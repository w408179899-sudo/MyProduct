using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Skills;
using Wow.Application.Accounts;
using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class GameRecoveryTests
{
    private sealed class PlayerSource : IWowSkillObservationSource, IWowPlayerSource, IWowHuntReloadSource, IWowUiReloadObservationSource
    {
        internal SkillGameSession Session = new(42, 2, 3, Guid.NewGuid());
        internal SkillObservation<NearbyPlayers>? Next;
        internal ulong Chat;
        public SkillObservation<HuntReloadSafety> ObserveHuntReloadSafety(SkillGameSession session, CancellationToken token) =>
            new(new(session, true), true);
        public SkillObservation<GameUiReloadState> ObserveUiReload(SkillGameSession session, CancellationToken token) =>
            new(new(session, (1, 2), false, Chat), true);
        public SkillGameSession? GetSession() => Session;
        public SkillObservation<NearbyPlayers> ObservePlayers(SkillGameSession session, CancellationToken token) =>
            Next ?? throw new IOException();
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
    }

    internal static async Task PlayerLogoutAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var settings = new AccountAutomationSettings();
        Require(!settings.LogoutNearPlayers && settings.PlayerRadius == 100 && settings.ReentrySeconds == 5, "小退默认设置错误");
        var source = new PlayerSource();
        var input = new HuntTests.RecordingInput { OnKeyPress = key => source.Chat = key == "Enter" && source.Chat == 0 ? 42UL : 0 };
        using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);
        var other = Guid.NewGuid();
        var empty = ImmutableDictionary<Guid, float>.Empty;
        var initial = new NearbyPlayers(source.Session, empty.Add(source.Session.Player, 0).Add(other, 100.01f));
        Require(!initial.Within(100), "不应计算自己或范围外玩家");
        source.Next = new(new(source.Session, empty.Add(other, 100)), true);
        Require((await snapshots.ReadPlayersAsync(token)).Within(100), "边界玩家应触发");
        source.Next = null;
        Require((await snapshots.ReadPlayersAsync(token)).Within(100), "短读不可清除玩家");
        source.Next = new(new(source.Session, empty.Add(Guid.NewGuid(), 101)), false);
        Require((await snapshots.ReadPlayersAsync(token)).Distances.Count == 2, "部分列表需按身份合并");
        Require(!await snapshots.TryLogoutAsync(source.Session, 100, () => true, token) && input.Keys.Count == 0,
            "仅上次看到的近处玩家不可触发输入");
        source.Next = new(new(source.Session, empty.Add(other, 97)), false);
        Require(await snapshots.TryLogoutAsync(source.Session, 100, () => true, token) &&
            input.Keys is ["Enter", "Enter"] && input.SubmittedText is ["/logout"], "其他玩家短读不影响本次确认的近处玩家");
        source.Next = new(new(source.Session, empty), true);
        Require(!(await snapshots.ReadPlayersAsync(token)).Within(100), "完整空表需清除玩家");

        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "Test")
            { ProcessIdentity = 123, Actor = source.Session };
        var logins = 0;
        var submits = 0;
        var waits = 0;
        var stopped = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await new GameRecovery(NoOpAppLogger.Instance, (duration, ct) =>
        {
            if (duration == TimeSpan.FromSeconds(5))
            {
                Require(submits == 1 && logins == 1, "必须先确认小退");
                waits++;
                return Task.CompletedTask;
            }
            return Task.Delay(duration, ct);
        }, watchPlayers: (_, ct) => logins == 1 ? started.Task.WaitAsync(ct) : Task.Delay(-1, ct),
        logout: (_, _) =>
        {
            Require(stopped, "小退前应停止普通输入");
            submits++;
            return Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(5));
        }).RunAsync(_ => { logins++; return Task.FromResult(online); },
            _ => Task.FromResult(submits == 1 && logins == 1 ? online with { Stage = LoginStage.CharacterSelection, Actor = null } : online),
            async (_, ct) =>
            {
                if (logins > 1) return;
                started.SetResult();
                try { await Task.Delay(-1, ct); }
                finally { stopped = true; }
            }, (_, _, _) => throw new InvalidOperationException("不应大退"), token);
        Require(logins == 2 && submits == 1 && waits == 1, "应仅小退并重登一次");
    }

    internal static async Task RecoversOnlyConfirmedLossAsync()
    {
        await CheckRecoveryAsync(new GameLoginSnapshot(LoginStage.CharacterSelection, ProcessId: 42), close: false);
        await CheckRecoveryAsync(new GameLoginSnapshot(LoginStage.GameClosed), close: false);
        await CheckRecoveryAsync(new GameLoginSnapshot(LoginStage.Disconnected, ProcessId: 42), close: true);
        await CheckRecoveryAsync(new(LoginStage.Disconnected, LoginAction.DismissDisconnect, 42), close: false);
        await CheckRecoveryAsync(new(LoginStage.Disconnected, LoginAction.Reconnect, 42), close: false);
    }

    internal static async Task StallReplacesWorkerWithoutGameExitAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        int logins = 0, exits = 0, restarts = 0;
        var released = false;
        var recovery = new GameRecovery(NoOpAppLogger.Instance, requestWorkerRestart: () =>
        {
            restarts++;
            stop.Cancel();
        });
        try
        {
            await recovery.RunAsync(_ => { logins++; return Task.FromResult(online); },
                _ => Task.FromResult(online), async (request, token) =>
                {
                    request();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    finally { released = true; }
                }, (_, _, _) => { exits++; stop.Cancel(); return Task.CompletedTask; }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(released && logins == 1 && exits == 0 && restarts == 1,
            $"发呆只应请求替换后台，退出 {exits} 次、登录 {logins} 次、请求重启 {restarts} 次。");
    }

    private static async Task CheckRecoveryAsync(GameLoginSnapshot changed, bool close)
    {
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var activity = new List<string>();
        var probes = 0;
        var logins = 0;
        var runs = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        Func<CancellationToken, Task<GameLoginSnapshot>> login = _ =>
        {
            logins++;
            activity.Add("login");
            return Task.FromResult(online);
        };
        Func<CancellationToken, Task<GameLoginSnapshot>> observe = _ => Task.FromResult(
            logins > 1 || Interlocked.Increment(ref probes) == 1 ? online : changed with { });
        Func<Action, CancellationToken, Task> work = async (_, token) =>
        {
            activity.Add("work");
            if (++runs == 2) return;
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { activity.Add("released"); }
        };
        Func<GameLoginSnapshot, Action, CancellationToken, Task> exit = (target, dispatched, _) =>
        {
            Require(target.ProcessId == 42, "Recovery must close the original game.");
            dispatched();
            activity.Add("exit");
            return Task.CompletedTask;
        };
        Func<TimeSpan, CancellationToken, Task> delay = (_, token) => Task.Delay(1, token);
        await new GameRecovery(NoOpAppLogger.Instance, delay).RunAsync(login, observe, work, exit, deadline.Token);
        Require(activity.SequenceEqual(close
            ? ["login", "work", "released", "exit", "login", "work"]
            : ["login", "work", "released", "login", "work"]), "Recovery must drain the old task before closing or logging in.");
    }

    internal static async Task RecoveryAltF4IsSentOnceAndAwaitsExitAsync()
    {
        var game = new ExitSession();
        var workflow = new GameAutoExit(game, NoOpAppLogger.Instance, (_, token) => Task.Delay(1, token));
        var dispatched = 0;
        await workflow.RunRecoveryAsync(CancellationToken.None, TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(2),
            onExitDispatched: () => dispatched++);
        Require(dispatched == 1, "Only the actual close action crosses the exit dispatch boundary.");
        Require(game.Actions.Count(action => action == GameExitAction.CloseWindow) == 1 && game.CloseReads == 4,
            "Alt+F4 must wait for the game window, be sent once, and await process exit.");
    }

    internal static async Task StopCancelsRecoveryBeforeLoginAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logins = 0;
        var closing = 0;
        var active = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var task = new GameRecovery(NoOpAppLogger.Instance).RunAsync(
            _ => { logins++; return Task.FromResult(active); },
            _ => Task.FromResult(active with { Stage = LoginStage.Disconnected }),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            async (_, dispatched, token) =>
            {
                closing++;
                dispatched();
                requested.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }, stop.Token);
        await requested.Task.WaitAsync(stop.Token);
        stop.Cancel();
        try { await task; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(logins == 1 && closing == 1, "Stopping while waiting for the old game must cancel re-login.");
    }

    internal static async Task CloseWaitsForVerifiedProcessAndStopsOnTimeoutAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var rejectFirst = new ExitSession(rejectFirstClose: true);
        var workflow = new GameAutoExit(rejectFirst, NoOpAppLogger.Instance, (_, token) => Task.Delay(1, token));
        await workflow.RunRecoveryAsync(stop.Token, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(1));
        Require(rejectFirst.CloseAttempts == 2 && rejectFirst.Actions.SequenceEqual([GameExitAction.CloseWindow]),
            "A changed process may be rechecked, but the close chord is only submitted once.");

        var stuck = new ExitSession(processNeverExits: true);
        var stuckFlow = new GameAutoExit(stuck, NoOpAppLogger.Instance, (_, token) => Task.Delay(1, token));
        try
        {
            await stuckFlow.RunRecoveryAsync(stop.Token, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
            throw new Exception("A still-running game cannot be treated as exited.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("Alt+F4", StringComparison.Ordinal)) { }
        Require(stuck.Actions.SequenceEqual([GameExitAction.CloseWindow]), "A still-running game must not receive repeated close chords.");
    }

    internal static async Task ChangedGameReturnsToLoginWithoutClosingAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var game = new ExitSession(recheckLogin: true);
        await new GameAutoExit(game, NoOpAppLogger.Instance).RunRecoveryAsync(stop.Token);
        Require(game.CloseReads == 0 && game.Actions.Count == 0,
            "When the selected game changes or the character screen returns, recovery must recheck login without closing the window.");
    }

    internal static async Task HeldDesktopPublicationCannotAuthorizeCloseAsync()
    {
        var process = 42;
        var readable = true;
        var sameProcess = true;
        using var channel = new WowDesktopSnapshotChannel<int, GameExitSnapshot>("exit.close_window", () => process,
            (pid, generation, _) =>
            {
                if (!readable) throw new IOException("injected partial desktop capture");
                return Task.FromResult(new GameExitSnapshot(GameExitStage.Waiting,
                    sameProcess ? GameExitAction.CloseWindow : GameExitAction.None, (uint)pid, Identity: sameProcess ? 19u : 0u)
                    { SessionGeneration = generation });
            }, NoOpAppLogger.Instance);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var expected = await channel.ReadAsync(budget.Token);
        readable = false;
        using (var unavailable = new CancellationTokenSource(120))
        {
            try
            {
                await channel.ReadAsync(unavailable.Token);
                throw new InvalidOperationException("A previous window cannot confirm the close action.");
            }
            catch (OperationCanceledException) when (unavailable.IsCancellationRequested) { }
        }
        Require(!await channel.VerifyAsync(state => state == expected, budget.Token), "Held state alone cannot authorize the close chord.");
        readable = true;
        sameProcess = false;
        Require(!await channel.VerifyAsync(state => state == expected, budget.Token), "The previous process can no longer be closed.");
        process++;
        sameProcess = true;
        Require(!await channel.VerifyAsync(state => state == expected, budget.Token), "A replacement process cannot be closed using the old request.");
    }

    internal static async Task BriefCharacterScreenDoesNotRestartWorkerAsync()
    {
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var reads = 0;
        var logins = 0;
        var closes = 0;
        var runtime = new GameRecovery(NoOpAppLogger.Instance, (_, token) => Task.Delay(1, token));
        var worker = runtime.RunAsync(
            _ => { logins++; return Task.FromResult(online); },
            _ => Task.FromResult(++reads switch
            {
                2 => online with { Stage = LoginStage.CharacterSelection },
                4 => Recovered(),
                _ => online
            }),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            (_, _, _) => { closes++; return Task.CompletedTask; }, stop.Token);
        await observed.Task.WaitAsync(stop.Token);
        stop.Cancel();
        try { await worker; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(logins == 1 && closes == 0, "A single character selection observation must leave a recovering game in place.");

        GameLoginSnapshot Recovered()
        {
            observed.TrySetResult();
            return online;
        }
    }

    internal static async Task CharacterSelectionRequiresSeparatePublicationsAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var selection = online with { Stage = LoginStage.CharacterSelection };
        var reads = 0;
        var readsAtLogin = 0;
        var logins = 0;
        var runs = 0;
        await new GameRecovery(NoOpAppLogger.Instance, (_, token) => Task.Delay(1, token)).RunAsync(
            _ =>
            {
                if (++logins == 2) readsAtLogin = reads;
                return Task.FromResult(online);
            },
            _ => Task.FromResult(++reads <= 4 ? selection : selection with { }),
            (_, token) => ++runs == 1 ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask,
            (_, _, _) => throw new InvalidOperationException("Re-enter the character without closing the game."), stop.Token);
        Require(logins == 2 && readsAtLogin >= 5, "Returning the same cached publication must not confirm the character selection screen.");
    }

    internal static async Task StopsRepeatedDesktopTimeoutsAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var screen = online with { Stage = LoginStage.Disconnected };
        var logins = 0;
        var exits = 0;
        var logger = new InMemoryAppLogger();
        try
        {
            await new GameRecovery(logger, (_, token) => Task.Delay(1, token)).RunAsync(
                _ => ++logins == 1 ? Task.FromResult(online) :
                    Task.FromException<GameLoginSnapshot>(new DesktopMatchTimeoutException("启动超时")),
                _ => Task.FromResult(screen), (_, token) => Task.Delay(Timeout.Infinite, token),
                (_, dispatched, _) => { exits++; dispatched(); return Task.CompletedTask; }, stop.Token);
            throw new Exception("连续桌面识别超时必须停止重试");
        }
        catch (InvalidOperationException error) when (error.InnerException is DesktopMatchTimeoutException)
        {
            Require(logins == 4 && exits == 1 &&
                logger.Entries.Count(entry => entry.EventName == "game_recovery.desktop_unresolved") == 1,
                "三次桌面识别超时退出恢复，不能重新提交退出游戏");
        }
    }

    internal static async Task RetriesLoginWithoutRepeatingExitAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var screen = online with { Stage = LoginStage.Disconnected };
        var logins = 0;
        var exits = 0;
        var runs = 0;
        var waits = new List<TimeSpan>();
        await new GameRecovery(NoOpAppLogger.Instance, (delay, token) =>
        {
            waits.Add(delay);
            return Task.Delay(1, token);
        }).RunAsync(
            _ => ++logins == 2 ? Task.FromException<GameLoginSnapshot>(new TimeoutException("Temporary login timeout.")) : Task.FromResult(online),
            // The monitor can run before the resumed worker. Publish the recovered session
            // after login succeeds so that the fixture only injects one disconnect.
            _ => Task.FromResult(logins >= 3 ? online : screen),
            (_, token) => ++runs == 1 ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask,
            (_, dispatched, _) => { exits++; dispatched(); return Task.CompletedTask; }, stop.Token);
        Require(logins == 3 && runs == 2 && exits == 1 && waits.Any(wait => wait >= TimeSpan.FromSeconds(3)),
            "Retry login with backoff after the previous exit has already completed.");
    }

    internal static async Task ExitFailureRespectsDispatchBoundaryAsync(bool alreadyDispatched)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var screen = online with { Stage = LoginStage.Disconnected };
        var attempts = 0;
        var runs = 0;
        var logins = 0;
        var readsAfterDispatch = 0;
        await new GameRecovery(NoOpAppLogger.Instance, (_, token) => Task.Delay(1, token)).RunAsync(
            _ => { logins++; return Task.FromResult(online); },
            _ => Task.FromResult(logins > 1 ? online : alreadyDispatched && attempts > 0 && ++readsAfterDispatch >= 3
                ? screen with { Stage = LoginStage.CharacterSelection } : screen),
            (_, token) => ++runs == 1 ? Task.Delay(Timeout.InfiniteTimeSpan, token) : Task.CompletedTask,
            (_, dispatched, _) =>
            {
                if (++attempts == 1)
                {
                    if (alreadyDispatched) dispatched();
                    return Task.FromException(new TimeoutException("退出流程被中断。"));
                }
                dispatched();
                return Task.CompletedTask;
            },
            stop.Token);
        Require(attempts == (alreadyDispatched ? 1 : 2) && logins == 2 && runs == 2,
            "发出退出前失败可重试，发出后只等游戏状态变化再恢复挂机。");
    }

    internal static async Task RequestsWorkerRestartWhenOldWorkCannotStopAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var logger = new InMemoryAppLogger();
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logins = 0;
        var recovery = new GameRecovery(logger, requestWorkerRestart: () => requested.TrySetResult()).RunAsync(
            _ => { logins++; return Task.FromResult(online); },
            _ => Task.FromResult(online with { Stage = LoginStage.GameClosed }),
            (_, _) => stuck.Task,
            (_, _, _) => throw new InvalidOperationException("Do not send game input while the old work still owns it."),
            stop.Token);
        try
        {
            await requested.Task.WaitAsync(stop.Token);
            Require(logger.Entries.Any(entry => entry.EventName == "game_recovery.worker_restart_requested") &&
                logins == 1 && !recovery.IsCompleted,
                "The manager must be alerted before old work is released, with no concurrent login.");
        }
        finally
        {
            stop.Cancel();
            stuck.TrySetResult();
            try { await recovery; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    internal static async Task StopCancelsLoginBackoffAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: 42, CharacterName: "路");
        var logins = 0;
        var recovery = new GameRecovery(NoOpAppLogger.Instance, (_, token) =>
        {
            waiting.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        }).RunAsync(
            _ => ++logins == 1 ? Task.FromResult(online) : Task.FromException<GameLoginSnapshot>(new TimeoutException()),
            _ => Task.FromResult(online with { Stage = LoginStage.GameClosed }),
            (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token),
            (_, _, _) => throw new InvalidOperationException("Do not close an already closed game."), stop.Token);
        await waiting.Task.WaitAsync(stop.Token);
        stop.Cancel();
        try { await recovery.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Require(logins == 2 && recovery.IsCanceled, "Stopping during recovery backoff must cancel the next login attempt.");
    }

    internal static void OnlyRecognizesTheKnownDisconnectCode()
    {
        Require(WowRecoveryUi.IsDisconnectText("您已断开连接。(WOW51900319)") &&
            !WowRecoveryUi.IsDisconnectText("正在登录") &&
            !WowRecoveryUi.IsDisconnectText("WOW519003190") &&
            !WowRecoveryUi.IsDisconnectText("XWOW51900319"), "Only the exact known disconnect code may trigger recovery.");
    }

    internal static void RequiresSixMinutesOfConfirmedActionFailure()
    {
        var requests = 0;
        var tracker = new HuntStallTracker(() => requests++);
        var observe = tracker.Observe;
        observe(TimeSpan.FromMinutes(5), false);
        observe(TimeSpan.Zero, true);
        observe(TimeSpan.FromMinutes(5), false);
        observe(TimeSpan.Zero, false);
        observe(TimeSpan.FromSeconds(59), false);
        Require(requests == 0, "A successful action resets the timer and time without confirmed failures is excluded.");
        observe(TimeSpan.FromSeconds(1), false);
        observe(TimeSpan.FromMinutes(1), false);
        Require(requests == 1, "Exactly one recovery should be requested after six minutes of confirmed failures.");

        var log = new InMemoryAppLogger();
        var pending = true;
        var guarded = new HuntStallTracker(() => requests++, pendingTrade: () => pending, logger: log);
        guarded.Observe(TimeSpan.FromMinutes(6), false);
        guarded.Observe(TimeSpan.Zero, false);
        pending = false;
        guarded.Observe(TimeSpan.Zero, false);
        guarded.RequestRecovery();
        Require(requests == 2 &&
            log.Entries.Count(e => e.EventName == "hunt.recovery.skipped" && e.Fields["reason"] is "pending_trade") == 1 &&
            log.Entries.Any(e => e.EventName == "hunt.recovery.skipped" && e.Fields["reason"] is "already_requested") &&
            log.Entries.Single(e => e.EventName == "hunt.recovery.requested").Fields["unresponsiveMs"] is 360000L,
            "the final trade guard and duplicate suppression must be distinct from a delivered request");
    }

    internal static void RecoveryUsesPublishedState()
    {
        var folder = FindRoot(AppContext.BaseDirectory) ?? FindRoot(Environment.CurrentDirectory);
        Require(folder is not null, "The source tree is needed to verify recovery wiring.");
        var root = Path.Combine(folder!.FullName, "Wow");
        var worker = File.ReadAllText(Path.Combine(root, "Infrastructure", "Vmm", "DmaSkillWorker.cs"));
        Require(worker.Contains("new GameRecovery(", StringComparison.Ordinal) &&
            worker.Contains(".ReadRecoveryAsync", StringComparison.Ordinal), "The live worker must use the recovery workflow and provider.");
        var workflow = File.ReadAllText(Path.Combine(root, "Application", "Accounts", "GameRecovery.cs"));
        Require(!new[] { "WowReadOnlyVmm", "WowSkillReader", "WowLoginWindows", "RawRead", "GetProcessByPID" }
            .Any(forbidden => workflow.Contains(forbidden, StringComparison.Ordinal)),
            "The recovery workflow can only consume published values.");

        static DirectoryInfo? FindRoot(string path)
        {
            for (var folder = new DirectoryInfo(path); folder is not null; folder = folder.Parent)
                if (File.Exists(Path.Combine(folder.FullName, "WOWwow.sln"))) return folder;
            return null;
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ExitSession(bool rejectFirstClose = false, bool processNeverExits = false, bool recheckLogin = false) : IGameExitSession
    {
        internal List<GameExitAction> Actions { get; } = [];
        internal int CloseReads { get; private set; }
        internal int CloseAttempts { get; private set; }

        public Task<GameExitSnapshot> ReadAsync(CancellationToken token) =>
            Task.FromResult(new GameExitSnapshot(recheckLogin ? GameExitStage.RecheckLogin : GameExitStage.Exiting, ProcessId: 42));

        public Task<GameExitSnapshot> ReadCloseAsync(CancellationToken token) => Task.FromResult(++CloseReads switch
        {
            1 => new GameExitSnapshot(GameExitStage.Waiting, ProcessId: 42),
            2 or 3 => new GameExitSnapshot(GameExitStage.Waiting, GameExitAction.CloseWindow, ProcessId: 42, Identity: 19),
            _ when processNeverExits => new GameExitSnapshot(GameExitStage.Waiting, GameExitAction.CloseWindow, ProcessId: 42, Identity: 19),
            _ => new GameExitSnapshot(GameExitStage.Exited, ProcessId: 42)
        });

        public Task<bool> TryPerformAsync(GameExitSnapshot expected, CancellationToken token, Action? onExitDispatched = null)
        {
            if (expected.Action == GameExitAction.CloseWindow && ++CloseAttempts == 1 && rejectFirstClose)
                return Task.FromResult(false);
            Actions.Add(expected.Action);
            onExitDispatched?.Invoke();
            return Task.FromResult(true);
        }
    }
}
