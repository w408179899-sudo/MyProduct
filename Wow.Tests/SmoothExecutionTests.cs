using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;
using SimulatedInput = Wow.Tests.RouteExecutionTests.SimulatedInput;

namespace Wow.Tests;

internal static class SmoothExecutionTests
{
    internal static readonly SmoothGround OpenFloor = new(() => (_, end) => new(end, 2), HuntMonsterObstacles.Empty);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task FixedLegsAsync()
    {
        HuntRoutePoint[] points = [new(8, 0, 0), new(16, 0, 0), new(24, 0, 0)];
        var plan = new CoordinateRoute(0, default, points, 24)
        {
            DetailedGround = true, PreciseCorners = points, PlannedLegs = new HashSet<int>(), FinalReach = .35m,
            SmoothGround = OpenFloor with { AllowReplan = false, PreciseLegs = new HashSet<int> { 1 } }
        };
        var input = new SimulatedInput(0, 10);
        var log = new InMemoryAppLogger();
        var x = 0m;
        var stamp = DateTimeOffset.UnixEpoch;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await new RouteFollower(_ =>
        {
            if (input.Walking) x += .3m;
            stamp = stamp.AddMilliseconds(60);
            return Task.FromResult(new RouteFollowPose(new(0, new(x, 0, 0), stamp), new(input.Yaw, 10, stamp), false));
        }, input, dragOptions: new RouteDragOptions(PathPollMs: 0) { PrecisionTurning = true }, logger: log)
            .ExecuteAsync(plan.ToWalkRequest(3), deadline.Token);
        var probes = log.Entries.Where(e => e.EventName == "route.smooth.probe")
            .Select(e => Convert.ToInt32(e.Fields["waypoint"])).Distinct();
        Check(probes.SequenceEqual([1, 3]) && Math.Abs(x - 24) <= .35m && !input.Walking,
            "固定路线仅在无法验证的路段停用探照，之后恢复并按商人精度到达。");
    }

    internal static async Task BendFeedbackAsync()
    {
        // Integrate the actual yaw sent by the follower over each 60 ms step, including turns across 0°.
        // The simulation never snaps the character back onto a waypoint.
        var device = new SimulatedInput(0, 10) { YawDegreesPerCount = 1 / 4.45 };
        var goal = new HuntRoutePoint(40, 2, 0);
        var plan = new CoordinateRoute(1, default, [new(10, 0, 0), new(19, 4, 0), new(28, -1, 0), goal], 45)
            { SmoothGround = OpenFloor };
        var position = plan.Start;
        var stamp = DateTimeOffset.UnixEpoch;
        var heading = 0d;
        var trace = new InMemoryAppLogger();
        var options = new RouteDragOptions(PathPollMs: 0, YawPixelsPerDegree: 4.45) { PrecisionTurning = true };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await new RouteFollower(Read, device, dragOptions: options, logger: trace)
            .ExecuteAsync(plan.ToWalkRequest(3), deadline.Token);

        Check(device.Starts == 1 && device.Events.Count(e => e == "w-up") == 1 && !device.Walking && !device.Right,
            "开阔连续弯道需保持一次 W，终点释放。");
        Check(device.Moves.Any(m => m.X > 0) && device.Moves.Any(m => m.X < 0) &&
            device.Events.IndexOf("move") > device.Events.IndexOf("w-down") &&
            device.Events.LastIndexOf("move") < device.Events.IndexOf("w-up"), "应在前进时向左右两侧修正朝向。");
        Check(RouteFollower.Distance(position, goal) <= (double)plan.FinalReach &&
            trace.Entries.Any(e => e.EventName == "route.smooth.summary" && Equals(e.Fields["result"], "arrived")),
            "流畅过弯后仍须按终点精度确认停稳并记录总结。");

        // The last two corners fall inside the endpoint radius. One may still be a mandatory landing.
        foreach (var centered in new[] { false, true })
        {
            var marker = new HuntRoutePoint(1.2m, 0, 0);
            var end = new HuntRoutePoint(.6m, 0, 0);
            var tail = new CoordinateRoute(1, default, [new(1.35m, .1m, 0), marker, end], 2)
                { SmoothGround = OpenFloor, CenteredCorners = centered ? [marker] : [] };
            var indexed = new List<int>();
            var request = tail.ToWalkRequest(3) with { WaypointChanged = (_, index) => indexed.Add(index) };
            var input = new SimulatedInput(0, 10);
            var x = 0m;
            await new RouteFollower(_ =>
            {
                if (input.Walking) x += .3m;
                stamp = stamp.AddMilliseconds(60);
                return Task.FromResult(new RouteFollowPose(new(1, new(x, 0, 0), stamp), new(input.Yaw, 10, stamp), false));
            }, input, dragOptions: options).ExecuteAsync(request, deadline.Token);
            if (centered)
                Check(indexed.Contains(1) && input.Starts == 1 && !input.Walking && Math.Abs(x - marker.X) <= .35m,
                    "即使已在终点半径内，剩余居中点仍须精准通过。");
            else
                Check(indexed.SequenceEqual([0, 2]) && input.Events.Count == 0,
                    "终点已满足且只剩普通小拐点时应直接确认停稳，无需转向或重新起步。");
        }

        Task<RouteFollowPose> Read(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            stamp = stamp.AddMilliseconds(60);
            Check(stamp < DateTimeOffset.UnixEpoch.AddSeconds(15), "离线路线超时。");
            if (device.Walking)
            {
                var mid = heading + RouteFollower.ShortestYaw(device.Yaw - heading) * .5;
                position = new(position.X + .42m * (decimal)Math.Cos(mid * Math.PI / 180),
                    position.Y + .42m * (decimal)Math.Sin(mid * Math.PI / 180), 0);
            }
            heading = device.Yaw;
            return Task.FromResult(new RouteFollowPose(new(1, position, stamp), new(heading, device.Pitch, stamp), false));
        }
    }

