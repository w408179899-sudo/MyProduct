using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly HuntBlockMemory _blocks = new();
    private HuntRoutePoint? _blockedHeading;
    private HuntMonsterObstacles WithBlocks(HuntMonsterObstacles obstacles) => _blocks.Apply(obstacles, _clock.GetUtcNow());

    private readonly Queue<HuntRoutePoint> _recentRecoverySteps = new();
    private DateTimeOffset _nextNavigationRecovery;

    private async Task<HuntMove> MoveToPlannedPointAsync(HuntWorld frame, HuntRoutePoint point, decimal reach,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token, Action<HuntWorld>? observeArrival = null,
        bool useStairNavigation = false, bool preciseEnd = true, bool ignoreDanger = false, decimal navigationReach = .85m,
        bool recoverStationApproach = false, MaintenanceTrip? returningTrip = null, bool combatApproach = false)
    {
        if (navigation is null) return HuntMove.Blocked;
        var generation=game.WorldGeneration;
        var monsterObstacles = returningTrip!=null ? HuntMonsterObstacles.Empty :
            await ReadMovementMonsterObstaclesAsync(frame, token, ignoreDanger).ConfigureAwait(false);
        if (monsterObstacles is null) return HuntMove.Interrupted;
        var liveObstacles = monsterObstacles;
        monsterObstacles = WithBlocks(monsterObstacles);
        var observedAt = _clock.GetTimestamp();
        CoordinateRoute? Plan(HuntMonsterObstacles limits) =>
            PlanPointGround(frame, point, reach, limits, token, useStairNavigation, recoverStationApproach);
        var route = recoverStationApproach ? PlanTaxiWalk(() => Plan(monsterObstacles)) : Plan(monsterObstacles);
        if (returningTrip != null)
            TraceReturn(returningTrip, frame, point, "station_plan", route is null ? "no_route" : "planned",
                route: route, started: observedAt);
        if (route is null || route.MapId != frame.Position.MapId || monsterObstacles.Blocks(route))
            return MonstersBlockGroundRoute(frame, point, reach, liveObstacles, route, token, useStairNavigation, recoverStationApproach)
                ? HuntMove.Interrupted : HuntMove.Blocked;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5)
        {
            if (returningTrip != null)
                TraceReturn(returningTrip, current, point, "station_check", current.Session != frame.Session ?
                    "session_changed" : current.Life != HuntLife.Alive ? "not_alive" : "route_start_changed", route: route);
            return HuntMove.Interrupted;
        }
        if (route.Waypoints.Count == 0)
        {
            observeArrival?.Invoke(current);
            if (!IsAtNavigationPoint(current.Position.Point, point, reach)) return HuntMove.Blocked;
            _blocks.Arrived(point);
            return HuntMove.Arrived;
        }

        if (CreatePointWalk(route, point, reach, preciseEnd, navigationReach) is not { } request) return HuntMove.Blocked;
        LogPlannedPoint(route);
        if (combatApproach) request = request with { CombatApproach = true };
        // Combat revalidates the target at every step. Never start an independent retreat
        // toward a stale position while the combat controller owns the approach.
        if (State == HuntState.Approach && settings.SmoothNavigation && request.SmoothGround is not null)
            request = request with { SmoothPursuit = true };
        var progress = new HuntRouteProgress(WithBlocks);
        if (returningTrip != null && generation != game.WorldGeneration) return HuntMove.Interrupted;
        var guard = returningTrip != null ? keepMoving :
            GuardMovementAgainstMonsterGroups(current, keepMoving,
                (next, observed) => !progress.Blocks(next, observed), observedAt, ignoreDanger);
        if (returningTrip != null) TraceReturn(returningTrip, current, point, "station_walk", "started", route: route);
        var moved = await MoveAsync(current, progress.Track(request), guard, token).ConfigureAwait(false);
        if (returningTrip != null) TraceReturn(returningTrip, current, point, "station_result", moved.ToString(), route: route);
        if (recoverStationApproach && moved == HuntMove.Blocked && _blockedHeading is not null &&
            route.IsPlannedLeg(progress.NextPoint))
            return await TryRecoverNavigationAsync(current, point, keepMoving, token, ignoreDanger: ignoreDanger)
                .ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;

        var after = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (after.Session != frame.Session || after.Life != HuntLife.Alive) return HuntMove.Interrupted;
        observeArrival?.Invoke(after);
        if (!IsAtNavigationPoint(after.Position.Point, point, reach)) return HuntMove.Blocked;
        _blocks.Arrived(point);
        return HuntMove.Arrived;
    }

    private void LogPlannedPoint(CoordinateRoute route) =>
        logger.Info("hunt.navigation.point_planned", new Dictionary<string, object?>
        {
            ["state"] = State.ToString(), ["mapId"] = route.MapId,
            ["waypointCount"] = route.Waypoints.Count, ["length"] = route.Length,
            ["detailedGround"] = route.DetailedGround, ["recordedPassages"] = route.RecordedPassages,
            ["smooth"] = route.SmoothGround is not null, ["preciseLegs"] = route.SmoothGround?.PreciseLegs?.Count,
            ["cityFallback"] = route.BuiltInCityRoute,
            ["startZ"] = route.Start.Z,
            ["targetZ"] = route.Waypoints.LastOrDefault(route.Start).Z
        });

    private RouteExecutionRequest? CreatePointWalk(CoordinateRoute route, HuntRoutePoint point, decimal reach,
        bool preciseEnd = true, decimal navigationReach = .85m)
    {
        var end = route.Waypoints[^1];
        var allowedEndDistance = reach - (decimal)RouteFollower.Distance(end, point);
        if (allowedEndDistance <= 0 || Math.Abs(end.Z - point.Z) > 2.5m) return null;
        var walk = route.GroundWalk(navigationReach, settings.NavigationReach);
        return walk with
        {
            ReachDistance = preciseEnd ? Math.Min(allowedEndDistance, walk.ReachDistance) : allowedEndDistance,
            CornerReachDistance = walk.CornerReachDistance ?? walk.ReachDistance
        };
    }

    private static bool IsAtNavigationPoint(HuntRoutePoint current, HuntRoutePoint point, decimal reach) =>
        RouteFollower.Distance(current, point) <= (double)reach && Math.Abs(current.Z - point.Z) <= 2.5m;

    private CoordinateRoute? PlanPointGround(HuntWorld frame, HuntRoutePoint point, decimal reach, HuntMonsterObstacles avoid,
        CancellationToken token, bool travel, bool station) =>
        station ? navigation?.PlanArrival(frame.Position, point, RouteArrival.FlightMaster, token, avoid, taxiLeg: true) :
        travel ? navigation?.PlanTravelLeg(frame.Position, point, (double)reach, token, avoid) :
        navigation?.PlanNear(frame.Position, point, (double)reach, token, avoid);

    private bool MonstersBlockGroundRoute(HuntWorld frame, HuntRoutePoint point, decimal reach, HuntMonsterObstacles live,
        CoordinateRoute? rejected, CancellationToken token, bool travel, bool station = false)
    {
        if (live.Circles.Count == 0) return false;
        if (live.BlocksDanger(frame.Position.Point, point)) return true;
        var terrain = WithBlocks(HuntMonsterObstacles.Empty);
        var ground = rejected ?? PlanPointGround(frame, point, reach, terrain, token, travel, station);
        return ground is not null && ground.MapId == frame.Position.MapId && live.Blocks(ground);
    }

    private (HuntRoutePoint Point, DateTimeOffset Until)? _preferredExit;
    private DateTimeOffset _nextReposition;
    private readonly ElitePatrol _combatPatrol = new();
    private HuntMonsters? _lastCombatSurvey;
    private HuntMonsterObstacles? _lastCombatHazards;
    private Guid _lastCombatEnemy;
    private DateTimeOffset _combatSurveyAt;
    private DateTimeOffset _holdExitUntil;

    private HuntMonsterObstacles CombatHazards(HuntWorld frame, HuntMonsters survey, Guid enemy)
    {
        var now = _clock.GetUtcNow();
        if (_lastCombatEnemy == enemy && ReferenceEquals(_lastCombatSurvey, survey) && _lastCombatHazards != null)
        {
            if (now - _combatSurveyAt <= TimeSpan.FromSeconds(2)) return _lastCombatHazards;
            // A held publication must not keep a stale patrol projection alive.
            return HuntMonsterObstacles.From(survey.Units.Where(u => u.Id != enemy).ToArray(),
                frame.PlayerLevel, IsFreeHunt, _combatAvoidance);
        }
        _combatSurveyAt = now;
        // The engaged enemy follows the player. Do not let its own circle close every exit.
        var other = survey.Units.Where(u => u.Id != enemy).ToArray();
        var actual = HuntMonsterObstacles.From(other, frame.PlayerLevel, IsFreeHunt, _combatAvoidance);
        _lastCombatSurvey = survey;
        _lastCombatEnemy = enemy;
        return _lastCombatHazards = _combatPatrol.Observe(frame,other,actual,_combatAvoidance,
            now,includeOrdinary:true);
    }

    private PatrolObservation? _patrolObservation;
    private DateTimeOffset _nextRetreatPreview;
    private DateTimeOffset _nextRouteTrial;
    private bool CanTrialRoute=>routeTrial && previewRetreat && combatReposition && escapeEnabled &&
        collectTargets && settings.Mode==HuntMode.Free && targetClass>0 && learning?.AllowsTrail==true &&
        routeLossModel is {Model:PatrolDecision.RouteLossFamily,Revision:not null};

    private async Task<bool> TryRouteTrialAsync(HuntWorld frame,PatrolObservation observation,CancellationToken token)
    {
        if (!CanTrialRoute || areaRecording?.Invoke()!=true || _clock.GetUtcNow()<_nextRouteTrial ||
            frame.Target.Id!=observation.Enemy || !frame.Target.Defending || frame.Target.BlockedByClaim ||
            frame.Target.MaximumHealth is not >0 || frame.Target.Health<=0 ||
            frame.PlayerInCombat!=true || frame.Life!=HuntLife.Alive || frame.PlayerCastingOrChanneling ||
            _skills.HasPendingAction || frame.OnTaxi==true || _retreat!=null || _recoverAfterRetreat ||
            _clock.GetUtcNow()<_nextRetreat || settingsPending?.Invoke()==true ||
            game.WorldGeneration!=observation.Generation || game.LastWorldVersion!=observation.Decision.World ||
            _clock.GetUtcNow().ToUnixTimeMilliseconds()-observation.Decision.At is <0 or >500 ||
            observation.Decision.EscapePreview is not {Complete:true,ClearSeparation:>0,Pursuers:1}) return false;
        var decision=observation.Decision with {RouteLoss=observation.Decision.ScoreRoute(targetClass,routeLossModel!)};
        var id=Guid.NewGuid();
        var draw=new EscapeTrial(id,CycleDecision.Switch(id),100d*frame.Target.Health/frame.Target.MaximumHealth.Value);
        if (!draw.Valid(decision)) return false;
        _nextRouteTrial=_clock.GetUtcNow().AddSeconds(30);
        _patrolObservation=observation with {Decision=decision with {Trial=draw}};
        return draw.Applied && await TickRetreatAsync(frame,token,_patrolObservation).ConfigureAwait(false);
    }

    private PatrolObservation PreviewRetreat(PatrolObservation observation,HuntWorld frame,HuntMonsters survey,
        HuntMonsterObstacles hazards,CancellationToken token)
    {
        if (!previewRetreat || !escapeEnabled || _clock.GetUtcNow()<_nextRetreatPreview ||
            frame.PlayerInCombat!=true || frame.Life!=HuntLife.Alive || _retreat!=null ||
            settingsPending?.Invoke()==true || survey.Units.Any(u=>u.Position==null || u.Level is not >0 || u.Rank==null))
            return observation;
        var chasing=RetreatPlanner.Pursuers(frame,survey);
        if (!chasing.Contains(observation.Enemy)) return observation;
        var positions=RetreatPlanner.Positions(frame,survey,chasing).Select(x=>x.Point).ToArray();
        if (positions.Length!=chasing.Count) return observation;
        _nextRetreatPreview=_clock.GetUtcNow().AddSeconds(10);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        var timer=System.Diagnostics.Stopwatch.StartNew();
        limit.CancelAfter(50);
        RetreatPlan? plan=null;
        try
        {
            var terrain=WithBlocks(HuntMonsterObstacles.Empty);
            var danger=RetreatPlanner.Hazards(frame,survey,chasing,_monsterAvoidance)
                .Concat(hazards.Circles.Where(c=>c.Predicted)).ToArray();
            var targets=RetreatPlanner.Goals(frame.Position.Point,0);
            var routes=navigation!.PlanLocal(frame.Position,targets,true,limit.Token,terrain);
            limit.Token.ThrowIfCancellationRequested();
            var ranked=RetreatPlanner.Rank(frame.Position,routes,terrain,danger,positions,null,null).ToArray();
            if (routes.Count==targets.Length && game.WorldGeneration==observation.Generation &&
                game.LastWorldVersion==observation.Decision.World && !limit.IsCancellationRequested)
                plan=DescribeRetreat(observation.Decision.World,survey,routes.Count,ranked,chasing.Count,positions.Length);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && limit.IsCancellationRequested) {}
        token.ThrowIfCancellationRequested();
        var elapsed=timer.ElapsedMilliseconds;
        return observation with {Decision=observation.Decision with
            {PreviewMs=elapsed,EscapePreview=elapsed<=50?plan:null}};
    }

    private PatrolObservation? ObservePatrol(HuntWorld frame,HuntMonsters survey,HuntMonsterObstacles hazards)
    {
        var generation=game.WorldGeneration;
        var version=game.LastWorldVersion;
        if (!collectTargets || generation==Guid.Empty || version<=0 || survey.Publication<=version ||
            survey.Incomplete || survey.Contacts.Count!=0 || survey.Units.Count>24 ||
            frame.PlayerHealth is not {Current:>0,Maximum:>0} health || health.Current>health.Maximum ||
            hazards.Patrols.Count==0 || _patrolObservation is {} prior && prior.Generation==generation &&
            prior.Decision.Survey>=survey.Publication) return null;
        var point=frame.Position.Point;
        var approaching=hazards.Patrols.Count(p=>p.Approaches(point) ||
            p.Project().Any(c=>HuntMonsterObstacles.Intersects(point,point,c)));
        if (approaching==0) return null;
        var covered=hazards.CoversDanger(point);
        var decision=new PatrolDecision(version,survey.Publication,_clock.GetUtcNow().ToUnixTimeMilliseconds(),
            frame.Position.MapId,0,100d*health.Current/health.Maximum,approaching,covered,escapeEnabled,
            covered?"pending":"continue",null,null,null);
        return _patrolObservation=new(generation,_engaged,decision);
    }

    private async Task<bool> TryRepositionAsync(HuntWorld frame, CancellationToken token)
    {
        if (navigation == null || !IsFreeHunt || frame.Target.Id != _engaged ||
            !frame.Target.Eligible || frame.PlayerCastingOrChanneling || frame.OnTaxi == true ||
            _maintenanceTrip != null || _recoveryState != null ||
            _clock.GetUtcNow() < _nextReposition) return false;
        _nextReposition = _clock.GetUtcNow() + MovingScanInterval;
        var survey = await game.ReadMonstersInSessionAsync(frame.Session,token).ConfigureAwait(false);
        if (survey?.Session != frame.Session) return false;
        learning?.Survey(frame,survey.Units);
        if (survey.Units.Any(u => u.Id != _engaged && frame.IsDefenseTarget(u))) return false;
        var hazards = CombatHazards(frame,survey,_engaged);
        var patrol=ObservePatrol(frame,survey,hazards);
        if (patrol!=null) patrol=_patrolObservation=PreviewRetreat(patrol,frame,survey,hazards,token);
        if (!hazards.CoversDanger(frame.Position.Point))
            return patrol!=null && await TryRouteTrialAsync(frame,patrol,token).ConfigureAwait(false);
        if (_skills.HasPendingAction)
        {
            var combat = await game.ReadAsync(token).ConfigureAwait(false);
            if (combat.Session != frame.Session || combat.Target != _engaged) return true;
            await _skills.TickAsync(combat, token, allowedSpells: NoSpells, allowPriority: false).ConfigureAwait(false);
            // A pending acknowledgement prevents a new cast, but is not an active cast.
            if (combat.CastingSpell != 0 || combat.ChannelSpell != 0) return true;
        }
        return await TryLeaveDangerCircleAsync(frame,hazards,token,_engaged,patrol).ConfigureAwait(false);
    }

    // A rejected arc only disables rolling starts. The selected route and its
    // normal safety checks still apply after stationary alignment.
    private sealed class EscapeArc
    {
        private HuntMonsterCircle[]? _circles;

        internal void Observe(HuntMonsters survey, IEnumerable<HuntMonsterCircle> hazards,
            IEnumerable<HuntRoutePoint> pursuers)
        {
            _circles = survey.Incomplete || survey.Contacts.Count != 0 ||
                survey.Units.Any(u => u.Position == null)
                ? null : [.. hazards, .. pursuers.Select(p => new HuntMonsterCircle(p, 4, 3, false))];
        }

        internal bool Clear(HuntRoutePoint from, HuntRoutePoint to) =>
            _circles != null && !_circles.Any(c => HuntMonsterObstacles.Intersects(from, to, c));
    }

    private async Task<bool> TryLeaveDangerCircleAsync(HuntWorld frame, HuntMonsterObstacles obstacles,
        CancellationToken token, Guid following = default,PatrolObservation? patrol=null)
    {
        var preferred = _preferredExit is { } prior && prior.Until > _clock.GetUtcNow() ? prior.Point : (HuntRoutePoint?)null;
        _preferredExit = null;
        if (!ShouldAvoidMonsters(frame) || !obstacles.CoversDanger(frame.Position.Point)) return false;
        var inCombat = following != Guid.Empty || frame.PlayerInCombat == true || _engaged != Guid.Empty;
        if (following == Guid.Empty && (_engaged != Guid.Empty || _nominated != Guid.Empty))
            ResetEngagement();
        if (navigation is null) return true;
        var planning = WithBlocks(obstacles);
        var exit = new DangerExit(frame.Position.Point, planning);
        var routes = navigation.PlanLocal(frame.Position, exit.Destinations, true, token, exit.Limits(planning));
        var options = new List<(CoordinateRoute Route, ExitOption Option)>();
        var choice=exit.Choose(frame.Position.MapId,routes,planning,preferred,options);
        if (patrol!=null && patrol.Generation==game.WorldGeneration)
        {
            _patrolObservation=patrol with {Decision=patrol.Decision with
            {
                Decision=choice==null?"blocked":"route",Planned=routes.Count,Viable=options.Count,
                SafeRoutes=options.Count(o=>o.Option.Along==0 && o.Option.AtExit==0)
            }};
        }
        if (choice is {} route)
        {
            var best = options.OrderBy(x => x.Option.Along).ThenBy(x => x.Option.AtExit)
                .ThenBy(x => x.Option.Cost).Take(6).ToArray();
            var candidates = best.Select(x => x.Option).ToArray();
            var suggestion = exitModel?.Suggest(candidates,inCombat) ?? 0;
            var selected = applyExitModel ? suggestion : 0;
            if (selected != 0) route = best[selected].Route;
            var end = route.Waypoints[^1];
            var risk = DangerExit.Risk(route.Start, route.Waypoints, 0, planning);
            var current = await game.ReadSafetyWorldAsync(token).ConfigureAwait(false);
            if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
                PathRecordingBuffer.Distance(current.Position.Point, route.Start) > .6) return true;
            var progress = new HuntRouteProgress();
            var arc = new EscapeArc();
            var request = progress.Track(route.ToWalkRequest(settings.NavigationReach) with
            {
                EscapeTurn = true, EscapeArcClear = route.AtFootOfSlope ? null : arc.Clear
            });
            var nextScan = DateTimeOffset.MinValue;
            string? stopReason = null;
            bool StopExit(string reason)
            {
                stopReason = reason;
                return false;
            }
            async Task<bool> ContinueExit(HuntWorld next, CancellationToken cancellation)
            {
                if (next.Session != frame.Session || next.Life != HuntLife.Alive) return StopExit("session_or_life");
                if (following != Guid.Empty && (next.Target.Id != following || next.Target.Health <= 0 ||
                    !next.Target.Eligible || next.Target.BlockedByClaim || !next.Target.Defending ||
                    next.PlayerCastingOrChanneling || next.OnTaxi == true))
                    return StopExit("target_changed");
                if (_clock.GetUtcNow() < nextScan) return true;
                nextScan = _clock.GetUtcNow() + MovingScanInterval;
                var survey = await ReadNearbySnapshotAsync(next, cancellation).ConfigureAwait(false);
                if (survey?.Session != frame.Session) return StopExit("session_or_life");
                if (following != Guid.Empty && survey.Units.Any(u => u.Id != following && next.IsDefenseTarget(u)))
                    return StopExit("defense");
                var observed = following == Guid.Empty ? MonsterObstacles(next, survey.Units) :
                    CombatHazards(next,survey,following);
                var defending = survey.Units.Where(next.IsDefenseTarget).Select(u => u.Position!.Value);
                if (next.Target is { Defending: true, Position: { } enemy }) defending = defending.Append(enemy);
                arc.Observe(survey, observed.Circles.Concat(observed.ExitRisks), defending);
                if (!DangerExit.SafeEnd(end, observed)) return StopExit("exit_buffer");
                if (progress.Blocks(next, exit.Limits(observed))) return StopExit("route_blocked");
                var remaining = progress.ExitRisk(next, observed);
                if (remaining.CompareTo(risk) > 0) return StopExit("ordinary_risk");
                risk = remaining;
                return true;
            }
            HuntMove? moved = null;
            _exitSession = current.Session;
            _exitDecision = new(Guid.NewGuid(),inCombat,routes.Count,options.Count,candidates,"moving",null)
                { Selected=selected, Suggested=suggestion, Model=exitModel?.Revision };
            if (await ContinueExit(current, token).ConfigureAwait(false))
            {
                _leavingDanger = true;
                try { moved = await MoveAsync(current, request, ContinueExit, token, recoveryStep: true).ConfigureAwait(false); }
                finally { _leavingDanger = false; }
            }
            _exitDecision = _exitDecision with { Result = moved?.ToString() ?? "before_move", Reason = stopReason };
            logger.Info("hunt.navigation.danger_exit", new Dictionary<string, object?>
            {
                ["mapId"] = route.MapId, ["startX"] = route.Start.X, ["startY"] = route.Start.Y,
                ["targetX"] = end.X, ["targetY"] = end.Y, ["length"] = route.Length,
                ["model"] = exitModel?.Revision, ["suggestedIndex"] = suggestion, ["selectedIndex"] = selected,
                ["combatTransfer"] = inCombat, ["viable"] = options.Count,
                ["dangerCount"] = obstacles.Circles.Count(c => c.IsDanger),
                ["patrolCount"] = obstacles.Patrols.Count, ["footOfSlope"] = route.AtFootOfSlope,
                ["alongRisk"] = risk.Along, ["exitRisk"] = risk.AtExit, ["priorExit"] = preferred.HasValue,
                ["result"] = moved?.ToString() ?? "before_move", ["reason"] = stopReason
            });
            if (moved == HuntMove.Interrupted && stopReason is null) _preferredExit = (end, _clock.GetUtcNow().AddSeconds(3));
            if (following != Guid.Empty)
            {
                if (moved is HuntMove.Arrived or HuntMove.Interrupted)
                    _holdExitUntil = _clock.GetUtcNow().AddSeconds(3);
                return true;
            }
            if (moved != HuntMove.Blocked) return true;
            frame = await game.ReadSafetyWorldAsync(token).ConfigureAwait(false);
            if (frame.Session != current.Session || frame.Life != HuntLife.Alive ||
                await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false) is not { } latest ||
                !latest.CoversDanger(frame.Position.Point)) return true;
        }
        if (following != Guid.Empty) return false;
        _leavingDanger = true;
        try
        {
            await TryRecoverNavigationAsync(frame, goal: null,
                (next, _) => Task.FromResult(next.Session == frame.Session && next.Life == HuntLife.Alive), token)
                .ConfigureAwait(false);
        }
        finally { _leavingDanger = false; }
        return true;
    }

    private async Task<HuntWorld?> ReadLockedApproachWorldAsync(HuntWorld expected, CancellationToken token)
    {
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        return current.Session == expected.Session && current.Life == HuntLife.Alive && current.Target.Id == expected.Target.Id &&
            (_engagedDefense || !OutsideArea(current)) && current.Target is { Eligible: true, Health: > 0, Position: not null } ? current : null;
    }

    // Look ahead for one input cycle only. Never extrapolate the stop point or attack range.
    internal static HuntRoutePoint? PursuitLead(HuntRoutePoint from, HuntRoutePoint previous,
        HuntRoutePoint target, double elapsed)
    {
        if (elapsed is < .05 or > .8 || !double.IsFinite(elapsed) ||
            Math.Abs(target.Z - previous.Z) > 1 || RouteFollower.Distance(from, target) < 6) return null;
        var step = RouteFollower.Distance(previous, target);
        if (step < .5 || step > elapsed * 12) return null;
        var factor = (decimal)Math.Min(.12 / elapsed, .8 / step);
        return target with { X = target.X + factor * (target.X - previous.X),
            Y = target.Y + factor * (target.Y - previous.Y) };
    }

    private async Task<HuntMove?> MoveStraightToLockedTargetAsync(HuntWorld frame,
        Func<HuntWorld, CancellationToken, Task<bool>> keepApproaching, CancellationToken token, bool requireDirectPath = false,
        bool predictHeading = false)
    {
        var current = await ReadLockedApproachWorldAsync(frame, token).ConfigureAwait(false);
        if (current?.Target.Position is not { } aim) return null;
        if (!requireDirectPath && !await keepApproaching(current, token).ConfigureAwait(false)) return null;
        if (_lastAttackSight == AttackSight.Blocked) requireDirectPath = true;

        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(current, token).ConfigureAwait(false);
        if (monsterObstacles is null || monsterObstacles.Blocks(current.Position.Point, aim)) return null;
        if (StraightShot && !game.IsDirectMovementClear(current.Position, aim)) return null;
        var trace = settings.SmoothNavigation && predictHeading ? navigation?.OpenPursuitTrace(current.Position, aim, token) : null;
        if (requireDirectPath && (monsterObstacles.CoversDanger(current.Position.Point) ||
            trace is null && FreeNavigation.FindDirect(current.Position, [aim], token) < 0)) return null;

        SetState(HuntState.Approach);
        bool Direct(RoutePosition from, HuntRoutePoint to, CancellationToken cancellation) =>
            trace is null ? FreeNavigation.FindDirect(from, [to], cancellation) >= 0 :
            trace(from.Point, to) is { } hit && Math.Abs(hit.End.Z - to.Z) <= 1;
        var predict = trace is not null;
        var sampled = current.Position.CapturedAt;
        HuntRoutePoint? heading = null;
        var request = ChasePoint(current, aim, .85m) with
        {
            PreciseNavigation = true,
            MovingTarget = () => aim,
            PursuitHeading = predict ? time => time >= sampled && time - sampled <= TimeSpan.FromMilliseconds(180) ? heading : null : null
        };
        var guard = GuardMovementAgainstMonsterGroups(current, ContinueAsync, (next, observed) =>
        {
            monsterObstacles = observed;
            if (heading is { } projected && observed.Blocks(next.Position.Point, projected)) heading = null;
            if (!observed.Blocks(next.Position.Point, aim)) return true;
            LogBlocked(next, "monster_obstacle");
            return false;
        });
        return await MoveAsync(current, request, guard, token).ConfigureAwait(false);

        async Task<bool> ContinueAsync(HuntWorld next, CancellationToken cancellation)
        {
            if (next.Target.Position is not { } position) return false;
            var drift = PathRecordingBuffer.Distance(aim, position);
            if (!await keepApproaching(next, cancellation).ConfigureAwait(false)) return false;
            if (!requireDirectPath && _lastAttackSight == AttackSight.Blocked)
            {
                requireDirectPath = true;
                if (!Direct(next.Position, position, cancellation)) return false;
            }
            if (drift < .5) return true;

            var blocked = monsterObstacles.Blocks(next.Position.Point, position) ? "monster_obstacle" :
                !game.IsDirectMovementClear(next.Position, position) ? "map_obstacle" :
                (requireDirectPath || predict) && !Direct(next.Position, position, cancellation)
                    ? "direct_path_unavailable" : null;
            if (blocked is not null)
            {
                LogBlocked(next, blocked);
                return false;
            }
            if (predict)
            {
                var elapsed = (next.Position.CapturedAt - sampled).TotalSeconds;
                sampled = next.Position.CapturedAt;
                heading = null;
                if (PursuitLead(next.Position.Point, aim, position, elapsed) is { } lead &&
                    (_engagedDefense || InsideHuntArea(next, lead)) &&
                    !monsterObstacles.Blocks(next.Position.Point, lead) && game.IsDirectMovementClear(next.Position, lead) &&
                    Direct(next.Position, lead, cancellation))
                    heading = lead;
            }
            aim = position;
            return true;
        }

        void LogBlocked(HuntWorld next, string reason) =>
            logger.Info("hunt.combat.direct_blocked", new Dictionary<string, object?>
            {
                ["targetId"] = next.Target.Id, ["distance"] = next.TargetDistance, ["reason"] = reason
            });
    }

    private async Task<HuntMove> TryRecoverNavigationAsync(HuntWorld frame, HuntRoutePoint? goal,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token, HuntRoutePoint? blockedWaypoint = null,
        bool ignoreDanger = false, bool recoverStart = false)
    {
        if (navigation is null || _clock.GetUtcNow() < _nextNavigationRecovery) return HuntMove.Blocked;
        _nextNavigationRecovery = _clock.GetUtcNow() + ExplorationRetry;
        var dangerRecovery = _leavingDanger;
        Task<HuntWorld> ReadStepAsync() => dangerRecovery
            ? game.ReadSafetyWorldAsync(token) : game.ReadWorldAsync(token);
        var origin = await ReadStepAsync().ConfigureAwait(false);
        if (origin.Session != frame.Session || origin.Life != frame.Life) return HuntMove.Interrupted;
        var returning = _maintenanceTrip?.Phase == MaintenancePhase.Return && ignoreDanger;
        var monsterObstacles = returning ? HuntMonsterObstacles.Empty :
            await ReadMovementMonsterObstaclesAsync(origin, token, ignoreDanger).ConfigureAwait(false);
        if (monsterObstacles is null) return HuntMove.Interrupted;
        var heading = _blockedHeading;
        _blockedHeading = null;
        var dynamicOnly = goal is null || origin.PlayerCastingOrChanneling || origin.Target.Defending ||
            _engagedDefense || _nominatedDefense ||
            heading is { } next && monsterObstacles.Blocks(origin.Position.Point, next);
        var recoveryDirection = goal;
        var preferLeft = false;
        if (goal is not null && _blocks.CoolingDown(origin.Position.Point, _clock.GetUtcNow())) return HuntMove.Blocked;
        if (!dynamicOnly && goal is { } destination && heading is { } toward)
        {
            var attempt = _blocks.Record(origin.Position.Point, destination, toward, _clock.GetUtcNow());
            logger.Warn("hunt.navigation.block_memory", new Dictionary<string, object?>
            {
                ["mapId"] = origin.Position.MapId, ["state"] = State.ToString(), ["attempt"] = attempt,
                ["x"] = origin.Position.Point.X, ["y"] = origin.Position.Point.Y, ["z"] = origin.Position.Point.Z,
                ["avoid"] = attempt >= HuntBlockMemory.Limit
            });
            if (attempt > HuntBlockMemory.Limit) return HuntMove.Blocked;
            var direction = attempt;
            if (attempt == 2 && _blocks.PreviousSideWasRight(origin.Position.Point, destination) is { } movedRight)
            {
                preferLeft = movedRight;
                direction = movedRight ? 1 : 2;
            }
            recoveryDirection = HuntBlockMemory.EscapeDirection(origin.Position.Point, toward, direction);
            if (attempt == HuntBlockMemory.Limit)
            {
                blockedWaypoint = null;
                // Enforce the new exclusion on this recovery step too, not just the next full route.
                monsterObstacles = WithBlocks(monsterObstacles);
            }
        }
        var tried = dynamicOnly || heading is null && monsterObstacles.Circles.Count > 0
            ? new Queue<HuntRoutePoint>() : _recentRecoverySteps;
        var sideStep = blockedWaypoint is { } blocked
            ? navigation.PlanBlockedSideStep(origin.Position, blocked, token, monsterObstacles, preferLeft) : null;
        if (sideStep is { Waypoints.Count: 1 } && tried.Any(p =>
                PathRecordingBuffer.Distance(p, sideStep.Waypoints[0]) < .5)) sideStep = null;
        var startStep = recoverStart ? navigation.PlanStartRecovery(origin.Position, tried, token, monsterObstacles) : null;
        var route = sideStep ?? startStep ?? navigation.PlanRecovery(origin.Position, recoveryDirection, tried, token, monsterObstacles);
        if (route is null || route.MapId != origin.Position.MapId || route.Waypoints.Count != 1 || monsterObstacles.Blocks(route))
        {
            if (tried.Count > 0) tried.Dequeue();
            return HuntMove.Blocked;
        }

        var current = await ReadStepAsync().ConfigureAwait(false);
        if (current.Session != origin.Session || current.Life != origin.Life ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > .6) return HuntMove.Interrupted;
        var anchor = route.Waypoints[0];
        tried.Enqueue(current.Position.Point);
        tried.Enqueue(anchor);
        while (tried.Count > 12) tried.Dequeue();
        var guard = returning ? keepMoving : GuardMovementAgainstMonsterGroups(current, keepMoving,
            (next, observed) => !observed.Blocks(next.Position.Point, anchor), ignoreDanger: ignoreDanger);
        var request = route.ToWalkRequest() with { DangerRecovery = dangerRecovery };
        var preciseStep = sideStep is not null || startStep is not null;
        if (preciseStep) request = request with { ReachDistance = .30m };
        var moved = await MoveAsync(current, request, guard, token, recoveryStep: true).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;

        var after = await ReadStepAsync().ConfigureAwait(false);
        if (after.Session != current.Session || after.Life != current.Life) return HuntMove.Interrupted;
        var distance = PathRecordingBuffer.Distance(current.Position.Point, after.Position.Point);
        if (!dynamicOnly && goal is { } original && heading is { } obstruction)
            _blocks.ObserveSide(current.Position.Point, original, obstruction, after.Position.Point);
        logger.Info("hunt.navigation.recovery_step", new Dictionary<string, object?>
        {
            ["mapId"] = current.Position.MapId, ["state"] = State.ToString(), ["distance"] = distance,
            ["sideStep"] = sideStep is not null, ["startProjection"] = startStep is not null,
            ["preferLeft"] = preferLeft, ["deltaX"] = after.Position.Point.X - current.Position.Point.X,
            ["deltaY"] = after.Position.Point.Y - current.Position.Point.Y
        });
        // The caller still needs to replan toward its original destination.
        return distance >= (preciseStep ? .3 : 1) ? HuntMove.Interrupted : HuntMove.Blocked;
    }

    private bool AvoidMonstersDuringMovement(HuntWorld frame, bool ignoreDanger) =>
        frame.Life == HuntLife.Alive && !_nominatedDefense && !_engagedDefense && (!ignoreDanger || IsFreeHunt) &&
        (_engaged == Guid.Empty || ShouldAvoidMonsters(frame));

    private readonly ElitePatrol _patrol = new();

    private HuntMonsterObstacles MonsterObstacles(HuntWorld frame, IReadOnlyList<NearbyMonster> units, bool includeDanger = true)
    {
        var avoidance = InAvoidanceCombat(frame) ||
            (_combatAvoidance != _monsterAvoidance && units.Any(unit => frame.IsDefenseTarget(unit)))
            ? _combatAvoidance : _monsterAvoidance;
        var actual = HuntMonsterObstacles.From(units, frame.PlayerLevel, includeAggressiveGroups: IsFreeHunt,
            settings: avoidance, includeDanger: includeDanger);
        return includeDanger ? _patrol.Observe(frame, units, actual, avoidance, _clock.GetUtcNow()) : actual;
    }

    private async Task<HuntMonsterObstacles?> ReadMovementMonsterObstaclesAsync(HuntWorld frame, CancellationToken token,
        bool ignoreDanger = false)
    {
        if (!AvoidMonstersDuringMovement(frame, ignoreDanger)) return HuntMonsterObstacles.Empty;
        var survey = await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
        if (survey?.Session != frame.Session) return null;
        var obstacles = MonsterObstacles(frame, survey.Units, includeDanger: !ignoreDanger);
        return ignoreDanger || OpeningStillSafe(frame, survey.Units, obstacles, approaching: true) ? obstacles : null;
    }

    private Func<HuntWorld, CancellationToken, Task<bool>> GuardMovementAgainstMonsterGroups(HuntWorld frame,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, Func<HuntWorld, HuntMonsterObstacles, bool> routeClear,
        long? observedAt = null, bool ignoreDanger = false)
    {
        if (!AvoidMonstersDuringMovement(frame, ignoreDanger)) return keepMoving;
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        if (observedAt is { } stamp) nextScan -= _clock.GetElapsedTime(stamp);
        return async (next, token) =>
        {
            var now = _clock.GetUtcNow();
            if (game is ITravelSurveySource source && !ignoreDanger &&
                State is HuntState.TravelToStart or HuntState.Explore or HuntState.ReturnHome)
            {
                var (pending, survey) = await source.PollTravelSurveyAsync(next, token).ConfigureAwait(false);
                if (!pending)
                {
                    if (survey?.Session != next.Session) return false;
                    var obstacles = MonsterObstacles(next, survey.Units);
                    if (!OpeningStillSafe(next, survey.Units, obstacles, approaching: true) ||
                        !routeClear(next, obstacles)) return false;
                }
            }
            else if (now >= nextScan)
            {
                nextScan = now + MovingScanInterval;
                var obstacles = await ReadMovementMonsterObstaclesAsync(next, token, ignoreDanger).ConfigureAwait(false);
                if (obstacles is null || !routeClear(next, obstacles)) return false;
            }
            return await keepMoving(next, token).ConfigureAwait(false);
        };
    }

    internal sealed class HuntRouteProgress(Func<HuntMonsterObstacles, HuntMonsterObstacles>? includeBlocks = null)
    {
        private HuntMonsterObstacles? _current;
        private MovingHazards? _motion;
        private HuntMonsterObstacles? _preview;
        private long _scans;
        private SmoothDetour.Immediate? _avoidance;
        private IReadOnlyList<HuntRoutePoint> _points = [];
        private int _nextPoint;

        internal bool PassedFirstWaypoint => _nextPoint > 0;
        internal int NextPoint => _nextPoint;
        internal IReadOnlyList<HuntRoutePoint> Points => _points;

        internal (int Along, int AtExit) ExitRisk(HuntWorld frame, HuntMonsterObstacles obstacles) =>
            DangerExit.Risk(frame.Position.Point, _points, _nextPoint, obstacles);

        internal RouteExecutionRequest Track(RouteExecutionRequest request)
        {
            _avoidance=null;
            _motion=null;
            _current=_preview=null;
            SetWaypoint(request.Route.Points, 0);
            if (includeBlocks is not null && request.SmoothGround is { } ground &&
                request.RefreshRoute is null && request.MovementObstacles is null)
            {
                _current = ground.Obstacles;
                request = request with { MovementObstacles = () => _current };
                if (!request.SmoothPursuit && ground.AllowReplan && request.Route.Points.Count > 0 && request is { ChaseStartAngle: null, MovingTarget: null, FromStart: true,
                    PreciseNavigation: true, Route.Loop: false, JumpWaypoints.Count: 0 })
                {
                    _motion = new(request.Route.Points[^1]);
                    _avoidance = new(ground, request.MovementObstacles, _motion);
                    request = request with
                    {
                        TakeAvoidance = _avoidance.Take, PlanningObstacles = () => _preview ?? _current,
                        ObstacleScan = () => _scans
                    };
                }
            }
            return request with { WaypointChanged = SetWaypoint };
        }

        internal void SeedFlightLimits(HuntMonsterCircle[] hazards)
        {
            if(_current!=null && hazards.Length>0) _current=_current.WithForecasts([..hazards]);
        }

        internal bool Blocks(HuntWorld frame, HuntMonsterObstacles obstacles)
        {
            // Give background A* time to resolve distant conflicts. The short-range
            // guard remains authoritative when the next steps are no longer clear.
            if (_avoidance is not null) return BlocksWithin(frame, obstacles, MaintenanceMonsterLookAhead);
            if (_current is not null) _current = includeBlocks!(obstacles);
            return obstacles.Blocks(frame.Position.Point, _points, _nextPoint);
        }

        internal bool BlocksWithin(HuntWorld frame, HuntMonsterObstacles obstacles, double distance)
        {
            _scans++;
            _avoidance?.Invalidate();
            var closing = false;
            if (_motion is not null) obstacles = _motion.Observe(frame, obstacles, out closing);
            if (_current is not null) _current = includeBlocks!(obstacles);
            if (_motion is not null) _preview = _motion.ForPlanning(_current!);
            if (_avoidance is { Retreating: true })
                return !_avoidance.ContinueRetreat(frame.Position, closing);
            if (obstacles.Circles.Count == 0) return false;
            var start = frame.Position.Point;
            for (var index = _nextPoint; index < _points.Count && distance > 0; index++)
            {
                var end = _points[index];
                var length = RouteFollower.Distance(start, end);
                if (length <= 0) continue;
                if (length > distance)
                {
                    var fraction = (decimal)(distance / length);
                    end = new(start.X + (end.X - start.X) * fraction,
                        start.Y + (end.Y - start.Y) * fraction, start.Z + (end.Z - start.Z) * fraction);
                }
                var intercept = index == _nextPoint && _motion?.Intercepts(start, end) == true;
                if (intercept || obstacles.Blocks(start, end))
                {
                    if ((intercept || closing) && _avoidance!.TryRetreat(frame.Position, _points, _nextPoint)) return false;
                    if (_avoidance is null) return true;
                    if (_avoidance.TryPlan(frame.Position, _points, _nextPoint)) return false;
                    return obstacles.Patrols.Count == 0 || !_avoidance.TryRetreat(frame.Position, _points, _nextPoint);
                }
                distance -= length;
                start = end;
            }
            return false;
        }

        internal double DistanceRemaining(HuntRoutePoint start, bool fromCurrent = false)
        {
            var previous = fromCurrent || _nextPoint == 0 ? start : _points[_nextPoint - 1];
            var remaining = 0d;
            for (var index = _nextPoint; index < _points.Count; index++)
            {
                var next = _points[index];
                remaining += RouteFollower.Distance(previous, next);
                previous = next;
            }
            return remaining;
        }

        private void SetWaypoint(IReadOnlyList<HuntRoutePoint> points, int nextPoint)
        {
            _points = points;
            _nextPoint = nextPoint;
        }
    }
}
