using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan ReviveRetry = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(600);
    private const int ReviveRouteFailureLimit = 3;
    // Defense can temporarily change State after resurrection while the return route is pending.
    private HuntState? _recoveryState;
    private DateTimeOffset _nextReviveInput;
    private DateTimeOffset _nextCorpsePlan;
    private DateTimeOffset _nextMissingCorpseLog;
    private int _revivePoint;
    private DateTimeOffset _nextReviveRouteAttempt;
    private int _reviveRouteFailures;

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

        if (frame.Life == HuntLife.Ghost && corpse is null && _clock.GetUtcNow() >= _nextMissingCorpseLog)
        {
            _nextMissingCorpseLog = _clock.GetUtcNow().AddSeconds(15);
            logger.Warn("hunt.corpse.position_unavailable", new Dictionary<string, object?>
                { ["mapId"] = frame.Position.MapId, ["corpseMapId"] = frame.Corpse?.MapId });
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
        ResetPetDefenseSelection();
        ResetEngagement();
        ClearLoot();
        SetState(phase);
        await game.ReleaseAsync(token).ConfigureAwait(false);
        _recoveryState = phase;
        _revivePoint = 0;
        ResetReviveRouteRetry();
        _nextReviveInput = _clock.GetUtcNow() + ReleaseDelay;
        _nextCorpsePlan = default;
        _nextMissingCorpseLog = default;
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

    private async Task<bool> TryInterceptReviveReturnAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles obstacles, CancellationToken token)
    {
        if (await TryFinishSelectionAsync(frame, nearby, token, obstacles).ConfigureAwait(false)) return true;
        if (Nominate(frame, nearby, obstacles) is not { } target) return false;
        await ApproachCandidateAsync(frame, target, defense: false, token).ConfigureAwait(false);
        return true;
    }

    private async Task ResumeAfterReviveAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles obstacles, CancellationToken token)
    {
        if (IsFreeHunt)
        {
            _recoveryState = null;
            SetState(HuntState.Acquire);
            return;
        }

        var route = settings.ReviveRoute;
        var onMap = (route.MapId ?? frame.Position.MapId) == frame.Position.MapId;
        if (route.Points.Count > 0)
        {
            if (onMap && await TryInterceptReviveReturnAsync(frame, nearby, obstacles, token).ConfigureAwait(false)) return;
            SetState(HuntState.ReviveReturn);
            if (!onMap) return;
            var moved = await MoveReviveRoutePointAsync(frame, route.Points[_revivePoint], token).ConfigureAwait(false);
            if (moved is not (HuntMove.Arrived or HuntMove.Blocked)) return;
            ResetReviveRouteRetry();
            if (++_revivePoint < route.Points.Count) return;
        }
        else if (_home is { } home && _homeMap == frame.Position.MapId &&
            (!IsAtNavigationPoint(frame.Position.Point, home, settings.PathReachDistance) ||
                !game.IsDirectMovementClear(frame.Position, home)))
        {
            if (await TryInterceptReviveReturnAsync(frame, nearby, obstacles, token).ConfigureAwait(false)) return;
            SetState(HuntState.ReturnHome);
            var moved = await MoveReviveRoutePointAsync(frame, home, token).ConfigureAwait(false);
            if (moved is not (HuntMove.Arrived or HuntMove.Blocked)) return;
        }

        ResetReviveRouteRetry();
        _recoveryState = null;
        _pathPoint = null;
        _direction = 1;
        _patrolFinished = false;
        SetHome(frame);
        SetState(HuntState.Acquire);
    }

    private async Task<HuntMove> MoveReviveRoutePointAsync(HuntWorld frame, HuntRoutePoint point, CancellationToken token)
    {
        if (_clock.GetUtcNow() < _nextReviveRouteAttempt) return HuntMove.Interrupted;
        var keepMoving = HuntTravelMovementGuard();
        var reach = settings.PathReachDistance;
        var obstacles = await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false);
        if (obstacles is null) return HuntMove.Interrupted;
        var route = navigation?.PlanNear(frame.Position, point, (double)reach, token, obstacles);
        if (route is null || route.MapId != frame.Position.MapId || obstacles.Blocks(route))
        {
            if (EliteBlocksGroundRoute(frame, point, reach, obstacles, route, token))
            {
                _nextReviveRouteAttempt = _clock.GetUtcNow() + ExplorationRetry;
                return HuntMove.Interrupted;
            }
            return await RetryReviveRoutePointAsync(frame, point, keepMoving, "no_route", token).ConfigureAwait(false);
        }

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            !IsAtNavigationPoint(current.Position.Point, route.Start, 1.5m)) return HuntMove.Interrupted;
        if (route.Waypoints.Count == 0 && IsAtNavigationPoint(current.Position.Point, point, reach)) return HuntMove.Arrived;
        if (route.Waypoints.Count == 0 || CreatePointWalk(route, point, reach) is not { } walk)
            return await RetryReviveRoutePointAsync(current, point, keepMoving, "unreachable_goal", token).ConfigureAwait(false);
        LogPlannedPoint(route);
        var progress = new HuntRouteProgress();
        var guard = GuardMovementAgainstMonsterGroups(current, keepMoving, (next, observed) => !progress.Blocks(next, observed));
        var moved = await MoveAsync(current, progress.Track(walk), guard, token).ConfigureAwait(false);
        if (moved is HuntMove.Died or HuntMove.Interrupted) return moved;

        var after = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (after.Session != current.Session || after.Life != HuntLife.Alive) return HuntMove.Interrupted;
        if (moved == HuntMove.Arrived && IsAtNavigationPoint(after.Position.Point, point, reach)) return HuntMove.Arrived;
        return await RetryReviveRoutePointAsync(after, point, keepMoving, "route_blocked", token).ConfigureAwait(false);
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

    private void ResetReviveRouteRetry()
    {
        _nextReviveRouteAttempt = default;
        _reviveRouteFailures = 0;
    }
}