    internal static async Task DoorWalkAsync(bool indoorStart, bool blocked, bool missingExit = false)
    {
        var points = new[] { 4, 8, 12, 16, 20, 24, 28 }.Select(x => new HuntRoutePoint(x, 0, 0)).ToArray();
        var ground = new SmoothGround(() => (a, b) =>
            a.X < 15.85m && b.X > 14 || missingExit && b.X == 16 || blocked && b.X >= 18 ? null : new GroundSample(b, 2),
            HuntMonsterObstacles.Empty) { FirstSmoothLeg = indoorStart ? 4 : 0 };
        var route = new CoordinateRoute(0, default, points, 28, true)
        {
            PreciseCorners = [points[2], points[3]], DoorExits = [3], SmoothGround = ground
        };
        Check((route with { DoorExits = [1] }).ToWalkRequest(3).SmoothGround is null &&
            (route with { DoorExits = [] }).ToWalkRequest(3).SmoothGround is null, "缺失或错位的门口必须保留精确行走");
        var walk = route.ToWalkRequest(3);
        Check(walk.SmoothGround is { AllowReplan: false } && walk.CornerReachOverride!(2) == .6m &&
            walk.CornerReachOverride(3) == .6m, "保留门口精度并禁止绕过门口重算");
        var x = 0m;
        var starts = new List<decimal>();
        var device = new SimulatedInput(0, 10) { OnWalk = () => starts.Add(x) };
        var stamp = DateTimeOffset.UnixEpoch;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var follower = new RouteFollower(ct =>
        {
            ct.ThrowIfCancellationRequested();
            stamp = stamp.AddMilliseconds(50);
            if (device.Walking) x += .25m;
            return Task.FromResult(new RouteFollowPose(new(0, new(x, 0, 0), stamp), new(device.Yaw, 10, stamp), false));
        }, device, dragOptions: new RouteDragOptions(PathPollMs: 0) { PrecisionTurning = true });
        try
        {
            await follower.ExecuteAsync(walk, deadline.Token);
            Check(!blocked && !missingExit && Math.Abs(x - 28) <= .85m, "必须到达终点或在断路前停止");
        }
        catch (RouteWalkBlockedException) when (blocked || missingExit)
        {
            Check(x >= 15.85m && x < 18 && (!missingExit || starts.Count == 2), "门外断路或出口未确认时不得继续前进");
        }
        Check(!device.Walking && !device.Right, "结束时释放按键");
        if (!blocked && !missingExit)
            Check(starts.Count == (indoorStart ? 5 : 3) && Math.Abs(starts[^2] - 12) <= .6m &&
                Math.Abs(starts[^1] - 16) <= .15m, $"仅在门口及未确认的室内段重新起步，实际位置 {string.Join(",", starts)}");
    }

