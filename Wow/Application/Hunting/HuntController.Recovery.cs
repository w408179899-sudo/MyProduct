using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan ReviveRetry = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan ReviveLegTimeout = TimeSpan.FromSeconds(25);
    private const double ReviveLegLength = 120;
    private const int ReviveRouteFailureLimit = 3;
    // Defense can temporarily change State after resurrection while the return route is pending.
    private HuntState? _recoveryState;
    private DateTimeOffset _nextReviveInput;
    private DateTimeOffset _nextCorpsePlan;
    private int _revivePoint;
    private ReviveWalk? _reviveWalk;
    private DateTimeOffset _nextReviveRouteAttempt;
    private int _reviveRouteFailures;

    private sealed record ReviveWalk(SkillGameSession Session, HuntRoutePoint Goal, CoordinateRoute Route);

    private async Task TickCorpseRecoveryAsync(HuntWorld frame, CancellationToken token)
    {
        var phase = HuntState.ReleaseSpirit;
        RoutePosition? corpse = null;
        if (frame.Life == HuntLife.Ghost)
        {
            if (frame.Corpse is { } target && target.MapId == frame.Position.MapId)
            {
                corpse = target;
                phase = frame.IsNearCorpse(target)
                    ? HuntState.ReclaimCorpse : HuntState.ReachCorpse;
            }
            else
            {
                // The corpse can disappear before the live character update arrives.
                phase = _recoveryState == HuntState.ReclaimCorpse ? HuntState.ReclaimCorpse : HuntState.ReachCorpse;
            }
        }

        if (_recoveryState is null or HuntState.ReviveReturn ||
            phase == HuntState.ReleaseSpirit && _recoveryState != phase)
            await BeginRecoveryAsync(token, phase).ConfigureAwait(false);
        else if (_recoveryState != phase)
        {
            _recoveryState = phase;
            _nextReviveInput = default;
            _nextCorpsePlan = default;
            SetState(phase);
        }

        switch (phase)
        {
            case HuntState.ReleaseSpirit:
                await ReviveInputAsync(frame, HuntInput.ReleaseSpirit, token).ConfigureAwait(false);
                break;
            case HuntState.ReachCorpse when corpse is not null:
                await ReachCorpseAsync(frame, corpse, token).ConfigureAwait(false);
                break;
            case HuntState.ReclaimCorpse when corpse is not null:
                await ReviveInputAsync(frame, HuntInput.ReclaimCorpse, token).ConfigureAwait(false);
                break;
        }
    }

    private async Task BeginRecoveryAsync(CancellationToken token, HuntState phase = HuntState.ReleaseSpirit)
    {
        _returnAfterFight = false;
        ResetPetRecovery();
        ResetEngagement();
        ClearLoot();
        SetState(phase);
        await game.ReleaseAsync(token).ConfigureAwait(false);
        _recoveryState = phase;
        _revivePoint = 0;
        ResetReviveWalk();
        _nextReviveInput = _clock.GetUtcNow() + ReleaseDelay;
        _nextCorpsePlan = default;
        logger.Info("hunt.death.observed");
    }

    private async Task ReviveInputAsync(HuntWorld frame, HuntInput action, CancellationToken token)
    {
        if (_clock.GetUtcNow() < _nextReviveInput) return;
        _nextReviveInput = _clock.GetUtcNow() + ReviveRetry;
        if (await game.TryInputAsync(frame, action, token).ConfigureAwait(false))
            logger.Info(action == HuntInput.ReleaseSpirit ? "hunt.spirit.request" : "hunt.revive.request");
    }

    private async Task ReachCorpseAsync(HuntWorld frame, RoutePosition corpse, CancellationToken token)
    {
        if (_clock.GetUtcNow() < _nextCorpsePlan) return;
        _nextCorpsePlan = _clock.GetUtcNow() + ReviveRetry;
        var route = navigation?.PlanNear(frame.Position, corpse.Point, HuntWorld.CorpseReach, token);
        if (route is null || route.Waypoints.Count == 0)
        {
            logger.Warn("hunt.corpse.path_unavailable", new Dictionary<string, object?> { ["mapId"] = corpse.MapId });
            await TryRecoverNavigationAsync(frame, corpse.Point, KeepRecoveringAsync, token).ConfigureAwait(false);
            return;
        }

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || !IsRecoveringCorpse(current) ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5) return;
        logger.Info("hunt.corpse.path_planned", new Dictionary<string, object?>
        {
            ["mapId"] = route.MapId,
            ["waypointCount"] = route.Waypoints.Count,
            ["length"] = route.Length
        });
        if (await MoveAsync(current, route.ToWalkRequest(), KeepRecoveringAsync, token).ConfigureAwait(false) == HuntMove.Blocked)
            await TryRecoverNavigationAsync(current, corpse.Point, KeepRecoveringAsync, token).ConfigureAwait(false);

        bool IsRecoveringCorpse(HuntWorld world) => world is { Life: HuntLife.Ghost, Corpse: { } target } &&
            target.MapId == corpse.MapId && target.Point == corpse.Point;
        Task<bool> KeepRecoveringAsync(HuntWorld world, CancellationToken _) => Task.FromResult(IsRecoveringCorpse(world));
    }

    private async Task<bool> TryInterceptReviveReturnAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token)
    {
        if (await TryFinishSelectionAsync(frame, token).ConfigureAwait(false)) return true;
        if (IsFreeHunt)
        {
            SkipStalledFreeTarget(frame);
            var started = _clock.GetTimestamp();
            if (FindFreeTravelTarget(frame, nearby, token) is not { } target) return false;
            await StartFreeTargetAsync(frame, target, defense: false, started, token).ConfigureAwait(false);
        }
        else
        {
            if (Nominate(frame, nearby) is not { } target) return false;
            await ApproachCandidateAsync(frame, target, defense: false, token).ConfigureAwait(false);
        }
        return true;
    }

    private async Task ResumeAfterReviveAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token)
    {
        var route = settings.ReviveRoute;
        var onMap = (route.MapId ?? frame.Position.MapId) == frame.Position.MapId;
        if (route.Points.Count > 0 && (!IsFreeHunt || onMap))
        {
            if (onMap && await TryInterceptReviveReturnAsync(frame, nearby, token).ConfigureAwait(false)) return;
            SetState(HuntState.ReviveReturn);
            if (!onMap) return;
            var moved = await MoveReviveRoutePointAsync(frame, route.Points[_revivePoint], token).ConfigureAwait(false);
            if (moved is not (HuntMove.Arrived or HuntMove.Blocked)) return;
            ResetReviveWalk();
            if (++_revivePoint < route.Points.Count) return;
        }
        else if (_home is { } home && _homeMap == frame.Position.MapId &&
            (!IsAtNavigationPoint(frame.Position.Point, home, settings.PathReachDistance) ||
                !game.IsDirectMovementClear(frame.Position, home)))
        {
            if (await TryInterceptReviveReturnAsync(frame, nearby, token).ConfigureAwait(false)) return;
            SetState(HuntState.ReturnHome);
            var moved = await MoveReviveRoutePointAsync(frame, home, token).ConfigureAwait(false);
            if (moved is not (HuntMove.Arrived or HuntMove.Blocked)) return;
        }

        ResetReviveWalk();
        _recoveryState = null;
        _pathPoint = null;
        _direction = 1;
        _patrolFinished = false;
        if (!IsFreeHunt) SetHome(frame);
        SetState(HuntState.Acquire);
    }

    private async Task<HuntMove> MoveReviveRoutePointAsync(HuntWorld frame, HuntRoutePoint point, CancellationToken token)
    {
        if (_clock.GetUtcNow() < _nextReviveRouteAttempt) return HuntMove.Interrupted;
        var keepMoving = HuntTravelMovementGuard();
        var reach = settings.PathReachDistance;
        var previous = _reviveWalk;
        _reviveWalk = null;
        var route = previous is not null && previous.Session == frame.Session && previous.Goal == point &&
            IsAtNavigationPoint(frame.Position.Point, previous.Route.Start, 1.5m) ? previous.Route : null;
        var reuse = route is not null;
        route ??= navigation?.PlanNear(frame.Position, point, (double)reach, token);
        if (route is null || route.MapId != frame.Position.MapId)
            return await RetryReviveRoutePointAsync(frame, point, keepMoving, "no_route", token).ConfigureAwait(false);

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            !IsAtNavigationPoint(current.Position.Point, route.Start, 1.5m)) return HuntMove.Interrupted;
        if (route.Waypoints.Count == 0 && IsAtNavigationPoint(current.Position.Point, point, reach)) return HuntMove.Arrived;
        if (route.Waypoints.Count == 0 || CreatePointWalk(route, point, reach) is not { } walk)
            return await RetryReviveRoutePointAsync(current, point, keepMoving, "unreachable_goal", token).ConfigureAwait(false);
        if (!reuse) LogPlannedPoint(route);

        var (points, consumed) = TakeNavigationLeg(route, ReviveLegLength);
        var complete = consumed == route.Waypoints.Count;
        var request = walk with
        {
            Route = walk.Route with { Points = points },
            ReachDistance = complete ? walk.ReachDistance : walk.CornerReachDistance ?? walk.ReachDistance
        };

        var started = _clock.GetTimestamp();
        var timedOut = false;
        var moved = await MoveAsync(current, request, KeepWalkingAsync, token).ConfigureAwait(false);
        if (moved == HuntMove.Died || (moved == HuntMove.Interrupted && !timedOut)) return moved;

        var after = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (after.Session != current.Session || after.Life != HuntLife.Alive) return HuntMove.Interrupted;
        if (timedOut && PathRecordingBuffer.Distance(after.Position.Point, current.Position.Point) >= 1)
            return HuntMove.Interrupted;
        var reached = complete ? point : points[^1];
        if (moved != HuntMove.Arrived ||
            !IsAtNavigationPoint(after.Position.Point, reached, complete ? reach : request.ReachDistance))
            return await RetryReviveRoutePointAsync(after, point, keepMoving, timedOut ? "leg_timeout" : "leg_blocked", token)
                .ConfigureAwait(false);
        if (complete) return HuntMove.Arrived;

        _reviveWalk = new(after.Session, point, route with
        {
            Start = points[^1], Waypoints = route.Waypoints.Skip(consumed).ToArray()
        });
        return HuntMove.Interrupted;

        async Task<bool> KeepWalkingAsync(HuntWorld next, CancellationToken cancellation)
        {
            timedOut = _clock.GetElapsedTime(started) >= ReviveLegTimeout;
            return !timedOut && await keepMoving(next, cancellation).ConfigureAwait(false);
        }
    }

    private async Task<HuntMove> RetryReviveRoutePointAsync(HuntWorld frame, HuntRoutePoint point,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, string reason, CancellationToken token)
    {
        var exhausted = ++_reviveRouteFailures >= ReviveRouteFailureLimit;
        logger.Warn(exhausted ? "hunt.revive.route_skipped" : "hunt.revive.route_retry", new Dictionary<string, object?>
        {
            ["state"] = State.ToString(), ["point"] = _revivePoint + 1, ["attempt"] = _reviveRouteFailures,
            ["reason"] = reason, ["mapId"] = frame.Position.MapId
        });
        if (exhausted) return HuntMove.Blocked;
        _nextReviveRouteAttempt = _clock.GetUtcNow() + ExplorationRetry;
        var recovery = await TryRecoverNavigationAsync(frame, point, keepMoving, token).ConfigureAwait(false);
        return recovery == HuntMove.Died ? HuntMove.Died : HuntMove.Interrupted;
    }

    private void ResetReviveWalk()
    {
        _reviveWalk = null;
        _nextReviveRouteAttempt = default;
        _reviveRouteFailures = 0;
    }
}
