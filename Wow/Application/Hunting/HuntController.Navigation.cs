using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly Queue<HuntRoutePoint> _recentRecoverySteps = new();
    private DateTimeOffset _nextNavigationRecovery;

    private async Task<HuntMove> MoveToPatrolOrHomePointAsync(HuntWorld frame, HuntRoutePoint point, decimal reach,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token)
    {
        var route = navigation?.PlanNear(frame.Position, point, (double)reach, token);
        if (route is null || route.MapId != frame.Position.MapId) return HuntMove.Blocked;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5) return HuntMove.Interrupted;
        if (route.Waypoints.Count == 0)
            return IsAtNavigationPoint(current.Position.Point, point, reach) ? HuntMove.Arrived : HuntMove.Blocked;

        if (CreatePointWalk(route, point, reach) is not { } request) return HuntMove.Blocked;
        LogPlannedPoint(route);
        var moved = await MoveAsync(current, request, keepMoving, token).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;

        var after = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (after.Session != frame.Session || after.Life != HuntLife.Alive) return HuntMove.Interrupted;
        return IsAtNavigationPoint(after.Position.Point, point, reach) ? HuntMove.Arrived : HuntMove.Blocked;
    }

    private void LogPlannedPoint(CoordinateRoute route) =>
        logger.Info("hunt.navigation.point_planned", new Dictionary<string, object?>
        {
            ["state"] = State.ToString(), ["mapId"] = route.MapId,
            ["waypointCount"] = route.Waypoints.Count, ["length"] = route.Length
        });

    private static RouteExecutionRequest? CreatePointWalk(CoordinateRoute route, HuntRoutePoint point, decimal reach)
    {
        var end = route.Waypoints[^1];
        var allowedEndDistance = reach - (decimal)RouteFollower.Distance(end, point);
        if (allowedEndDistance <= 0 || Math.Abs(end.Z - point.Z) > 2.5m) return null;
        var walk = route.ToWalkRequest();
        return walk with
        {
            ReachDistance = Math.Min(allowedEndDistance, walk.ReachDistance),
            CornerReachDistance = walk.CornerReachDistance ?? walk.ReachDistance
        };
    }

    private static bool IsAtNavigationPoint(HuntRoutePoint current, HuntRoutePoint point, decimal reach) =>
        RouteFollower.Distance(current, point) <= (double)reach && Math.Abs(current.Z - point.Z) <= 2.5m;

    private static (IReadOnlyList<HuntRoutePoint> Points, int Consumed) TakeNavigationLeg(CoordinateRoute route, double remaining)
    {
        var last = route.Start;
        List<HuntRoutePoint> points = [];
        for (var index = 0; index < route.Waypoints.Count; index++)
        {
            var point = route.Waypoints[index];
            var length = PathRecordingBuffer.Distance(last, point);
            if (length > remaining)
            {
                if (remaining > 0)
                {
                    var fraction = (decimal)(remaining / length);
                    points.Add(new(last.X + (point.X - last.X) * fraction, last.Y + (point.Y - last.Y) * fraction,
                        last.Z + (point.Z - last.Z) * fraction));
                }
                return (points, index);
            }
            points.Add(point);
            last = point;
            remaining -= length;
        }
        return (points, route.Waypoints.Count);
    }

    private async Task<HuntMove> TryRecoverNavigationAsync(HuntWorld frame, HuntRoutePoint? goal,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token)
    {
        if (navigation is null || _clock.GetUtcNow() < _nextNavigationRecovery) return HuntMove.Blocked;
        _nextNavigationRecovery = _clock.GetUtcNow() + ExplorationRetry;
        var origin = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (origin.Session != frame.Session || origin.Life != frame.Life) return HuntMove.Interrupted;
        var route = navigation.PlanRecovery(origin.Position, goal, _recentRecoverySteps, token);
        if (route is null || route.MapId != origin.Position.MapId || route.Waypoints.Count != 1)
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
        var moved = await MoveAsync(current, route.ToWalkRequest(), keepMoving, token).ConfigureAwait(false);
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
}