    internal static void LocalProbe()
    {
        var goal = new HuntRoutePoint(7, 0, 0);
        var walk = new CoordinateRoute(1, default, [goal], 7).ToWalkRequest();
        // Only a backward diagonal has an open exit. Neither a disconnected
        // second leg nor a projection onto another deck can count as a route.
        foreach (var mode in new[] { "open", "gap", "floor", "hazard", "first" })
        {
            GroundSample? Trace(HuntRoutePoint a, HuntRoutePoint b)
            {
                if (a == default)
                    return b.X < 0 && b.Y > 0 && (mode != "first" || RouteFollower.Distance(a, b) > 1)
                        ? new(b, 1) : null;
                return mode == "gap" ? null : new(mode == "floor" ? b with { Z = 4 } : b, 1);
            }
            var obstacles = mode == "hazard" ? HuntMonsterObstacles.Empty.WithTerrainExclusion(new(5, 0, 0)) :
                HuntMonsterObstacles.Empty;
            var steering = new SmoothSteering(new(() => Trace, obstacles), null);
            var step = steering.LocalStep(walk, default, goal, false);
            Check(mode == "open" ? step is { X: < 0, Y: > 0 } : step is null, $"全周探照错误 {mode}");
        }
    }

    internal static async Task LocalWalkAsync()
    {
        foreach (var scenario in new[] { "start", "corner", "moving", "stalled" })
        {
            var stalled = scenario == "stalled";
            var input = new SimulatedInput(0, 10) { YawDegreesPerCount = 1 / 4.45 };
            var goal = new HuntRoutePoint(8, 0, 0);
            var position = default(HuntRoutePoint);
            var log = new InMemoryAppLogger();
            var ground = OpenFloor with { Open = () => (a, b) =>
                !stalled && b != a && (scenario == "moving" ? a.X >= 1 && a.Y == 0 : a == default) &&
                Math.Abs(b.Y) < .15m ? null : new(b, 2) };
            var plan = new CoordinateRoute(1, default, scenario == "corner" ? [default, goal] : [goal], 8)
                { SmoothGround = ground };
            var walk = plan.ToWalkRequest() with { ReachDistance = .5m, RecoverStalledStep = true,
                PreciseProgressTimeout = TimeSpan.FromMilliseconds(500) };
            var options = new RouteDragOptions(PathPollMs: 5, YawPixelsPerDegree: 4.45) { PrecisionTurning = true };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            await new RouteFollower(_ =>
            {
                if (input.Walking && (!stalled || input.Starts > 1))
                {
                    var angle = input.Yaw * Math.PI / 180;
                    position = new(position.X + .24m * (decimal)Math.Cos(angle), position.Y + .24m * (decimal)Math.Sin(angle), 0);
                }
                var now = DateTimeOffset.UtcNow;
                return Task.FromResult(new RouteFollowPose(new(1, position, now), new(input.Yaw, input.Pitch, now), false));
            }, input, dragOptions: options, logger: log).ExecuteAsync(walk, deadline.Token);
            Check(log.Entries.Count(e => e.EventName == "route.smooth.local_step") == 1 &&
                RouteFollower.Distance(position, goal) <= .5 && !input.Walking && !input.Right,
                $"{scenario} 绕行后必须回到原终点并释放输入。");
        }
    }

    internal static void NarrowEntrance()
    {
        var start = new HuntRoutePoint(-5638.528m, -2531.031m, 376.9727m);
        var entry = new HuntRoutePoint(-5638.666m, -2531.166m, 377.1199m);
        var exit = new HuntRoutePoint(-5642.333m, -2535.333m, 375.8754m);
        var ground = new SmoothGround(() => Trace, HuntMonsterObstacles.Empty);
        var route = new CoordinateRoute(0, start, [entry, exit], 6) { SmoothGround = ground };
        var walk = route.ToWalkRequest(2.75m);
        var pose = new RouteFollowPose(new(0, start, DateTimeOffset.UnixEpoch),
            new(226.5943, 10, DateTimeOffset.UnixEpoch), false);
        var steering = new SmoothSteering(ground, null);
        var points = route.Waypoints.ToArray();
        Check(steering.Evaluate(pose, walk, points, 1, false, .72).Mode == "unconfirmed",
            "不能从贴边站位直接切向出口。");
        steering.Center(start, points, walk);
        Check(points[0] != entry && points[1] == exit && steering.Connects(walk, start, points[0]) &&
            steering.Connects(walk, points[0], exit) &&
            steering.Evaluate(pose, walk, points, 0, false, .72).Mode == "start",
            "重算后应能经过窄入口接回出口。");
        var blocked = new SmoothSteering(ground with { Open = () => (a, b) =>
            b == exit ? null : Trace(a, b) }, null);
        points = route.Waypoints.ToArray();
        blocked.Center(start, points, walk);
        Check(points[0] == entry, "出口断开时不得只验证第一段。");

        // Model the narrow strip around the 213.75-degree sample on map 0.
        GroundSample? Trace(HuntRoutePoint from, HuntRoutePoint to)
        {
            if (from != start || to == entry) return new(to, 0);
            var dx = to.X - start.X;
            var dy = to.Y - start.Y;
            if (dx >= 0 || Math.Abs(dy - .697m * dx) > .08m) return null;
            return new(to with { Z = 377.2243m }, .739);
        }
    }

