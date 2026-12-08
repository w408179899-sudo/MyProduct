using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan ReviveRetry = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan DistantPopupPoll = TimeSpan.FromMilliseconds(350);
    private const int ReviveRouteFailureLimit = 3;
    private const double CorpseApproachReach = 5;
    private const double CorpseSearchRange = 40;
    private const double RecoveryUiWatchRange = 50;
    private static readonly int[] RevivalSearchRadii = [39, 37, 34, 30, 24, 18, 12, 5];
    // Defense can temporarily change State after resurrection while the return route is pending.
    private HuntState? _recoveryState;
    private DateTimeOffset _nextReviveInput;
    private DateTimeOffset _nextCorpsePlan;
    private DateTimeOffset _nextMissingCorpseLog;
    private (SkillGameSession Session, uint MapId, HuntRoutePoint Point)? _reclaimTarget;
    private bool _reclaimSubmitted;
    private readonly List<HuntRoutePoint> _triedReviveLandings = [];
    private int _revivePoint;
    private DateTimeOffset _nextReviveRouteAttempt;
    private int _reviveRouteFailures;

    private async Task TickCorpseRecoveryAsync(HuntWorld frame, CancellationToken token)
    {
        if (frame.Life == HuntLife.Dead)
        {
            if (_recoveryState != HuntState.ReleaseSpirit)
                await BeginRecoveryAsync(token).ConfigureAwait(false);
            await ReadRecoveryEquipmentAsync(frame, token).ConfigureAwait(false);
            if (game is ISpiritHealerRecoverySession && _recoveryEquipmentBroken is null) return;
            if (_clock.GetUtcNow() >= _nextReviveInput)
            {
                _nextReviveInput = _clock.GetUtcNow() + ReviveRetry;
                if (await game.TryInputAsync(frame, HuntInput.ReleaseSpirit, token).ConfigureAwait(false))
                    logger.Info("hunt.spirit.request");
            }
            return;
        }

        if (_recoveryState is null or HuntState.ReviveReturn)
            await BeginRecoveryAsync(token, HuntState.ReachCorpse).ConfigureAwait(false);
        if (await TickSpiritHealerAsync(frame, token).ConfigureAwait(false)) return;
        if (frame.Corpse is not { } corpse || corpse.MapId != frame.Position.MapId)
        {
            if (!_reclaimSubmitted) SetRecoveryPhase(HuntState.ReachCorpse);
            if (_clock.GetUtcNow() >= _nextMissingCorpseLog)
            {
                _nextMissingCorpseLog = _clock.GetUtcNow().AddSeconds(15);
                logger.Warn("hunt.corpse.position_unavailable", new Dictionary<string, object?>
                    { ["mapId"] = frame.Position.MapId, ["corpseMapId"] = frame.Corpse?.MapId });
            }
            return;
        }

        var target = (frame.Session, corpse.MapId, corpse.Point);
        if (_reclaimTarget != target)
        {
            ResetCorpseApproach();
            _reclaimTarget = target;
        }

        var button = await game.ReadReclaimButtonAsync(frame, token).ConfigureAwait(false);
        if (_reclaimSubmitted)
        {
            // A newly shown button can be considered after the previous one has closed.
            if (button == false) _reclaimSubmitted = false;
            return;
        }

        var distance = PathRecordingBuffer.Distance(frame.Position.Point, corpse.Point);
        var survey = button == true || distance <= RecoveryUiWatchRange
            ? await ReadReviveSurveyAsync(frame, token).ConfigureAwait(false) : null;
        if (button == true && (survey is null || HuntReviveArea.Clearance(frame.Position.Point, survey) > 0))
        {
            if (HuntReviveArea.HasCoverage(frame, survey))
                await ReclaimAtLandingAsync(frame, token).ConfigureAwait(false);
            return;
        }

        SetRecoveryPhase(HuntState.ReachCorpse);
        if (_clock.GetUtcNow() < _nextCorpsePlan) return;
        var needsOuterLanding = survey is not null && (HuntReviveArea.Clearance(corpse.Point, survey) <= 0 ||
            button == true && HuntReviveArea.Clearance(frame.Position.Point, survey) <= 0);
        if (needsOuterLanding)
            await ReachCorpseAsync(frame, corpse, survey, token).ConfigureAwait(false);
        else if (button != true && distance > CorpseApproachReach)
            await ReachCorpseAsync(frame, corpse, null, token).ConfigureAwait(false);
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
        ResetCorpseApproach();
        ResetSpiritHealer();
        _nextMissingCorpseLog = default;
        logger.Info("hunt.death.observed");
    }

    private void ResetCorpseApproach()
    {
        _nextCorpsePlan = default;
        _reclaimTarget = null;
        _reclaimSubmitted = false;
        _triedReviveLandings.Clear();
    }

    private void SetRecoveryPhase(HuntState phase)
    {
        _recoveryState = phase;
        SetState(phase);
    }

    private async Task ReclaimAtLandingAsync(HuntWorld frame, CancellationToken token)
    {
        SetRecoveryPhase(HuntState.ReclaimCorpse);
        _reclaimSubmitted = await game.TryInputAsync(frame, HuntInput.ReclaimCorpse, token).ConfigureAwait(false);
        if (_reclaimSubmitted) logger.Info("hunt.revive.request");
    }

    private async Task<HuntMonsters?> ReadReviveSurveyAsync(HuntWorld frame, CancellationToken token)
    {
        var survey = await game.TryReadCurrentMonstersAsync(token).ConfigureAwait(false);
        return survey?.Session == frame.Session ? survey : null;
    }

    private async Task ReachCorpseAsync(HuntWorld frame, RoutePosition corpse, HuntMonsters? hazards, CancellationToken token)
    {
        var stoppedForButton = false;
        var nextDistantPopupRead = _clock.GetUtcNow() + DistantPopupPoll;
        _nextCorpsePlan = _clock.GetUtcNow() + ReviveRetry;
        var route = hazards is null ? navigation?.PlanNear(frame.Position, corpse.Point, CorpseApproachReach, token)
            : PlanReviveLanding(frame.Position, corpse.Point, hazards, token);
        if (route is null || route.Waypoints.Count == 0 || route.MapId != corpse.MapId)
        {
            logger.Warn(hazards is null ? "hunt.corpse.path_unavailable" : "hunt.revive.landing_unavailable",
                new Dictionary<string, object?> { ["mapId"] = corpse.MapId });
            if (hazards is null)
            {
                await TryRecoverNavigationAsync(frame, corpse.Point, KeepRecoveringAsync, token).ConfigureAwait(false);
                if (stoppedForButton) await CheckAfterCorpseWalkAsync(frame, token).ConfigureAwait(false);
            }
            else
                _triedReviveLandings.Clear();
            return;
        }

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (!current.MatchesGhostCorpse(frame) ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5) return;
        logger.Info("hunt.corpse.path_planned", new Dictionary<string, object?>
        {
            ["mapId"] = route.MapId,
            ["waypointCount"] = route.Waypoints.Count,
            ["length"] = route.Length
        });
        var moved = await MoveAsync(current, route.ToWalkRequest(), KeepRecoveringAsync, token).ConfigureAwait(false);
        if (moved == HuntMove.Blocked)
        {
            if (hazards is null)
                await TryRecoverNavigationAsync(current, corpse.Point, KeepRecoveringAsync, token).ConfigureAwait(false);
            else
                _triedReviveLandings.Add(route.Waypoints[^1]);
        }

        if (stoppedForButton || hazards is not null && moved == HuntMove.Arrived)
        {
            var button = await CheckAfterCorpseWalkAsync(frame, token).ConfigureAwait(false);
            if (hazards is not null && button == false && moved == HuntMove.Arrived)
                _triedReviveLandings.Add(route.Waypoints[^1]);
        }

        async Task<bool> KeepRecoveringAsync(HuntWorld world, CancellationToken cancellation)
        {
            if (!world.MatchesGhostCorpse(frame)) return false;
            if (hazards is not null && HuntReviveArea.Clearance(world.Position.Point, hazards) <= 0)
                return true;
            var now = _clock.GetUtcNow();
            if (PathRecordingBuffer.Distance(world.Position.Point, corpse.Point) > RecoveryUiWatchRange &&
                now < nextDistantPopupRead)
                return true;
            nextDistantPopupRead = now + DistantPopupPoll;
            stoppedForButton = await game.ReadReclaimButtonAsync(world, cancellation).ConfigureAwait(false) == true;
            return !stoppedForButton;
        }
    }

    private async Task<bool?> CheckAfterCorpseWalkAsync(HuntWorld expected, CancellationToken token)
    {
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (!current.MatchesGhostCorpse(expected)) return null;
        var button = await game.ReadReclaimButtonAsync(current, token).ConfigureAwait(false);
        if (button != true) return button;
        _nextCorpsePlan = default;
        if (HuntReviveArea.CanLand(current, await ReadReviveSurveyAsync(current, token).ConfigureAwait(false)))
            await ReclaimAtLandingAsync(current, token).ConfigureAwait(false);
        return true;
    }

    private CoordinateRoute? PlanReviveLanding(RoutePosition start, HuntRoutePoint corpse, HuntMonsters hazards,
        CancellationToken token)
    {
        if (navigation is null) return null;
        var candidates = new List<HuntRoutePoint>();
        foreach (var radius in RevivalSearchRadii)
        {
            for (var degrees = 0; degrees < 360; degrees += 15)
            {
                var angle = degrees * Math.PI / 180;
                var point = corpse with { X = corpse.X + radius * (decimal)Math.Cos(angle),
                    Y = corpse.Y + radius * (decimal)Math.Sin(angle) };
                if (IsLandingCandidate(point)) candidates.Add(point);
            }
        }
        return navigation.PlanLocal(start, candidates, projectGround: true, token).OfType<CoordinateRoute>()
            .Where(route => route.MapId == start.MapId && route.Waypoints.Count > 0 && IsLandingCandidate(route.Waypoints[^1]))
            .OrderByDescending(route => Math.Min(15, HuntReviveArea.Clearance(route.Waypoints[^1], hazards)))
            .ThenBy(route => route.Length)
            .FirstOrDefault();

        bool IsLandingCandidate(HuntRoutePoint point) =>
            Math.Abs(point.Z - corpse.Z) <= HuntMonsterObstacles.FloorTolerance &&
            PathRecordingBuffer.Distance(corpse, point) <= CorpseSearchRange &&
            PathRecordingBuffer.Distance(start.Point, point) > 1.5 &&
            HuntReviveArea.Clearance(point, hazards) > 0 &&
            _triedReviveLandings.All(tried => PathRecordingBuffer.Distance(tried, point) > 1.5);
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
            FinishTaxiLeg("revive_return");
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
            FinishTaxiLeg("revive_return");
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
        var route = navigation?.PlanTravelLeg(frame.Position, point, (double)reach, token, obstacles);
        if (await TryTravelByTaxiAsync("revive_return", frame, point, reach, route, obstacles, keepMoving, token)
                .ConfigureAwait(false) is { } flight) return flight;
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
