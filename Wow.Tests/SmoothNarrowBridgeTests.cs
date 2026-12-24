using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using SimulatedInput = Wow.Tests.RouteExecutionTests.SimulatedInput;

namespace Wow.Tests;

internal static class SmoothNarrowBridgeTests
{
    internal static Task StraightAsync() =>
        CrossAsync([new(5, 0, 0), new(9, 0, 0), new(14, 0, 0)], .45m, .85m);

    internal static Task RightAngleAsync() =>
        CrossAsync([new(14, 0, 0), new(14, 12, 0)], .7m, .85m);

    internal static async Task LatePoseAsync(bool synchronous = false)
    {
        // A blind 320 ms at running speed would travel 2.24 yd past a 1.55 yd runway.
        var device = new SimulatedInput(0, 10);
        var delayed = false;
        var edge = new HuntRoutePoint(1.1m, 0, 0);
        var walk = new CoordinateRoute(1, default, [edge], 1.1)
        {
            SmoothGround = new(() => (_, to) => to.X <= 1.55m ? new(to, .45) : null, HuntMonsterObstacles.Empty)
        }.ToWalkRequest();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var follower = new RouteFollower(async ct =>
        {
            if (device.Walking && !delayed)
            {
                delayed = true;
                if (synchronous) Thread.Sleep(381);
                else await Task.Delay(320, ct);
                if (device.Walking) throw new InvalidOperationException("等待姿态期间应在桥面尽头前松开 W。");
            }
            var now = DateTimeOffset.UtcNow;
            return new RouteFollowPose(new(1, delayed ? edge : default, now), new(device.Yaw, 10, now), false);
        }, device, dragOptions: new(PathPollMs: 1));
        await follower.ExecuteAsync(walk, timeout.Token);
        if (!delayed || device.Starts != 1 || device.Walking || device.Right)
            throw new InvalidOperationException("桥边停车后应以新位置确认到达，不能重复起步。");
    }

    internal static void CenteredSlant()
    {
        HuntRoutePoint[] points = [new(10, 1.3m, 0), new(22, -1.8m, 0), new(34, 0, 0)];
        var original = points.ToArray();
        var ground = new SmoothGround(() => (_, to) => new GroundSample(to, .7), HuntMonsterObstacles.Empty);
        var route = new CoordinateRoute(1, default, points, 35) { SmoothGround = ground };
        new SmoothSteering(ground, null).Center(default, points, route.ToWalkRequest(3));
        if (!points.SequenceEqual(original))
            throw new InvalidOperationException("窄桥上没有增加净空时，不能为了缩短路线移动弯道中心。");
    }

    internal static void CornerEntrance()
    {
        // At .64 yd from the vertex, the outgoing two-yard chord can pass a discrete
        // trace while the first .6 yd clips the inside wall of a 1.1 yd wide bend.
        var ground = new SmoothGround(() => (_, to) =>
            new GroundSample(to, .55 - Math.Min(Math.Abs((double)to.X), Math.Abs((double)to.Y))),
            HuntMonsterObstacles.Empty);
        var steering = new SmoothSteering(ground, null);
        var next = new HuntRoutePoint(0, 4, 0);
        var walk = new CoordinateRoute(1, new(-10, 0, 0), [default, next], 14)
            { SmoothGround = ground }.ToWalkRequest(3);
        if (steering.CanLeaveCorner(walk, new(-.64m, 0, 0), next) ||
            !steering.CanLeaveCorner(walk, new(-.32m, 0, 0), next))
            throw new InvalidOperationException("直角桥切换航点时要保证入口净空，不能仅检查两码外的落点。");
    }

    // The goal lies inside the arrival radius at the start, across a .6-yard gap.
    // The only connection between the two arms of the bridge is 14 yards away.
    internal static Task ReturnAcrossGapAsync() =>
        CrossAsync([new(14, 0, 0), new(14, 2, 0), new(0, 2, 0)], .7m, 2.5m);