    internal static void RecheckEntrance(bool guard)
    {
        // The character stopped .136 yd short of a corner. The exit 63 yd
        // farther on must move first to open a safe chord from a wider entry.
        var entry = new HuntRoutePoint(.136m, 0, 0);
        var exit = new HuntRoutePoint(.136m, 63, 2.246m);
        var goal = new HuntRoutePoint(8, 63, 2.246m);
        var ground = new SmoothGround(() => Trace, HuntMonsterObstacles.Empty);
        var route = new CoordinateRoute(0, default, [entry, exit, goal], 71) { SmoothGround = ground };
        var pose = new RouteFollowPose(new(0, default, DateTimeOffset.UnixEpoch), new(0, 10, DateTimeOffset.UnixEpoch), false);
        var walk = route.ToWalkRequest(3);
        var trace = new InMemoryAppLogger();
        var steering = new SmoothSteering(ground, trace);
        var points = route.Waypoints.ToArray();
        Check(steering.Evaluate(pose, walk, points, 1, false, .72).Mode == "unconfirmed",
            "从角色实际位置直接朝第二点起步应撞到内角。");
        if (guard)
        {
            var danger = HuntMonsterObstacles.Empty.WithForecasts([new(new(1.4m, 2, 0), .95m, 4, true)]);
            VerifyStop(walk with { MovementObstacles = () => danger });
            VerifyStop((route with { CenteredCorners = [entry] }).ToWalkRequest(3));
            VerifyStop((route with { PreciseCorners = [entry] }).ToWalkRequest(3));
            VerifyStop(walk, ground with { Open = () => (a, b) =>
                a.X > entry.X && a.Y < 5 && b.Y > 5 ? null : Trace(a, b) });
            return;
        }

        steering.Center(default, points, walk);
        Check(points[0] != entry && points[1] != exit && points[2] == goal &&
            steering.Connects(walk, default, points[0]) && steering.Connects(walk, points[0], points[1]) &&
            steering.Connects(walk, points[1], goal), "雷达起步必须从实测位置连续接回原终点。");
        Check(steering.Evaluate(pose, walk, points, 0, false, .72).Mode == "start" &&
            trace.Entries.Count(e => e.EventName == "route.smooth.center" && Equals(e.Fields["recheck"], true)) == 1,
            "出口调整后应只回查一次入口，可直接起步。");

        void VerifyStop(RouteExecutionRequest request, SmoothGround? surface = null)
        {
            var test = new SmoothSteering(surface ?? ground, null);
            var path = route.Waypoints.ToArray();
            test.Center(default, path, request);
            Check(path[0] == entry && path[1] != exit && path[2] == goal &&
                test.Evaluate(pose, request, path, 1, false, .72).Mode is "unconfirmed" or "blocked",
                "重新检查入口时不能越过指定落点、危险怪范围或地面断层。");
        }

        GroundSample? Trace(HuntRoutePoint from, HuntRoutePoint to)
        {
            // The left wall starts at the entry. A short spur just before
            // the exit prevents moving the entry alone to the right.
            if (from == default && to.Y > 0 || to.X < entry.X && to.Y > 0) return null;
            if (from.Y < 62 && to.Y >= 62)
            {
                var x = from.X + (to.X - from.X) * (62 - from.Y) / (to.Y - from.Y);
                if (x > entry.X && x < .6m) return null;
            }
            return new(to, Math.Clamp((double)(to.X - entry.X), 0, 2));
        }
    }

