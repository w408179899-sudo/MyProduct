using System.Globalization;
using Wow.Application.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Tests;

internal static class WorkerRecoveryTests
{
    internal static int RunFixture(string launch, string pipe)
    {
        return WorkerProcessHost.RunAsync(launch, (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            NoOpAppLogger.Instance, TimeSpan.FromSeconds(1), expectedProduct: "worker-recovery-test", expectedPipe: pipe,
            readKillCount: ReadCount, recoveryRequested: () => MarkerMatches("recovery-requested")).GetAwaiter().GetResult();

        long ReadCount()
        {
            if (MarkerMatches("unresponsive")) Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        bool MarkerMatches(string name)
        {
            var marker = Path.Combine(Path.GetDirectoryName(launch)!, name);
            return File.Exists(marker) && File.ReadAllText(marker) == Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        }
    }

    internal static async Task WorkerRequestReplacesProcessAndStopCancelsNextReplacementAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-worker-recovery-");
        var executable = Path.Combine(AppContext.BaseDirectory, "Wow.Tests.exe");
        var logger = new InMemoryAppLogger();
        var validating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var manager = new WorkerProcessManager(root.FullName, executable, "worker-recovery-test", logger, async (_, token) =>
        {
            if (++starts != 3) return;
            validating.TrySetResult();
            await resume.Task.WaitAsync(token);
        });
        var runtime = new AccountWorkerRuntime(manager, null!, false, logger);
        var account = Guid.NewGuid();
        var marker = Path.Combine(root.FullName, account.ToString("N"), "recovery-requested");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            await runtime.StartAsync(account, stop.Token);
            var first = runtime.Get(account).ProcessId;
            await MarkCurrentProcessAsync();
            await runtime.RefreshAsync(account, stop.Token);
            Require(runtime.Get(account).ProcessId is int replacement && replacement != first && starts == 2,
                "The published recovery request must replace even a responsive worker.");

            await MarkCurrentProcessAsync();
            var recovery = runtime.RefreshAsync(account, stop.Token);
            await validating.Task.WaitAsync(stop.Token);
            var stopping = runtime.StopAsync(account, stop.Token);
            resume.TrySetResult();
            await Task.WhenAll(recovery, stopping);
            await runtime.RefreshAsync(account, stop.Token);
            Require(!runtime.Get(account).Active && await manager.StatusAsync(account, stop.Token) is null &&
                logger.Entries.Count(entry => entry.EventName == "worker.ready") == 2,
                "Manual stop during recovery admission must prevent launching another worker.");
        }
        finally
        {
            resume.TrySetResult();
            await manager.StopAllAsync(CancellationToken.None);
            root.Delete(recursive: true);
        }

        Task MarkCurrentProcessAsync() => File.WriteAllTextAsync(marker,
            runtime.Get(account).ProcessId!.Value.ToString(CultureInfo.InvariantCulture), stop.Token);
    }

    internal static async Task ReplacesUnresponsiveWorkerAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-worker-recovery-");
        var executable = Path.Combine(AppContext.BaseDirectory, "Wow.Tests.exe");
        var logger = new InMemoryAppLogger();
        var manager = new WorkerProcessManager(root.FullName, executable, "worker-recovery-test", logger);
        var runtime = new AccountWorkerRuntime(manager, null!, false, logger);
        var account = Guid.NewGuid();
        var neighbor = Guid.NewGuid();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            await runtime.StartAsync(account, stop.Token);
            await runtime.StartAsync(neighbor, stop.Token);
            var original = runtime.Get(account).ProcessId!.Value;
            var neighborPid = runtime.Get(neighbor).ProcessId;
            var marker = Path.Combine(root.FullName, account.ToString("N"), "unresponsive");
            await File.WriteAllTextAsync(marker, original.ToString(CultureInfo.InvariantCulture), stop.Token);
            while (runtime.Get(account).ProcessId is not int replacement || replacement == original)
            {
                await runtime.RefreshAsync(account, stop.Token);
                await Task.Delay(20, stop.Token);
            }
            await runtime.RefreshAsync(neighbor, stop.Token);
            Require(runtime.Get(neighbor).ProcessId == neighborPid, "Recovery must not restart a neighboring account.");
            await runtime.StopAsync(account, stop.Token);
            await runtime.RefreshAsync(account, stop.Token);
            Require(!runtime.Get(account).Active && await manager.StatusAsync(account, stop.Token) is null,
                "Polling must not recreate a worker after a manual stop.");
        }
        finally
        {
            await manager.StopAllAsync(CancellationToken.None);
            root.Delete(recursive: true);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
