using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly Queue<HuntRoutePoint> _recentRecoverySteps = new();
    private DateTimeOffset _nextNavigationRecovery;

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
