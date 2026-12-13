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
        for (var i = 0; i < 89; i++)
        {
            monitor.ObserveWorld(world with { Target = new(Guid.NewGuid(), 100, true, false) });
            Expect(1, HuntRecoveryAction.None);
        }
        Expect(1, HuntRecoveryAction.Reload);
        Check(monitor.TakeAction() == HuntRecoveryAction.Reload && monitor.TakeAction() == HuntRecoveryAction.None,
            "重载请求只交接一次。");
        monitor.ReloadSubmitted();
        Expect(119, HuntRecoveryAction.None);
        Expect(1, HuntRecoveryAction.RestartWorker);
        monitor.ObserveWorld(world with { Position = Position(Point2) });
        Expect(30, HuntRecoveryAction.Local);
        monitor.Confirmed();
        Check(monitor.TakeAction() == HuntRecoveryAction.None, "已确认进展必须清除排队的恢复动作。");
        monitor.ObserveWorld(world);
        Expect(119, HuntRecoveryAction.Local);
        var target = new HuntTarget(Guid.NewGuid(), 100, true, false);
        monitor.ObserveWorld(world with { Target = target });
        monitor.ObserveWorld(world with { Target = target with { Health = 80 } });
        Expect(1, HuntRecoveryAction.None);
        Expect(118, HuntRecoveryAction.Local);
        monitor.ObserveWorld(world with { Life = HuntLife.Ghost, Corpse = Position(Point1) });
        Expect(1, HuntRecoveryAction.None);
        monitor.ReloadSubmitted();
        Expect(119, HuntRecoveryAction.None);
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
        clock.Advance(90000);
        Check(monitor.Poll(false) == HuntRecoveryAction.Reload, "长时间未见进展应尝试重载。");
        monitor.Poll(true);
        Check(monitor.TakeAction() == HuntRecoveryAction.None, "交易提交后要撤销尚未执行的重载。");
    }

    internal static async Task ProgressHuntLoopAsync()
    {
        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        var game = new Fake();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        int reloads = 0, releases = 0;
        game.ReleaseInput = _ => { releases++; return Task.CompletedTask; };
        var bot = new HuntController(Settings with { Mode = HuntMode.Stationary }, game, NoOpAppLogger.Instance,
            [], [], progressMonitor: monitor, reloadIdle: _ =>
            {
                reloads++;
                stop.Cancel();
                return Task.CompletedTask;
            });
        for (var i = 0; i < 15; i++)
        {
            clock.Advance(20000);
            await bot.TickAsync(stop.Token);
            Check(monitor.Poll(false) == HuntRecoveryAction.None, "原地挂机正常等怪不应计时。");
        }
        using var step = new CancellationTokenSource();
        monitor.SetStep(step);
        clock.Advance(120000);
        Check(monitor.Poll(false) == HuntRecoveryAction.Reload && step.IsCancellationRequested,
            "长期不返回的步骤应先收回执行权。");
        monitor.SetStep(null);
        try { await bot.RunAsync(() => true, stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(reloads == 1 && releases > 0, "主循环在旧步骤结束、键鼠释放后才重载一次。");
    }

    internal static async Task ProgressIndependentAsync()
    {
        var clock = new Clock();
        var monitor = new HuntProgressMonitor(clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var restarted = 0;
        var watch = monitor.WatchAsync(() => false, () => restarted++, NoOpAppLogger.Instance, stop.Token);
        clock.Advance(240000);
        await watch.WaitAsync(stop.Token);
        Check(restarted == 1, "主循环不再返回时，独立监控必须能请求后台接管。");
        stop.Cancel();
        await monitor.WatchAsync(() => false, () => restarted++, NoOpAppLogger.Instance, stop.Token);
        Check(restarted == 1, "手动停止优先。");
    }

    internal static async Task BlockedSurveyReloadAsync()
    {
        var input = new RecordingInput();
        var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
        reader.UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
            true, false, input.Keys.Count(key => key == "Enter") % 2 == 1 ? 1UL : 0UL);
        reader.MonsterRead = () => new(new(Scope, []), input.SubmittedText.Count != 0)
            { Issue = "阵营声望索引无效或重复。" };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        var tracker = new HuntStallTracker(() => throw new Exception("不应重启"));
        var game = new DmaHuntSession(provider, input, input, logger: logger, stall: tracker);
        var bot = new HuntController(Settings with { Mode = HuntMode.Stationary }, game, logger, [], [],
            progressMonitor: tracker.Progress, reloadIdle: game.ReloadIdleAsync);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await bot.TickAsync(stop.Token);
        Check(input.SubmittedText.SequenceEqual(["/reload"]) && tracker.Progress.ReloadSent &&
            logger.Entries.Any(e => e.EventName == "game.ui_reload.completed" &&
                Equals(e.Fields.GetValueOrDefault("channel"), "hunt.monsters")),
            "首次正式快照超时就应重载并确认原通道恢复。");
        await bot.TickAsync(stop.Token);
        reader.MonsterRead = () => throw new IOException("短读");
        await bot.TickAsync(stop.Token);
        Check(input.SubmittedText.Count == 1 && logger.Entries.Any(e => e.EventName == "hunt.snapshot.resumed"),
            "正常空列表或可沿用的发布不应触发重载。");
    }

    internal static async Task BlockedTargetReloadAsync()
    {
        var input = new RecordingInput();
        var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
        var target = new NearbyMonster(Guid.NewGuid(), 1, "甲", Point1);
        reader.Monsters = new(new(Scope, [target]), true);
        reader.UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
            true, false, input.Keys.Count(key => key == "Enter") % 2 == 1 ? 1UL : 0UL);
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input, stall: new HuntStallTracker(() => { }));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await game.ReadWorldAsync(stop.Token);
        await game.ReadMonstersAsync(stop.Token);
        reader.MonsterRead = () => input.SubmittedText.Count == 0 ? new(new(Scope, []), false) : reader.Monsters;
        async Task Select(CancellationToken token) =>
            Check(!await game.TryInputAsync(reader.World, HuntInput.SelectEnemy, token, candidate: target.Id),
                "不能按上次位置选怪。");
        await game.RunStepAsync(Select, stop.Token);
        Check(input.Keys.Count == 0, "偶发复核失败不应重载。");
        await Task.Delay(3100, stop.Token);
        await game.RunStepAsync(Select, stop.Token);
        Check(input.SubmittedText.SequenceEqual(["/reload"]) && input.Keys.SequenceEqual(["Enter", "Enter"]),
            "持续无法核实目标应重载，不能替业务补按选怪键。");
    }

    internal static async Task BlockedReadGuardsAsync()
    {
        var input = new RecordingInput();
        var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
        reader.UiReloadRead = () => new(reader.Scope, (1, 2), true, false, input.Keys.Count % 2 == 1 ? 1UL : 0UL);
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
        input.FailTextInput = true;
        await game.RunStepAsync(Block, stop.Token);
        await game.RunStepAsync(Block, stop.Token);
        Check(input.Keys.SequenceEqual(["Enter", "Escape"]), "同一持续故障不能反复打开聊天。");
    }

    internal static async Task IdleReloadAsync()
    {
        var world = FrameWorld() with { OnTaxi = false };
        var input = new RecordingInput();
        var reader = new FakeReader { World = world };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        var tracker = new HuntStallTracker(() => throw new Exception("不应重启"));
        var game = new DmaHuntSession(provider, input, input, logger: logger, stall: tracker);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await game.ReadWorldAsync(stop.Token);
        var foreground = false;
        reader.UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
            foreground, false, input.Keys.Count(key => key == "Enter") % 2 == 1 ? 1UL : 0UL);
        await game.ReloadIdleAsync(stop.Token);
        Check(input.Keys.Count == 0, "非前台不能打开聊天框。");
        foreground = true;
        await game.ReloadIdleAsync(stop.Token);
        Check(input.SubmittedText.SequenceEqual(["/reload"]) && logger.Entries.Any(e =>
            e.EventName == "game.ui_reload.completed"), "必须确认新界面及同一角色，无须读取路径姿态。");
        Rectangle repair = new(10, 10, 20, 20);
        var merchant = new MerchantSellUi(Scope, new(repair.Location, new(0, 0, 1280, 720)), Guid.NewGuid(), false, [])
        {
            Controls = new(0, 1, repair, Rectangle.Empty, Rectangle.Empty, Rectangle.Empty, [], [])
        };
        reader.ReloadTestMerchant = merchant;
        Check(await provider.TryRepairAllAsync(merchant, repair, _ => Task.CompletedTask, stop.Token) is not null &&
            provider.HasPendingTrade(), "修理已提交，应保留待确认记录。");
        await game.ReloadIdleAsync(stop.Token);
        Check(input.SubmittedText.Count == 1 && provider.HasPendingTrade() && logger.Entries.Any(e =>
            e.EventName == "game.ui_reload.skipped" && Equals(e.Fields.GetValueOrDefault("reason"), "trade_pending")),
            "待确认交易不能被全局重载清除。");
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