    internal static async Task PursuitSwitchAsync()
    {
        foreach (var delay in new[] { false, true })
        {
            var device = new SimulatedInput(0, 10);
            var x = 0m;
            var replaced = false;
            var origin = new CoordinateRoute(1, default, [new(8, 0, 0), new(20, 0, 0)], 20) { SmoothGround = OpenFloor };
            var blocked = OpenFloor with { Open = () => (_, _) => null };
            var request = origin.ToWalkRequest() with
            {
                SmoothPursuit = true,
                RefreshRoute = (position, _, _) =>
                {
                    if (delay || replaced || x < 1) return null;
                    replaced = true;
                    return new CoordinateRoute(1, position.Point, [new(22, 0, 0)], 21) { SmoothGround = blocked };
                }
            };
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var follower = new RouteFollower(async token =>
            {
                if (device.Walking)
                {
                    x += .4m;
                    if (delay) await Task.Delay(650, token);
                }
                var stamp = DateTimeOffset.UnixEpoch.AddSeconds((double)x);
                return new RouteFollowPose(new(1, new(x, 0, 0), stamp), new(device.Yaw, 10, stamp), false);
            }, device, dragOptions: new(PathPollMs: 0));
            Exception? error = null;
            try { await follower.ExecuteAsync(request, limit.Token); }
            catch (Exception ex) { error = ex; }
            Check((delay ? error is RouteHazardException : replaced && error is RouteWalkBlockedException) &&
                !device.Walking && !device.Right && device.Starts == 1 && x < 2,
                $"追击遇到失效地面或观察超时应停车并由战斗重新判断，delay={delay}, x={x}, error={error}");
        }
    }

    internal static void ProtectedCorners()
    {
        var corner = new HuntRoutePoint(10, 0, 0);
        var next = new HuntRoutePoint(19, 1, 0);
        var plan = new CoordinateRoute(1, default, [corner, next], 20) { SmoothGround = OpenFloor };
        var now = DateTimeOffset.UnixEpoch;
        var pose = new RouteFollowPose(new(1, new(8, 0, 0), now), new(0, 10, now), false);
        bool Early(CoordinateRoute route)
        {
            var steering = new SmoothSteering(route.SmoothGround!, null);
            return steering.Evaluate(pose, route.ToWalkRequest(), route.Waypoints.ToArray(), 0, true, .72).Advance;
        }
        Check(Early(plan), "普通小弯前方已连通时应允许提前转向。");
        Check(!Early(plan with { CenteredCorners = [corner] }) && !Early(plan with { PreciseCorners = [corner] }),
            "中央落点与精准点禁止提前越过。");
        Check(!Early(plan with { Waypoints = [corner with { Z = 4 }, next] }), "不同高度的拐点不可跨越。");
        var tail = plan with { Waypoints = [corner, new(13, 2, 0)] };
        SmoothSteering.Decision Approach(CoordinateRoute route) =>
            new SmoothSteering(route.SmoothGround!, null).Evaluate(pose, route.GroundWalk(2.5m, 3),
                route.Waypoints.ToArray(), 0, true, .72);
        Check(Approach(tail) is { Mode: "approach", Turn: > 15 and < 25 } &&
            Approach(tail with { PreciseCorners = [corner] }).Mode != "approach" &&
            Approach(tail with { SmoothGround = OpenFloor with
                { Open = () => (_, end) => end == tail.Waypoints[^1] ? null : new(end, 2) } }).Mode != "approach",
            "只有可连接终点、没有强制落脚点时才可以提前转向停靠区。");
        var wrongFloor = OpenFloor with { Open = () => (_, end) => new(end with { Z = end.Z + 4 }, 2) };
        Check(!Early(plan with { SmoothGround = wrongFloor }), "探照落在另一层时不可切弯。");
        Check((plan with { ThroughDoor = true }).ToWalkRequest().SmoothGround is null &&
            (plan with { RecordedPassages = 1 }).ToWalkRequest().SmoothGround is null &&
            (plan with { JumpWaypoints = [0] }).ToWalkRequest().SmoothGround is null,
            "门、录制通道、跳跃路线必须保留精准移动。");
    }

