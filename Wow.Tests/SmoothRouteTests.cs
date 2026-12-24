using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static class SmoothRouteTests
{
    private sealed class MovementClock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    internal static async Task ReplacedWhileStuckAsync()
    {
        var device = new RouteExecutionTests.SimulatedInput(0, 10);
        var clock = new MovementClock();
        var route = new CoordinateRoute(0, default, [new(40, 0, 0)], 40)
        {
            SmoothGround = new(() => (_, end) => new(end, 2), HuntMonsterObstacles.Empty)
        };
        long previous = 0;
        var request = route.ToWalkRequest() with
        {
            MovementObstacles = () => HuntMonsterObstacles.Empty,
            TakeAvoidance = _ =>
            {
                if (!device.Walking || clock.Milliseconds - previous < 500) return null;
                previous = clock.Milliseconds;
                return route with { Waypoints = [new(20, .1m, 0), route.Waypoints[0]] };
            }
        };
        var follower = new RouteFollower(_ =>
        {
            clock.Milliseconds += 100;
            if (clock.Milliseconds > 3100) throw new InvalidOperationException("换线不应刷新停滞计时。");
            var at = DateTimeOffset.UnixEpoch.AddMilliseconds(clock.Milliseconds);
            return Task.FromResult(new RouteFollowPose(new(0, default, at), new(0, 10, at), false));
        }, device, clock: clock, dragOptions: new(PathPollMs: 1));
        try { await follower.ExecuteAsync(request, default); }
        catch (RouteWalkBlockedException error) when (error.BlockedWaypoint.HasValue && previous >= 2000 &&
            !device.Walking && !device.Right && device.Starts == 1) { return; }
        throw new InvalidOperationException("原地持续换线仍需松键并报告碰撞方向。");
    }

    public static void Detour()
    {
        var start = new HuntRoutePoint(0, 0, 0);
        var end = new HuntRoutePoint(38, 0, 0);
        var block = HuntMonsterObstacles.Empty.WithTerrainExclusion(new(20, 0, 0));
        static GroundSample? Floor(HuntRoutePoint a, HuntRoutePoint b) => b.Y < 0 ? null : new(b, 2);
        var points = SmoothDetour.Search(start, end, Floor, block, default);
        if (points is not { Length: >= 2 } || points[^1] != end || block.Blocks(start, points) ||
            points.Any(p => p.Y < 0)) throw new InvalidOperationException("绕行必须避开危险圈并回到原路线。");
        if (SmoothDetour.Search(start, end, (_, _) => null, block, default) != null ||
            SmoothDetour.Search(start, end, Floor, block.WithTerrainExclusion(end), default) != null)
            throw new InvalidOperationException("地形不连通或终点禁行时不可放行。");
        var ground = new SmoothGround(() => Floor, block);
        var position = new RoutePosition(0, start, DateTimeOffset.UtcNow);
        var current = block;
        var emergency = new SmoothDetour.Immediate(ground, () => current);
        if (!emergency.TryPlan(position, [end], 0) || emergency.Take(position) is not { } repair ||
            block.Blocks(repair) || emergency.Take(position) != null)
            throw new InvalidOperationException("同一次避让只能接入一次已验证的新路线。");
        var distant = new HuntRoutePoint(360, 0, 0);
        if (!emergency.TryPlan(position, [distant], 0) || emergency.Take(position) is not { } longLeg ||
            longLeg.Waypoints[^1] != distant || longLeg.Waypoints.Count < 3 || block.Blocks(longLeg))
            throw new InvalidOperationException("长直道遇到近处封路时必须绕过障碍并接回原终点。");
        if (!emergency.TryPlan(position, [end], 0)) throw new InvalidOperationException();
        current = block.WithTerrainExclusion(end);
        try
        {
            emergency.Take(position);
            throw new InvalidOperationException("新怪物进入路线后不应接入旧方案。");
        }
        catch (RouteHazardException) { }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var background = new SmoothDetour(ground, null, deadline.Token);
        var plan = new[] { end };
        CoordinateRoute? rerouted = null;
        while (rerouted is null)
        {
            deadline.Token.ThrowIfCancellationRequested();
            rerouted = background.Update(position, plan, 0, block);
            if (rerouted is null) Thread.Sleep(2);
        }
        if (block.Blocks(rerouted) || rerouted.Waypoints[^1] != end) throw new InvalidOperationException();
    }

    public static async Task FollowsAsync()
    {
        var route = new CoordinateRoute(0, default, [new(6, 0, 0), new(12, 0, 0)], 12);
        var walk = route.ToWalkRequest() with { SmoothGround = new(() => (_, end) => new(end, 2), HuntMonsterObstacles.Empty) };
        var device = new RouteExecutionTests.SimulatedInput(0, 10);
        var x = 0m;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await new RouteFollower(_ =>
        {
            if (device.Walking) x += .4m;
            return Task.FromResult(new RouteFollowPose(new(0, new(x, 0, 0), DateTimeOffset.UtcNow),
                new(device.Yaw, device.Pitch, DateTimeOffset.UtcNow), false));
        }, device, dragOptions: new(PathPollMs: 1)).ExecuteAsync(walk, timeout.Token);
        if (device.Starts != 1 || device.Right || device.Walking || Math.Abs(12 - x) > .85m)
            throw new InvalidOperationException($"普通规划点应保持 W，实际起步 {device.Starts} 次，终点 {x}。");
    }
}
