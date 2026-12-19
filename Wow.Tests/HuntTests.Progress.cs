using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void ProgressDeadlines()
    {
        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        var world = FrameWorld() with { OnTaxi = false };
        monitor.ObserveWorld(world);
        void Expect(int seconds, HuntRecoveryAction action)
        {
            clock.Advance(seconds * 1000);
            Check(monitor.Poll(false) == action, $"发呆计时应为 {action}");
        }
        Expect(29, HuntRecoveryAction.None);
        Expect(1, HuntRecoveryAction.Local);
        Check(monitor.TakeAction() == HuntRecoveryAction.Local, "先由原模块恢复输入。");
        for (var i = 0; i < 29; i++)
        {
            monitor.ObserveWorld(world with { Target = new(Guid.NewGuid(), 100, true, false) });
            Expect(1, HuntRecoveryAction.None);
        }
        Expect(1, HuntRecoveryAction.RestartWorker);
        Check(monitor.TakeAction() == HuntRecoveryAction.None, "满 60 秒后由后台直接接管，主循环不能发聊天命令。");
        monitor.ObserveWorld(world with { Position = Position(Point2) });
        Expect(30, HuntRecoveryAction.Local);
        monitor.Confirmed();
        Check(monitor.TakeAction() == HuntRecoveryAction.None, "已确认进展必须清除排队的恢复动作。");
        monitor.ObserveWorld(world);
        Expect(59, HuntRecoveryAction.Local);
        var target = new HuntTarget(Guid.NewGuid(), 100, true, false);
        monitor.ObserveWorld(world with { Target = target });
        monitor.ObserveWorld(world with { Target = target with { Health = 80 } });
        Expect(1, HuntRecoveryAction.None);
        Expect(58, HuntRecoveryAction.Local);
        monitor.ObserveWorld(world with { Life = HuntLife.Ghost, Corpse = Position(Point1) });
        Expect(1, HuntRecoveryAction.None);
        monitor.ReloadSubmitted();
        Expect(59, HuntRecoveryAction.None);
        Expect(1, HuntRecoveryAction.RestartWorker);
    }

    internal static void ProgressWaits()
    {
        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        var frame = FrameWorld();
        for (var i = 0; i < 600; i++)
        {
            clock.Advance(2000);
            if (i < 100) monitor.ObserveWorld(frame with { OnTaxi = true });
            else if (i < 200) monitor.ObserveWorld(frame with { PlayerCastingOrChanneling = true });
            else if (i < 300) monitor.Waiting();
            Check(monitor.Poll(i >= 300) == HuntRecoveryAction.None, "正常飞行、施法、等怪及交易核对不能打断。");
        }
        clock.Advance(30000);
        Check(monitor.Poll(false) == HuntRecoveryAction.Local, "等待结束后继续计时。");
        clock.Advance(30000);
        Check(monitor.Poll(true) == HuntRecoveryAction.None && monitor.TakeAction() == HuntRecoveryAction.None,
            "交易提交后要撤销尚未执行的恢复，不得重启。");
        clock.Advance(59000);
        Check(monitor.Poll(false) == HuntRecoveryAction.Local, "交易保护结束后应从头计时。");
    }

    internal static async Task ProgressHuntLoopAsync()
    {
        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        var game = new Fake();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var verified = false;
        game.CharacterRecovery = expected =>
        {
            verified = expected == Scope && game.Releases > 0;
            stop.Cancel();
        };
        var bot = new HuntController(Settings with { Mode = HuntMode.Stationary }, game, NoOpAppLogger.Instance,
            [], [], progressMonitor: monitor);
        for (var i = 0; i < 15; i++)
        {
            clock.Advance(20000);
            await bot.TickAsync(stop.Token);
            Check(monitor.Poll(false) == HuntRecoveryAction.None, "原地挂机正常等怪不应计时。");
        }
        clock.Advance(30000);
        Check(monitor.Poll(false) == HuntRecoveryAction.Local, "三十秒后应交回主循环释放输入。");
        try { await bot.RunAsync(() => true, stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(verified && game.Inputs.Count == 0, "主循环应先松键再核验当前角色，普通卡顿不直接发键。");
    }

    internal static async Task ProgressIndependentAsync()
    {
        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var restarted = 0;
        var log = new InMemoryAppLogger();
        monitor.ObserveWorld(FrameWorld());
        monitor.Waypoint(Point2);
        var watch = monitor.WatchAsync(() => false, () => restarted++, log, stop.Token);
        clock.Advance(60000);
        await watch.WaitAsync(stop.Token);
        Check(restarted == 1, "主循环不再返回时，独立监控必须能请求后台接管。");
        stop.Cancel();
        await monitor.WatchAsync(() => false, () => restarted++, NoOpAppLogger.Instance, stop.Token);
        Check(restarted == 1, "手动停止优先。");
        var fields = log.Entries.Single(e => e.EventName == "hunt.progress.stalled").Fields;
        Check(fields.GetValueOrDefault("reason") is "no_progress" && fields["progressAgeMs"] is 60000L &&
            Equals(fields["processId"], Scope.ProcessId) && Equals(fields["mapId"], Scope.Map) &&
            Equals(fields["positionX"], Start.X) && Equals(fields["waypointX"], Point2.X) &&
            fields["lastProgress"] is "session" && log.Entries.Any(e => e.EventName == "hunt.progress.restart_forwarded"),
            "无进展必须记录最后进展、角色位置、航点和实际重启请求。");
    }

    internal static async Task ReadStallDiagnosticsAsync()
    {
        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        var log = new InMemoryAppLogger();
        var generation = Guid.NewGuid();
        for (var i = 0; i <= 60; i++)
        {
            monitor.ObservePublication(false, generation, Math.Min(51, i + 1));
            monitor.ObservePublication(true, generation, 17);
            monitor.WaitingForTargets();
            if (i < 60) clock.Advance(1000);
        }
        using var stop = new CancellationTokenSource(3500);
        var polls = 0;
        var restarted = false;
        await monitor.WatchAsync(() =>
        {
            if (++polls == 3) stop.Cancel();
            return polls >= 2;
        }, () => restarted = true, log, stop.Token);
        var fields = log.Entries.Single(e => e.EventName == "hunt.progress.stalled").Fields;
        Check(!restarted && fields.GetValueOrDefault("reason") is "publication_stalled" &&
            Equals(fields["sessionGeneration"], generation) && fields["worldVersion"] is 51L && fields.GetValueOrDefault("triggerChannel") is "hunt.monsters" &&
            fields["monsterVersion"] is 17L && fields["monsterAgeMs"] is 60000L &&
            fields["worldAgeMs"] is 10000L && fields["progressAgeMs"] is 0L &&
            log.Entries.Any(e => e.EventName == "hunt.progress.restart_skipped" && e.Fields["reason"] is "pending_trade"),
            "持续沿用同版时必须能区分通道停滞和业务停滞，交易保护撤销重启要有记录。");
    }

    internal static async Task CharacterRecoveryAsync()
    {
        foreach (var mode in new[] { "persistent", "held", "transient", "healthy", "combat", "changed", "blocked" })
        {
            var input = new RecordingInput();
            var reads = 0;
            var reader = new FakeReader
            {
                World = FrameWorld() with { OnTaxi = false, Target = mode == "combat" ?
                    new(Guid.NewGuid(), 100, true, false, Defending: true) : NoTarget },
                RequireFreshCharacter = true,
                CharacterRead = () =>
                {
                    reads++;
                    if (mode != "healthy" && (mode != "held" || reads > 1) &&
                        (mode != "transient" || reads == 1) && input.SubmittedText.Count == 0)
                        throw new IOException("角色表短读");
                    return new(new(Scope, "路", 48, 3), true);
                },
                UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
                    mode == "blocked", input.Keys.Count(k => k == "Enter") % 2 == 1 ? 1UL : 0UL)
            };
            var logger = new InMemoryAppLogger();
            using var provider = new WowSkillSnapshotProvider(reader, logger);
            var tracker = new HuntStallTracker(() => throw new Exception());
            var game = new DmaHuntSession(provider, input, input, stall: tracker);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await game.ReadWorldAsync(stop.Token);
            if (mode == "held") await game.RecoverCharacterAsync(Scope, stop.Token);
            if (mode == "changed") reader.Scope = Scope with { Player = Guid.NewGuid() };
            await game.RecoverCharacterAsync(Scope, stop.Token);
            await game.RecoverCharacterAsync(Scope, stop.Token);
            var confirmed = logger.Entries.Count(e => e.EventName == "game.ui_reload.completed");
            Check(mode is "persistent" or "held" ?
                input.SubmittedText.SequenceEqual(["/reload"]) && confirmed == 1 && reads == (mode == "held" ? 4 : 3) :
                input.Keys.Count == 0 && confirmed == 0, $"局部恢复角色核验 {mode} reads={reads}");
        }
    }

    internal static async Task BlockedSurveyWithoutReloadAsync()
    {
        var input = new RecordingInput();
        var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
        reader.UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
            false, input.Keys.Count(key => key == "Enter") % 2 == 1 ? 1UL : 0UL);
        reader.MonsterRead = () => new(new(Scope, []), false)
            { Issue = "阵营声望索引无效或重复。" };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        var tracker = new HuntStallTracker(() => throw new Exception("不应重启"));
        var game = new DmaHuntSession(provider, input, input, logger: logger, stall: tracker);
        var bot = new HuntController(Settings with { Mode = HuntMode.Stationary }, game, logger, [], [],
            progressMonitor: tracker.Progress);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await bot.TickAsync(stop.Token);
        Check(input.SubmittedText.Count == 0 && input.Keys.Count == 0 && input.Releases > 0 &&
            logger.Entries.Any(e => e.EventName == "hunt.operation.deferred"),
            "首次周围对象读取超时应释放输入，不能重载。");
        reader.MonsterRead = () => new(new(Scope, []), true);
        await bot.TickAsync(stop.Token);
        reader.MonsterRead = () => throw new IOException("短读");
        await bot.TickAsync(stop.Token);
        Check(input.SubmittedText.Count == 0 && logger.Entries.Any(e => e.EventName == "hunt.snapshot.resumed"),
            "正常空列表或可沿用的发布不应触发重载。");
    }

    internal static async Task BlockedTargetWithoutReloadAsync()
    {
        var input = new RecordingInput();
        var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
        var target = new NearbyMonster(Guid.NewGuid(), 1, "甲", Point1);
        reader.Monsters = new(new(Scope, [target]), true);
        reader.UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
            false, input.Keys.Count(key => key == "Enter") % 2 == 1 ? 1UL : 0UL);
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input, stall: new HuntStallTracker(() => { }));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await game.ReadWorldAsync(stop.Token);
        await game.ReadMonstersAsync(stop.Token);
        reader.MonsterRead = () => new(new(Scope, []), false);
        async Task Select(CancellationToken token) =>
            Check(!await game.TryInputAsync(reader.World, HuntInput.SelectEnemy, token, candidate: target.Id),
                "不能按上次位置选怪。");
        await game.RunStepAsync(Select, stop.Token);
        Check(input.Keys.Count == 0, "偶发复核失败不应重载。");
        await Task.Delay(2100, stop.Token);
        await game.RunStepAsync(Select, stop.Token);
        Check(input.SubmittedText.Count == 0 && input.Keys.Count == 0,
            "持续无法核实目标时不得打开聊天或补按选怪键。");
    }

    internal static async Task BlockedReadGuardsAsync()
    {
        var input = new RecordingInput();
        var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
        reader.UiReloadRead = () => new(reader.Scope, (1, 2), false, input.Keys.Count % 2 == 1 ? 1UL : 0UL);
        reader.RecoveryUiRead = () => throw new IOException("模拟窗口不可读");
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var tracker = new HuntStallTracker(() => { });
        var game = new DmaHuntSession(provider, input, input, stall: tracker);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        async Task Block(CancellationToken token)
        {
            try { await game.ReadReclaimButtonAsync(reader.World, token); }
            catch (HuntSnapshotTimeoutException) { return; }
            throw new Exception("窗口没有读到，不能当作已关闭。");
        }
        using (var cancel = new CancellationTokenSource(100))
            await Cancelled(() => game.RunStepAsync(Block, cancel.Token));
        await game.RunStepAsync(async token =>
        {
            await Block(token);
            reader.Scope = Scope with { Player = Guid.NewGuid() };
            reader.World = reader.World with { Session = reader.Scope };
            await game.ReadWorldAsync(token);
        }, stop.Token);
        Check(input.Keys.Count == 0, "取消或换角色不能发键。");
        reader.Scope = Scope;
        reader.World = reader.World with { Session = Scope };
        await game.ReadWorldAsync(stop.Token);
        Rectangle repair = new(10, 10, 20, 20);
        reader.ReloadTestMerchant = new MerchantSellUi(Scope, new(repair.Location, new(0, 0, 1280, 720)), Guid.NewGuid(), false, [])
        {
            Controls = new(0, 1, repair, Rectangle.Empty, Rectangle.Empty, Rectangle.Empty, [], [])
        };
        await game.RunStepAsync(async token =>
        {
            await Block(token);
            Check(await provider.TryRepairAllAsync(reader.ReloadTestMerchant, repair, _ => Task.CompletedTask, token) is not null,
                "模拟待确认交易。");
        }, stop.Token);
        Check(input.Keys.Count == 0 && provider.HasPendingTrade(), "交易核对期间不能重载。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = reader.World with { Session = reader.Scope };
        await game.ReadWorldAsync(stop.Token);
        await game.RunStepAsync(Block, stop.Token);
        await game.RunStepAsync(Block, stop.Token);
        Check(input.Keys.Count == 0 && input.SubmittedText.Count == 0, "持续读取失败不得打开聊天。");
    }

    internal static void WorkerRestartBudget()
    {
        var one = new WorkerRestartBudget();
        var two = new WorkerRestartBudget();
        one.Record(Now);
        one.Record(Now.AddMinutes(1));
        Check(one.RetryAt(Now.AddMinutes(2)) == Now.AddMinutes(10) &&
            two.RetryAt(Now.AddMinutes(2)) == null && one.RetryAt(Now.AddMinutes(10)) == null,
            "同一账号十分钟最多自动重启两次，不能影响其他账号。");
    }
}
