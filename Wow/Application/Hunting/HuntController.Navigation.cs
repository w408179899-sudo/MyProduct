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
        bool recoverStationApproach = false)
    {
        if (navigation is null) return HuntMove.Blocked;
        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(frame, token, ignoreDanger).ConfigureAwait(false);
        if (monsterObstacles is null) return HuntMove.Interrupted;
        var liveObstacles = monsterObstacles;
        monsterObstacles = WithBlocks(monsterObstacles);
        var observedAt = _clock.GetTimestamp();
        var route = PlanPointGround(frame, point, reach, monsterObstacles, token, useStairNavigation, recoverStationApproach);
        if (route is null || route.MapId != frame.Position.MapId || monsterObstacles.Blocks(route))
            return MonstersBlockGroundRoute(frame, point, reach, liveObstacles, route, token, useStairNavigation, recoverStationApproach)
                ? HuntMove.Interrupted : HuntMove.Blocked;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > 1.5) return HuntMove.Interrupted;
        if (route.Waypoints.Count == 0)
        {
            observeArrival?.Invoke(current);
            if (!IsAtNavigationPoint(current.Position.Point, point, reach)) return HuntMove.Blocked;
            _blocks.Arrived(point);
            return HuntMove.Arrived;
        }

        if (CreatePointWalk(route, point, reach, preciseEnd, navigationReach) is not { } request) return HuntMove.Blocked;
        LogPlannedPoint(route);
        // Combat revalidates the target at every step. Never start an independent retreat
        // toward a stale position while the combat controller owns the approach.
        if (State == HuntState.Approach && settings.SmoothNavigation && request.SmoothGround is not null)
            request = request with { SmoothPursuit = true };
        var progress = new HuntRouteProgress(WithBlocks);
        var guard = GuardMovementAgainstMonsterGroups(current, keepMoving,
            (next, observed) => !progress.Blocks(next, observed), observedAt, ignoreDanger);
        var moved = await MoveAsync(current, progress.Track(request), guard, token).ConfigureAwait(false);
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

    private async Task<bool> TryLeaveDangerCircleAsync(HuntWorld frame, HuntMonsterObstacles obstacles, CancellationToken token)
    {
        var preferred = _preferredExit is { } prior && prior.Until > _clock.GetUtcNow() ? prior.Point : (HuntRoutePoint?)null;
        _preferredExit = null;
        if (!obstacles.CoversDanger(frame.Position.Point)) return false;
        if (navigation is null) return true;
        var planning = WithBlocks(obstacles);
        var exit = new DangerExit(frame.Position.Point, planning);
        var routes = navigation.PlanLocal(frame.Position, exit.Destinations, true, token, exit.Limits(planning));
        if (exit.Choose(frame.Position.MapId, routes, planning, preferred) is { } route)
        {
            var end = route.Waypoints[^1];
            var risk = DangerExit.Risk(route.Start, route.Waypoints, 0, planning);
            var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
                PathRecordingBuffer.Distance(current.Position.Point, route.Start) > .6) return true;
            var progress = new HuntRouteProgress();
            var request = progress.Track(route.ToWalkRequest(settings.NavigationReach));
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
                if (next.Target is { Defending: true, Eligible: true, Health: > 0 }) return StopExit("defense");
                if (_clock.GetUtcNow() < nextScan) return true;
                nextScan = _clock.GetUtcNow() + MovingScanInterval;
                var survey = await ReadNearbySnapshotAsync(next, cancellation).ConfigureAwait(false);
                if (survey?.Session != frame.Session) return StopExit("session_or_life");
                if (HasPriorityCombatTarget(next, survey.Units)) return StopExit("defense");
                var observed = MonsterObstacles(next, survey.Units);
                if (!DangerExit.SafeEnd(end, observed)) return StopExit("exit_buffer");
                if (progress.Blocks(next, exit.Limits(observed))) return StopExit("route_blocked");
                var remaining = progress.ExitRisk(next, observed);
                if (remaining.CompareTo(risk) > 0) return StopExit("ordinary_risk");
                risk = remaining;
                return true;
            }
            var moved = await ContinueExit(current, token).ConfigureAwait(false)
                ? await MoveAsync(current, request, ContinueExit, token, recoveryStep: true).ConfigureAwait(false)
                : (HuntMove?)null;
            logger.Info("hunt.navigation.danger_exit", new Dictionary<string, object?>
            {
                ["mapId"] = route.MapId, ["startX"] = route.Start.X, ["startY"] = route.Start.Y,
                ["targetX"] = end.X, ["targetY"] = end.Y, ["length"] = route.Length,
                ["dangerCount"] = obstacles.Circles.Count(c => c.IsDanger),
                ["patrolCount"] = obstacles.Patrols.Count, ["footOfSlope"] = route.AtFootOfSlope,
                ["alongRisk"] = risk.Along, ["exitRisk"] = risk.AtExit, ["priorExit"] = preferred.HasValue,
                ["result"] = moved?.ToString() ?? "before_move", ["reason"] = stopReason
            });
            if (moved == HuntMove.Interrupted && stopReason is null) _preferredExit = (end, _clock.GetUtcNow().AddSeconds(3));
            if (moved != HuntMove.Blocked) return true;
            frame = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (frame.Session != current.Session || frame.Life != HuntLife.Alive ||
                await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false) is not { } latest ||
                !latest.CoversDanger(frame.Position.Point)) return true;
        }
        await TryRecoverNavigationAsync(frame, goal: null, DefenseMovementGuard(), token).ConfigureAwait(false);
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
        bool trackTarget = false)
    {
        var current = await ReadLockedApproachWorldAsync(frame, token).ConfigureAwait(false);
        if (current?.Target.Position is not { } aim) return null;
        if (!requireDirectPath && !await keepApproaching(current, token).ConfigureAwait(false)) return null;
        if (_lastAttackSight == AttackSight.Blocked) requireDirectPath = true;

        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(current, token).ConfigureAwait(false);
        if (monsterObstacles is null || monsterObstacles.Blocks(current.Position.Point, aim)) return null;
        if (StraightShot && !game.IsDirectMovementClear(current.Position, aim)) return null;
        var trace = settings.SmoothNavigation && trackTarget ? navigation?.OpenPursuitTrace(current.Position, aim, token) : null;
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
            MovingTarget = trackTarget ? () => aim : null,
            PursuitHeading = predict ? time => time >= sampled && time - sampled <= TimeSpan.FromMilliseconds(180) ? heading : null : null
        };
        var guard = GuardMovementAgainstMonsterGroups(current, ContinueAsync, (next, observed) =>
        {
            monsterObstacles = observed;
            if (heading is { } projected && observed.Blocks(next.Position.Point, projected)) heading = null;
            if (!observed.Blocks(next.Position.Point, aim)) return true;
            if (trackTarget) LogBlocked(next, "monster_obstacle");
            return false;
        });
        return await MoveAsync(current, request, guard, token).ConfigureAwait(false);

        async Task<bool> ContinueAsync(HuntWorld next, CancellationToken cancellation)
        {
            if (next.Target.Position is not { } position) return false;
            var drift = PathRecordingBuffer.Distance(aim, position);
            if (!trackTarget && drift >= TargetDriftLimit) return false;
            if (!await keepApproaching(next, cancellation).ConfigureAwait(false)) return false;
            if (!requireDirectPath && _lastAttackSight == AttackSight.Blocked)
            {
                requireDirectPath = true;
                if (!Direct(next.Position, position, cancellation)) return false;
            }
            if (!trackTarget || drift < .5) return true;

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
        var origin = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (origin.Session != frame.Session || origin.Life != frame.Life) return HuntMove.Interrupted;
        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(origin, token, ignoreDanger).ConfigureAwait(false);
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

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != origin.Session || current.Life != origin.Life ||
            PathRecordingBuffer.Distance(current.Position.Point, route.Start) > .6) return HuntMove.Interrupted;
        var anchor = route.Waypoints[0];
        tried.Enqueue(current.Position.Point);
        tried.Enqueue(anchor);
        while (tried.Count > 12) tried.Dequeue();
        var guard = GuardMovementAgainstMonsterGroups(current, keepMoving,
            (next, observed) => !observed.Blocks(next.Position.Point, anchor), ignoreDanger: ignoreDanger);
        var request = route.ToWalkRequest();
        var preciseStep = sideStep is not null || startStep is not null;
        if (preciseStep) request = request with { ReachDistance = .30m };
        var moved = await MoveAsync(current, request, guard, token, recoveryStep: true).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return moved;

        var after = await game.ReadWorldAsync(token).ConfigureAwait(false);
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
        frame.Life == HuntLife.Alive && !_nominatedDefense && !_engagedDefense && (!ignoreDanger || IsFreeHunt);

    private readonly ElitePatrol _patrol = new();

    private HuntMonsterObstacles MonsterObstacles(HuntWorld frame, IReadOnlyList<NearbyMonster> units, bool includeDanger = true)
    {
        var actual = HuntMonsterObstacles.From(units, frame.PlayerLevel, includeAggressiveGroups: IsFreeHunt,
            settings: _monsterAvoidance, includeDanger: includeDanger);
        return includeDanger ? _patrol.Observe(frame, units, actual, _monsterAvoidance, _clock.GetUtcNow()) : actual;
    }

    private async Task<HuntMonsterObstacles?> ReadMovementMonsterObstaclesAsync(HuntWorld frame, CancellationToken token,
        bool ignoreDanger = false)
    {
        if (!AvoidMonstersDuringMovement(frame, ignoreDanger)) return HuntMonsterObstacles.Empty;
        var survey = await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
        return survey?.Session == frame.Session ? MonsterObstacles(frame, survey.Units, includeDanger: !ignoreDanger) : null;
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
            if (now >= nextScan)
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
