using Wow.Application.Hunting;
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
        await JumpLandingAsync(false);
        await JumpLandingAsync(true);
    }

    internal static async Task SettleBeforeReplanAsync()
    {
        // The run between the two enchanting trainers briefly crossed a raised object.
        var start = new HuntRoutePoint(-4807.411m, -1189.977m, 505.8151m);
        var raised = new HuntRoutePoint(-4804.636m, -1194.235m, 506.7936m);
        var landing = new HuntRoutePoint(-4803.056m, -1196.618m, 505.8141m);
        var corner = new HuntRoutePoint(-4802.4m, -1197.6m, 505.8141m);
        foreach (var connected in new[] { true, false })
        {
            var clock = new MovementClock();
            var device = new RouteExecutionTests.SimulatedInput(303.4, 10);
            var stopped = 0;
            var route = new CoordinateRoute(0, start, [corner], 9)
            {
                SmoothGround = new(() => (from, to) =>
                    from.Z == raised.Z && RouteFollower.Distance(raised, to) > .5 || !connected && from == landing
                        ? null : new(to, 2), HuntMonsterObstacles.Empty)
            };
            var follower = new RouteFollower(_ =>
            {
                clock.Milliseconds += 75;
                if (device.Starts == 1 && !device.Walking) stopped++;
                var at = DateTimeOffset.UnixEpoch.AddMilliseconds(clock.Milliseconds);
                var point = device.Starts switch { 0 => start, 1 => stopped > 0 ? landing : raised, _ => corner };
                return Task.FromResult(new RouteFollowPose(new(0, point, at), new(device.Yaw, device.Pitch, at), false));
            }, device, clock: clock, dragOptions: new(PathPollMs: 1));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            try { await follower.ExecuteAsync(route.ToWalkRequest(), timeout.Token); }
            catch (RouteWalkBlockedException) when (!connected && stopped >= 3 && device.Starts == 1 &&
                !device.Walking && !device.Right) { continue; }
            if (!connected || stopped < 3 || device.Starts != 2 || device.Walking || device.Right)
                throw new InvalidOperationException($"应松开 W 等待稳定落脚，只能在地面重新连通后继续。连通 {connected}，采样 {stopped}，起步 {device.Starts}");
        }
    }

    internal static async Task RaisedObjectAsync()
    {
        var origin = new HuntRoutePoint(0, 0, .987m);
        var stand = new HuntRoutePoint(.8m, 0, 0);
        var goal = new HuntRoutePoint(6, 0, 0);
        foreach (var kind in new[] { "step_down", "wall", "still_high" })
        {
            var clock = new MovementClock();
            var device = new RouteExecutionTests.SimulatedInput(0, 10);
            var plan = new CoordinateRoute(0, origin, [stand, goal], 6)
            {
                StartCorrection = stand, PreciseCorners = [stand],
                SmoothGround = new(() => (_, to) => kind == "wall" && to.X > 1.1m
                    ? null : new(to with { Z = 0 }, 2), HuntMonsterObstacles.Empty)
            };
            var x = 0m;
            var follower = new RouteFollower(_ =>
            {
                if (device.Walking) x += .4m;
                clock.Milliseconds += 80;
                var at = DateTimeOffset.UnixEpoch.AddMilliseconds(clock.Milliseconds);
                var z = x >= 1.4m && kind == "step_down" ? 0 : origin.Z;
                return Task.FromResult(new RouteFollowPose(new(0, new(x, 0, z), at), new(device.Yaw, device.Pitch, at), false));
            }, device, clock: clock, dragOptions: new(PathPollMs: 1));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await follower.ExecuteAsync(plan.ToWalkRequest(), timeout.Token); }
            catch (RouteWalkBlockedException) when (kind != "step_down" && !device.Walking && !device.Right &&
                device.Starts == (kind == "wall" ? 1 : 2)) { continue; }
            if (kind != "step_down" || device.Starts != 3 || x < 5.15m || device.Walking || device.Right)
                throw new InvalidOperationException($"落脚验证错误 {kind} x={x} starts={device.Starts}");
        }
    }

    private sealed class MinimumRoll : Random
    {
        public override int Next(int maxValue) => 0;
    }

    private static async Task JumpLandingAsync(bool missingFloor)
    {
        var clock = new MovementClock();
        var device = new RouteExecutionTests.SimulatedInput(0, 10);
        var actions = new HuntActionEngine(new RandomHuntPolicy(new MinimumRoll()), clock, new Random(42));
        long? jump = null;
        var x = 0m;
        var plan = new CoordinateRoute(0, default, [new(36, 0, 0)], 36)
        {
            SmoothGround = new(() => (from, to) => from.Z > 1.2m || missingFloor && jump.HasValue && from.X > 12
                ? null : new(to with { Z = 0 }, 2), HuntMonsterObstacles.Empty)
        };
        var follower = new RouteFollower(_ =>
        {
            clock.Milliseconds += 80;
            var time = jump.HasValue ? (clock.Milliseconds - jump.Value) / 1000m : 0m;
            var height = Math.Max(0m, 10m * time * (.8m - time));
            if (height > 0 && device.Starts > 1)
                throw new InvalidOperationException("随机跳腾空失去地面时不能重新按下 W。");
            if (device.Walking || height > 0) x += .56m;
            var at = DateTimeOffset.UnixEpoch.AddMilliseconds(clock.Milliseconds);
            return Task.FromResult(new RouteFollowPose(new(0, new(x, 0, height), at), new(0, 10, at), false));
        }, device, clock: clock, dragOptions: new(PathPollMs: 1), actions: actions, randomJump: (_, _, _) =>
        {
            jump = clock.Milliseconds;
            return Task.CompletedTask;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try { await follower.ExecuteAsync(plan.ToWalkRequest(), timeout.Token); }
        catch (RouteWalkBlockedException) when (missingFloor && jump.HasValue &&
            clock.Milliseconds - jump >= 800 && device.Starts == 1 && !device.Walking && !device.Right) { return; }
        if (missingFloor || jump is null || device.Starts != 2 || device.Walking || device.Right || Math.Abs(x - 36) > .85m)
            throw new InvalidOperationException("随机跳离地应松开 W，落地后只在重新确认地面时继续原路线。");
    }
}
