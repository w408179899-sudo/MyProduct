using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Processes;

namespace Wow.Infrastructure.WorkerProcesses;

public sealed class WorkerProcessManager
{
    private readonly string _root;
    private readonly string _executable;
    private readonly string _product;
    private readonly IAppLogger _logger;
    private readonly Func<Guid, CancellationToken, Task>? _validateStart;
    private readonly SemaphoreSlim _lifecycle = new(1);
    private readonly TimeSpan _startupTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _stopTimeout = TimeSpan.FromSeconds(5);

    public WorkerProcessManager(string root, string executable, string product, IAppLogger logger)
        : this(root, executable, product, logger, null) { }

    internal WorkerProcessManager(string root, string executable, string product, IAppLogger logger,
        Func<Guid, CancellationToken, Task>? validateStart)
    {
        _root = Path.GetFullPath(root);
        _executable = Path.GetFullPath(executable);
        _product = product;
        _logger = logger;
        _validateStart = validateStart;
    }

    public async Task<WorkerProcessStatus> StartAsync(Guid id, CancellationToken token) =>
        (await StartIfAsync(id, static () => true, token).ConfigureAwait(false))!;

    internal async Task<WorkerProcessStatus?> StartIfAsync(Guid id, Func<bool> shouldStart, CancellationToken token, bool scheduled = false)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try { return shouldStart() ? await StartCoreAsync(id, shouldStart, token, scheduled: scheduled).ConfigureAwait(false) : null; }
        finally { _lifecycle.Release(); }
    }

    internal async Task<WorkerProcessStatus?> RestartAsync(Guid id, Func<bool> shouldRestart, CancellationToken token, int worldRestarts = 0)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!shouldRestart()) return null;
            await StopCoreAsync(id, token).ConfigureAwait(false);
            return shouldRestart() ? await StartCoreAsync(id, shouldRestart, token, recovery: true, worldRestarts: worldRestarts).ConfigureAwait(false) : null;
        }
        finally { _lifecycle.Release(); }
    }

    private async Task<WorkerProcessStatus?> StartCoreAsync(Guid id, Func<bool> shouldStart, CancellationToken token,
        bool recovery = false, int worldRestarts = 0, bool scheduled = false)
    {
        Process? process = null;
        string? writtenLaunch = null;
        var stage = "discovery";
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (await FindAsync(id, token).ConfigureAwait(false) is { } existing)
            {
                stage = "existing_status";
                return await ReadStatusAsync(existing, token).ConfigureAwait(false);
            }

            stage = "validation";
            if (_validateStart is not null) await _validateStart(id, token).ConfigureAwait(false);
            stage = "launch_file";
            var path = LaunchFile(id);
            var launch = new WorkerLaunch(id, StateFile(id), "wow-worker-" + Guid.NewGuid().ToString("N"),
                Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), _product, DateTimeOffset.UtcNow, recovery, worldRestarts, scheduled);
            await AtomicJsonFile.WriteAsync(path, launch, WorkerProcessFiles.Json, token).ConfigureAwait(false);
            writtenLaunch = path;
            stage = "launch";
            token.ThrowIfCancellationRequested();
            if (!shouldStart()) return null;
            var start = ChildProcess.StartInfo(_executable, "--worker", path, launch.PipeName);
            // A detached worker must not keep the invoking manager's standard pipes open.
            start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
            process = Process.Start(start) ?? throw new InvalidOperationException("无法启动后台进程。");
            stage = "descriptor";
            var descriptor = await WaitForDescriptorAsync(launch, process, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("后台进程在就绪前退出。");
            stage = "status";
            var status = await ReadStatusAsync(descriptor, token).ConfigureAwait(false);
            _logger.Info("worker.ready", new Dictionary<string, object?>
            {
                ["workerId"] = id, ["processId"] = status.ProcessId, ["startedAt"] = status.StartedAt,
                ["recovery"] = recovery, ["worldRestarts"] = worldRestarts, ["scheduled"] = scheduled,
                ["elapsedMs"] = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
            return status;
        }
        catch (Exception error)
        {
            _logger.Warn("worker.start_interrupted", new Dictionary<string, object?>
            {
                ["workerId"] = id, ["processId"] = process?.Id, ["stage"] = stage, ["errorType"] = error.GetType().Name,
                ["reason"] = stage == "validation" && error is InvalidOperationException ? error.Message : null,
                ["exitCode"] = TryExitCode(process), ["recovery"] = recovery, ["cancelled"] = token.IsCancellationRequested,
                ["elapsedMs"] = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
            });
            if (process is not null)
                await ChildProcess.TerminateAsync(process, _stopTimeout).ConfigureAwait(false);
            throw;
        }
        finally
        {
            process?.Dispose();
            if (writtenLaunch is not null) WorkerProcessHost.TryDelete(writtenLaunch);
        }
    }

    public async Task<WorkerProcessStatus?> StatusAsync(Guid id, CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var descriptor = await FindAsync(id, token, waitForPending: false).ConfigureAwait(false);
            return descriptor is null ? null : await ReadStatusAsync(descriptor, token).ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    internal async Task<WorkerSnapshotReply<T>?> ReadSnapshotAsync<T>(Guid id, string method, CancellationToken token,
        bool retryMissing = true) where T : class
    {
        if (!method.StartsWith("snapshot.", StringComparison.Ordinal)) throw new ArgumentException(nameof(method));
        var descriptor = await FindAsync(id, token, retryMissing: retryMissing).ConfigureAwait(false);
        if (descriptor is null) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var snapshot = await new WorkerRpcClient(descriptor.PipeName, descriptor.Token)
                .CallAsync<T>(method, [], deadline.Token).ConfigureAwait(false);
            return new(snapshot);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("等待后台快照超时。");
        }
        catch (WorkerRpcException error)
        {
            throw new InvalidOperationException(error.Message, error);
        }
        catch (IOException) when (!token.IsCancellationRequested)
        {
            if (await FindAsync(id, token, retryMissing: retryMissing).ConfigureAwait(false) is null) return null;
            throw;
        }
    }

    public async Task StopAsync(Guid id, CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try { await StopCoreAsync(id, token).ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAllAsync(CancellationToken token)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_root)) return;
            var failures = new List<Exception>();
            foreach (var directory in Directory.EnumerateDirectories(_root))
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out var id)) continue;
                try { await StopCoreAsync(id, token).ConfigureAwait(false); }
                catch (Exception error) when (!token.IsCancellationRequested) { failures.Add(error); }
            }
            if (failures.Count != 0) throw new AggregateException("部分后台进程未能退出。", failures);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StopCoreAsync(Guid id, CancellationToken token)
    {
        var descriptor = await FindAsync(id, token).ConfigureAwait(false);
        if (descriptor is null) return;
        using var process = OpenOwnedProcess(descriptor);
        if (process is null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_stopTimeout);
        var started = Stopwatch.GetTimestamp();
        var mode = "graceful";
        var stage = "shutdown_rpc";
        try
        {
            var client = new WorkerRpcClient(descriptor.PipeName, descriptor.Token);
            await client.CallAsync<bool>("shutdown", [], deadline.Token).ConfigureAwait(false);
            stage = "wait_exit";
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or TimeoutException or WorkerRpcException or OperationCanceledException)
        {
            mode = "termination_requested";
            _logger.Warn("worker.shutdown_timeout", new Dictionary<string, object?>
            {
                ["workerId"] = id, ["processId"] = descriptor.ProcessId, ["startedAt"] = descriptor.StartedAt,
                ["stage"] = stage, ["error"] = error.Message, ["errorType"] = error.GetType().Name,
                ["elapsedMs"] = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                ["budgetMs"] = _stopTimeout.TotalMilliseconds
            });
            await ChildProcess.TerminateAsync(process, _stopTimeout).ConfigureAwait(false);
        }
        WorkerProcessHost.TryDelete(StateFile(id));
        _logger.Info("worker.stopped", new Dictionary<string, object?>
        {
            ["workerId"] = id, ["processId"] = descriptor.ProcessId, ["startedAt"] = descriptor.StartedAt,
            ["shutdownMode"] = mode, ["exitCode"] = TryExitCode(process),
            ["elapsedMs"] = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
        });
    }

    private static int? TryExitCode(Process? process)
    {
        try { return process is { HasExited: true } ? process.ExitCode : null; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    internal bool HasStartingOrRunningWorker(Guid id) =>
        ReadPendingLaunch(id, retryMissing: false) is not null || FindRunningWorker(id, retryMissing: false) is not null;

    private async Task<WorkerDescriptor?> FindAsync(Guid id, CancellationToken token, bool waitForPending = true,
        bool retryMissing = true)
    {
        var descriptor = FindRunningWorker(id, retryMissing);
        if (descriptor is not null) return descriptor;
        var pending = ReadPendingLaunch(id, retryMissing);
        return waitForPending && pending is not null
            ? await WaitForDescriptorAsync(pending, null, token, retryMissing).ConfigureAwait(false)
            : null;
    }

    private WorkerDescriptor? FindRunningWorker(Guid id, bool retryMissing)
    {
        var descriptor = ReadDescriptor(id, StateFile(id), retryMissing);
        if (descriptor is null) return null;
        using var process = OpenOwnedProcess(descriptor);
        return process is null ? null : descriptor;
    }

    private WorkerLaunch? ReadPendingLaunch(Guid id, bool retryMissing)
    {
        var pending = WorkerProcessFiles.Read<WorkerLaunch>(LaunchFile(id), retryMissing);
        return pending is not null && pending.CreatedAt + _startupTimeout > DateTimeOffset.UtcNow && pending.Id == id
            ? pending : null;
    }

    private async Task<WorkerDescriptor?> WaitForDescriptorAsync(WorkerLaunch launch, Process? started, CancellationToken token,
        bool retryMissing = true)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var remaining = launch.CreatedAt + _startupTimeout - DateTimeOffset.UtcNow;
        deadline.CancelAfter(remaining <= TimeSpan.Zero ? TimeSpan.Zero :
            remaining < _startupTimeout ? remaining : _startupTimeout);
        try
        {
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (started is not null && ChildProcess.HasExited(started)) return null;
                var descriptor = ReadDescriptor(launch.Id, StateFile(launch.Id), retryMissing);
                if (descriptor is not null && descriptor.PipeName == launch.PipeName && descriptor.Token == launch.Token &&
                    (started is null || started.Id == descriptor.ProcessId))
                {
                    using var process = OpenOwnedProcess(descriptor);
                    if (process is not null) return descriptor;
                }
                await Task.Delay(50, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (started is null) return null;
            throw new TimeoutException("等待后台进程就绪超时。");
        }
    }

    private static WorkerDescriptor? ReadDescriptor(Guid id, string state, bool retryMissing)
    {
        var descriptor = WorkerProcessFiles.Read<WorkerDescriptor>(state, retryMissing);
        if (descriptor is not null && (descriptor.Id != id || descriptor.ProcessId <= 0 ||
            descriptor.StartedAt == default || descriptor.Token is not { Length: 64 } || string.IsNullOrWhiteSpace(descriptor.PipeName)))
            throw new InvalidDataException("后台进程身份文件无效。");
        return descriptor;
    }

    private Process? OpenOwnedProcess(WorkerDescriptor descriptor)
    {
        Process process;
        try { process = Process.GetProcessById(descriptor.ProcessId); }
        catch (ArgumentException) { return null; }
        var owned = false;
        try
        {
            owned = !process.HasExited && process.StartTime.ToUniversalTime().Ticks == descriptor.StartedAt.UtcTicks
                && string.Equals(process.MainModule?.FileName, _executable, StringComparison.OrdinalIgnoreCase);
            return owned ? process : null;
        }
        catch (Exception error) when ((error is InvalidOperationException or Win32Exception) && ChildProcess.HasExited(process))
        { return null; }
        finally { if (!owned) process.Dispose(); }
    }

    private static async Task<WorkerProcessStatus> ReadStatusAsync(WorkerDescriptor descriptor, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var status = await new WorkerRpcClient(descriptor.PipeName, descriptor.Token)
                .CallAsync<WorkerProcessStatus>("status", [], deadline.Token).ConfigureAwait(false);
            if (status is null || status.ProcessId != descriptor.ProcessId || status.StartedAt != descriptor.StartedAt)
                throw new InvalidDataException("后台进程报告的身份不匹配。");
            return status;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("读取后台状态超时。"); }
    }

    internal string WorkerFolder(Guid id) => Path.Combine(_root, id.ToString("N"));
    private string StateFile(Guid id) => Path.Combine(WorkerFolder(id), "worker.json");
    private string LaunchFile(Guid id) => Path.Combine(WorkerFolder(id), "launch.json");

    internal sealed record WorkerSnapshotReply<T>(T? Snapshot) where T : class;
}
