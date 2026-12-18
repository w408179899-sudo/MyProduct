using Wow.Application.Accounts;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Infrastructure.Config;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private sealed class IntermittentTradeStore : IWorkflowStore
    {
        public bool Unavailable { get; set; }
        public int Reads { get; private set; }
        public T? Read<T>(string key) where T : class
        {
            Reads++;
            return Unavailable ? throw new IOException("模拟交易记录暂不可读") : null;
        }
        public void Save<T>(string key, T value) where T : class => throw new InvalidOperationException();
        public void Clear(string key) => throw new InvalidOperationException();
    }

    internal static async Task LoginReadTimeoutAsync()
    {
        foreach (var mode in new[] { "character", "other", "limit", "stop" })
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var requested = 0;
            var recovery = new GameRecovery(NoOpAppLogger.Instance, worldRestarts: mode == "limit" ? 3 : 1,
                requestWorldRestart: attempt => { requested = attempt; stop.Cancel(); });
            Task<GameLoginSnapshot> Login(CancellationToken token)
            {
                if (mode == "stop") stop.Cancel();
                if (mode == "other") throw new InvalidOperationException("启动器等待超时");
                throw new LoginCharacterTimeoutException();
            }
            try
            {
                await recovery.RunAsync(Login, _ => throw new Exception(), (_, _) => throw new Exception(),
                    (_, _, _) => throw new Exception(), stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (InvalidOperationException) when (mode != "character") { }
            Check(requested == (mode == "character" ? 2 : 0), $"角色首读替换 {mode}");
        }
    }

    internal static async Task StartupWorldRecoveryAsync()
    {
        var input = new RecordingInput();
        var reader = new FakeReader { WorldRead = () => throw new IOException("持续世界短读") };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance) { TradeStore = new IntermittentTradeStore() };
        var game = new DmaHuntSession(provider, input, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { await game.ReconcileTradeOnStartAsync(game.ReleaseAsync, stop.Token); }
        catch (HuntSnapshotTimeoutException error) when (error.MissingInitialWorldObjects)
        {
            Check(input.Releases == 2 && input.Keys.Count == 0, "第一次松键重试，连续失败后再交给后台");
            return;
        }
        throw new Exception("首份世界数据不能一直等待");
    }

    internal static async Task StartupTradeReadTimeoutAsync()
    {
        var input = new RecordingInput();
        var store = new IntermittentTradeStore();
        var reader = new FakeReader { WorldRead = () => throw new IOException("启动时角色状态短读") };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance) { TradeStore = store };
        var game = new DmaHuntSession(provider, input, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var before = 0;
        await game.ReconcileTradeOnStartAsync(async token =>
        {
            await game.ReleaseAsync(token);
            before = store.Reads;
            reader.WorldRead = null;
        }, stop.Token);
        Check(input.Releases == 1 && before > 0 && store.Reads > before &&
            input.SubmittedText.Count == 0 && input.Keys.Count == 0,
            "后台启动遇到角色首读超时应先松键，恢复后继续核对交易，不得发键或重载。");
    }

    internal static async Task SessionJournalReadFailureAsync()
    {
        var store = new IntermittentTradeStore();
        var reader = new FakeReader { World = FrameWorld() };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance) { TradeStore = store };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var first = await provider.ReadHuntWorldPublicationAsync(timeout.Token);
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = FrameWorld() with { Session = reader.Scope };
        store.Unavailable = true;
        using (var cancel = new CancellationTokenSource(150))
            await Cancelled(() => provider.ReadHuntWorldPublicationAsync(cancel.Token));
        store.Unavailable = false;
        var next = await provider.ReadHuntWorldPublicationAsync(timeout.Token);
        Check(next.Value.Session == reader.Scope && next.Stamp.Generation != first.Stamp.Generation,
            "交易记录恢复后只能发布新角色的快照。");
    }

    internal static async Task WorldReadBudgetAsync()
    {
        var attempts = 0;
        var reader = new FakeReader { WorldRead = () => { attempts++; throw new IOException("模拟世界短读"); } };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2.8));
        try { await provider.ReadHuntWorldPublicationAsync(stop.Token); }
        catch (HuntSnapshotTimeoutException error)
        {
            Check(error.MissingInitialWorldObjects && error.Channel == "hunt.world" && attempts >= 35, $"首次世界读取应在两秒内按 25ms 间隔重试，实际 {attempts} 次");
            var game = new Fake { WorldRead = _ => Task.FromException<HuntWorld>(error) };
            var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [],
                workflows: new IntermittentTradeStore());
            try { await bot.TickAsync(stop.Token); throw new Exception("首次世界读取超时未交给恢复流程"); }
            catch (HuntSnapshotTimeoutException failure) when (failure == error) { }
            Check(game.Releases == 1 && game.Inputs.Count == 0, "首次世界读取超时应先松键，再交给恢复流程。");
            reader.WorldRead = null;
            var recovered = await provider.ReadHuntWorldPublicationAsync(stop.Token);
            reader.WorldRead = () => throw new IOException("再次短读");
            Check(ReferenceEquals(recovered, await provider.ReadHuntWorldPublicationAsync(stop.Token)), "短读不能伪造新版本。");
            return;
        }
        throw new Exception("读取没有按时让出。");
    }

    internal static async Task RequireFirstWorldTraversalAsync()
    {
        var calls = 0;
        var reader = new FakeReader { MonsterRead = () => ++calls == 1
            ? new(new(Scope, [FreeMonster("不完整", 15, 8)]), false)
            : new(new(Scope, []), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var first = await provider.ReadMonsterPublicationAsync(stop.Token);
        Check(first.Value.Units.Count == 0 && calls == 2, "首份周围对象必须等待完整遍历。");
    }

    internal static async Task LateNativeResultAsync()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var reader = new FakeReader { WorldRead = () =>
        {
            Interlocked.Increment(ref count);
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(6));
            return new(FrameWorld(), true);
        }};
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var pending = provider.ReadHuntWorldPublicationAsync(stop.Token);
            await entered.Task.WaitAsync(stop.Token);
            try { await pending; throw new Exception("阻塞读不能交付过期结果"); }
            catch (HuntSnapshotTimeoutException error) { Check(!error.AwaitingFirstPublication, "未核实会话不能触发重登。"); }
            using var cancel = new CancellationTokenSource(100);
            await Cancelled(() => provider.ReadHuntWorldPublicationAsync(cancel.Token));
            Check(count == 1, "取消后的原生读取未退出时禁止叠加采集。");
        }
        finally { release.Set(); }
        reader.WorldRead = () => throw new IOException("模拟短读");
        using var missing = new CancellationTokenSource(100);
        await Cancelled(() => provider.ReadHuntWorldPublicationAsync(missing.Token));
        reader.WorldRead = null;
        Check((await provider.ReadHuntWorldPublicationAsync(stop.Token)).Value.Session == Scope,
            "过期采集退场后同一个 Provider 可以恢复发布。");
    }

    internal static async Task ColdWorldHandoffAsync()
    {
        var folder = Directory.CreateTempSubdirectory("wow-cold-world-");
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var input = new RecordingInput();
            var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false },
                Monsters = new(new(Scope, []), true) };
            var store = new WorkerWorkflowStore(folder.FullName);
            var log = new InMemoryAppLogger();
            var clock = new Clock();
            using var provider = new WowSkillSnapshotProvider(reader, log, clock: clock)
                { TradeStore = store, HuntReadTimeout = TimeSpan.FromMilliseconds(80) };
            await provider.ReadHuntMonstersAsync(stop.Token);
            await provider.ResetGameSessionAsync(stop.Token);
            reader.UiReloadRead = () => new(Scope, (1, 2), true, 0);
            reader.MonsterRead = () =>
            {
                clock.Advance(2000);
                throw new IOException("模拟重新进场后首次周围对象读取超时");
            };
            var tracker = new HuntStallTracker(() => throw new Exception("不能按普通发呆处理"));
            var game = new DmaHuntSession(provider, input, input, logger: log, stall: tracker);
            var bot = new HuntController(Settings with { Mode = HuntMode.Stationary }, game, log, [], [],
                progressMonitor: tracker.Progress, workflows: store);
            var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: Scope.ProcessId, CharacterName: "测试")
                { Actor = Scope, ForegroundProcessIdentity = 42 };
            var request = 0;
            try
            {
                await new GameRecovery(log, requestWorldRestart: attempt => { request = attempt; stop.Cancel(); })
                    .RunAsync(_ => Task.FromResult(online), _ => Task.FromResult(online),
                        (_, token) => bot.RunAsync(() => true, token), (_, _, _) => throw new Exception("不应提前退出"), stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            var blocked = log.Entries.Count(e => e.EventName == "game.ui_reload.skipped" && Equals(e.Fields["reason"], "ui_blocked"));
            Check(request == 1 && input.Releases > 0 && input.SubmittedText.Count == 0 && blocked == 2 &&
                store.Read<HuntController.Checkpoint>("hunt")?.Player == Scope.Player,
                $"首份周围对象缺失应先释放输入、保存任务，再交给 Worker 管理器。请求={request} 拦截={blocked} 释放={input.Releases}");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task WorldRecoverySequenceAsync()
    {
        var online = new GameLoginSnapshot(LoginStage.InWorld, ProcessId: Scope.ProcessId, CharacterName: "测试")
            { Actor = Scope, ForegroundProcessIdentity = 45 };
        for (var count = 0; count <= 3; count++)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            int starts = 0, attempts = 0, exits = 0, logins = 0;
            var recovery = new GameRecovery(NoOpAppLogger.Instance, worldRestarts: count,
                requestWorldRestart: attempt => { attempts = attempt; stop.Cancel(); });
            try
            {
                await recovery.RunAsync(_ => { logins++; return Task.FromResult(online); },
                    _ => Task.FromResult(online), (_, _) => ++starts == 1
                        ? Task.FromException(new HuntSnapshotTimeoutException("hunt.monsters", default, true))
                        : Task.CompletedTask,
                    (target, sent, _) =>
                    {
                        Check(target.Actor == Scope, "仅可恢复原角色。");
                        exits++;
                        sent();
                        return Task.CompletedTask;
                    }, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(count < 3 ? attempts == count + 1 && exits == 0 && logins == 1 :
                starts == 2 && attempts == 0 && logins == 2 && exits == 1,
                $"已替换 {count} 次时恢复级别错误。");
        }
    }

    internal static async Task RetainedManaCannotAuthorizeReviveAsync()
    {
        var reader = new FakeReader { World = FrameWorld() with
            { PlayerLevel = 20, PlayerMana = new(500, 500), HasActivePet = false, PlayerCastingOrChanneling = false } };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var world = await provider.ReadWorldAsync(default);
        reader.World = world with { PlayerMana = null };
        Check(world.CanRevivePet && (await provider.ReadWorldAsync(default)).PlayerMana == world.PlayerMana,
            "普通读取沿用最后核实的蓝量。");
        Check(!await provider.TryHuntInputAsync(world, (_, _) => throw new Exception("旧蓝量不得授权发键"),
            default, verifyPetMana: true), "复活前必须核实本次蓝量。");
    }

    internal static async Task DmaReconnectAsync()
    {
        var disposed = false;
        var opens = 0;
        var waits = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var health = new DmaReadRecovery(NoOpAppLogger.Instance, (delay, _) =>
        {
            Check(disposed && delay == TimeSpan.FromSeconds(5), "必须先排空旧连接，再进入五秒冷却。");
            waits++;
            return Task.CompletedTask;
        });
        WowDmaShortReadException Failure(uint pid, string operation = "session.player_identity") =>
            new("模拟短读", 0, 20, 3, null, operation, pid);
        Check(!health.IdentityFailed(Failure(1)) && !health.IdentityFailed(Failure(1)) &&
            !health.IdentityFailed(Failure(2)), "角色进程切换后计数不能串用。");
        health.Reset();
        Check(!health.IdentityFailed(Failure(2, "session.world_pointer")) && !health.IdentityFailed(Failure(2)) &&
            !health.IdentityFailed(Failure(2, "session.verify_player_identity")) && health.IdentityFailed(Failure(2)),
            "只有同一进程的角色身份读取故障达到三次才重连。");
        var result = await health.RunAsync(async (reset, token) =>
        {
            if (++opens > 1) return 42;
            try
            {
                reset();
                reset();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return 0;
            }
            finally { disposed = true; }
        }, stop.Token);
        Check(result == 42 && opens == 2 && waits == 1, "同一连接只能触发一次恢复。");
        var cool = new DmaReadRecovery(NoOpAppLogger.Instance, (_, ct) => { stop.Cancel(); return Task.Delay(50, ct); });
        await Cancelled(() => cool.RunAsync((reset, _) => { opens++; reset(); return Task.FromResult(0); }, stop.Token));
        Check(opens == 3, "冷却期间手动停止不可再次打开设备。");
    }
}
