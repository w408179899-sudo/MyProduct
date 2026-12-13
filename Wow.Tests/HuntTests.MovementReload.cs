using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void MovementReloadTiming()
    {
        var clock = new Clock();
        var tracker = new MovementStallTracker(clock);
        var world = FrameWorld() with { OnTaxi = false };
        tracker.ObserveWorld(world);
        MovementRecovery Turn(bool changed = false)
        {
            tracker.CameraSent();
            clock.Advance(1000);
            return tracker.TurnFinished(changed);
        }
        void WaitTurns(int count)
        {
            for (int i = 0; i < count; i++)
                Check(Turn() == MovementRecovery.None, "提前触发移动恢复。");
        }
        WaitTurns(29);
        Check(Turn(true) == MovementRecovery.None, "转向已有反馈，普通绕路不应重载。");
        WaitTurns(29);
        clock.Advance(1000);
        Check(tracker.TurnFinished(false) == MovementRecovery.None, "设备未确认转向输入时不能判为卡住。");
        WaitTurns(20);
        clock.Advance(90000);
        WaitTurns(29);
        Check(Turn() == MovementRecovery.Reload, "连续无反馈满三十秒才重载。");
        tracker.ReloadDispatched();
        Check(Turn(true) == MovementRecovery.None, "转向恢复后无位移仍应保留本次重载记录。");
        WaitTurns(59);
        Check(Turn() == MovementRecovery.RestartWorker, "同一故障重载后持续六十秒应交给重启后台。");
        Check(tracker.ObserveWorld(world with { Position = Position(Point1) }), "重载后应单独记录真实位移。");
        WaitTurns(29);
        Check(Turn() == MovementRecovery.Reload, "真实位移后新故障可以重载。");
        tracker.ReloadDispatched();
        tracker.ObserveWorld(world with { Session = Scope with { Player = Guid.NewGuid() } });
        WaitTurns(29);
        Check(Turn() == MovementRecovery.Reload, "换角色不可继承旧角色的重载状态。");
    }

    internal static async Task MovementReloadGuardsAsync()
    {
        var expected = FrameWorld() with { Life = HuntLife.Ghost, Corpse = Position(Point3), OnTaxi = false };
        var reader = new FakeReader { World = expected };
        using var provider = new WowSkillSnapshotProvider(reader, new InMemoryAppLogger());
        await provider.ReadHuntWorldPublicationAsync(default);
        var sent = 0;
        var restarts = 0;
        Task Recover(CancellationToken token = default) => provider.RecoverMovementAsync(expected,
            (_, _) => { sent++; return Task.FromResult(false); }, () => restarts++, token);
        foreach (var current in new[] { expected with { OnTaxi = true }, expected with { OnTaxi = null },
            expected with { PlayerCastingOrChanneling = true }, expected with { Position = Position(Point2) },
            expected with { Corpse = Position(Point1) }, expected with { Life = HuntLife.Alive } })
        {
            reader.World = current;
            reader.UiReloadRead = () => new(Scope, (1, 2), true, false, 0);
            await Recover();
        }
        reader.World = expected;
        reader.UiReloadRead = () => new(Scope, (1, 2), false, false, 0);
        await Recover();
        reader.UiReloadRead = () => new(Scope, (1, 2), true, true, 0);
        await Recover();
        reader.UiReloadRead = () => new(Scope, (1, 2), true, false, 1);
        await Recover();
        reader.UiReloadRead = () => new(Scope, (1, 2), true, false, 0);
        await Cancelled(() => Recover(new CancellationToken(true)));
        Check(sent == 0 && restarts == 0, "不安全的窗口、角色变化或手动停止均不得发送命令或要求重启后台。");
        await Recover();
        Check(sent == 1 && restarts == 0, "同会话、同尸体且窗口安全时才可尝试重载。");
    }

    internal static async Task MovementReloadConfirmationAsync()
    {
        var world = FrameWorld() with { OnTaxi = false };
        var reader = new FakeReader { World = world };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await provider.ReadHuntWorldPublicationAsync(limit.Token);
        var dispatched = false;
        var uiReads = 0;
        var poses = 0;
        reader.UiReloadRead = () => new(Scope, !dispatched || ++uiReads == 1 ? (1UL, 2UL) : (3UL, 4UL), true, false, 0);
        reader.PoseRead = () =>
        {
            Check(uiReads > 1, "旧界面仍可见时不能确认姿态。");
            if (++poses == 1) throw new IOException("模拟加载中");
            return new(new(Scope, new(Position(poses == 2 ? Point3 : Start), new(0, 10, Now), false)), poses != 3);
        };
        await provider.RecoverMovementAsync(world, (_, _) => Task.FromResult(dispatched = true),
            () => throw new InvalidOperationException("不应重启后台"), limit.Token);
        Check(poses == 4 && logger.Entries.Count(e => e.EventName == "game.ui_reload.completed") == 1,
            "须等新界面、同会话新位置和完整姿态一致后再继续。");
        using var stop = new CancellationTokenSource();
        reader.UiReloadRead = () => new(Scope, (3, 4), true, false, 0);
        await Cancelled(() => provider.RecoverMovementAsync(world, (_, _) =>
        {
            stop.Cancel();
            return Task.FromResult(true);
        }, () => throw new InvalidOperationException("停止后不可重启后台"), stop.Token));
        await provider.RecoverMovementAsync(world, (_, _) =>
        {
            reader.Scope = Scope with { Player = Guid.NewGuid() };
            return Task.FromResult(true);
        }, () => throw new InvalidOperationException("换角色后不可重启后台"), limit.Token);
        Check(logger.Entries.Any(e => e.EventName == "game.ui_reload.failed" &&
            Equals(e.Fields.GetValueOrDefault("reason"), "session_changed")), "换角色不得继续原移动。");
    }

    internal static async Task MovementReloadAsync(bool ghost)
    {
        var clock = new Clock();
        var input = new RecordingInput { OnMouseMove = (_, _) => { } };
        var logger = new InMemoryAppLogger();
        var requests = 0;
        var stall = new HuntStallTracker(() => requests++, clock);
        var world = FrameWorld() with
        {
            Life = ghost ? HuntLife.Ghost : HuntLife.Alive, OnTaxi = false,
            Corpse = ghost ? Position(Point3) : null
        };
        var reads = 0;
        var reader = new FakeReader
        {
            World = world,
            PoseRead = () =>
            {
                if (++reads > 1 && ghost && input.SubmittedText.Count == 0)
                    throw new IOException("模拟跑尸路径姿态读取中断");
                return new(new(Scope, new(Position(input.SubmittedText.Count == 0 && ghost ? Point3 : Start),
                    new(0, 10, Now), ghost)), true);
            },
            UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
                true, false, input.Keys.Count(key => key == "Enter") % 2 == 0 ? 0UL : 1UL)
        };
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        var game = new DmaHuntSession(provider, input, input, logger: logger, stall: stall);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var walk = new CoordinateRoute(Scope.Map, Start, [new(0, 50, 0)], 50).ToWalkRequest() with
        {
            PreciseProgressTimeout = TimeSpan.FromSeconds(1)
        };
        await game.ReadWorldAsync(limit.Token);
        SimulateTurns(28);
        var blocked = 0;
        while (input.SubmittedText.Count == 0)
        {
            clock.Advance(1000);
            try
            {
                Check(await Walk() == HuntMove.Interrupted, "重载后必须放弃原路线并重新规划。");
            }
            catch (RouteWalkBlockedException) { blocked++; }
        }
        Check(blocked > 0 && input.SubmittedText.SequenceEqual(["/reload"]) && input.Releases > 0 &&
            requests == 0 && logger.Entries.Any(e => e.EventName == "game.ui_reload.completed"),
            $"连续转向无反馈应跨重试释放键鼠、重载一次并核实新姿态。受阻 {blocked} 次，重载 {input.SubmittedText.Count} 次。");
        SimulateTurns(59);
        clock.Advance(1000);
        Check(await Walk() == HuntMove.Interrupted && requests == 1 && input.SubmittedText.Count == 1,
            "重载后同一故障持续六十秒，须交给重启后台且不再发命令。");

        Task<HuntMove> Walk() => game.MoveAsync(world, walk, (_, _) => Task.FromResult(true), limit.Token);
        void SimulateTurns(int seconds)
        {
            for (var i = 0; i < seconds; i++)
            {
                stall.Movement.CameraSent();
                clock.Advance(1000);
                Check(stall.Movement.TurnFinished(false) == MovementRecovery.None, "计时过早触发或重复重载。");
            }
        }
    }
}
