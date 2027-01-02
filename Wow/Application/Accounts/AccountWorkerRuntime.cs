using System.Collections.Concurrent;
using Wow.Application.Licensing;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Localization;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Application.Accounts;

internal sealed class AccountWorkerRuntime(WorkerProcessManager workers, LicenseCoordinator license,
    bool requireAuthorization, IAppLogger logger) : IAccountRuntime
{
    private readonly ConcurrentDictionary<Guid, AccountWorkerView> _statuses = new();
    private readonly ConcurrentDictionary<Guid, RecoveryState> _recovery = new();
    private readonly object _lifecycle = new();

    public AccountWorkerView Get(Guid accountId) => _statuses.TryGetValue(accountId, out var view) ? view : new("未运行");

    public async Task RefreshAsync(Guid accountId, CancellationToken token)
    {
        var state = GetRecovery(accountId);
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var generation = state.Generation;
            state.ResetFor(generation);
            if (state.RestartPending && MayRecover(state, generation))
            {
                await RecoverWorkerAsync(accountId, state, generation, token).ConfigureAwait(false);
                return;
            }

            WorkerProcessStatus? status;
            var pollStarted = Environment.TickCount64;
            try { status = await workers.StatusAsync(accountId, token).ConfigureAwait(false); }
            catch (Exception error) when (!token.IsCancellationRequested && MayRecover(state, generation) &&
                error is IOException or TimeoutException or WorkerRpcException)
            {
                state.UnresponsivePolls++;
                logger.Warn("manager.worker_status_failed", new Dictionary<string, object?>
                {
                    ["workerId"] = accountId, ["processId"] = Get(accountId).ProcessId,
                    ["consecutiveFailures"] = state.UnresponsivePolls, ["errorType"] = error.GetType().Name,
                    ["elapsedMs"] = Environment.TickCount64 - pollStarted
                });
                if (state.UnresponsivePolls >= 3)
                {
                    RequestRecovery(accountId, state, "ipc_unresponsive");
                    await RecoverWorkerAsync(accountId, state, generation, token).ConfigureAwait(false);
                }
                return;
            }

            if (state.Generation != generation) return;
            var failedPolls = state.UnresponsivePolls;
            state.UnresponsivePolls = 0;
            if (status is null)
            {
                state.Disarm(generation);
                state.Previous = null;
                if (WorkerWorkflowStore.BagReturnStopped(workers.WorkerFolder(accountId)))
                {
                    _statuses[accountId] = new("包满炉石已落地，脚本已停止") { BagReturnStopped = true };
                    return;
                }
                if (ReadDeathStop(accountId) is { } rule)
                {
                    _statuses[accountId] = new(UiText.Format("{0}分钟内死亡{1}次，已停止", rule.Minutes, rule.Count));
                    return;
                }
                if (_statuses.TryRemove(accountId, out var previous) && previous.Active)
                    logger.Warn("manager.worker_missing", new Dictionary<string, object?>
                    {
                        ["workerId"] = accountId, ["processId"] = previous.ProcessId, ["activity"] = previous.Activity?.Name,
                        ["activitySince"] = previous.Activity?.Since, ["consecutiveFailures"] = failedPolls,
                        ["reason"] = "no_worker_status"
                    });
                return;
            }
            if (failedPolls > 0)
                logger.Info("manager.worker_status_resumed", new Dictionary<string, object?>
                    { ["workerId"] = accountId, ["processId"] = status.ProcessId, ["failedPolls"] = failedPolls });
            if ((status.RecoveryRequested || status.RequestedWorldRestart is >= 1 and <= GameRecovery.MaximumWorldRestarts) &&
                MayRecover(state, generation))
            {
                state.WorldRestart = status.RecoveryRequested ? 0 : status.RequestedWorldRestart;
                RequestRecovery(accountId, state, state.WorldRestart == 0 ? "worker_requested" : "world_snapshot", status);
                await RecoverWorkerAsync(accountId, state, generation, token).ConfigureAwait(false);
                return;
            }
            var view = ToView(status, state.Previous);
            if (await TryReadCharacterAsync(accountId, token).ConfigureAwait(false) is { } character)
                view = view with { Character = character };
            if (state.Generation == generation) _statuses[accountId] = view;
        }
        finally { state.Gate.Release(); }
    }

    private void RequestRecovery(Guid id, RecoveryState state, string reason, WorkerProcessStatus? finalStatus = null)
    {
        state.RestartPending = true;
        // Freeze the outgoing worker's totals once, even when replacement takes several retries.
        var totals = finalStatus is null ? Get(id) : ToView(finalStatus, state.Previous);
        state.Previous = totals.Stats;
        _statuses[id] = totals with { Status = "后台自动恢复中", ProcessId = null, Character = null, Activity = null };
        state.Recovery = new RecoveryTrace(totals.ProcessId, reason, state.WorldRestart);
        var fields = state.Recovery.Fields(id);
        fields["processId"] = totals.ProcessId;
        fields["activity"] = totals.Activity?.Name;
        fields["activitySince"] = totals.Activity?.Since;
        fields["consecutiveFailures"] = state.UnresponsivePolls;
        logger.Warn("manager.worker_recovery_requested", fields);
    }

    private async Task RecoverWorkerAsync(Guid id, RecoveryState state, long generation, CancellationToken token)
    {
        if (DateTimeOffset.UtcNow < state.RetryAt) return;
        var trace = state.Recovery!;
        if (state.WorldRestart == 0 && state.Budget.RetryAt(DateTimeOffset.UtcNow) is { } next)
        {
            state.RetryAt = next;
            _statuses[id] = Get(id) with { Status = "后台重启冷却中" };
            var fields = trace.Fields(id);
            fields["retryAt"] = next;
            logger.Warn("manager.worker_recovery_limited", fields);
            return;
        }
        try
        {
            var status = await workers.RestartAsync(id, () => MayRecover(state, generation), token, state.WorldRestart).ConfigureAwait(false);
            if (status is null || !MayRecover(state, generation))
            {
                logger.Info("manager.worker_recovery_cancelled", trace.Fields(id));
                return;
            }
            if (state.WorldRestart == 0) state.Budget.Record(DateTimeOffset.UtcNow);
            state.WorldRestart = 0;
            state.RestartPending = false;
            state.UnresponsivePolls = 0;
            state.RestartFailures = 0;
            state.RetryAt = default;
            _statuses[id] = ToView(status, state.Previous);
            var fields = trace.Fields(id);
            fields["processId"] = status.ProcessId;
            fields["startedAt"] = status.StartedAt;
            logger.Info("manager.worker_recovered", fields);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !MayRecover(state, generation))
        {
            logger.Info("manager.worker_recovery_cancelled", trace.Fields(id));
        }
        catch (Exception error) when (!token.IsCancellationRequested && MayRecover(state, generation) &&
            error is IOException or TimeoutException or WorkerRpcException or InvalidOperationException or
                System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            var seconds = ++state.RestartFailures switch { 1 => 3, 2 => 10, _ => 30 };
            state.RetryAt = DateTimeOffset.UtcNow.AddSeconds(seconds);
            var fields = trace.Fields(id);
            fields["retryAfterMs"] = seconds * 1000;
            fields["failedAttempts"] = state.RestartFailures;
            logger.Error("manager.worker_recovery_retry", error, fields);
        }
    }

    private bool MayRecover(RecoveryState state, long generation) =>
        state.IsWanted(generation) && (!requireAuthorization || license.IsAuthorized);

    private DeathStopSettings? ReadDeathStop(Guid id)
    {
        var folder = workers.WorkerFolder(id);
        // Avoid the workflow store's missing-file retries on every idle account poll.
        if (!File.Exists(Path.Combine(folder, "workflow-death.json"))) return null;
        try { return WorkerDeathGuard.ReadStopRule(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            logger.Error("manager.death_status_failed", error, new Dictionary<string, object?> { ["workerId"] = id });
            return null;
        }
    }

    private RecoveryState GetRecovery(Guid id) => _recovery.GetOrAdd(id, static _ => new());

    private async Task<CharacterIdentity?> TryReadCharacterAsync(Guid accountId, CancellationToken token)
    {
        // Character display is optional for older workers and must not hold up status refresh.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        try
        {
            return (await workers.ReadSnapshotAsync<CharacterIdentity>(accountId, WorkerSnapshotAccess.Character, deadline.Token)
                .ConfigureAwait(false))?.Snapshot;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is OperationCanceledException or InvalidOperationException or IOException or TimeoutException)
        {
            return null;
        }
    }

    private static AccountWorkerView ToView(WorkerProcessStatus status, AccountRunStats? previous) =>
        new("后台运行中", status.ProcessId, previous?.Started ?? status.StartedAt, true,
            Total(previous?.KillCount, status.KillCount), DeathCount: Total(previous?.DeathCount, status.DeathCount),
            Activity: status.Activity);

    private static long? Total(long? previous, long? current) =>
        current is null ? previous : (previous ?? 0) + current.Value;

    public async Task StartAsync(Guid accountId, CancellationToken token, AccountRunStats? resume = null, bool scheduled = false)
    {
        RecoveryState state;
        long generation;
        lock (_lifecycle)
        {
            state = GetRecovery(accountId);
            generation = state.BeginLifecycleChange();
        }
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (state.Generation != generation) return;
            if (requireAuthorization && !license.IsAuthorized &&
                !(await license.InitializeAsync(token).ConfigureAwait(false)).IsAuthorized)
                throw new InvalidOperationException("请在全局设置中激活许可证后启动后台任务。");
            if (state.Generation != generation) return;
            var status = await workers.StartIfAsync(accountId, () => state.Generation == generation, token,
                scheduled: scheduled).ConfigureAwait(false);
            if (status is null) return;
            if (requireAuthorization && !license.IsAuthorized)
            {
                await workers.StopAsync(accountId, CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException("授权状态已变化，后台进程已退出。");
            }
            if (!state.Arm(generation)) return;
            state.Previous = resume;
            _statuses[accountId] = ToView(status, state.Previous);
            logger.Info("manager.worker_started", new Dictionary<string, object?>
                { ["workerId"] = accountId, ["processId"] = status.ProcessId, ["startedAt"] = status.StartedAt });
        }
        finally { state.Gate.Release(); }
    }

    public async Task StopAsync(Guid accountId, CancellationToken token)
    {
        var state = GetRecovery(accountId);
        var generation = state.BeginLifecycleChange();
        await state.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (state.Generation != generation) return;
            await workers.StopAsync(accountId, token).ConfigureAwait(false);
            _statuses.TryRemove(accountId, out _);
        }
        finally { state.Gate.Release(); }
    }

    public async Task StopAllAsync(CancellationToken token)
    {
        lock (_lifecycle)
            foreach (var state in _recovery.Values) state.BeginLifecycleChange();
        await workers.StopAllAsync(token).ConfigureAwait(false);
        _statuses.Clear();
    }

    private sealed class RecoveryTrace(int? previousProcessId, string reason, int worldRestart)
    {
        private readonly Guid _id = Guid.NewGuid();
        private readonly long _start = Environment.TickCount64;

        internal Dictionary<string, object?> Fields(Guid workerId) => new()
        {
            ["workerId"] = workerId, ["recoveryId"] = _id, ["previousProcessId"] = previousProcessId,
            ["reason"] = reason, ["worldRestart"] = worldRestart, ["elapsedMs"] = Environment.TickCount64 - _start
        };
    }

    private sealed class RecoveryState
    {
        private readonly object _intent = new();
        private long _generation;
        private bool _wanted;
        private long _observedGeneration = -1;

        internal SemaphoreSlim Gate { get; } = new(1);
        internal AccountRunStats? Previous { get; set; }
        internal int WorldRestart { get; set; }
        internal bool RestartPending { get; set; }
        internal RecoveryTrace? Recovery { get; set; }
        internal int UnresponsivePolls { get; set; }
        internal int RestartFailures { get; set; }
        internal DateTimeOffset RetryAt { get; set; }
        internal WorkerRestartBudget Budget { get; private set; } = new();
        internal long Generation { get { lock (_intent) return _generation; } }

        internal long BeginLifecycleChange()
        {
            lock (_intent)
            {
                _wanted = false;
                return ++_generation;
            }
        }

        internal bool Arm(long generation)
        {
            lock (_intent)
            {
                if (_generation != generation) return false;
                _wanted = true;
                return true;
            }
        }

        internal void Disarm(long generation)
        {
            lock (_intent)
                if (_generation == generation) _wanted = false;
        }

        internal bool IsWanted(long generation)
        {
            lock (_intent) return _generation == generation && _wanted;
        }

        internal void ResetFor(long generation)
        {
            if (_observedGeneration == generation) return;
            _observedGeneration = generation;
            Budget = new();
            WorldRestart = 0;
            RestartPending = false;
            Recovery = null;
            UnresponsivePolls = 0;
            RestartFailures = 0;
            RetryAt = default;
        }
    }
}

internal sealed class WorkerRestartBudget
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly Queue<DateTimeOffset> _starts = new();

    internal void Record(DateTimeOffset now) => _starts.Enqueue(now);

    internal DateTimeOffset? RetryAt(DateTimeOffset now)
    {
        while (_starts.TryPeek(out var at) && at + Window <= now) _starts.Dequeue();
        return _starts.Count >= 2 ? _starts.Peek() + Window : null;
    }
}
