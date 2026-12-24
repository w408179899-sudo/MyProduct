using System.Diagnostics;
using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static class SmoothHazardEdgeTests
{
    private static readonly RoutePosition Origin = new(1, new(0, 0, 0), DateTimeOffset.UnixEpoch);
    private static readonly HuntWorld Frame = new(new(1, 1, 1, Guid.NewGuid(), 1), Origin, HuntLife.Alive,
        new(Guid.Empty, 0, false, false), null, 7);
    private static readonly SmoothGround Floor = new(() => (_, p) => new(p, 2), HuntMonsterObstacles.Empty);

    private static HuntMonsterObstacles Group(decimal x) => HuntMonsterObstacles.From(
        [new(Guid.NewGuid(), 1, "左", new(x, 1, 0), Level: 7, Aggressive: true),
         new(Guid.NewGuid(), 2, "右", new(x, -1, 0), Level: 7, Aggressive: true)], 7,
        settings: new() { GroupRadius = 3 });

    private static HuntMonsterObstacles Danger(decimal x, decimal z = 0, decimal radius = 3) =>
        HuntMonsterObstacles.From([new(Guid.NewGuid(), 3, "危险怪", new(x, 0, z), Level: 10, Aggressive: true)],
            7, settings: new() { DangerRadius = radius });

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static async Task ProjectedSlopeAsync()
    {
        // The route endpoints are on level ground. The first 0.8 yards climb into a hazard's height range.
        var goal = new HuntRoutePoint(25, 0, 0);
        var danger = Danger(3, 3.3m, 4);
        var slope = new SmoothGround(() => (_, p) => new(p with { Z = Math.Min(.5m, p.X / 2) }, 2),
            HuntMonsterObstacles.Empty, AllowReplan: false);
        var live = HuntMonsterObstacles.Empty;
        Check(!danger.Blocks(Origin.Point, goal) && danger.Blocks(Origin.Point, new HuntRoutePoint(.8m, 0, .4m)),
            "测试坡面应仅在落点投影后进入危险圈。");
        var request = new CoordinateRoute(1, Origin.Point, [goal], 25) { SmoothGround = slope }.ToWalkRequest()
            with { MovementObstacles = () => live };
        var input = new RouteExecutionTests.SimulatedInput(0, 10);
        var log = new InMemoryAppLogger();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var follower = new RouteFollower(_ =>
        {
            live = danger;
            return Task.FromResult(new RouteFollowPose(Origin, new(0, 10, Origin.CapturedAt), false));
        }, input, dragOptions: new(PathPollMs: 1), logger: log);
        Exception? failure = null;
        try { await follower.ExecuteAsync(request, limit.Token); }
        catch (Exception error) { failure = error; }
        Check(failure is RouteHazardException && input.Events.Count == 0 &&
            log.Entries.All(e => e.EventName != "route.walk_blocked"),
            $"投影后进入动态危险范围须中断，不能记录地形卡死。实际为 {failure?.GetType().Name}。");
    }

    internal static async Task BrakeBeforeSteeringAsync()
    {
        var goal = new HuntRoutePoint(25, 0, 0);
        var current = new HuntRoutePoint(.42m, 0, 0);
        var danger = HuntMonsterObstacles.From(
            [new(Guid.NewGuid(), 3, "侧面危险怪", new(.82m, 3.02m, 0), Level: 10, Aggressive: true)],
            7, settings: new() { DangerRadius = 3 });
        Check(!danger.Blocks(current, goal) && danger.Blocks(current, new HuntRoutePoint(.799m, .067m, 0)),
            "直线应可行，但转向前沿当前朝向移动会进入禁行区。");
        var input = new RouteExecutionTests.SimulatedInput(0, 10);
        var ticks = 0;
        var request = new CoordinateRoute(1, Origin.Point, [goal], 25) { SmoothGround = Floor }.ToWalkRequest()
            with { MovementObstacles = () => ticks < 2 ? HuntMonsterObstacles.Empty : danger };
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var follower = new RouteFollower(_ =>
        {
            if (++ticks == 2) input.DriftYaw(10);
            if (ticks > 2)
            {
                Check(!input.Walking, "发现当前航向会入圈后，下一次位置更新前仍保持着 W。");
                limit.Cancel();
                limit.Token.ThrowIfCancellationRequested();
            }
            var now = Origin.CapturedAt.AddMilliseconds(ticks * 60);
            return Task.FromResult(new RouteFollowPose(new(1, ticks == 1 ? Origin.Point : current, now),
                new(input.Yaw, 10, now), false));
        }, input, dragOptions: new(PathPollMs: 0));
        try { await follower.ExecuteAsync(request, limit.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && ticks == 3) { }
        catch (RouteHazardException) { }
        Check(input.Starts == 1 && !input.Walking && !input.Right &&
            (input.Moves.Count == 0 || input.Events.IndexOf("w-up") < input.Events.IndexOf("move")),
            "遇到贴身危险时必须先松 W，再决定是否原地转向。");
    }

    internal static void GroupDisappearsBeforeAdoption()
    {
        var goal = new HuntRoutePoint(38, 0, 0);
        var plan = new CoordinateRoute(1, Origin.Point, [goal], 38) { SmoothGround = Floor };
        var progress = new HuntController.HuntRouteProgress(static obs => obs);
        var request = progress.Track(plan.ToWalkRequest());
        var pack = Group(8);
        Check(request.TakeAvoidance is not null && pack.Blocks(plan) && !progress.BlocksWithin(Frame, pack, 12),
            "近处怪群应先产生可用绕行。");
        Check(!progress.BlocksWithin(Frame, HuntMonsterObstacles.Empty, 12) && request.TakeAvoidance!(Origin) is null,
            "接入前怪群已离开，应保留恢复畅通的原路线。");
    }

    internal static void ProtectCenteredCorner()
    {
        var marker = new HuntRoutePoint(20, 4, 0);
        var plan = new CoordinateRoute(1, Origin.Point, [marker, new(40, 0, 0)], 42) { CenteredCorners = [marker] };
        var progress = new HuntController.HuntRouteProgress(static obs => obs);
        var request = progress.Track((plan with { SmoothGround = Floor with { AllowReplan = plan.CanReplanGround } })
            .ToWalkRequest(3));
        var pack = Group(8);
        Check(request.CornerReachOverride!(0) == .35m && pack.Blocks(plan), "既有居中点精度未正确设置。");
        if (progress.BlocksWithin(Frame, pack, 12)) return;
        var detour = request.TakeAvoidance?.Invoke(Origin);
        Check(detour != null && !pack.Blocks(detour) && detour.Waypoints.Contains(marker) &&
            detour.CenteredCorners.Contains(marker), "近处绕行丢失了原路线的 0.35 码必达居中点。");
    }

    internal static void DistantConflictDoesNotResetProgress()
    {
        // A conflict beyond the next rejoin must not keep replacing the same safe prefix every 500 ms.
        HuntRoutePoint[] points = [new(80, 0, 0), new(160, 0, 0)];
        var live = Group(115);
        using var background = new SmoothDetour(Floor, null, default);
        var replacement = Pump(background, Origin, points, live);
        Check(replacement is null || !replacement.Waypoints.SequenceEqual(points) && !live.Blocks(replacement),
            "远处封路不能让相同的 [80,160] 路线反复接入并重置卡死计时。");
    }

    internal static async Task StationaryWithDistantGroupAsync()
    {
        // This actor is physically stuck at x=0. A different group 115 yards away
        // must not restart its no-progress timer on every planning refresh.
        var plan = new CoordinateRoute(1, Origin.Point, [new(80, 0, 0), new(160, 0, 0)], 160)
            { SmoothGround = Floor };
        var progress = new HuntController.HuntRouteProgress(static obstacles => obstacles);
        var request = progress.Track(plan.ToWalkRequest() with { PreciseProgressTimeout = TimeSpan.FromMilliseconds(650) });
        var pack = Group(115);
        var input = new RouteExecutionTests.SimulatedInput(0, 10);
        var log = new InMemoryAppLogger();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var follower = new RouteFollower(_ =>
        {
            var now = DateTimeOffset.UtcNow;
            Check(!progress.BlocksWithin(Frame, pack, 12), "远处怪群不应封住眼前道路。");
            return Task.FromResult(new RouteFollowPose(Origin with { CapturedAt = now }, new(0, 10, now), false));
        }, input, dragOptions: new(PathPollMs: 5), logger: log);
        Exception? failure = null;
        try { await follower.ExecuteAsync(request, timeout.Token); }
        catch (Exception error) { failure = error; }
        Check(failure is RouteWalkBlockedException blocked && (blocked.BlockedWaypoint ?? blocked.StalledHeading) != null &&
            input.Starts == 1 && !input.Walking && !input.Right &&
            log.Entries.Any(entry => entry.EventName == "route.walk_blocked"),
            $"位置不变应触发卡死保护、交还受阻方向并释放输入。实际为 {failure?.GetType().Name}。");
    }

    internal static void RecheckAppendedLeg()
    {
        HuntRoutePoint[] points = [new(80, 0, 0), new(85, 0, 0)];
        var initial = Group(21);
        var later = initial.WithTerrainExclusion(points[^1]);
        using var background = new SmoothDetour(Floor, null, default);
        _ = background.Update(Origin, points, 0, initial);
        var replacement = Pump(background, Origin, points, later);
        Check(replacement is null || !later.Blocks(replacement),
            "后台规划期间接回点之后的短段被封，不能只验证 A* 前缀就接入。");
    }

    internal static void StalePlanDoesNotTurnBack()
    {
        HuntRoutePoint[] points = [new(80, 0, 0), new(160, 0, 0)];
        using var background = new SmoothDetour(Floor, null, default);
        _ = background.Update(Origin, points, 0, Group(12));
        var now = Origin with { Point = new(23, 0, 0), CapturedAt = Origin.CapturedAt.AddSeconds(3) };
        Check(background.Update(now, points, 0, HuntMonsterObstacles.Empty) is null, "障碍消失时不应切换路线。");
        var later = Danger(107);
        var replacement = Pump(background, now, points, later);
        Check(replacement is null || replacement.Waypoints[0].X >= now.Point.X && !later.Blocks(replacement),
            "较远的新怪不能触发已消失的旧绕路，迫使角色折返。");
    }

    internal static void InvalidationStopsPendingSearch()
    {
        // Hold the first A* edge until the movement thread has adopted an urgent plan.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = Environment.CurrentManagedThreadId;
        var reads = 0;
        var ground = Floor with { Open = () => (_, to) =>
        {
            if (Environment.CurrentManagedThreadId != caller)
            {
                if (++reads == 1)
                {
                    entered.TrySetResult();
                    if (!next.Task.Wait(1500)) return null;
                }
                if (reads > 16) continued.TrySetResult();
            }
            return new(to, 2);
        } };
        using var detour = new SmoothDetour(ground, null, default);
        _ = detour.Update(Origin, [new(65, 0, 0)], 0, Group(25));
        try
        {
            Check(entered.Task.Wait(1500), "未触发后台绕行。");
            detour.Invalidate();
        }
        finally { next.TrySetResult(); }
        Check(!continued.Task.Wait(150), "失效的后台 A* 仍在继续扩展节点。");
    }

    private static CoordinateRoute? Pump(SmoothDetour detour, RoutePosition position,
        HuntRoutePoint[] path, HuntMonsterObstacles live)
    {
        var budget = Stopwatch.StartNew();
        do
        {
            if (detour.Update(position, path, 0, live) is { } route) return route;
            Thread.Sleep(2);
        } while (budget.ElapsedMilliseconds < 400);
        return null;
    }
}
