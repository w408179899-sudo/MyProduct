using System.Globalization;
using Wow.Application.Accounts;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.WorkerProcesses;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static class WorkerRecoveryTests
{
    internal static int RunFixture(string launch, string pipe)
    {
        var worldRestarts = 0;
        return WorkerProcessHost.RunAsync(launch, (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            NoOpAppLogger.Instance, TimeSpan.FromSeconds(1), expectedProduct: "worker-recovery-test", expectedPipe: pipe,
            readActivity: () => new("战斗中", DateTimeOffset.UnixEpoch)
            {
                Behavior = new(Environment.ProcessId, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1),
                    BehaviorCatalog.All.ToDictionary(d => (int)d.Socket, d => (int)d.Socket % 101), "M", "Bags")
            },
            readKillCount: ReadCount, readDeathCount: () => MarkerMatches("stats") ? 2 : 0,
            recoveryRequested: () => MarkerMatches("recovery-requested"),
            onWorldRestarts: value => worldRestarts = value,
            requestedWorldRestart: () => MarkerMatches("world") ? worldRestarts + 1 : 0,
            onLaunch: new WorkerWorkflowStore(Path.GetDirectoryName(launch)!).Begin).GetAwaiter().GetResult();

        long ReadCount()
        {
            if (MarkerMatches("unresponsive")) Thread.Sleep(Timeout.Infinite);
            return MarkerMatches("stats") ? 7 : 0;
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
            Require(runtime.Get(account).Activity is { Name: "战斗中" } activity && activity.Since == DateTimeOffset.UnixEpoch,
                "现有状态请求应带回动作及其开始时间。");
            Require(runtime.Get(account).Activity?.Behavior is { } model && model.Revision == first &&
                model.Values.Count == BehaviorCatalog.All.Count &&
                BehaviorCatalog.All.All(d => model.Values[(int)d.Socket] == (int)d.Socket % 101),
                "账号状态应带回本进程的全部游标。");
            var started = runtime.Get(account).Started;
            await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(marker)!, "stats"),
                first!.Value.ToString(CultureInfo.InvariantCulture), stop.Token);
            var store = new WorkerWorkflowStore(Path.GetDirectoryName(marker)!);
            store.Save("hunt", "AuctionTravel");
            await MarkCurrentProcessAsync();
            await runtime.RefreshAsync(account, stop.Token);
            Require(store.Read<string>("hunt") == "AuctionTravel", "A replacement must preserve the account workflow.");
            Require(runtime.Get(account).ProcessId is int replacement && replacement != first && starts == 2,
                "The published recovery request must replace even a responsive worker.");
            Require(runtime.Get(account).Activity?.Behavior?.Revision == runtime.Get(account).ProcessId,
                "后台进程替换后不能沿用旧进程的模型。");

            var request = logger.Entries.Single(e => e.EventName == "manager.worker_recovery_requested").Fields;
            var recovered = logger.Entries.Single(e => e.EventName == "manager.worker_recovered").Fields;
            Require(request.GetValueOrDefault("recoveryId") is Guid correlation &&
                Equals(recovered["recoveryId"], correlation) && Equals(request["processId"], first) &&
                Equals(recovered["previousProcessId"], first) && Equals(recovered["processId"], runtime.Get(account).ProcessId) &&
                logger.Entries.Any(e => e.EventName == "worker.stopped" && Equals(e.Fields["processId"], first) &&
                    e.Fields["shutdownMode"] is "graceful" && e.Fields["exitCode"] is 0),
                "管理器要关联原进程、退出方式和接替进程。");

            await MarkCurrentProcessAsync();
            var recovery = runtime.RefreshAsync(account, stop.Token);
            await validating.Task.WaitAsync(stop.Token);
            Require(runtime.Get(account) is { Active: true, Activity: null, KillCount: 7, DeathCount: 2 } waiting &&
                waiting.Started == started, "恢复等待期间应保留本次运行的起点和累计统计。");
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

    internal static async Task ThreeWorldReplacementsAsync()
    {
        var root = Directory.CreateTempSubdirectory("wow-world-recovery-");
        var logger = new InMemoryAppLogger();
        var manager = new WorkerProcessManager(root.FullName, Path.Combine(AppContext.BaseDirectory, "Wow.Tests.exe"),
            "worker-recovery-test", logger);
        var runtime = new AccountWorkerRuntime(manager, null!, false, logger);
        var account = Guid.NewGuid();
        var neighbor = Guid.NewGuid();
        var scope = Path.Combine(root.FullName, account.ToString("N"));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await runtime.StartAsync(account, stop.Token);
            await runtime.StartAsync(neighbor, stop.Token);
            var other = runtime.Get(neighbor).ProcessId;
            var started = runtime.Get(account).Started;
            var store = new WorkerWorkflowStore(scope);
            store.Save("hunt", "AuctionTravel");
            for (var i = 1; i <= 3; i++)
            {
                var pid = runtime.Get(account).ProcessId!.Value;
                await File.WriteAllTextAsync(Path.Combine(scope, "stats"), pid.ToString(CultureInfo.InvariantCulture), stop.Token);
                await File.WriteAllTextAsync(Path.Combine(scope, "world"), pid.ToString(CultureInfo.InvariantCulture), stop.Token);
                Require((await manager.StatusAsync(account, stop.Token))?.RequestedWorldRestart == i, "恢复次数未传递到新后台。");
                await runtime.RefreshAsync(account, stop.Token);
                await runtime.RefreshAsync(account, stop.Token);
                var view = runtime.Get(account);
                Require(started != null && view.Started == started && view.KillCount == 7 * i && view.DeathCount == 2 * i,
                    "自动恢复应累计最后一份统计，重复刷新不能重复累加。");
                Require(runtime.Get(account).ProcessId is int current && current != pid &&
                    store.Read<string>("hunt") == "AuctionTravel", "首次世界数据失败可替换三次且保留拍卖任务。");
            }
            Require((await manager.StatusAsync(neighbor, stop.Token))?.ProcessId == other, "不能重启其他账号。");
            await runtime.StopAsync(account, stop.Token);
            await runtime.RefreshAsync(account, stop.Token);
            Require(!runtime.Get(account).Active, "手动停止取消恢复。");
            await runtime.StartAsync(account, stop.Token, new AccountRunStats(started!.Value, 21, 6), scheduled: true);
            await runtime.RefreshAsync(account, stop.Token);
            Require(runtime.Get(account) is { KillCount: 21, DeathCount: 6 } scheduled && scheduled.Started == started,
                "定时重启后应沿用原运行统计。");
            await runtime.StopAsync(account, stop.Token);
            await runtime.StartAsync(account, stop.Token);
            Require(runtime.Get(account) is { KillCount: 0, DeathCount: 0 } fresh && fresh.Started > started,
                "手动停启应重新计时并清零统计。");
            Require(runtime.Get(neighbor) is { KillCount: 0, DeathCount: 0 }, "账号之间不共享统计。");
        }
        finally
        {
            await manager.StopAllAsync(CancellationToken.None);
            root.Delete(recursive: true);
        }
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
            var store = new WorkerWorkflowStore(Path.Combine(root.FullName, account.ToString("N")));
            store.Save("hunt", "Return");
            var original = runtime.Get(account).ProcessId!.Value;
            var started = runtime.Get(account).Started;
            await File.WriteAllTextAsync(Path.Combine(root.FullName, account.ToString("N"), "stats"),
                original.ToString(CultureInfo.InvariantCulture), stop.Token);
            await runtime.RefreshAsync(account, stop.Token);
            var neighborPid = runtime.Get(neighbor).ProcessId;
            var marker = Path.Combine(root.FullName, account.ToString("N"), "unresponsive");
            await File.WriteAllTextAsync(marker, original.ToString(CultureInfo.InvariantCulture), stop.Token);
            while (runtime.Get(account).ProcessId is not int replacement || replacement == original)
            {
                await runtime.RefreshAsync(account, stop.Token);
                await Task.Delay(20, stop.Token);
            }
            Require(store.Read<string>("hunt") == "Return", "An unresponsive process must not lose return progress.");
            var failed = logger.Entries.Where(e => e.EventName == "manager.worker_status_failed").ToArray();
            Require(failed.Length == 3 && failed.All(e => Equals(e.Fields["processId"], original)) &&
                failed[^1].Fields["consecutiveFailures"] is 3 && failed[^1].Fields["errorType"] is string &&
                logger.Entries.Any(e => e.EventName == "manager.worker_recovered" &&
                    Equals(e.Fields["previousProcessId"], original) && e.Fields["reason"] is "ipc_unresponsive"),
                "IPC 连续失联要有三次独立证据，并关联到被替换的进程。");
            Require(runtime.Get(account) is { KillCount: 7, DeathCount: 2 } restored && restored.Started == started,
                "失联恢复应使用最后一次成功读取的统计。");
            await runtime.RefreshAsync(neighbor, stop.Token);
            Require(runtime.Get(neighbor).ProcessId == neighborPid, "Recovery must not restart a neighboring account.");
            await runtime.StopAsync(account, stop.Token);
            await runtime.RefreshAsync(account, stop.Token);
            Require(!runtime.Get(account).Active && await manager.StatusAsync(account, stop.Token) is null,
                "Polling must not recreate a worker after a manual stop.");
            await runtime.StartAsync(account, stop.Token);
            Require(store.Read<string>("hunt") is null, "A fresh launch must not run the canceled trip.");
            var lastPid = runtime.Get(account).ProcessId;
            await manager.StopAsync(account, stop.Token);
            await runtime.RefreshAsync(account, stop.Token);
            await runtime.RefreshAsync(account, stop.Token);
            Require(logger.Entries.Count(e => e.EventName == "manager.worker_missing" &&
                Equals(e.Fields["processId"], lastPid)) == 1, "运行中的后台消失要保留最后进程且只记录一次。");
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
