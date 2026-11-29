using Wow.Application.Shell;

namespace Wow.Tests;

internal static class MainWindowOperationsTests
{
    public static async Task DrainWaitsForCleanupAsync()
    {
        using var operations = new MainWindowOperations();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialization = operations.RunAsync(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
            finally
            {
                cancelled.TrySetResult();
                await cleanup.Task.ConfigureAwait(false);
            }
        });
        try
        {
            operations.BeginShutdown();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var drain = operations.DrainAsync();
            Require(!drain.IsCompleted, "The owner must stay alive until cancelled work finishes cleanup.");
            var lateActionRan = false;
            await ExpectCancelled(operations.RunAsync(_ => { lateActionRan = true; return Task.CompletedTask; })).ConfigureAwait(false);
            Require(!lateActionRan, "Late actions may not enter the closing workspace.");
            cleanup.TrySetResult();
            await drain.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            await ExpectCancelled(initialization).ConfigureAwait(false);
        }
        finally { cleanup.TrySetResult(); }
    }

    public static async Task FailedExitCanResumeAsync()
    {
        using var operations = new MainWindowOperations();
        var original = operations.Token;
        var action = operations.RunAsync(_ => throw new InvalidOperationException("fixture failure"));
        try
        {
            await action.ConfigureAwait(false);
            throw new Exception("Expected operation failure.");
        }
        catch (InvalidOperationException error) when (error.Message == "fixture failure") { }
        operations.BeginShutdown();
        await operations.DrainAsync().ConfigureAwait(false);
        operations.Resume();
        var invoked = false;
        await operations.RunAsync(token =>
        {
            Require(original.IsCancellationRequested && !token.IsCancellationRequested && !operations.IsClosing,
                "A failed exit recovers with a fresh cancellation scope.");
            invoked = true;
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        Require(invoked, "The next action can run after the failed exit.");
    }

    private static async Task ExpectCancelled(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected cancellation.");
    }

    private static void Require(bool valid, string description)
    {
        if (!valid) throw new InvalidOperationException(description);
    }
}
