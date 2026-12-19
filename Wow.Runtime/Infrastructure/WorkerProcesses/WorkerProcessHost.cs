using System.Diagnostics;
using System.Text.Json;
using Wow.Application.Scheduling;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Config;

namespace Wow.Infrastructure.WorkerProcesses;

public static class WorkerProcessHost
{
    public static async Task<int> RunAsync(string launchFile, Func<Guid, CancellationToken, Task> runWork,
        IAppLogger logger, TimeSpan interval, CancellationToken token = default, string? expectedProduct = null,
        string? expectedPipe = null, Func<string, CancellationToken, Task<object?>>? readSnapshot = null,
        Func<long>? readKillCount = null, Func<long>? readDeathCount = null, Func<bool>? recoveryRequested = null,
        Action<bool, bool>? onLaunch = null, Action<int>? onWorldRestarts = null, Func<int>? requestedWorldRestart = null,
        Func<WorkerActivity?>? readActivity = null)
    {
        var launch = WorkerProcessFiles.Read<WorkerLaunch>(launchFile) ?? throw new InvalidDataException("缺少后台启动配置。");
        if (launch.Id == Guid.Empty || string.IsNullOrWhiteSpace(launch.PipeName) || launch.Token is not { Length: 64 } ||
            string.IsNullOrWhiteSpace(launch.Product) || expectedProduct is not null && launch.Product != expectedProduct ||
            expectedPipe is not null && launch.PipeName != expectedPipe ||
            !string.Equals(Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(launchFile))), launch.Id.ToString("N"),
                StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(launchFile)),
                Path.GetDirectoryName(Path.GetFullPath(launch.StateFile)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("后台启动配置无效。");
        using var instance = new Mutex(false, @"Local\WOWwow.Worker." + WorkerProcessFiles.Identity(launch.StateFile),
            out var created);
        if (!created)
        {
            logger.Warn("worker.instance_busy", new Dictionary<string, object?>
                { ["workerId"] = launch.Id, ["processId"] = Environment.ProcessId, ["exitCode"] = 13 });
            return 13;
        }
        onLaunch?.Invoke(launch.Recovery, launch.Scheduled);
        onWorldRestarts?.Invoke(launch.Recovery ? launch.WorldRestarts : 0);
        using var process = Process.GetCurrentProcess();
        var descriptor = new WorkerDescriptor(launch.Id, process.Id, process.StartTime.ToUniversalTime(),
            launch.PipeName, launch.Token);
        await AtomicJsonFile.WriteAsync(launch.StateFile, descriptor, WorkerProcessFiles.Json, token).ConfigureAwait(false);
        var fields = WorkerProcessFiles.Fields(launch.Id);
        fields["processId"] = descriptor.ProcessId;
        fields["startedAt"] = descriptor.StartedAt;
        fields["recovery"] = launch.Recovery;
        fields["scheduled"] = launch.Scheduled;
        fields["worldRestarts"] = launch.Recovery ? launch.WorldRestarts : 0;
        logger.Info("worker.started", fields);
        var elapsed = Stopwatch.StartNew();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var execution = new SemaphoreSlim(1);
        var completed = 0L;
        var shutdownRequested = 0;
        var server = new WorkerRpcServer(launch.PipeName, launch.Token, Handle,
            method =>
            {
                if (method != "shutdown") return;
                Volatile.Write(ref shutdownRequested, 1);
                lifetime.Cancel();
            });
        var rpc = server.RunAsync(lifetime.Token);
        var work = PeriodicWork.RunAsync(ExecuteOnceAsync, logger, interval, maxRetries: 2,
            TimeSpan.FromMilliseconds(250), lifetime.Token, workerId: launch.Id);
        Task? first = null;
        try
        {
            first = await Task.WhenAny(rpc, work).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return 0; }
        finally
        {
            lifetime.Cancel();
            try { await Task.WhenAll(rpc, work).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                TryDelete(launch.StateFile);
                var reason = rpc.IsFaulted || work.IsFaulted ? "loop_faulted" :
                    Volatile.Read(ref shutdownRequested) != 0 ? "shutdown_requested" :
                    token.IsCancellationRequested ? "host_cancelled" : "loop_completed";
                var fault = (work.Exception ?? rpc.Exception)?.GetBaseException();
                logger.Info("worker.loop.exit", new Dictionary<string, object?>(fields)
                {
                    ["reason"] = reason, ["errorType"] = fault?.GetType().Name,
                    ["workStatus"] = work.Status.ToString(), ["rpcStatus"] = rpc.Status.ToString(),
                    ["loop"] = work.IsFaulted || (!rpc.IsFaulted && first == work) ? "work" : "rpc",
                    ["elapsedMs"] = elapsed.ElapsedMilliseconds, ["completed"] = Interlocked.Read(ref completed)
                });
            }
        }

        async Task ExecuteOnceAsync(CancellationToken cancellation)
        {
            await execution.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                await runWork(launch.Id, cancellation).ConfigureAwait(false);
                Interlocked.Increment(ref completed);
            }
            finally { execution.Release(); }
        }

        async Task<object?> Handle(string method, JsonElement[] arguments, IProgress<string> progress, CancellationToken cancellation)
        {
            if (arguments.Length != 0) throw new InvalidDataException("此后台命令不接受参数。");
            switch (method)
            {
                case "status":
                    return new WorkerProcessStatus(descriptor.ProcessId, descriptor.StartedAt, Interlocked.Read(ref completed))
                    {
                        Activity = readActivity?.Invoke(),
                        KillCount = readKillCount?.Invoke(), DeathCount = readDeathCount?.Invoke(),
                        RecoveryRequested = recoveryRequested?.Invoke() == true,
                        RequestedWorldRestart = requestedWorldRestart?.Invoke() ?? 0
                    };
                case "shutdown": return true;
                case "run":
                    // This command has its own pipe cancellation and does not outlive the caller.
                    progress.Report("后台任务已开始。");
                    await ExecuteOnceAsync(cancellation).ConfigureAwait(false);
                    return Interlocked.Read(ref completed);
                default:
                    if (readSnapshot is not null && method.StartsWith("snapshot.", StringComparison.Ordinal))
                        return await readSnapshot(method, cancellation).ConfigureAwait(false);
                    throw new InvalidOperationException("未知后台命令。");
            }
        }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
