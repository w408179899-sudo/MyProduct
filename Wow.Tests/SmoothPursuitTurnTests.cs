using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using SimulatedInput = Wow.Tests.RouteExecutionTests.SimulatedInput;

namespace Wow.Tests;

internal static class SmoothPursuitTurnTests
{
    internal static void GroundPreview()
    {
        var now = DateTimeOffset.UnixEpoch;
        var pose = new RouteFollowPose(new(1, default, now), new(0, 10, now), false);
        var target = new HuntRoutePoint(24, 9, 0);
        foreach (var connected in new[] { true, false })
        {
            var floor = new SmoothGround(() => (_, to) =>
                to.X > 4 && (!connected || to != target) ? null : new GroundSample(to, 2),
                HuntMonsterObstacles.Empty);
            var walk = new CoordinateRoute(1, default, [target], 26) { SmoothGround = floor };
            var control = new SmoothSteering(floor, null, pursuit: true)
                .Evaluate(pose, walk.ToWalkRequest(), [target], 0, true, .85);
            Check((control.Mode == "follow") == connected,
                "坡顶预瞄缺地面时仅可沿完整连通且能安全转向的目标方向跟随。");
        }

        HuntRoutePoint[] points = [new(4, 0, 0), new(16, 4, 0)];
        foreach (var pursuit in new[] { false, true })
        foreach (var edge in new[] { false, true })
        {
            var floor = new SmoothGround(() => (_, to) =>
                new GroundSample(to, edge && to.X is > 3 and < 5 && to.Y > .5m ? .15 : 2),
                HuntMonsterObstacles.Empty);
            var walk = new CoordinateRoute(1, default, points, 17) { SmoothGround = floor };
            var control = new SmoothSteering(floor, null, pursuit)
                .Evaluate(pose, walk.ToWalkRequest(), points, 0, true, .72);
            Check(control.Advance != edge, "沿切弯中段采样，贴边时延迟切换到下一段。");
        }
    }

    internal static async Task RollingStartAsync()
    {
        var planned = await RunAsync(15);
        Check(planned.Error is null && planned.StartYaw == 15 && planned.Device.Starts == 1 &&
              planned.Device.Events.IndexOf("move") > planned.Device.Events.IndexOf("w-down"),
            "开阔接近段应先按 W 再调整朝向。");
        var direct = await RunAsync(15, directAngle: 1);
        Check(direct.Error is null && direct.StartYaw <= 1, "直追起步必须服从吸附角度。");
        var precise = await RunAsync(15, directAngle: 0);
        Check(precise.Error is null && precise.StartYaw <= .5 && precise.Batches == 0,
            "直追吸附角度为零时应保持原精准起步。");
    }

    internal static async Task LargeTurnAsync()
    {
        var trial = await RunAsync(177, "slope");
        Check(trial.Error is null && trial.Batches == 3 && trial.Device.Starts == 1 && trial.StartYaw <= 18 &&
              Math.Abs(trial.Device.Pitch - 10) <= 1,
            "接近掉头时应按观测朝向分批转动，剩余角度过大前不能按 W。");
        var narrow = await RunAsync(177, "narrow");
        Check(narrow.Error is null && narrow.Batches == 3 && narrow.Device.Starts == 1 && narrow.StartYaw <= 1,
            "窄地允许原地分批掉头，起步仍需精确对准。");
    }

    internal static async Task SafetyAsync()
    {
        foreach (var cause in new[] { "narrow", "edge", "locked" })
        {
            var trial = await RunAsync(15, cause);
            Check(trial.Error is null && trial.StartYaw <= 1 && trial.Batches == 0,
                $"窄路、起步弧线受阻或已锁定时应保留精准转向，场景 {cause}。");
        }
        foreach (var cause in new[] { "stale", "frozen", "replan", "hazard" })
        {
            var trial = await RunAsync(177, cause);
            Check(trial.Device.Starts == 0 && trial.Batches == 1 && (cause switch
            {
                "stale" => trial.Error is CameraFeedbackTimeoutException,
                "replan" => trial.Error is RouteWalkBlockedException,
                _ => trial.Error is RouteHazardException
            }), $"起步转向期间观察异常、出现怪物或地面变化时禁止继续发键，场景 {cause}。");
        }
    }

    private static async Task<(SimulatedInput Device, double? StartYaw, int Batches, Exception? Error)>
        RunAsync(double yaw, string scenario = "", int? directAngle = null)
    {
        var device = new SimulatedInput(yaw, scenario == "slope" ? 15.75 : 10)
            { YawDegreesPerCount = 1 / 4.45, CameraNeedsRecovery = scenario == "frozen" };
        double? startYaw = null;
        device.Walked += () => startYaw ??= Math.Abs(RouteFollower.ShortestYaw(device.Yaw));
        var goal = new HuntRoutePoint(16, 0, 0);
        var point = default(HuntRoutePoint);
        var ground = new SmoothGround(() => (_, end) =>
            scenario == "edge" && end.Y > .25m ? null :
                new GroundSample(end, scenario == "narrow" ? .4 : 2), HuntMonsterObstacles.Empty);
        var plan = new CoordinateRoute(1, point, [goal], 16) { SmoothGround = ground };
        var replacement = false;
        var request = plan.ToWalkRequest(3) with
        {
            SmoothPursuit = true,
            ChaseStartAngle = scenario == "locked" ? null : () => directAngle,
            RefreshRoute = (_, _, _) =>
            {
                if (scenario != "replan" || replacement || device.Moves.Count == 0) return null;
                replacement = true;
                return plan with { SmoothGround = ground with { Open = () => (_, _) => null } };
            },
            MovementObstacles = () => scenario == "hazard" && device.Moves.Count != 0
                ? HuntMonsterObstacles.Empty.WithTerrainExclusion(new(4, 0, 0)) : HuntMonsterObstacles.Empty
        };
        var drag = new RouteDragOptions(PathPollMs: 0, PathYawTolerance: 1, YawPixelsPerDegree: 4.45)
            { PrecisionTurning = true, CorrectionCountsPerDegree = 4.45 };
        var log = new InMemoryAppLogger();
        var stamp = DateTimeOffset.UnixEpoch;
        var follower = new RouteFollower(_ =>
        {
            if (scenario != "stale" || device.Moves.Count == 0) stamp = stamp.AddMilliseconds(60);
            if (device.Walking)
            {
                var heading = device.Yaw * Math.PI / 180;
                point = new(point.X + .42m * (decimal)Math.Cos(heading), point.Y + .42m * (decimal)Math.Sin(heading), 0);
            }
            return Task.FromResult(new RouteFollowPose(new(1, point, stamp), new(device.Yaw, device.Pitch, stamp), false));
        }, device, dragOptions: drag, logger: log);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        Exception? error = null;
        try { await follower.ExecuteAsync(request, stop.Token); }
        catch (Exception ex) when (ex is RouteWalkBlockedException or RouteHazardException or CameraFeedbackTimeoutException)
            { error = ex; }
        Check(!device.Right && !device.Walking && (error is not null || RouteFollower.Distance(point, goal) <= .85),
            "接近结束后必须释放按键，正常结束时应实际到达。");
        return (device, startYaw, log.Entries.Count(e => e.EventName == "route.smooth.approach_turn"), error);
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
