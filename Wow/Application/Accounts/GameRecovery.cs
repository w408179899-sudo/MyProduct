using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Application.Accounts;

internal sealed class GameRecovery(IAppLogger logger, Func<TimeSpan, CancellationToken, Task>? delay = null,
    Action? requestWorkerRestart = null, int worldRestarts = 0, Action<int>? requestWorldRestart = null)
{
    internal const int MaximumWorldRestarts = 3;
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StopBudget = TimeSpan.FromSeconds(3);

    public async Task RunAsync(Func<CancellationToken, Task<GameLoginSnapshot>> login,
        Func<CancellationToken, Task<GameLoginSnapshot>> observe, Func<Action, CancellationToken, Task> run,
        Func<GameLoginSnapshot, Action, CancellationToken, Task> exit, CancellationToken token)
    {
        var replacements = worldRestarts;
        GameLoginSnapshot online;
        try { online = await login(token).ConfigureAwait(false); }
        catch (LoginCharacterTimeoutException) when (requestWorldRestart is not null && replacements < MaximumWorldRestarts)
        {
            // No confirmed actor yet. Only replace the worker, never dispatch input or exit the game.
            token.ThrowIfCancellationRequested();
            logger.Warn("worker.login_character.restart_requested", new Dictionary<string, object?>
                { ["attempt"] = replacements + 1 });
            requestWorldRestart(replacements + 1);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return;
        }
        while (true)
        {
            var reason = await RunUntilRecoveryAsync(online, observe, run, token).ConfigureAwait(false);
            if (reason is null) return;

            logger.Info("game_recovery.requested", Fields(reason.Value, online.ProcessId));
            if (reason == RecoveryReason.Stalled || reason == RecoveryReason.ColdWorld && replacements < MaximumWorldRestarts)
            {
                token.ThrowIfCancellationRequested();
                if (reason == RecoveryReason.ColdWorld && requestWorldRestart is not null)
                {
                    logger.Warn("worker.world_snapshot.restart_requested", new Dictionary<string, object?>
                        { ["attempt"] = replacements + 1, ["processId"] = online.ProcessId });
                    requestWorldRestart(replacements + 1);
                }
                else requestWorkerRestart?.Invoke();
                // Keep serving status until the manager replaces this account or Stop cancels it.
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                return;
            }
            if (reason == RecoveryReason.ColdWorld)
                logger.Warn("game_session.world_snapshot_relogin_requested", Fields(reason.Value, online.ProcessId));
            online = await RestoreAsync(online, reason.Value, login, observe, exit, token).ConfigureAwait(false);
            replacements = 0;
            logger.Info("game_recovery.completed", Fields(reason.Value, online.ProcessId));
        }
    }

    private async Task<GameLoginSnapshot> RestoreAsync(GameLoginSnapshot online, RecoveryReason reason,
        Func<CancellationToken, Task<GameLoginSnapshot>> login, Func<CancellationToken, Task<GameLoginSnapshot>> observe,
        Func<GameLoginSnapshot, Action, CancellationToken, Task> exit, CancellationToken token)
    {
        var wait = delay ?? Task.Delay;
        var exitDispatched = false;
        var readyForLogin = false;
        var failures = 0;
        var desktopTimeouts = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!readyForLogin)
                {
                    var current = await observe(token).ConfigureAwait(false);
                    if (NeedsExit(online, current) || reason == RecoveryReason.ColdWorld &&
                        current.Stage == LoginStage.InWorld && current.ProcessId == online.ProcessId &&
                        current.ForegroundProcessIdentity == online.ForegroundProcessIdentity &&
                        current.ForegroundProcessIdentity != 0 && current.Actor is not null && MatchesActor(online, current))
                    {
                        if (exitDispatched) throw new TimeoutException("等待上一次退出请求的结果。");
                        await exit(online with { Stage = current.Stage, Actor = current.Actor ?? online.Actor },
                                () => exitDispatched = true, token)
                            .ConfigureAwait(false);
                    }
                    readyForLogin = true;
                }

                return await login(token).ConfigureAwait(false);
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is InvalidOperationException or TimeoutException or IOException)
            {
                desktopTimeouts = error is DesktopMatchTimeoutException ? desktopTimeouts + 1 : 0;
                if (desktopTimeouts >= 3)
                {
                    var stopped = Fields(reason, online.ProcessId);
                    stopped["attempt"] = desktopTimeouts;
                    logger.Error("game_recovery.desktop_unresolved", error, stopped);
                    throw new InvalidOperationException("连续三次登录超时仍无法确认桌面，请切到战网主窗口后重新启动账号。", error);
                }
                var retry = TimeSpan.FromSeconds(++failures switch { 1 => 3, 2 => 10, _ => 30 });
                var fields = Fields(reason, online.ProcessId);
                fields["attempt"] = failures;
                fields["exitDispatched"] = exitDispatched;
                fields["retryAfterMs"] = retry.TotalMilliseconds;
                logger.Error("game_recovery.retry", error, fields);
                await wait(retry, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<RecoveryReason?> RunUntilRecoveryAsync(GameLoginSnapshot online, Func<CancellationToken, Task<GameLoginSnapshot>> observe,
        Func<Action, CancellationToken, Task> run, CancellationToken token)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // A synchronous device call in either branch must leave the other branch runnable.
        var worker = Task.Run<RecoveryReason?>(async () =>
        {
            try
            {
                await run(() => stalled.TrySetResult(), phase.Token).ConfigureAwait(false);
                return null;
            }
            catch (HuntSnapshotTimeoutException error) when (error.MissingInitialWorldObjects)
            {
                return RecoveryReason.ColdWorld;
            }
        });
        var monitor = Task.Run(() => MonitorAsync(online, observe, phase.Token));
        try
        {
            var first = await Task.WhenAny(worker, monitor, stalled.Task).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (first == worker) return await worker.ConfigureAwait(false);
            return first == monitor ? await monitor.ConfigureAwait(false) : RecoveryReason.Stalled;
        }
        finally
        {
            var cancelled = phase.CancelAsync();
            var drained = Task.WhenAll(cancelled, DrainAsync(worker, phase.Token), DrainAsync(monitor, phase.Token));
            using var stopDeadline = new CancellationTokenSource(StopBudget);
            try { await drained.WaitAsync(stopDeadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stopDeadline.IsCancellationRequested)
            {
                if (!token.IsCancellationRequested)
                {
                    logger.Warn("game_recovery.worker_restart_requested", new Dictionary<string, object?>
                    {
                        ["processId"] = online.ProcessId, ["workStopped"] = worker.IsCompleted,
                        ["monitorStopped"] = monitor.IsCompleted
                    });
                    requestWorkerRestart?.Invoke();
                }
                // The old task may still own input and device state. Only the manager may replace this process.
                await drained.ConfigureAwait(false);
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<RecoveryReason> MonitorAsync(GameLoginSnapshot online, Func<CancellationToken, Task<GameLoginSnapshot>> observe,
        CancellationToken token)
    {
        var wait = delay ?? Task.Delay;
        GameLoginSnapshot? previous = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var state = await observe(token).ConfigureAwait(false);
            if (state.Stage == LoginStage.GameClosed) return RecoveryReason.GameClosed;
            if (state.Stage == LoginStage.Disconnected) return RecoveryReason.Disconnected;
            if (state.Stage == LoginStage.InWorld && !MatchesActor(online, state)) return RecoveryReason.CharacterChanged;
            // The desktop provider returns the original publication instance when it holds a failed capture.
            if (state.Stage == LoginStage.CharacterSelection && previous?.Stage == state.Stage &&
                !ReferenceEquals(previous, state) && previous.SessionGeneration == state.SessionGeneration &&
                previous.ProcessId == state.ProcessId && previous.ForegroundProcessIdentity == state.ForegroundProcessIdentity)
                return RecoveryReason.CharacterSelection;
            previous = state;
            await wait(MonitorInterval, token).ConfigureAwait(false);
        }
    }

    private static bool NeedsExit(GameLoginSnapshot online, GameLoginSnapshot current) =>
        current.ProcessId == online.ProcessId && current.ForegroundProcessIdentity == online.ForegroundProcessIdentity &&
        current.Stage == LoginStage.Disconnected;

    private static bool MatchesActor(GameLoginSnapshot expected, GameLoginSnapshot current) =>
        GameAutoLogin.Matches(current.CharacterName ?? "", expected.CharacterName ?? "") &&
        current.Actor?.Player == expected.Actor?.Player;

    private static async Task DrainAsync(Task task, CancellationToken token)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static Dictionary<string, object?> Fields(RecoveryReason reason, uint processId) =>
        new() { ["reason"] = reason.ToString(), ["processId"] = processId };

    private enum RecoveryReason { GameClosed, Disconnected, CharacterSelection, CharacterChanged, Stalled, ColdWorld }
}
