using Wow.Core.Common;
using Wow.Infrastructure.Diagnostics;

namespace Wow.Tests;

internal static class RuntimeUtilityTests
{
    internal static async Task OperationBudgetsPropagateAcrossAwaitsAsync()
    {
        using var caller = new CancellationTokenSource();
        using var outer = OperationBudget.Enter(Timeout.InfiniteTimeSpan);
        using var callerScope = OperationBudget.EnterCancellation(caller.Token);
        using (OperationBudget.Enter(TimeSpan.FromMilliseconds(30)))
        {
            using var deadline = await Task.Run(() => OperationBudget.CreateCancellation()).ConfigureAwait(false);
            await ExpectAsync<OperationCanceledException>(() =>
                Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token).WaitAsync(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
            Require(!OperationBudget.IsCallerCancelled, "A deadline should not be classified as caller cancellation.");
        }

        CancellationTokenSource detached;
        using (OperationBudget.EnterCancellation(CancellationToken.None))
            detached = OperationBudget.CreateCancellation();
        using (detached)
            Require(detached.IsCancellationRequested, "Leaving a caller scope must cancel pending descendants.");

        using var restored = OperationBudget.CreateCancellation();
        Require(!restored.IsCancellationRequested, "Disposing the nested scope must restore the outer caller.");
        caller.Cancel();
        Require(restored.IsCancellationRequested && OperationBudget.IsCallerCancelled,
            "The caller must still be able to cancel restored downstream scopes.");
    }

    internal static async Task ExecutorRetiresAfterTimeoutAndDefersCleanupAsync()
    {
        var executor = new SerialOperationExecutor(TimeSpan.FromMilliseconds(300));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returnValue = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = 0;
        var operation = executor.RunTaskAsync(_ =>
        {
            started.SetResult();
            return returnValue.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        try
        {
            await ExpectAsync<InvalidOperationException>(() => executor.RunAsync(_ => 2)).ConfigureAwait(false);
            await ExpectAsync<TimeoutException>(() => operation.WaitAsync(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
            await ExpectAsync<ObjectDisposedException>(() => executor.RunAsync(_ => 3)).ConfigureAwait(false);

            var cleanup = executor.CloseAsync(() => Interlocked.Increment(ref cleaned));
            Require(ReferenceEquals(cleanup, executor.CloseAsync(() => Interlocked.Increment(ref cleaned))),
                "Repeated cleanup requests must share one completion.");
            Require(!cleanup.IsCompleted, "Cleanup must wait for an uncooperative operation to return.");
            returnValue.SetException(new IOException("A late operation fault"));
            await cleanup.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            Require(cleaned == 1, "A late fault must still allow cleanup once.");
        }
        finally
        {
            returnValue.TrySetResult(0);
        }
    }

    internal static async Task ExecutorPreservesCallerCancellationAndOrdinaryFailuresAsync()
    {
        var executor = new SerialOperationExecutor(Timeout.InfiniteTimeSpan);
        await ExpectAsync<IOException>(() => executor.RunAsync<int>(_ => throw new IOException())).ConfigureAwait(false);
        Require(await executor.RunAsync(_ => 9).ConfigureAwait(false) == 9,
            "A completed failure must release the executor for a later operation.");

        using var caller = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var operation = executor.RunTaskAsync(_ =>
            {
                started.SetResult();
                return finish.Task;
            }, caller.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            caller.Cancel();
            try
            {
                await operation.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                throw new InvalidOperationException("Expected the operation to acknowledge caller cancellation.");
            }
            catch (OperationCanceledException error)
            {
                Require(error.CancellationToken == caller.Token, "Caller cancellation must keep its original token.");
            }
            await ExpectAsync<ObjectDisposedException>(() => executor.RunAsync(_ => 0)).ConfigureAwait(false);
        }
        finally
        {
            finish.TrySetResult(0);
            await executor.CloseAsync(() => { }).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        }
    }

    internal static async Task ReportsRetryLockedReplacementAndRecordFailuresAsync()
    {
        var directory = Directory.CreateTempSubdirectory("wow-report-");
        try
        {
            var path = Path.Combine(directory.FullName, "status.json");
            var publisher = new ReportFilePublisher();
            const string original = """{"status":"旧状态"}""";
            const string updated = """{"status":"已更新"}""";
            Require(await publisher.TryWriteAsync(path, original).ConfigureAwait(false), "Initial report must be written.");
            Task<bool> pending;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                pending = publisher.TryWriteAsync(path, updated);
                await Task.Delay(65).ConfigureAwait(false);
                Require(!pending.IsCompleted && File.ReadAllText(path) == original,
                    "Content must remain intact while replacement is blocked.");
            }
            Require(await pending.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false)
                && File.ReadAllText(path) == updated && publisher.Status.FailureCount == 0,
                "A transient sharing violation should finish without recording a failure.");

            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Require(!await publisher.TryWriteAsync(path, original).ConfigureAwait(false),
                    "A report that remains locked must return a recoverable failure.");
                using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
                await ExpectAsync<OperationCanceledException>(() =>
                    publisher.TryWriteAsync(path, original, cancelled.Token)).ConfigureAwait(false);
            }
            Require(publisher.Status is { FailureCount: 1, LastFailureAtUtc: not null, LastFailureHResult: not null }
                && File.ReadAllText(path) == updated && Directory.GetFiles(directory.FullName).Length == 1,
                "Failure and cancellation must preserve the last report and remove temporary files.");
            Require(await publisher.TryWriteAsync(path, original).ConfigureAwait(false)
                && publisher.Status.FailureCount == 1, "A later report can succeed while preserving failure diagnostics.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task ExpectAsync<TException>(Func<Task> operation) where TException : Exception
    {
        try { await operation().ConfigureAwait(false); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