    private static async Task CrossAsync(HuntRoutePoint[] path, decimal halfWidth, decimal reach)
    {
        var goal = path[^1];
        var bend = 14m - halfWidth;
        var gapTop = goal.X == 0 ? goal.Y - halfWidth : goal.Y + halfWidth + 1;
        var device = new SimulatedInput(0, 10) { YawDegreesPerCount = 1 / 4.45 };
        var position = default(HuntRoutePoint);
        var heading = 0d;
        var stamp = DateTimeOffset.UnixEpoch;
        var route = new CoordinateRoute(1, position, path, 14 + (double)goal.Y + (goal.X == 0 ? 14 : 0))
        {
            FinalReach = reach,
            SmoothGround = new(() => Trace, HuntMonsterObstacles.Empty)
        };
        var drag = new RouteDragOptions(PathPollMs: 0, YawPixelsPerDegree: 4.45, PathYawTolerance: 1)
            { PrecisionTurning = true, CorrectionCountsPerDegree = 4.45 };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await new RouteFollower(Read, device, dragOptions: drag).ExecuteAsync(route.ToWalkRequest(3), deadline.Token);

        if (RouteFollower.Distance(position, goal) > (double)reach || Trace(position, goal) is null)
            throw new InvalidOperationException($"窄桥未到达连通的终点区域，当前位置 {position}，目标 {goal}。");
        if (device.Starts < 1 || device.Walking || device.Right || device.Events.Count(e => e == "w-up") != device.Starts)
            throw new InvalidOperationException("通过窄桥必须实际行走并释放全部按键。");
        if (goal.Y == 0 && device.Starts != 1)
            throw new InvalidOperationException("直桥没有障碍，避免为中间航点重复松开 W。");

        Task<RouteFollowPose> Read(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            stamp = stamp.AddMilliseconds(60);
            if (stamp > DateTimeOffset.UnixEpoch.AddSeconds(20))
                throw new InvalidOperationException($"窄桥未取得进展，位置 {position}，朝向 {heading:F2}。");
            if (device.Walking)
            {
                // Integrate 7 yards/s against actual camera feedback, with no waypoint snapping.
                var mid = heading + RouteFollower.ShortestYaw(device.Yaw - heading) * .5;
                var next = new HuntRoutePoint(position.X + .42m * (decimal)Math.Cos(mid * Math.PI / 180),
                    position.Y + .42m * (decimal)Math.Sin(mid * Math.PI / 180), 0);
                if (Trace(position, next) is null)
                    throw new InvalidOperationException($"行进中越过桥面边界，从 {position} 到 {next}。");
                position = next;
            }
            heading = device.Yaw;
            return Task.FromResult(new RouteFollowPose(new(1, position, stamp), new(heading, device.Pitch, stamp), false));
        }

        GroundSample? Trace(HuntRoutePoint from, HuntRoutePoint to)
        {
            // Clip the whole chord against the opening on the left of the far bend.
            // Checking only the endpoints could admit a diagonal over the gap.
            var left = from.X <= to.X ? from : to;
            var right = from.X <= to.X ? to : from;
            var top = goal.Y + halfWidth;
            if (left.X < -halfWidth || right.X > 14 + halfWidth ||
                Math.Min(left.Y, right.Y) < -halfWidth || Math.Max(left.Y, right.Y) > top) return null;
            if (left.X < bend)
            {
                var edgeY = right.X <= bend ? right.Y :
                    left.Y + (right.Y - left.Y) * (bend - left.X) / (right.X - left.X);
                if (Math.Max(left.Y, edgeY) > halfWidth && Math.Min(left.Y, edgeY) < gapTop) return null;
            }
            var outer = Math.Min(Math.Min(to.X + halfWidth, 14 + halfWidth - to.X),
                Math.Min(to.Y + halfWidth, top - to.Y));
            var dx = (double)Math.Max(0, to.X - bend);
            var dy = (double)Math.Max(0, Math.Max(halfWidth - to.Y, to.Y - gapTop));
            return new(to, Math.Min((double)outer, Math.Sqrt(dx * dx + dy * dy)));
        }
    }
}
