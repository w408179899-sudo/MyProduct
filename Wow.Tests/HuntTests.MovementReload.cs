using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task IndependentCameraFeedbackAsync()
    {
        foreach (var stop in new[] { "none", "danger", "death" })
        {
            var world = FrameWorld() with { Life = HuntLife.Alive, OnTaxi = false };
            var moved = false;
            var cameras = 0;
            var guards = 0;
            var reader = new FakeReader
            {
                WorldRead = () => new(moved && stop == "death" ? world with { Life = HuntLife.Dead } : world, true),
                PoseRead = () => moved ? throw new InvalidOperationException("原地转向反馈回读了坐标")
                    : new(new(Scope, new(Position(Start), new(0, 10, DateTimeOffset.UtcNow), false)), true),
                TurnCameraRead = () => stop == "death" ? throw new IOException("死亡期间镜头短读") :
                    new(++cameras < 4 ? 80 : 90, 10, DateTimeOffset.UtcNow)
            };
            var input = new RecordingInput { OnMouseMove = (_, _) => moved = true };
            using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
            var game = new DmaHuntSession(provider, input, input, cameraCalibration: new() { PrecisionTurning = true });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var result = await game.FaceAsync(world, new(0, 50, 0), (_, _) =>
            {
                guards++;
                return Task.FromResult(!moved || stop != "danger");
            }, deadline.Token, combatYawTolerance: 2);
            Check(moved && guards > 0 && input.ForwardDowns == 0 && result == (stop switch
            {
                "danger" => HuntMove.Interrupted, "death" => HuntMove.Died, _ => HuntMove.Arrived
            }), $"独立转向检查 {stop} result={result} cameras={cameras} guards={guards}");
        }
    }

    internal static void CameraRetriesUseProvider()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        if (root is null) throw new DirectoryNotFoundException("需要仓库源码以核查转向快照边界。");
        var adapter = File.ReadAllText(Path.Combine(root.FullName, "Wow", "Infrastructure", "Vmm", "DmaHuntSession.cs"));
        Check(adapter.Contains("snapshots.ReadHuntPosePublicationAsync(") && adapter.Contains("snapshots.ReadHuntCameraAsync(") &&
            !adapter.Contains("ObserveHuntCamera(") &&
            !adapter.Contains("ObserveHuntPose(") && !adapter.Contains("ObservePose(") &&
            !adapter.Contains("WowRoutePositionProbe") && !adapter.Contains("snapshots.ReadPoseAsync("),
            "挂机转向重试只能从 Provider 获取已核验的路径姿态。");
    }

    internal static async Task MovementWithoutReloadAsync(bool ghost, bool responsive = false, bool partial = false)
    {
        var clock = new Clock();
        var moves = 0;
        var input = new RecordingInput { OnMouseMove = (_, _) => moves++ };
        var logger = new InMemoryAppLogger();
        var requests = 0;
        var stall = new HuntStallTracker(() => requests++, clock);
        var world = FrameWorld() with
        {
            Life = ghost ? HuntLife.Ghost : HuntLife.Alive, OnTaxi = false,
            Corpse = ghost ? Position(Point3) : null
        };
        var reader = new FakeReader
        {
            World = world,
            PoseRead = () =>
            {
                if (responsive) clock.Advance(15);
                if (moves > 0 && !responsive)
                {
                    if (partial) return new(new(Scope, new(Position(Start), null, ghost)), false);
                    throw new IOException("模拟路径姿态读取中断");
                }
                return new(new(Scope, new(Position(ghost ? Point3 : Start),
                    new(0, 10, clock.GetUtcNow()), ghost)), true);
            },
            UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
                false, input.Keys.Count(key => key == "Enter") % 2 == 0 ? 0UL : 1UL)
        };
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        var game = new DmaHuntSession(provider, input, input, logger: logger, stall: stall);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var walk = new CoordinateRoute(Scope.Map, Start, [new(0, 50, 0)], 50).ToWalkRequest() with
        {
            PreciseProgressTimeout = TimeSpan.FromSeconds(1)
        };
        await game.ReadWorldAsync(limit.Token);
        clock.Advance(29000);
        if (responsive)
        {
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                while (!limit.IsCancellationRequested && input.SubmittedText.Count == 0)
                {
                    clock.Advance(1000);
                    try { await Walk(); } catch (RouteWalkBlockedException) { }
                }
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
            Check(stall.Progress.Poll(false) == HuntRecoveryAction.None && requests == 0 && input.SubmittedText.Count == 0 &&
                logger.Entries.Any(e => e.EventName == "route.camera.reset") &&
                !logger.Entries.Any(e => e.EventName == "game.ui_reload.requested"), "正常发布的原地转向只复位，不重载或重启");
            return;
        }
        var firstBatch = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            clock.Advance(1000);
            Check(await Walk() == HuntMove.Interrupted, "旧镜头不能确认转向成功。");
            if (attempt == 0) firstBatch = moves;
            Check(firstBatch > 0 && moves == firstBatch, "镜头停更时跨寻路重试不得重复拖动鼠标。");
        }
        Check(stall.Progress.Poll(false) == HuntRecoveryAction.Local && input.SubmittedText.Count == 0 &&
            !input.Keys.Contains("Enter") && requests == 0 && logger.Entries.Any(e => e.EventName == "route.camera.read_timeout") &&
            !logger.Entries.Any(e => e.EventName is "game.ui_reload.requested" or "route.camera.reset"),
            "旧镜头只能让出本轮，不能发聊天或当作鼠标无响应。");
        clock.Advance(29000);
        Check(stall.Progress.Poll(false) == HuntRecoveryAction.RestartWorker,
            "持续 60 秒没有新姿态，须由全局监控接管。");
        reader.TurnCameraRead = () => new(0, 10, DateTimeOffset.UnixEpoch);
        Check(!await game.PrepareMovementPlanAsync(world, limit.Token) && moves == firstBatch,
            "旧镜头仍未恢复时，不得重新生成起点路线。");
        reader.TurnCameraRead = () => new(15, 10, clock.GetUtcNow());
        Check(await game.PrepareMovementPlanAsync(world, limit.Token) && moves == firstBatch,
            "同一会话新镜头恢复后才能重新规划，检查本身不得拖动。");
        reader.TurnCameraRead = null;
        reader.PoseRead = () => new(new(Scope, new(Position(ghost ? Point3 : Start),
            new(15, 10, clock.GetUtcNow()), ghost)), true);
        Check(await Walk() == HuntMove.Interrupted && moves > firstBatch, "新镜头到达后应允许重新计算并转向。");

        Task<HuntMove> Walk() => game.MoveAsync(world, walk, (_, _) => Task.FromResult(true), limit.Token);
    }
}