    internal static async Task InterruptionsAsync()
    {
        foreach (var reason in new[] { "cancel", "rejected", "terrain", "hazard", "unsafe-start" })
        {
            var device = new SimulatedInput(0, 10) { RejectWalk = reason == "rejected" };
            var x = 0m;
            var obstacle = HuntMonsterObstacles.Empty.WithTerrainExclusion(new(5, 0, 0));
            var floor = OpenFloor with
            {
                AllowReplan = false,
                Open = () => (_, end) => reason == "unsafe-start" || reason == "terrain" && x >= 1 ? null : new(end, 2)
            };
            var walk = new CoordinateRoute(1, default, [new(25, 0, 0)], 25).ToWalkRequest() with
            {
                SmoothGround = floor,
                MovementObstacles = () => reason == "hazard" && x >= 1 ? obstacle : HuntMonsterObstacles.Empty
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var trace = new InMemoryAppLogger();
            var follower = new RouteFollower(_ =>
            {
                if (device.Walking) x += .4m;
                if (reason == "cancel" && x >= 1) deadline.Cancel();
                var now = DateTimeOffset.UtcNow;
                return Task.FromResult(new RouteFollowPose(new(1, new(x, 0, 0), now), new(0, 10, now), false));
            }, device, dragOptions: new(PathPollMs: 0), logger: trace);
            Exception? failure = null;
            try { await follower.ExecuteAsync(walk, deadline.Token); }
            catch (Exception error) { failure = error; }
            Check(reason switch
            {
                "cancel" => failure is OperationCanceledException && x >= 1,
                "rejected" => failure is InvalidOperationException && x == 0,
                "terrain" or "unsafe-start" => failure is RouteWalkBlockedException
                    { StalledHeading: not null, BlockedWaypoint: null } && trace.Entries.Any(
                    e => e.EventName == "route.walk_blocked" && Equals(e.Fields["reason"], "no_safe_step")),
                "hazard" => failure is RouteHazardException,
                _ => false
            }, $"{reason} 未按预期中断，结果 {failure}");
            if (reason == "unsafe-start")
            {
                Check(device.Events.Count == 0, "起点没有可通行的下一步时不可发送移动输入。");
                continue;
            }
            Check(x <= 1.2m && !device.Walking && !device.Right &&
                device.Events.SequenceEqual(["right-down", "w-down", "w-up", "right-up"]),
                $"{reason} 后应立即松开 W 与右键，不得重新起步。");
        }

        // An avoidance request can be published while the actor is aligning in place.
        var turning = new SimulatedInput(35, 10);
        var issued = false;
        var goal = new HuntRoutePoint(25, 0, 0);
        var direct = new CoordinateRoute(1, default, [goal], 25) { SmoothGround = OpenFloor };
        var group = HuntMonsterObstacles.Empty.WithTerrainExclusion(new(0, 4, 0));
        var reroute = direct.ToWalkRequest() with
        {
            MovementObstacles = () => issued ? group : HuntMonsterObstacles.Empty,
            TakeAvoidance = _ =>
            {
                if (issued || turning.Moves.Count == 0) return null;
                issued = true;
                return direct with { Waypoints = [new(0, 10, 0), goal] };
            }
        };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var align = new RouteFollower(_ =>
        {
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(new RouteFollowPose(new(1, default, now), new(turning.Yaw, 10, now), false));
        }, turning, dragOptions: new(StepDelayMs: 0, PathPollMs: 0));
        try { await align.ExecuteAsync(reroute, limit.Token); }
        catch (RouteHazardException) when (issued && turning.Starts == 0 && !turning.Right) { return; }
        throw new InvalidOperationException("对齐期间收到绕行路线，应在按 W 前复核新路径并中断已被封锁的首步。");
    }
}

internal static partial class HuntTests
{
    internal static async Task SmoothSessionChangeAsync()
    {
        foreach (var death in new[] { false, true })
        {
            var reader = new FakeReader { World = FrameWorld() with { OnTaxi = false } };
            reader.PoseRead = () => new(new(reader.Scope, new(Position(Start), new(0, 10, Now), false)), true);
            var device = new SimulatedInput(0, 10)
            {
                OnWalk = () =>
                {
                    if (death) reader.World = reader.World with { Life = HuntLife.Dead };
                    else
                    {
                        reader.Scope = Scope with { Player = Guid.NewGuid() };
                        reader.World = reader.World with { Session = reader.Scope };
                    }
                }
            };
            using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
            var game = new DmaHuntSession(provider, device, new RecordingInput(), keepRightMouseDown: true);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var world = await game.ReadWorldAsync(timeout.Token);
            var walk = new CoordinateRoute(Scope.Map, Start, [new(25, 0, 0)], 25).ToWalkRequest() with
                { ShowOnRadar = false, SmoothGround = SmoothExecutionTests.OpenFloor };
            var result = await game.MoveAsync(world, walk, (_, _) => Task.FromResult(true), timeout.Token);
            Check(result == (death ? HuntMove.Died : HuntMove.Interrupted) && device.Starts == 1 &&
                !device.Walking && !device.Right && device.Moves.Count == 0,
                "正式发布换角或死亡后应立即中断流畅移动，释放 W 和常按右键。");
        }
    }
}
