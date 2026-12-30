using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static class SmoothMovingObstacleTests
{
    private static readonly HuntRoutePoint Goal = new(25, 0, 0);
    private static readonly HuntWorld Initial = new(new(1, 1, 1, Guid.NewGuid(), 1),
        new(1, new(0, 0, 0), DateTimeOffset.UnixEpoch), HuntLife.Alive, new(Guid.Empty, 0, false, false), null, 7);
    private static readonly HuntWorld Current = At(new(4, 0, 0), 700);
    private static readonly Guid First = Guid.NewGuid(), Second = Guid.NewGuid();
    private static readonly SmoothGround Floor = new(() => (_, to) => new(to, 2), HuntMonsterObstacles.Empty);

    private static HuntWorld At(HuntRoutePoint point, int ms) =>
        Initial with { Position = new(1, point, Initial.Position.CapturedAt.AddMilliseconds(ms)) };

    // The obstacle advances four yards while the player also advances four.
    // The near edge moves from 14 yards away to 6, enclosing the original destination.
    private static HuntMonsterObstacles Scan(bool pack, decimal nearEdge, decimal z = 0)
    {
        NearbyMonster[] monsters = pack
            ? [new(First, 1, "左", new(nearEdge + 18, 1, z), Level: 7, Aggressive: true),
               new(Second, 2, "右", new(nearEdge + 18, -1, z), Level: 7, Aggressive: true)]
            : [new(First, 1, "危险怪", new(nearEdge + 40, 0, z), Level: 11, Aggressive: true)];
        return HuntMonsterObstacles.From(monsters, 7, settings: new() { GroupRadius = 18, DangerRadius = 40 });
    }

    private static (HuntController.HuntRouteProgress Progress, RouteExecutionRequest Request) Begin(
        SmoothGround ground, HuntMonsterObstacles obstacles)
    {
        var progress = new HuntController.HuntRouteProgress(static o => o);
        var route = new CoordinateRoute(1, Initial.Position.Point, [Goal], 25) { SmoothGround = ground };
        var request = progress.Track(route.ToWalkRequest());
        Check(request.TakeAvoidance is not null && !progress.BlocksWithin(Initial, obstacles, 12) &&
            request.TakeAvoidance(Initial.Position) is null, "首次观测尚在 12 码以外，无需紧急改道。");
        return (progress, request);
    }

    internal static void PursuitPrediction()
    {
        var target = Goal with { Y = 1 };
        Check(HuntController.PursuitLead(default, Goal, target, .1) is { X: 25, Y: 1.8m } &&
            HuntController.PursuitLead(default, Goal, target, .3) is { Y: 1.4m }, "预测应受速度和最大偏移限制。");
        Check(HuntController.PursuitLead(default, Goal, target, 1) is null &&
            HuntController.PursuitLead(default, Goal, target, .06) is null &&
            HuntController.PursuitLead(Goal, Goal, target, .1) is null &&
            HuntController.PursuitLead(default, Goal, target with { Z = 4 }, .1) is null,
            "过期、瞬移、近身和跨层目标不能用预测朝向。");
    }

    internal static void ApproachingDangerRetreatsAndResumes() => RetreatAndResume(pack: false);
    internal static void ApproachingGroupRetreatsAndResumes() => RetreatAndResume(pack: true);

    internal static void ExtendBeforeStopping()
    {
        var (progress, request) = Begin(Floor, Scan(true, 14));
        Check(!progress.BlocksWithin(Current, Scan(true, 10), 12), "首次避险应有路可退。");
        var retreat = request.TakeAvoidance!(Current.Position)!;
        request.WaypointChanged!(retreat.Waypoints, 0);
        var near = At(new(-6, 0, 0), 2100);
        // At 7 yards/s the next 700ms scan will arrive after reaching this refuge.
        Check(!progress.BlocksWithin(near, Scan(true, -1), 12), "移动怪群追上时应继续离开。");
        var next = request.TakeAvoidance!(near.Position);
        Check(next is { TemporaryRetreat: true } && next.Waypoints[^1].X < retreat.Waypoints[^1].X - 2,
            "怪群继续逼近时应在到达临时点前接上下一段安全退路。");
    }

    internal static async Task EmergencyTurnAsync()
    {
        foreach (var blind in new[] { false, true })
        {
            var device = new RouteExecutionTests.SimulatedInput(0, 10) { AllowCursorReset = blind, YawDegreesPerCount = blind ? 0 : 1d / 4.45 };
            var route = new CoordinateRoute(1, default, [Goal], 25) { SmoothGround = Floor };
            var armed = true;
            var retreat = route with { Waypoints = [new(-12, 0, 0)], TemporaryRetreat = true };
            var walk = route.ToWalkRequest() with
            {
                MovementObstacles = () => HuntMonsterObstacles.Empty,
                TakeAvoidance = _ =>
                {
                    if (!device.Walking || !armed) return null;
                    armed = false;
                    return retreat;
                }
            };
            using var timeout = new CancellationTokenSource(700);
            var n = 0;
            var follower = new RouteFollower(_ =>
            {
                var at = DateTimeOffset.UnixEpoch.AddMilliseconds(++n * 60);
                if (device.Starts == 2) timeout.Cancel();
                return Task.FromResult(new RouteFollowPose(new(1, default, at), new(device.Yaw, 10, at), false));
            }, device, dragOptions: new(PathPollMs: 1, YawPixelsPerDegree: 4.45) { PrecisionTurning = true, CorrectionCountsPerDegree = 4.6 });
            try { await follower.ExecuteAsync(walk, timeout.Token); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !blind) { }
            catch (RouteHazardException) when (blind) { }
            Check(!device.Walking && !device.Right && !armed &&
                (blind ? device.Starts == 1 && device.CursorMoves.Count == 3 : device.Starts == 2 && Math.Abs(device.Yaw - 180) <= 3),
                "避险掉头应在下一次怪物扫描前完成并核对朝向，无相机反馈时不能重复盲转或发 W。");
        }
    }

    private static void RetreatAndResume(bool pack)
    {
        var (progress, request) = Begin(Floor, Scan(pack, 14));
        var live = Scan(pack, 10);
        var here = Current.Position.Point;
        Check(live.Blocks(Goal, Goal) && !live.Blocks(here, here), "目标已在圈内，角色仍在圈外。");
        Check(!progress.BlocksWithin(Current, live, 12), "同一批怪物迎面逼近且后方开阔，应能规划安全退路。");
        var retreat = request.TakeAvoidance!(Current.Position)
            ?? throw new InvalidOperationException("近处移动障碍封住目标，未返回临时退路。");
        Check(retreat.Start == here && retreat.Waypoints.Count > 0 && !live.Blocks(retreat) &&
            live.Clearance(retreat.Waypoints[^1]) > live.Clearance(here),
            "临时退路必须全程避开当前怪物，并增加距离。");

        request.WaypointChanged!(retreat.Waypoints, 0);
        var next = retreat.Waypoints[0];
        var midway = At(new((here.X + next.X) / 2, (here.Y + next.Y) / 2, 0), 1400);
        Check(!progress.BlocksWithin(midway, HuntMonsterObstacles.Empty, 12), "障碍离开后不应中断移动。");
        var resumed = request.TakeAvoidance!(midway.Position);
        Check(resumed is { Waypoints.Count: > 0 } && resumed.Start == midway.Position.Point &&
            resumed.Waypoints[^1] == Goal, "危险解除后必须从实测位置恢复原终点，临时退路不算抵达。");
    }

    internal static void NoSafeRetreatStops()
    {
        // At x=4 only a narrow forward strip is walkable. The only exit leads into danger.
        var strip = Floor with { Open = () => (_, to) => to.X >= 4 && to.Y == 0 ? new(to, 2) : null };
        var (progress, request) = Begin(strip, Scan(false, 14));
        Check(progress.BlocksWithin(Current, Scan(false, 10), 12) && request.TakeAvoidance!(Current.Position) is null,
            "背后没有地面且两侧均封闭，应停止，不能继续迎着危险怪前进。");
    }

    internal static void SlantedBridgeRetreat()
    {
        // Halfway between the default search directions. The nearest 15-degree
        // ray has only .21 yd of clearance after three yards.
        var slope = (decimal)Math.Tan(Math.PI / 24);
        var strip = Floor with { Open = () => (_, to) =>
        {
            var gap = .6 - Math.Abs((double)(to.Y - (to.X - 4) * slope));
            return gap >= 0 ? new(to, gap) : null;
        }};
        var target = Goal with { Y = (Goal.X - 4) * slope };
        var original = new CoordinateRoute(1, Current.Position.Point, [target], 22) { SmoothGround = strip };
        var progress = new HuntController.HuntRouteProgress(static obs => obs);
        var walk = progress.Track(original.ToWalkRequest());
        var prior = At(new(2, -2 * slope, 0), 0);
        Check(!progress.BlocksWithin(prior, Scan(true, 17), 12) &&
            !progress.BlocksWithin(Current, Scan(true, 10), 12), "斜桥有可走的退路。");
        var retreat = walk.TakeAvoidance!(Current.Position);
        Check(retreat is { TemporaryRetreat: true } && retreat.Waypoints[0].X < 0, "斜桥应沿桥退让。");
        walk.WaypointChanged!(retreat!.Waypoints, 0);
        var refuge = At(retreat.Waypoints[0], 2800);
        Check(!progress.BlocksWithin(refuge, HuntMonsterObstacles.Empty, 12) &&
            walk.TakeAvoidance(refuge.Position) is { TemporaryRetreat: false } back && back.Waypoints[^1] == target,
            "怪群离开时应沿斜桥接回目标。");
    }

    internal static void DifferentFloorDoesNotRetreat()
    {
        foreach (var pack in new[] { false, true })
        {
            var (progress, request) = Begin(Floor, Scan(pack, 14, 12));
            Check(!progress.BlocksWithin(Current, Scan(pack, 10, 12), 12) &&
                request.TakeAvoidance!(Current.Position) is null, "不同楼层的移动怪物不应让角色掉头。");
        }
    }

    internal static async Task SlowGuardReleasesForwardAsync()
    {
        var device = new RouteExecutionTests.SimulatedInput(0, 10);
        var progress = new HuntController.HuntRouteProgress(static obs => obs);
        var walk = progress.Track((new CoordinateRoute(1, default, [Goal], 25) { SmoothGround = Floor }).ToWalkRequest());
        var interrupted = false;
        using var limit = new CancellationTokenSource(2500);
        var follower = new RouteFollower(async ct =>
        {
            if (device.Walking)
            {
                await Task.Delay(850, ct);
                Check(!device.Walking, "行进中的观察迟迟未返回，仍在盲走。");
                interrupted = true;
            }
            return new RouteFollowPose(Initial.Position, new(0, 10, DateTimeOffset.UnixEpoch), false);
        }, device, dragOptions: new(PathPollMs: 1));
        try { await follower.ExecuteAsync(walk, limit.Token); }
        catch (RouteHazardException) when (interrupted && device.Starts == 1 && !device.Walking && !device.Right) { return; }
        throw new InvalidOperationException("超时松 W 之后应请求按新位置重新规划。");
    }

    internal static async Task ResumeAfterFreshGuardAsync(int brakes = 1)
    {
        var device = new RouteExecutionTests.SimulatedInput(0, 10);
        var progress = new HuntController.HuntRouteProgress(static obs => obs);
        var walk = progress.Track((new CoordinateRoute(1, default, [new(8, 0, 0)], 8) { SmoothGround = Floor }).ToWalkRequest());
        var x = 0m;
        var delayed = 0;
        var stationaryChecks = 0;
        using var limit = new CancellationTokenSource(3500 + 1500 * brakes);
        var follower = new RouteFollower(async ct =>
        {
            var now = DateTimeOffset.UtcNow;
            if (device.Walking)
            {
                x += .4m;
                if (delayed > 0) Check(stationaryChecks >= 3, "超时后没有等到新一轮守卫，不能再次发 W。");
                if (delayed < brakes)
                {
                    await Task.Delay(640, ct);
                    Check(!device.Walking, "超时观察结束前必须松键。");
                    delayed++;
                    stationaryChecks = 0;
                }
            }
            else if (delayed > 0) stationaryChecks++;
            var frame = Initial with { Position = new(1, new(x, 0, 0), now) };
            if (stationaryChecks == 0 || stationaryChecks >= 3) progress.Blocks(frame, HuntMonsterObstacles.Empty);
            return new RouteFollowPose(frame.Position, new(0, 10, now), false);
        }, device, dragOptions: new(PathPollMs: 1));
        await follower.ExecuteAsync(walk, limit.Token);
        Check(x >= 7.15m && device.Starts == brakes + 1 && !device.Walking && !device.Right, "守卫恢复后应继续前往原目标。");
    }

    internal static async Task HungGuardAsync()
    {
        var device = new RouteExecutionTests.SimulatedInput(0, 10);
        var progress = new HuntController.HuntRouteProgress(static obs => obs);
        var walk = progress.Track((new CoordinateRoute(1, default, [Goal], 25) { SmoothGround = Floor }).ToWalkRequest());
        using var external = new CancellationTokenSource(3100);
        var follower = new RouteFollower(async ct =>
        {
            if (device.Walking) await Task.Delay(Timeout.Infinite, ct);
            return new RouteFollowPose(Initial.Position, new(0, 10, DateTimeOffset.UnixEpoch), false);
        }, device, dragOptions: new(PathPollMs: 1));
        try { await follower.ExecuteAsync(walk, external.Token); }
        catch (RouteHazardException) when (!external.IsCancellationRequested && !device.Walking && !device.Right) { return; }
        throw new InvalidOperationException("单次观察挂起时要独立取消该次读取并及时交还控制权。");
    }

    internal static void PredictionScope()
    {
        var history = new MovingHazards();
        var previous = Scan(false, 16);
        var same = Scan(false, 16);
        var toward = Scan(false, 12);
        history.Observe(Initial, previous, out _);
        var still = history.Observe(Current, same, out var closing);
        Check(!closing && ReferenceEquals(still, same), "只有角色移动时不能预测出追来的怪物。");
        var near = At(new(5, 0, 0), 1400);
        var forecast = history.Observe(near, toward, out closing);
        Check(closing && forecast.Circles.Any(c => c.Predicted) && toward.Circles.All(c => !c.Predicted),
            "短期预测只作用于本段移动，不能改写真实选怪范围。");
        var reversed = history.Observe(At(new(5, 0, 0), 2100), same, out closing);
        Check(!closing && reversed.Circles.Where(c => c.Predicted).All(c => c.Center.X > same.Circles[0].Center.X),
            "怪物掉头后不能沿用旧的逼近方向。");
        foreach (var changed in new[]
                 {
                     Current with { Session = Current.Session with { Player = Guid.NewGuid() } },
                     Current with { Position = Current.Position with { MapId = 2 } },
                     At(Current.Position.Point, 4000)
                 })
        {
            history = new();
            history.Observe(Initial, previous, out _);
            Check(ReferenceEquals(history.Observe(changed, toward, out closing), toward) && !closing,
                "跨会话、跨地图或扫描间隔太长时必须丢弃速度。");
        }
        history = new();
        history.Observe(Initial, previous, out _);
        history.Observe(Current, HuntMonsterObstacles.Empty, out _);
        Check(ReferenceEquals(history.Observe(near, toward, out closing), toward) && !closing,
            "消失又出现的单位不能继续旧轨迹。");
    }

    internal static void CrossingLead()
    {
        var progress = new HuntController.HuntRouteProgress(static live => live);
        var route = new CoordinateRoute(1, default, [new(82, 0, 0)], 82) { SmoothGround = Floor };
        var request = progress.Track(route.ToWalkRequest());
        static HuntMonsterObstacles Cross(decimal y) => HuntMonsterObstacles.From(
            [new(First, 1, "横穿", new(40, y, 0), Level: 11, Aggressive: true)], 7);
        var now = Cross(47);
        Check(!progress.Blocks(Initial, Cross(50)) && !progress.Blocks(Current, now) &&
            request.TakeAvoidance!(Current.Position) is null, "远处横穿应交给后台提前规划。");
        // At 4.29 yards/s the center will reach y=34 in three seconds.
        var projected = request.PlanningObstacles!();
        var tangent = new HuntRoutePoint(40, -6, 0);
        Check(projected.Blocks(tangent, tangent) && !now.Blocks(tangent, tangent) &&
            !request.MovementObstacles!().Blocks(tangent, tangent),
            "横向穿越的怪物应提前给后台绕路留出约三秒空间。");
    }

    internal static void PatrolAcrossGoal()
    {
        var progress = new HuntController.HuntRouteProgress(static value => value);
        var goal = new HuntRoutePoint(72, 0, 0);
        var request = progress.Track((new CoordinateRoute(1, default, [goal], 72) { SmoothGround = Floor }).ToWalkRequest());
        var patrol = new ElitePatrol();
        for (var i = 0; i < 3; i++)
        {
            var frame = At(new(5 * i, 0, 0), i * 700);
            NearbyMonster[] monsters = [new(First, 1, "巡逻", new(42, 54 - 3 * i, 0), Level: 11, Aggressive: true)
                { Rank = MonsterRank.Elite }];
            var live = patrol.Observe(frame, monsters, HuntMonsterObstacles.From(monsters, 7),
                MonsterAvoidanceSettings.Default, frame.Position.CapturedAt);
            Check(!progress.Blocks(frame, live), "巡逻预测盖住终点时应退到安全位置，仍保留原目标。");
            var step = request.TakeAvoidance!(frame.Position);
            if (i == 2) Check(live.Patrols.Count == 1 && step is { TemporaryRetreat: true } &&
                !live.Blocks(step), "精英巡逻封路时不能无视原有的预测禁行区。");
        }
    }

    private sealed class WalkClock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    internal static async Task RefugeNeverCompletesAsync()
    {
        var device = new RouteExecutionTests.SimulatedInput(0, 10);
        var clock = new WalkClock();
        var route = new CoordinateRoute(1, default, [Goal], 25) { SmoothGround = Floor };
        var retreat = route with { Waypoints = [new(8, 0, 0)], TemporaryRetreat = true };
        var x = 0m;
        var pending = true;
        var walk = route.ToWalkRequest() with
        {
            ReachDistance = 4,
            MovementObstacles = () => HuntMonsterObstacles.Empty,
            TakeAvoidance = _ => { if (!pending) return null; pending = false; return retreat; }
        };
        var follower = new RouteFollower(_ =>
        {
            if (device.Walking) x += .5m;
            clock.Milliseconds += 100;
            Check(clock.Milliseconds < 9000, "临时避险点不能无限等待。");
            var at = DateTimeOffset.UnixEpoch.AddMilliseconds(clock.Milliseconds);
            return Task.FromResult(new RouteFollowPose(new(1, new(x, 0, 0), at), new(0, 10, at), false));
        }, device, clock: clock, dragOptions: new(PathPollMs: 1));
        try { await follower.ExecuteAsync(walk, default); }
        catch (RouteHazardException) when (x >= 7.15m && clock.Milliseconds >= 7500 &&
            !device.Walking && !device.Right && device.Starts == 1) { return; }
        throw new InvalidOperationException("临时避险点不能继承业务终点的大容差，也不能报告到达。");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
