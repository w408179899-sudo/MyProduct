using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private const int DangerousMonsterLevelDifference = 3;
    private const double DangerousMonsterRadius = 30;
    private static readonly TimeSpan ExplorationRetry = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FreeSelectionTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FreeApproachProgressTimeout = TimeSpan.FromSeconds(15);
    private static readonly (int X, int Y)[] ExplorationDirections =
        [(1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1)];
    private const int ExplorationCellSize = 24;
    private const int RecentExplorationLimit = 48;
    private const int ApproachBatchSize = 4;
    private const int DefenseSelectAttemptLimit = 3;
    private const double FreeTabRangeBuffer = 5;
    private const int BufferedEmptyLockLimit = 2;
    private const double TargetDriftLimit = 3;
    private const double ApproachRouteDriftLimit = 20;
    private const decimal FreeCenterReach = 2.25m;
    // Includes the navmesh endpoint projection and the close-enough empty-route tolerance.
    private const double RouteEndpointAllowance = 5;
    private readonly Queue<(decimal X, decimal Y)> _recentExploration = new();
    private DateTimeOffset _nextExploration;
    private DateTimeOffset _nextFreeCenterRetry;
    private HuntRoutePoint? _freeCenterLanding;
    private bool _freeStarted;
    private bool _freeClosingDistance;
    private int _freeSelectAttempts;
    private int _freeBufferedEmptyLocks;
    private bool _freeBufferedTabPending;
    private DateTimeOffset _freeTargetStartedAt;
    private (Guid Target, string Result)? _reportedPetCandidate;
    private bool IsFreeHunt => settings.Mode == HuntMode.Free;
    private IHuntNavigation FreeNavigation => navigation ?? throw new InvalidOperationException("自由打怪缺少地面寻路服务。");

    private async Task<bool> ReachFreeStartAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles monsterObstacles, CancellationToken token)
    {
        if (_freeStarted) return true;
        if (settings.FreeHunt.Start is not { } start)
        {
            _freeStarted = true;
            return true;
        }

        var started = _clock.GetTimestamp();
        if (FindFreeTravelTarget(frame, nearby, monsterObstacles, token) is { } target)
        {
            _freeStarted = true;
            logger.Info("hunt.free.start_local", new Dictionary<string, object?>
            {
                ["mapId"] = frame.Position.MapId, ["targetId"] = target.Monster.Id,
                ["distance"] = Math.Round(Distance(frame, target.Monster.Position!.Value), 1)
            });
            await StartFreeTargetAsync(frame, target, defense: false, started, monsterObstacles, token).ConfigureAwait(false);
            return false;
        }
        await ReturnToFreeCenterAsync(frame, start, monsterObstacles, token, allowFlight: true).ConfigureAwait(false);
        return false;
    }

    private async Task ReturnToFreeCenterAsync(HuntWorld frame, FreeHuntStart center,
        HuntMonsterObstacles monsterObstacles, CancellationToken token, bool allowFlight = false)
    {
        var point = frame.Position.Point;
        if (center.MapId == frame.Position.MapId && (IsAtNavigationPoint(point, center.Point, FreeCenterReach) ||
            _freeCenterLanding is { } landing && IsAtNavigationPoint(point, landing, FreeCenterReach)))
        {
            WaitAtFreeCenter();
            return;
        }

        SetState(HuntState.TravelToStart);
        if (_clock.GetUtcNow() < _nextFreeCenterRetry) return;
        _nextFreeCenterRetry = _clock.GetUtcNow() + ExplorationRetry;
        if (center.MapId != frame.Position.MapId)
        {
            logger.Warn("hunt.free.start_map_mismatch", new Dictionary<string, object?>
                { ["currentMap"] = frame.Position.MapId, ["startMap"] = center.MapId });
            return;
        }

        var routeChanged = false;
        var routeProgress = new HuntRouteProgress();
        var keepMoving = HuntTravelMovementGuard((next, observed) =>
        {
            routeChanged = routeProgress.Blocks(next, observed);
            return !routeChanged;
        });
        var route = Math.Abs(point.Z - center.Point.Z) > 2.5m
            ? FreeNavigation.PlanTravelLeg(frame.Position, center.Point, (double)FreeCenterReach, token, monsterObstacles)
            : null;
        route ??= FreeNavigation.PlanStart(frame.Position, center.Point, token, monsterObstacles);
        if (allowFlight && await TryTravelByTaxiAsync("free_start", frame, center.Point, FreeCenterReach, route, monsterObstacles,
                HuntTravelMovementGuard(), token).ConfigureAwait(false) is not null) return;
        if (route is not null && monsterObstacles.Blocks(route)) route = null;
        if (route is null)
            logger.Warn("hunt.free.start_unreachable", new Dictionary<string, object?> { ["mapId"] = center.MapId });
        var moved = route is null ? HuntMove.Blocked :
            await FollowFreeRouteAsync(frame, route, keepMoving, token, routeProgress: routeProgress).ConfigureAwait(false);
        if (routeChanged) _nextFreeCenterRetry = default;
        if (moved == HuntMove.Blocked)
            await TryRecoverNavigationAsync(frame, center.Point, HuntTravelMovementGuard(), token).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive) return;
        var arrival = route!.ProjectedGoal ?? center.Point;
        if (!IsAtNavigationPoint(current.Position.Point, arrival, FreeCenterReach))
        {
            await TryRecoverNavigationAsync(frame, center.Point, HuntTravelMovementGuard(), token).ConfigureAwait(false);
            return;
        }

        _freeCenterLanding = route.ProjectedGoal;
        WaitAtFreeCenter();
        logger.Info("hunt.free.start_reached", new Dictionary<string, object?> { ["mapId"] = center.MapId });
    }

    private void WaitAtFreeCenter()
    {
        FinishTaxiLeg("free_start");
        _freeStarted = true;
        _nextFreeCenterRetry = default;
        SetState(HuntState.Acquire);
    }

    private FreeCandidate? FindFreeTravelTarget(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles monsterObstacles, CancellationToken token) =>
        FindFreeTargetWithLowAggressor(frame, SelectFreeHuntCandidates(frame, nearby, monsterObstacles).ToArray(),
            nearby, token, monsterObstacles, excludeUnreachable: false);

    private IEnumerable<NearbyMonster> SelectFreeHuntCandidates(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles monsterObstacles)
    {
        var dangerPositions = FindDangerousMonsterPositions(frame, nearby);
        return nearby.Where(unit => !monsterObstacles.BlocksTarget(unit.Id, unit.Position) && IsSelectable(frame, unit) &&
            !IsInDangerousMonsterRange(unit.Position!.Value, dangerPositions));
    }

    private static HuntRoutePoint[] FindDangerousMonsterPositions(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby)
    {
        if (frame.PlayerLevel is not int playerLevel || playerLevel <= 0) return [];
        return nearby.Where(unit => unit is { Aggressive: true, Level: > 0, Position: not null } &&
                unit.Level.Value - playerLevel >= DangerousMonsterLevelDifference)
            .Select(unit => unit.Position!.Value).ToArray();
    }

    private static bool IsInDangerousMonsterRange(HuntRoutePoint target, HuntRoutePoint[] dangerPositions)
    {
        foreach (var danger in dangerPositions)
        {
            var dx = (double)target.X - (double)danger.X;
            var dy = (double)target.Y - (double)danger.Y;
            var dz = (double)target.Z - (double)danger.Z;
            if (dx * dx + dy * dy + dz * dz <= DangerousMonsterRadius * DangerousMonsterRadius) return true;
        }
        return false;
    }

    private async Task TickFreeTargetAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> units, bool defense, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null, IReadOnlyList<NearbyMonster>? allUnits = null)
    {
        SkipStalledFreeTarget(frame);

        var started = _clock.GetTimestamp();
        var obstacles = monsterObstacles ?? HuntMonsterObstacles.Empty;
        var choice = allUnits is null ? FindFreeTarget(frame, units, token, obstacles, defense: defense) :
            FindFreeTargetWithLowAggressor(frame, units, allUnits, token, obstacles);
        if (choice is { } target)
        {
            await StartFreeTargetAsync(frame, target, defense, started, obstacles, token).ConfigureAwait(false);
            return;
        }

        _nominated = Guid.Empty;
        _nominatedClearsFor = Guid.Empty;
        _freeClosingDistance = false;
        _freeSelectAttempts = 0;
        _freeBufferedEmptyLocks = 0;
        if (defense)
        {
            SetState(HuntState.Acquire);
            return;
        }
        if (settings.FreeHunt.Start is { } center)
            await ReturnToFreeCenterAsync(frame, center, obstacles, token).ConfigureAwait(false);
        else
            await ExploreAsync(frame, obstacles, token).ConfigureAwait(false);
    }

    private void SkipStalledFreeTarget(HuntWorld frame)
    {
        if (_nominated == Guid.Empty || HasFreeTargetProgressTime) return;
        LogFreeSelection("stalled", frame.Target.Id, _clock.GetUtcNow() - _lastProgress);
        Exclude(_nominated);
    }

    private bool HasFreeTargetProgressTime =>
        (!_nominatedDefense && _freeSelectAttempts > 0 && State == HuntState.Acquire) ||
        _clock.GetUtcNow() - _lastProgress < FreeTargetProgressTimeout;

    private TimeSpan FreeTargetProgressTimeout => _nominatedDefense ? TargetTimeout : FreeApproachProgressTimeout;

    private bool SkipExpiredFreeSelection(HuntWorld frame)
    {
        if (_nominated == Guid.Empty || _nominatedDefense) return false;
        var elapsed = _clock.GetUtcNow() - _freeTargetStartedAt;
        if (elapsed < FreeSelectionTimeout) return false;
        LogFreeSelection("timeout", frame.Target.Id, elapsed);
        Exclude(_nominated);
        return true;
    }
    private FreeCandidate? FindFreeTarget(HuntWorld frame, IReadOnlyList<NearbyMonster> units, CancellationToken token,
        HuntMonsterObstacles monsterObstacles, bool excludeUnreachable = true, bool defense = false)
    {
        var groups = units.Where(unit => frame.IsDefenseTarget(unit) || !_skipped.ContainsKey(unit.Id))
            .OrderBy(unit => Distance(frame, unit.Position!.Value)).ThenBy(unit => unit.Id)
            .GroupBy(unit => (Priority: frame.CombatPriority(unit), Aggressive: settings.PreferAggressiveMonster && unit.Aggressive))
            .OrderByDescending(group => group.Key.Priority).ThenByDescending(group => group.Key.Aggressive);
        foreach (var group in groups)
        {
            var retained = group.FirstOrDefault(unit => unit.Id == _nominated);
            var choice = (retained is null ? null : FindFreeCandidate(frame, [retained], token, monsterObstacles, excludeUnreachable, defense)) ??
                FindFreeCandidate(frame, group.Where(unit => unit.Id != _nominated).ToArray(), token, monsterObstacles, excludeUnreachable, defense);
            if (choice is not null) return choice;
        }
        return null;
    }

    private async Task StartFreeTargetAsync(HuntWorld frame, FreeCandidate choice, bool defense, long started,
        HuntMonsterObstacles monsterObstacles, CancellationToken token)
    {
        var position = choice.Monster.Position!.Value;
        var sameCandidate = _nominated == choice.Monster.Id;
        var canStopInBuffer = !defense &&
            (!sameCandidate || !_freeClosingDistance && _freeBufferedEmptyLocks < BufferedEmptyLockLimit);
        var inStopRange = InAcquireRange(frame, position);
        if (inStopRange || canStopInBuffer && InFreeTabRange(frame, position))
        {
            if (choice.Route is not null && CanReachFreeTargetDirectly(frame, position, monsterObstacles, token))
                choice = choice with { Route = null };
        }
        else if (choice.Route is null)
        {
            var route = FreeNavigation.PlanLocal(frame.Position, [position], projectGround: false, token, monsterObstacles)[0];
            if (route is null || monsterObstacles.Blocks(route))
            {
                if (defense) LogFreeDefenseSelectionBlocked(frame, choice.Monster.Id, position, "plan",
                    route is null ? "route_unavailable" : "route_blocked");
                if (monsterObstacles.Circles.Count == 0) Exclude(choice.Monster.Id);
                else ResetEngagement();
                return;
            }
            choice = choice with { Route = route };
        }

        if (!defense) _nextFreeCenterRetry = default;
        if (!sameCandidate)
        {
            _nominated = choice.Monster.Id;
            _lastProgress = _clock.GetUtcNow();
            _freeTargetStartedAt = _lastProgress;
            _freeClosingDistance = false;
            _freeSelectAttempts = 0;
            _freeBufferedEmptyLocks = 0;
            logger.Info("hunt.free.target", new Dictionary<string, object?>
            {
                ["targetId"] = _nominated, ["name"] = choice.Monster.Name,
                ["action"] = choice.Route is null ? "select" : "approach",
                ["petSupport"] = frame.PetCombatPriority(choice.Monster) > 0,
                ["defense"] = defense,
                ["clearsFor"] = choice.ClearsFor == Guid.Empty ? null : choice.ClearsFor,
                ["distance"] = Math.Round(Distance(frame, position), 1),
                ["planningMs"] = _clock.GetElapsedTime(started).TotalMilliseconds
            });
        }

        _nominatedDefense = defense;
        _nominatedClearsFor = choice.ClearsFor;
        if (!defense && inStopRange && choice.Route is null) _freeBufferedEmptyLocks = 0;
        await ApproachOrSelectFreeAsync(frame, choice, token).ConfigureAwait(false);
    }

    private FreeCandidate? FindFreeCandidate(HuntWorld frame, NearbyMonster[] units, CancellationToken token,
        HuntMonsterObstacles monsterObstacles, bool excludeUnreachable, bool defense)
    {
        if (units.Length == 0) return null;
        var nearest = units[0];
        // A clear straight path to the nearest unit already has the shortest distance in this priority group.
        if (CanReachFreeTargetDirectly(frame, nearest.Position!.Value, monsterObstacles, token)) return new(nearest, null);

        FreeCandidate? best = null;
        for (var offset = 0; offset < units.Length; offset += ApproachBatchSize)
        {
            var batch = units.Skip(offset).Take(ApproachBatchSize)
                .TakeWhile(unit => best?.Route is not { } route ||
                    Distance(frame, unit.Position!.Value) <= route.Length + RouteEndpointAllowance).ToArray();
            if (batch.Length == 0) break;
            var routes = FreeNavigation.PlanLocal(frame.Position, batch.Select(unit => unit.Position!.Value).ToArray(),
                projectGround: false, token, monsterObstacles);
            for (var index = 0; index < batch.Length; index++)
            {
                var unit = batch[index];
                var route = routes[index];
                if (route is null || monsterObstacles.Blocks(route))
                {
                    if (defense) LogFreeDefenseSelectionBlocked(frame, unit.Id, unit.Position, "plan",
                        route is null ? "route_unavailable" : "route_blocked");
                    if (excludeUnreachable && monsterObstacles.Circles.Count == 0) Skip(unit.Id);
                }
                else if (best?.Route is not { } prior || route.Length < prior.Length ||
                    route.Length == prior.Length && unit.Id.CompareTo(best.Monster.Id) < 0)
                    best = new(unit, route);
            }
        }
        return best;
    }

    private bool CanReachFreeTargetDirectly(HuntWorld frame, HuntRoutePoint position,
        HuntMonsterObstacles monsterObstacles, CancellationToken token) =>
        !monsterObstacles.Blocks(frame.Position.Point, position) && FreeNavigation.FindDirect(frame.Position, [position], token) >= 0;

    private async Task ApproachOrSelectFreeAsync(HuntWorld frame, FreeCandidate choice, CancellationToken token)
    {
        var id = choice.Monster.Id;
        var position = choice.Monster.Position!.Value;
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        var latest = position;
        var monsterObstacles = HuntMonsterObstacles.Empty;
        var started = _clock.GetTimestamp();
        var useTabBuffer = !_nominatedDefense && _freeBufferedEmptyLocks < BufferedEmptyLockLimit;
        string? stopReason = null;
        if (choice.Route is { } route)
        {
            if (State == HuntState.Acquire && _freeSelectAttempts > 0) _lastProgress = _clock.GetUtcNow();
            if (!_nominatedDefense) _freeClosingDistance = true;
            SetState(HuntState.Approach);
            var progress = frame.Position.Point;
            var routeProgress = new HuntRouteProgress();
            var checkedMovingTab = false;
            var moved = await FollowFreeRouteAsync(frame, route, async (current, cancellation) =>
            {
                var now = _clock.GetUtcNow();
                if (useTabBuffer && _selectedAt.HasValue && IsSelectedFreeCandidate(current, id))
                {
                    stopReason = "target_selected";
                    return false;
                }
                if (Distance(current, progress) >= .5)
                {
                    progress = current.Position.Point;
                    _lastProgress = now;
                }
                if (now - _lastProgress >= FreeTargetProgressTimeout)
                {
                    stopReason = "stalled";
                    return false;
                }
                var tryMovingTab = useTabBuffer && !checkedMovingTab && _selectedAt is null &&
                    now - _freeTargetStartedAt < FreeSelectionTimeout && CanTabWhileMoving(current, latest);
                if (now < nextScan && !tryMovingTab) return true;
                checkedMovingTab |= tryMovingTab;
                if (!await RefreshTargetAsync(current, cancellation).ConfigureAwait(false)) return false;
                if (routeProgress.Blocks(current, monsterObstacles))
                {
                    stopReason = "aggressive_group_blocked_route";
                    return false;
                }
                var inStopRange = InAcquireRange(current, latest);
                if ((!inStopRange && !(tryMovingTab && CanTabWhileMoving(current, latest))) ||
                    monsterObstacles.Blocks(current.Position.Point, latest) ||
                    FreeNavigation.FindDirect(current.Position, [latest], cancellation) < 0)
                    return true;
                if (!inStopRange)
                {
                    await TryRequestFreeSelectionAsync(current, id, started, bufferedStanding: false, cancellation).ConfigureAwait(false);
                    return true;
                }
                stopReason = "in_range";
                return false;
            }, token, route.ThroughDoor ? null : settings.TargetAcquireDistance, routeProgress: routeProgress,
                preciseProgressTimeout: _nominatedDefense ? null : FreeApproachProgressTimeout).ConfigureAwait(false);

            var reachedStopRange = stopReason == "in_range";
            if (moved == HuntMove.Arrived)
            {
                var arrived = await game.ReadWorldAsync(token).ConfigureAwait(false);
                if (arrived.Session == frame.Session && arrived.Life == HuntLife.Alive)
                {
                    if (Distance(arrived, progress) >= .5) _lastProgress = _clock.GetUtcNow();
                    reachedStopRange = InAcquireRange(arrived, latest);
                }
            }
            if (!_nominatedDefense && reachedStopRange)
            {
                _freeClosingDistance = false;
                _freeBufferedEmptyLocks = 0;
            }
            logger.Info("hunt.free.approach", new Dictionary<string, object?>
            {
                ["targetId"] = id, ["result"] = moved.ToString(), ["waypoints"] = route.Waypoints.Count,
                ["reason"] = stopReason, ["elapsedMs"] = _clock.GetElapsedTime(started).TotalMilliseconds
            });
            if (moved == HuntMove.Blocked) Exclude(id);
            return;
        }

        _freeClosingDistance = false;
        SetState(HuntState.Acquire);
        var faced = await game.FaceAsync(frame, position, (current, cancellation) =>
            _clock.GetUtcNow() < nextScan ? Task.FromResult(true) : RefreshTargetAsync(current, cancellation), token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived)
        {
            if (_nominatedDefense) LogFreeDefenseSelectionBlocked(frame, id, latest, "face",
                stopReason ?? "facing_not_arrived", faced);
            if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
            return;
        }

        var nowFacing = await game.ReadWorldAsync(token).ConfigureAwait(false);
        var rejected = nowFacing switch
        {
            _ when nowFacing.Session != frame.Session => "session_changed",
            { Life: not HuntLife.Alive } => "player_not_alive",
            _ when !await RefreshTargetAsync(nowFacing, token).ConfigureAwait(false) => stopReason ?? "target_unavailable",
            _ when !(useTabBuffer ? InFreeTabRange(nowFacing, latest) : InAcquireRange(nowFacing, latest)) => "outside_acquire_range",
            _ when monsterObstacles.Blocks(nowFacing.Position.Point, latest) => "route_blocked",
            _ when (latest != position || nowFacing.Position.Point != frame.Position.Point) &&
                FreeNavigation.FindDirect(nowFacing.Position, [latest], token) < 0 => "direct_path_unavailable",
            _ => null
        };
        if (rejected is not null)
        {
            if (_nominatedDefense) LogFreeDefenseSelectionBlocked(nowFacing, id, latest, "recheck", rejected);
            return;
        }
        if (SkipExpiredFreeSelection(nowFacing)) return;

        if (!await TryRequestFreeSelectionAsync(nowFacing, id, started, bufferedStanding: !InAcquireRange(nowFacing, latest), token)
                .ConfigureAwait(false))
            Exclude(id);

        async Task<bool> RefreshTargetAsync(HuntWorld current, CancellationToken cancellation)
        {
            nextScan = _clock.GetUtcNow() + MovingScanInterval;
            var snapshot = await game.TryReadCurrentMonstersAsync(cancellation).ConfigureAwait(false);
            if (snapshot is null || snapshot.Session != current.Session || snapshot.UnverifiedIds.Contains(id))
            {
                stopReason = "target_unverified";
                return false;
            }
            var target = snapshot.Units.FirstOrDefault(unit => unit.Id == id);
            if (target is not null && IsSelectable(current, target, allowBelowLevel: choice.ClearsFor != Guid.Empty) &&
                (!_nominatedDefense || IsPriorityCombatTarget(current, target)))
            {
                if (!_nominatedDefense)
                {
                    monsterObstacles = HuntMonsterObstacles.From(snapshot.Units);
                    if (monsterObstacles.BlocksTarget(id, target.Position))
                    {
                        stopReason = "aggressive_group";
                        return false;
                    }
                }
                if (!_nominatedDefense &&
                    IsInDangerousMonsterRange(target.Position!.Value, FindDangerousMonsterPositions(current, snapshot.Units)))
                {
                    stopReason = "dangerous_monster_nearby";
                    return false;
                }
                var verified = snapshot.VerifiedUnits;
                if (!_nominatedDefense && !MatchesLowAggressorPriority(current, target, choice.ClearsFor, verified, monsterObstacles))
                {
                    stopReason = "low_aggressor_priority_changed";
                    return false;
                }
                if (HasHigherCombatPriority(current, target, verified))
                {
                    stopReason = "defense_priority";
                    return false;
                }
                latest = target.Position!.Value;
                var drift = RouteFollower.Distance(latest, position);
                var targetMoved = choice.Route is null ? drift >= TargetDriftLimit : drift > ApproachRouteDriftLimit;
                if (!targetMoved) return true;
                stopReason = "target_moved";
            }
            else
                stopReason = "target_unavailable";
            return false;
        }
    }

    private async Task<bool> TryRequestFreeSelectionAsync(HuntWorld frame, Guid target, long started, bool bufferedStanding,
        CancellationToken token)
    {
        _freeBufferedTabPending = false;
        if (IsSelectedFreeCandidate(frame, target))
        {
            _selectedAt = _clock.GetUtcNow();
            return true;
        }
        if (!await SelectEnemyAsync(frame, token).ConfigureAwait(false))
        {
            LogFreeSelection("input_rejected", frame.Target.Id, _clock.GetElapsedTime(started));
            return false;
        }

        _freeSelectAttempts++;
        _selectedAt = _clock.GetUtcNow();
        _freeBufferedTabPending = bufferedStanding;
        LogFreeSelection("sent", frame.Target.Id, _clock.GetElapsedTime(started));
        return true;
    }

    private static bool IsSelectedFreeCandidate(HuntWorld frame, Guid target) =>
        frame.Target.Id == target && frame.Target is { Eligible: true, Health: > 0 };

    private void FinishFreeSelectionAttempt(HuntWorld frame, DateTimeOffset pressed)
    {
        LogFreeSelection(frame.Target.Id == Guid.Empty ? "no_target" :
            frame.Target.Id == _nominated ? "target_invalid" : "wrong_target", frame.Target.Id, _clock.GetUtcNow() - pressed);
        _freeBufferedEmptyLocks = _freeBufferedTabPending && frame.Target.Id == Guid.Empty ? _freeBufferedEmptyLocks + 1 : 0;
        _freeBufferedTabPending = false;
        if (_nominatedDefense && _freeSelectAttempts >= DefenseSelectAttemptLimit) Exclude(_nominated);
    }

    private void LogFreeSelection(string result, Guid selected, TimeSpan elapsed)
    {
        logger.Info("hunt.free.select", new Dictionary<string, object?>
        {
            ["targetId"] = _nominated, ["selectedId"] = selected, ["attempt"] = _freeSelectAttempts,
            ["result"] = result, ["elapsedMs"] = elapsed.TotalMilliseconds
        });
    }

    private bool InAcquireRange(HuntWorld frame, HuntRoutePoint point) => Distance(frame, point) <= (double)settings.TargetAcquireDistance;

    private bool InFreeTabRange(HuntWorld frame, HuntRoutePoint point) =>
        Distance(frame, point) <= (double)settings.TargetAcquireDistance + FreeTabRangeBuffer;

    private bool CanTabWhileMoving(HuntWorld frame, HuntRoutePoint point)
    {
        if (frame.ForwardYaw is not { } yaw || InAcquireRange(frame, point) || !InFreeTabRange(frame, point)) return false;
        var player = frame.Position.Point;
        var bearing = Math.Atan2((double)(point.Y - player.Y), (double)(point.X - player.X)) * 180 / Math.PI;
        return Math.Abs(RouteFollower.ShortestYaw(bearing - yaw)) <= RouteFollower.PreLockYawTolerance;
    }

    private static double Distance(HuntWorld frame, HuntRoutePoint point) => RouteFollower.Distance(frame.Position.Point, point);

    private async Task<HuntMonsters> ReadNearbySnapshotAsync(HuntWorld frame, CancellationToken token)
    {
        var now = _clock.GetUtcNow();
        foreach (var id in _skipped.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
            _skipped.Remove(id);
        var snapshot = await game.ReadMonstersAsync(token).ConfigureAwait(false);
        if (snapshot.Session == frame.Session)
        {
            if (_clearedLowAggressor != Guid.Empty && !snapshot.Units.Any(unit => unit.Id == _clearedLowAggressor))
                _clearedLowAggressor = Guid.Empty;
            ReportPetCandidate(frame, snapshot.VerifiedUnits);
        }
        return snapshot;
    }

    private void ReportPetCandidate(HuntWorld frame, IReadOnlyList<NearbyMonster> units)
    {
        if (frame.LocalPets.Count == 0)
        {
            _reportedPetCandidate = null;
            return;
        }

        var target = units.Where(unit => frame.PetCombatPriority(unit) > 0).MaxBy(frame.PetCombatPriority);
        var id = target?.Id ?? frame.LocalPets.FirstOrDefault(pet => pet.InCombat)?.Target ?? Guid.Empty;
        if (target is null && !frame.LocalPets.Any(pet => pet.InCombat))
        {
            _reportedPetCandidate = null;
            return;
        }
        var result = target switch
        {
            null => id == Guid.Empty ? "no_target" : "not_in_nearby_units",
            _ when target.Position is null => "position_unavailable",
            _ when frame.IsDefenseTarget(target) => "defense",
            _ when IsFreeHunt && !settings.FreeHunt.Allows(frame.PlayerLevel, target.Level) => "level_out_of_range",
            _ when _excludedNames.Contains(target.Name) => "name_filtered",
            _ when _skipped.ContainsKey(target.Id) => "temporarily_excluded",
            _ => IsSelectable(frame, target) ? "eligible" : "outside_hunt_area"
        };
        if (_reportedPetCandidate == (id, result)) return;
        _reportedPetCandidate = (id, result);
        logger.Info("hunt.pet.candidate", new Dictionary<string, object?>
        {
            ["targetId"] = id, ["name"] = target?.Name, ["playerLevel"] = frame.PlayerLevel,
            ["targetLevel"] = target?.Level, ["state"] = State.ToString(), ["result"] = result
        });
    }

    private void Skip(Guid target) => _skipped[target] = _clock.GetUtcNow().AddSeconds(settings.StalledTargetExclusionSeconds);

    private async Task ExploreAsync(HuntWorld frame, HuntMonsterObstacles monsterObstacles, CancellationToken token)
    {
        SetState(HuntState.Explore);
        if (_clock.GetUtcNow() < _nextExploration) return;
        var origin = ExplorationCell(frame.Position.Point);
        RememberExploration(origin);
        var destinations = (from distance in new[] { 1, 2, 3 }
            from direction in ExplorationDirections
            let cell = (X: origin.X + distance * direction.X, Y: origin.Y + distance * direction.Y)
            where !_recentExploration.Contains(cell)
            select new HuntRoutePoint((cell.X + .5m) * ExplorationCellSize, (cell.Y + .5m) * ExplorationCellSize,
                frame.Position.Point.Z)).ToArray();
        var options = FreeNavigation.PlanLocal(frame.Position, destinations, projectGround: true, token, monsterObstacles);
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        HuntRouteProgress? routeProgress = null;
        var route = options.OfType<CoordinateRoute>()
            .Where(option => option.Waypoints.Count != 0 && option.Length >= 10 && !monsterObstacles.Blocks(option))
            .MinBy(option => option.Length);
        if (route is null)
        {
            _nextExploration = _clock.GetUtcNow() + ExplorationRetry;
            if (_recentExploration.Count > 1) _recentExploration.Dequeue();
            await TryRecoverNavigationAsync(frame, null, KeepExploringAsync, token).ConfigureAwait(false);
            return;
        }

        routeProgress = new();
        var result = await FollowFreeRouteAsync(frame, route, KeepExploringAsync, token, routeProgress: routeProgress).ConfigureAwait(false);
        if (result is HuntMove.Arrived or HuntMove.Blocked)
            RememberExploration(ExplorationCell(route.Waypoints[^1]));
        if (result == HuntMove.Blocked)
        {
            routeProgress = null;
            await TryRecoverNavigationAsync(frame, route.Waypoints[^1], KeepExploringAsync, token).ConfigureAwait(false);
        }

        async Task<bool> KeepExploringAsync(HuntWorld next, CancellationToken cancellation)
        {
            if (PauseTravelForPet(next)) return false;
            if (_clock.GetUtcNow() < nextScan) return true;
            nextScan = _clock.GetUtcNow() + MovingScanInterval;
            var snapshot = await ReadNearbySnapshotAsync(next, cancellation).ConfigureAwait(false);
            var obstacles = HuntMonsterObstacles.From(snapshot.Units);
            var verified = snapshot.VerifiedUnits;
            return snapshot.Session == next.Session && !HasPriorityCombatTarget(next, verified, obstacles) &&
                routeProgress?.Blocks(next, obstacles) != true && !SelectFreeHuntCandidates(next, verified, obstacles).Any();
        }
    }

    private static (decimal X, decimal Y) ExplorationCell(HuntRoutePoint point) =>
        (decimal.Floor(point.X / ExplorationCellSize), decimal.Floor(point.Y / ExplorationCellSize));

    private void RememberExploration((decimal X, decimal Y) cell)
    {
        if (_recentExploration.Contains(cell)) return;
        _recentExploration.Enqueue(cell);
        if (_recentExploration.Count > RecentExplorationLimit) _recentExploration.Dequeue();
    }

    private async Task FollowLockedTargetAsync(HuntWorld frame, HuntRoutePoint position, float range, CancellationToken token)
    {
        if (navigation is not { } planner) return;
        var target = frame.Target.Id;
        var latestPosition = position;
        var plannedPosition = position;
        var nextReplan = _clock.GetUtcNow() + MovingScanInterval;
        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false);
        if (monsterObstacles is null) return;
        if (monsterObstacles.CoversElite(position))
        {
            ResetEngagement();
            return;
        }
        if (await TryLeaveEliteCircleAsync(frame, monsterObstacles, token).ConfigureAwait(false)) return;
        var route = planner.PlanLocal(frame.Position, [position], projectGround: false, token, monsterObstacles)[0];
        string? reason = null;
        var replans = 0;
        SetState(HuntState.Approach);
        var routeProgress = new HuntRouteProgress();
        var keepMoving = GuardMovementAgainstMonsterGroups(frame, KeepApproachingAsync, (next, observed) =>
        {
            monsterObstacles = observed;
            if (next.Target.Position is { } aim && !observed.CoversElite(aim) && !routeProgress.Blocks(next, observed)) return true;
            reason = "aggressive_group_blocked_route";
            return false;
        });
        var moved = route is { Waypoints.Count: > 0 } && !monsterObstacles.Blocks(route)
            ? await FollowFreeRouteAsync(frame, route, keepMoving, token, refreshRoute: RefreshRoute, routeProgress: routeProgress).ConfigureAwait(false)
            : HuntMove.Blocked;
        var fields = new Dictionary<string, object?>
        {
            ["targetId"] = target, ["distance"] = Distance(frame, position), ["skillRange"] = range,
            ["result"] = moved.ToString(), ["reason"] = reason ?? moved switch
            {
                HuntMove.Arrived => "route_end",
                HuntMove.Blocked => "route_blocked",
                HuntMove.Died => "died",
                _ => "movement_interrupted"
            },
            ["replans"] = replans
        };
        if (moved is HuntMove.Blocked or HuntMove.Arrived)
        {
            var direct = await MoveStraightToLockedTargetAsync(frame, KeepApproachingAsync, token).ConfigureAwait(false);
            if (direct is { } result) fields["directResult"] = result.ToString();
        }
        logger.Info("hunt.combat.approach", fields);

        async Task<bool> KeepApproachingAsync(HuntWorld current, CancellationToken cancellation)
        {
            var stop = await CheckRangedApproachAsync(current, frame.Session, cancellation).ConfigureAwait(false);
            if (stop is not null)
            {
                reason = stop;
                return false;
            }
            latestPosition = current.Target.Position!.Value;
            return true;
        }

        CoordinateRoute? RefreshRoute(RoutePosition current, bool atEnd, CancellationToken cancellation)
        {
            var drift = RouteFollower.Distance(latestPosition, plannedPosition);
            var now = _clock.GetUtcNow();
            if (atEnd ? drift < .5 : drift <= ApproachRouteDriftLimit || now < nextReplan) return null;

            plannedPosition = latestPosition;
            nextReplan = now + MovingScanInterval;
            replans++;
            var updated = planner.PlanLocal(current, [plannedPosition], projectGround: false, cancellation, monsterObstacles)[0];
            if (updated is { Waypoints.Count: > 0 } && !monsterObstacles.Blocks(updated)) return updated;
            reason = "replan_blocked";
            return new(current.MapId, current.Point, [], 0);
        }
    }

    private async Task<HuntMove> FollowFreeRouteAsync(HuntWorld frame, CoordinateRoute route,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token, decimal? targetRange = null,
        Func<RoutePosition, bool, CancellationToken, CoordinateRoute?>? refreshRoute = null, HuntRouteProgress? routeProgress = null,
        TimeSpan? preciseProgressTimeout = null)
    {
        if (route.Waypoints.Count == 0) return HuntMove.Arrived;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            RouteFollower.Distance(current.Position.Point, route.Start) > 1.5)
            return HuntMove.Interrupted;
        var request = route.ToWalkRequest() with { RefreshRoute = refreshRoute, PreciseProgressTimeout = preciseProgressTimeout };
        if (targetRange is { } range)
        {
            var points = route.Waypoints.ToArray();
            var end = points[^1];
            var previous = points.Length == 1 ? route.Start : points[^2];
            var length = RouteFollower.Distance(previous, end);
            if (length > 1 && range > 2)
            {
                var fraction = (decimal)(Math.Min((double)range - 2, length - 1) / length);
                points[^1] = new(end.X + (previous.X - end.X) * fraction,
                    end.Y + (previous.Y - end.Y) * fraction, end.Z + (previous.Z - end.Z) * fraction);
                request = request with { Route = request.Route with { Points = points } };
            }
        }
        try
        {
            return await MoveAsync(current, routeProgress?.Track(request) ?? request, keepMoving, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (!token.IsCancellationRequested &&
            error is not HuntInputReleaseException && error.InnerException is not AggregateException)
        {
            logger.Warn("hunt.free.move_blocked", new Dictionary<string, object?>
                { ["state"] = State, ["reason"] = error.Message });
            return HuntMove.Blocked;
        }
    }

    private sealed record FreeCandidate(NearbyMonster Monster, CoordinateRoute? Route, Guid ClearsFor = default);
}
