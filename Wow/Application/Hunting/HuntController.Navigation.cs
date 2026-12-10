using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly Queue<HuntRoutePoint> _recentRecoverySteps = new();
    private DateTimeOffset _nextNavigationRecovery;

    private async Task<HuntMove> MoveToPlannedPointAsync(HuntWorld frame, HuntRoutePoint point, decimal reach,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token, Action<HuntWorld>? observeArrival = null,
        bool useStairNavigation = false, bool preciseEnd = true)
    {
        if (navigation is not { } planner) return HuntMove.Blocked;
        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false);
        if (monsterObstacles is null) return HuntMove.Interrupted;
        var route = useStairNavigation
            ? planner.PlanTravelLeg(frame.Position, point, (double)reach, token, monsterObstacles)
            : planner.PlanNear(frame.Position, point, (double)reach, token, monsterObstacles);
        if (route is null || route.MapId != frame.Position.MapId || monsterObstacles.Blocks(route))
            return DangerBlocksGroundRoute(frame, point, reach, monsterObstacles, route, token) ? HuntMove.Interrupted : HuntMove.Blocked;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5) return HuntMove.Interrupted;
        if (route.Waypoints.Count == 0)
        {
            observeArrival?.Invoke(current);
            return IsAtNavigationPoint(current.Position.Point, point, reach) ? HuntMove.Arrived : HuntMove.Blocked;
        }

        if (CreatePointWalk(route, point, reach, preciseEnd) is not { } request) return HuntMove.Blocked;
        LogPlannedPoint(route);
        var progress = new HuntRouteProgress();
        var guard = GuardMovementAgainstMonsterGroups(current, keepMoving, (next, observed) => !progress.Blocks(next, observed));
        var moved = await MoveAsync(current, progress.Track(request), guard, token).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;

        var after = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (after.Session != frame.Session || after.Life != HuntLife.Alive) return HuntMove.Interrupted;
        observeArrival?.Invoke(after);
        return IsAtNavigationPoint(after.Position.Point, point, reach) ? HuntMove.Arrived : HuntMove.Blocked;
    }

    private void LogPlannedPoint(CoordinateRoute route) =>
        logger.Info("hunt.navigation.point_planned", new Dictionary<string, object?>
        {
            ["state"] = State.ToString(), ["mapId"] = route.MapId,
            ["waypointCount"] = route.Waypoints.Count, ["length"] = route.Length,
            ["detailedGround"] = route.DetailedGround, ["recordedPassages"] = route.RecordedPassages,
            ["startZ"] = route.Start.Z,
            ["targetZ"] = route.Waypoints.LastOrDefault(route.Start).Z
        });

    private static RouteExecutionRequest? CreatePointWalk(CoordinateRoute route, HuntRoutePoint point, decimal reach,
        bool preciseEnd = true)
    {
        var end = route.Waypoints[^1];
        var allowedEndDistance = reach - (decimal)RouteFollower.Distance(end, point);
        if (allowedEndDistance <= 0 || Math.Abs(end.Z - point.Z) > 2.5m) return null;
        var walk = route.ToWalkRequest();
        return walk with
        {
            ReachDistance = preciseEnd ? Math.Min(allowedEndDistance, walk.ReachDistance) : allowedEndDistance,
            CornerReachDistance = walk.CornerReachDistance ?? walk.ReachDistance
        };
    }

    private static bool IsAtNavigationPoint(HuntRoutePoint current, HuntRoutePoint point, decimal reach) =>
        RouteFollower.Distance(current, point) <= (double)reach && Math.Abs(current.Z - point.Z) <= 2.5m;

    private bool DangerBlocksGroundRoute(HuntWorld frame, HuntRoutePoint point, decimal reach, HuntMonsterObstacles obstacles,
        CoordinateRoute? rejected, CancellationToken token)
    {
        if (!obstacles.Circles.Any(circle => circle.IsDanger)) return false;
        if (obstacles.BlocksDanger(frame.Position.Point, point)) return true;
        // In winding terrain the only path may enter a circle even when the straight line does not.
        var groundRoute = rejected ?? navigation?.PlanNear(frame.Position, point, (double)reach, token);
        return groundRoute is not null && groundRoute.MapId == frame.Position.MapId && obstacles.BlocksDanger(groundRoute);
    }

    private async Task<bool> TryLeaveDangerCircleAsync(HuntWorld frame, HuntMonsterObstacles obstacles, CancellationToken token)
    {
        if (!obstacles.CoversDanger(frame.Position.Point)) return false;
        await TryRecoverNavigationAsync(frame, goal: null, DefenseMovementGuard(), token).ConfigureAwait(false);
        return true;
    }

    private async Task<HuntMove?> MoveStraightToLockedTargetAsync(HuntWorld frame,
        Func<HuntWorld, CancellationToken, Task<bool>> keepApproaching, CancellationToken token)
    {
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive || current.Target.Id != frame.Target.Id ||
            current.Target is not { Eligible: true, Health: > 0, Position: { } aim } ||
            !await keepApproaching(current, token).ConfigureAwait(false)) return null;

        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(current, token).ConfigureAwait(false);
        if (monsterObstacles is null || monsterObstacles.Blocks(current.Position.Point, aim)) return null;

        // Keep the single aim point and use the precise follower's obstruction guard.
        var request = SinglePoint(current, aim, .85m) with { PreciseNavigation = true };
        var guard = GuardMovementAgainstMonsterGroups(current, (next, cancellation) =>
            next.Target.Position is { } position && PathRecordingBuffer.Distance(aim, position) < TargetDriftLimit
                ? keepApproaching(next, cancellation) : Task.FromResult(false),
            (next, observed) => !observed.Blocks(next.Position.Point, aim));
        return await MoveAsync(current, request, guard, token).ConfigureAwait(false);
    }

    private async Task<HuntMove> TryRecoverNavigationAsync(HuntWorld frame, HuntRoutePoint? goal,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token)
    {
        if (navigation is null || _clock.GetUtcNow() < _nextNavigationRecovery) return HuntMove.Blocked;
        _nextNavigationRecovery = _clock.GetUtcNow() + ExplorationRetry;
        var origin = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (origin.Session != frame.Session || origin.Life != frame.Life) return HuntMove.Interrupted;
        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(origin, token).ConfigureAwait(false);
        if (monsterObstacles is null) return HuntMove.Interrupted;
        var route = navigation.PlanRecovery(origin.Position, goal, _recentRecoverySteps, token, monsterObstacles);
        if (route is null || route.MapId != origin.Position.MapId || route.Waypoints.Count != 1 || monsterObstacles.Blocks(route))
        {
            if (_recentRecoverySteps.Count > 0) _recentRecoverySteps.Dequeue();
            return HuntMove.Blocked;
        }

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != origin.Session || current.Life != origin.Life ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > .6) return HuntMove.Interrupted;
        var anchor = route.Waypoints[0];
        _recentRecoverySteps.Enqueue(current.Position.Point);
        _recentRecoverySteps.Enqueue(anchor);
        while (_recentRecoverySteps.Count > 12) _recentRecoverySteps.Dequeue();
        var guard = GuardMovementAgainstMonsterGroups(current, keepMoving, (next, observed) => !observed.Blocks(next.Position.Point, anchor));
        var moved = await MoveAsync(current, route.ToWalkRequest(), guard, token).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;

        var after = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (after.Session != current.Session || after.Life != current.Life) return HuntMove.Interrupted;
        var distance = PathRecordingBuffer.Distance(current.Position.Point, after.Position.Point);
        logger.Info("hunt.navigation.recovery_step", new Dictionary<string, object?>
        {
            ["mapId"] = current.Position.MapId, ["state"] = State.ToString(), ["distance"] = distance
        });
        // The caller still needs to replan toward its original destination.
        return distance >= 1 ? HuntMove.Interrupted : HuntMove.Blocked;
    }

    private bool AvoidMonstersDuringMovement(HuntWorld frame) =>
        frame.Life == HuntLife.Alive && !_nominatedDefense && !_engagedDefense;

    private HuntMonsterObstacles MonsterObstacles(HuntWorld frame, IReadOnlyList<NearbyMonster> units) =>
        HuntMonsterObstacles.From(units, frame.PlayerLevel, includeAggressiveGroups: IsFreeHunt);

    private async Task<HuntMonsterObstacles?> ReadMovementMonsterObstaclesAsync(HuntWorld frame, CancellationToken token)
    {
        if (!AvoidMonstersDuringMovement(frame)) return HuntMonsterObstacles.Empty;
        var survey = await game.ReadMonstersAsync(token).ConfigureAwait(false);
        return survey.Session == frame.Session ? MonsterObstacles(frame, survey.Units) : null;
    }

    private Func<HuntWorld, CancellationToken, Task<bool>> GuardMovementAgainstMonsterGroups(HuntWorld frame,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, Func<HuntWorld, HuntMonsterObstacles, bool> routeClear)
    {
        if (!AvoidMonstersDuringMovement(frame)) return keepMoving;
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        return async (next, token) =>
        {
            var now = _clock.GetUtcNow();
            if (now >= nextScan)
            {
                nextScan = now + MovingScanInterval;
                var obstacles = await ReadMovementMonsterObstaclesAsync(next, token).ConfigureAwait(false);
                if (obstacles is null || !routeClear(next, obstacles)) return false;
            }
            return await keepMoving(next, token).ConfigureAwait(false);
        };
    }

    private sealed class HuntRouteProgress
    {
        private IReadOnlyList<HuntRoutePoint> _points = [];
        private int _nextPoint;

        internal RouteExecutionRequest Track(RouteExecutionRequest request)
        {
            SetWaypoint(request.Route.Points, 0);
            return request with { WaypointChanged = SetWaypoint };
        }

        internal bool Blocks(HuntWorld frame, HuntMonsterObstacles obstacles) =>
            obstacles.Blocks(frame.Position.Point, _points, _nextPoint);

        private void SetWaypoint(IReadOnlyList<HuntRoutePoint> points, int nextPoint)
        {
            _points = points;
            _nextPoint = nextPoint;
        }
    }
}
