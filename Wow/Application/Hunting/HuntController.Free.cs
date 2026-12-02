using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan ExplorationRetry = TimeSpan.FromSeconds(3);
    private static readonly (int X, int Y)[] ExplorationDirections =
        [(1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1)];
    private const int ExplorationCellSize = 24;
    private const int RecentExplorationLimit = 48;
    private const int ApproachBatchSize = 4;
    private const int SelectAttemptLimit = 3;
    private const double TargetDriftLimit = 3;
    // Includes the navmesh endpoint projection and the close-enough empty-route tolerance.
    private const double RouteEndpointAllowance = 5;
    private readonly Queue<(decimal X, decimal Y)> _recentExploration = new();
    private DateTimeOffset _nextExploration;
    private bool _freeStarted;
    private int _failedStartRoutes;
    private int _freeSelectAttempts;
    private (Guid Target, string Result)? _reportedPetCandidate;
    private bool IsFreeHunt => settings.Mode == HuntMode.Free;
    private IHuntNavigation FreeNavigation => navigation ?? throw new InvalidOperationException("自由打怪缺少地面寻路服务。");

    private async Task<bool> ReachFreeStartAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token)
    {
        if (_freeStarted) return true;
        if (settings.FreeHunt.Start is not { } start)
        {
            _freeStarted = true;
            return true;
        }

        var started = _clock.GetTimestamp();
        if (FindFreeTravelTarget(frame, nearby, token) is { } target)
        {
            _freeStarted = true;
            _nextExploration = default;
            logger.Info("hunt.free.start_local", new Dictionary<string, object?>
            {
                ["mapId"] = frame.Position.MapId, ["targetId"] = target.Monster.Id,
                ["distance"] = Math.Round(Distance(frame, target.Monster.Position!.Value), 1)
            });
            await StartFreeTargetAsync(frame, target, defense: false, started, token).ConfigureAwait(false);
            return false;
        }
        SetState(HuntState.TravelToStart);
        if (_clock.GetUtcNow() < _nextExploration) return false;
        _nextExploration = _clock.GetUtcNow() + ExplorationRetry;
        if (start.MapId != frame.Position.MapId)
        {
            logger.Warn("hunt.free.start_map_mismatch", new Dictionary<string, object?>
                { ["currentMap"] = frame.Position.MapId, ["startMap"] = start.MapId });
            return false;
        }

        var route = FreeNavigation.PlanStart(frame.Position, start.Point, token);
        if (route is null)
            logger.Warn("hunt.free.start_unreachable", new Dictionary<string, object?> { ["mapId"] = start.MapId });
        var keepMoving = HuntTravelMovementGuard();
        var moved = route is null ? HuntMove.Blocked :
            await FollowFreeRouteAsync(frame, route, keepMoving, token).ConfigureAwait(false);
        if (moved == HuntMove.Blocked) await RecoverStartAsync().ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return false;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        var delta = current.Position.Point;
        var arrival = route!.ProjectedGoal ?? start.Point;
        var horizontal = RouteFollower.Distance(delta, arrival);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive) return false;
        if (horizontal > 2.25 || Math.Abs(delta.Z - arrival.Z) > 2.5m)
        {
            await RecoverStartAsync().ConfigureAwait(false);
            return false;
        }
        _freeStarted = true;
        _nextExploration = default;
        logger.Info("hunt.free.start_reached", new Dictionary<string, object?> { ["mapId"] = start.MapId });
        // Re-read the actor position at the top of the next tick before selecting a target.
        return false;

        async Task RecoverStartAsync()
        {
            var recovery = await TryRecoverNavigationAsync(frame, start.Point, keepMoving, token).ConfigureAwait(false);
            if (recovery == HuntMove.Died || ++_failedStartRoutes < 3) return;
            _freeStarted = true;
            _nextExploration = default;
            logger.Warn("hunt.free.start_skipped", new Dictionary<string, object?> { ["mapId"] = start.MapId });
        }
    }

    private FreeCandidate? FindFreeTravelTarget(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token) =>
        FindFreeTarget(frame, nearby.Where(unit => IsSelectable(frame, unit) &&
            InAcquireRange(frame, unit.Position!.Value)).ToArray(), token, excludeUnreachable: false);

    private async Task TickFreeTargetAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> units, bool defense, CancellationToken token)
    {
        SkipStalledFreeTarget(frame);

        var started = _clock.GetTimestamp();
        if (FindFreeTarget(frame, units, token) is { } target)
        {
            await StartFreeTargetAsync(frame, target, defense, started, token).ConfigureAwait(false);
            return;
        }

        _nominated = Guid.Empty;
        _freeSelectAttempts = 0;
        if (defense)
        {
            SetState(HuntState.Acquire);
            return;
        }
        await ExploreAsync(frame, token).ConfigureAwait(false);
    }

    private void SkipStalledFreeTarget(HuntWorld frame)
    {
        if (_nominated == Guid.Empty || _clock.GetUtcNow() - _lastProgress < TargetTimeout) return;
        LogFreeSelection("stalled", frame.Target.Id, _clock.GetUtcNow() - _lastProgress);
        Exclude(_nominated);
    }
    private FreeCandidate? FindFreeTarget(HuntWorld frame, IReadOnlyList<NearbyMonster> units, CancellationToken token,
        bool excludeUnreachable = true)
    {
        var groups = units.Where(unit => !_skipped.ContainsKey(unit.Id))
            .OrderBy(unit => Distance(frame, unit.Position!.Value)).ThenBy(unit => unit.Id)
            .GroupBy(unit => (Priority: frame.CombatPriority(unit), Aggressive: settings.PreferAggressiveMonster && unit.Aggressive))
            .OrderByDescending(group => group.Key.Priority).ThenByDescending(group => group.Key.Aggressive);
        foreach (var group in groups)
        {
            var retained = group.FirstOrDefault(unit => unit.Id == _nominated);
            var choice = (retained is null ? null : FindFreeCandidate(frame, [retained], token, excludeUnreachable)) ??
                FindFreeCandidate(frame, group.Where(unit => unit.Id != _nominated).ToArray(), token, excludeUnreachable);
            if (choice is not null) return choice;
        }
        return null;
    }

    private async Task StartFreeTargetAsync(HuntWorld frame, FreeCandidate choice, bool defense, long started, CancellationToken token)
    {
        if (_nominated != choice.Monster.Id)
        {
            _nominated = choice.Monster.Id;
            _lastProgress = _clock.GetUtcNow();
            _freeSelectAttempts = 0;
            logger.Info("hunt.free.target", new Dictionary<string, object?>
            {
                ["targetId"] = _nominated, ["name"] = choice.Monster.Name,
                ["action"] = choice.Route is null ? "select" : "approach",
                ["petSupport"] = frame.PetCombatPriority(choice.Monster) > 0,
                ["defense"] = defense,
                ["distance"] = Math.Round(Distance(frame, choice.Monster.Position!.Value), 1),
                ["planningMs"] = _clock.GetElapsedTime(started).TotalMilliseconds
            });
        }

        _nominatedDefense = defense;
        await ApproachOrSelectFreeAsync(frame, choice, token).ConfigureAwait(false);
    }

    private FreeCandidate? FindFreeCandidate(HuntWorld frame, NearbyMonster[] units, CancellationToken token, bool excludeUnreachable)
    {
        if (units.Length == 0) return null;
        var nearby = units.TakeWhile(unit => InAcquireRange(frame, unit.Position!.Value)).ToArray();
        if (nearby.Length > 0)
        {
            var match = FreeNavigation.FindDirect(frame.Position, nearby.Select(unit => unit.Position!.Value).ToArray(), token);
            if (match >= 0) return new(nearby[match], null);
        }

        FreeCandidate? best = null;
        for (var offset = 0; offset < units.Length; offset += ApproachBatchSize)
        {
            var batch = units.Skip(offset).Take(ApproachBatchSize)
                .TakeWhile(unit => best?.Route is not { } route ||
                    Distance(frame, unit.Position!.Value) <= route.Length + RouteEndpointAllowance).ToArray();
            if (batch.Length == 0) break;
            var routes = FreeNavigation.PlanLocal(frame.Position, batch.Select(unit => unit.Position!.Value).ToArray(),
                projectGround: false, token);
            for (var index = 0; index < batch.Length; index++)
            {
                var unit = batch[index];
                if (routes[index] is not { } route)
                {
                    if (excludeUnreachable) Skip(unit.Id);
                }
                else if (best?.Route is not { } prior || route.Length < prior.Length ||
                    route.Length == prior.Length && unit.Id.CompareTo(best.Monster.Id) < 0)
                    best = new(unit, route);
            }
        }
        return best;
    }

    private async Task ApproachOrSelectFreeAsync(HuntWorld frame, FreeCandidate choice, CancellationToken token)
    {
        var id = choice.Monster.Id;
        var position = choice.Monster.Position!.Value;
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        var latest = position;
        var started = _clock.GetTimestamp();
        string? stopReason = null;
        if (choice.Route is { } route)
        {
            SetState(HuntState.Approach);
            var progress = frame.Position.Point;
            var moved = await FollowFreeRouteAsync(frame, route, async (current, cancellation) =>
            {
                var now = _clock.GetUtcNow();
                if (Distance(current, progress) >= .5)
                {
                    progress = current.Position.Point;
                    _lastProgress = now;
                }
                if (now - _lastProgress >= TargetTimeout)
                {
                    stopReason = "stalled";
                    return false;
                }
                if (now < nextScan) return true;
                if (!await RefreshTargetAsync(current, cancellation).ConfigureAwait(false)) return false;
                if (!InAcquireRange(current, latest) || FreeNavigation.FindDirect(current.Position, [latest], cancellation) < 0)
                    return true;
                stopReason = "in_range";
                return false;
            }, token, route.ThroughDoor ? null : settings.TargetAcquireDistance).ConfigureAwait(false);

            if (moved == HuntMove.Arrived)
            {
                var arrived = await game.ReadWorldAsync(token).ConfigureAwait(false);
                if (arrived.Session == frame.Session && arrived.Life == HuntLife.Alive && Distance(arrived, progress) >= .5)
                    _lastProgress = _clock.GetUtcNow();
            }
            logger.Info("hunt.free.approach", new Dictionary<string, object?>
            {
                ["targetId"] = id, ["result"] = moved.ToString(), ["waypoints"] = route.Waypoints.Count,
                ["reason"] = stopReason, ["elapsedMs"] = _clock.GetElapsedTime(started).TotalMilliseconds
            });
            if (moved == HuntMove.Blocked) Exclude(id);
            return;
        }

        SetState(HuntState.Acquire);
        var faced = await game.FaceAsync(frame, position, (current, cancellation) =>
            _clock.GetUtcNow() < nextScan ? Task.FromResult(true) : RefreshTargetAsync(current, cancellation), token).ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived) return;

        var nowFacing = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (nowFacing.Session != frame.Session || nowFacing.Life != HuntLife.Alive ||
            !await RefreshTargetAsync(nowFacing, token).ConfigureAwait(false) ||
            !InAcquireRange(nowFacing, latest) ||
            ((latest != position || nowFacing.Position.Point != frame.Position.Point) &&
                FreeNavigation.FindDirect(nowFacing.Position, [latest], token) < 0)) return;

        if (nowFacing.Target.Id == id && nowFacing.Target is { Eligible: true, Health: > 0 })
        {
            _selectedAt = _clock.GetUtcNow();
            return;
        }
        if (await game.TryInputAsync(nowFacing, HuntInput.SelectEnemy, token).ConfigureAwait(false))
        {
            _freeSelectAttempts++;
            _selectedAt = _clock.GetUtcNow();
            LogFreeSelection("sent", nowFacing.Target.Id, _clock.GetElapsedTime(started));
        }
        else
        {
            LogFreeSelection("input_rejected", nowFacing.Target.Id, _clock.GetElapsedTime(started));
            Exclude(id);
        }

        async Task<bool> RefreshTargetAsync(HuntWorld current, CancellationToken cancellation)
        {
            nextScan = _clock.GetUtcNow() + MovingScanInterval;
            var snapshot = await game.ReadMonstersAsync(cancellation).ConfigureAwait(false);
            var target = snapshot.Session == current.Session ? snapshot.Units.FirstOrDefault(unit => unit.Id == id) : null;
            if (target is not null && IsSelectable(current, target) && (!_nominatedDefense || current.IsDefenseTarget(target)))
            {
                if (HasHigherCombatPriority(current, target, snapshot.Units))
                {
                    stopReason = "defense_priority";
                    return false;
                }
                latest = target.Position!.Value;
                if (RouteFollower.Distance(latest, position) < TargetDriftLimit) return true;
                stopReason = "target_moved";
            }
            else
                stopReason = "target_unavailable";
            return false;
        }
    }

    private void FinishFreeSelectionAttempt(HuntWorld frame, DateTimeOffset pressed)
    {
        LogFreeSelection(frame.Target.Id == Guid.Empty ? "no_target" :
            frame.Target.Id == _nominated ? "target_invalid" : "wrong_target", frame.Target.Id, _clock.GetUtcNow() - pressed);
        if (_freeSelectAttempts >= SelectAttemptLimit) Exclude(_nominated);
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

    private static double Distance(HuntWorld frame, HuntRoutePoint point) => RouteFollower.Distance(frame.Position.Point, point);

    private async Task<HuntMonsters> ReadNearbySnapshotAsync(HuntWorld frame, CancellationToken token)
    {
        var now = _clock.GetUtcNow();
        foreach (var id in _skipped.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
            _skipped.Remove(id);
        var snapshot = await game.ReadMonstersAsync(token).ConfigureAwait(false);
        if (snapshot.Session == frame.Session) ReportPetCandidate(frame, snapshot.Units);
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
            _ when frame.IsDefenseTarget(target) => _skipped.ContainsKey(target.Id) ? "temporarily_excluded" : "defense",
            _ when IsFreeHunt && !settings.FreeHunt.Allows(frame.PlayerLevel, target.Level) => "level_out_of_range",
            _ when !MatchesTargetNames(target) => "name_filtered",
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

    private async Task ExploreAsync(HuntWorld frame, CancellationToken token)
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
        var options = FreeNavigation.PlanLocal(frame.Position, destinations, projectGround: true, token);
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        var route = options.OfType<CoordinateRoute>()
            .Where(option => option.Waypoints.Count != 0 && option.Length >= 10)
            .MinBy(option => option.Length);
        if (route is null)
        {
            _nextExploration = _clock.GetUtcNow() + ExplorationRetry;
            if (_recentExploration.Count > 1) _recentExploration.Dequeue();
            await TryRecoverNavigationAsync(frame, null, KeepExploringAsync, token).ConfigureAwait(false);
            return;
        }

        var result = await FollowFreeRouteAsync(frame, route, KeepExploringAsync, token).ConfigureAwait(false);
        if (result is HuntMove.Arrived or HuntMove.Blocked)
            RememberExploration(ExplorationCell(route.Waypoints[^1]));
        if (result == HuntMove.Blocked)
            await TryRecoverNavigationAsync(frame, route.Waypoints[^1], KeepExploringAsync, token).ConfigureAwait(false);

        async Task<bool> KeepExploringAsync(HuntWorld next, CancellationToken cancellation)
        {
            if (_clock.GetUtcNow() < nextScan) return true;
            nextScan = _clock.GetUtcNow() + MovingScanInterval;
            var snapshot = await ReadNearbySnapshotAsync(next, cancellation).ConfigureAwait(false);
            return snapshot.Session == next.Session && !snapshot.Units.Any(unit => next.IsDefenseTarget(unit) || IsSelectable(next, unit));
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
        var target = frame.Target.Id;
        var latestPosition = position;
        var plannedPosition = position;
        var progress = frame.Position.Point;
        var nextReplan = _clock.GetUtcNow() + MovingScanInterval;
        var route = FreeNavigation.PlanLocal(frame.Position, [position], projectGround: false, token)[0];
        string? reason = null;
        var replans = 0;
        SetState(HuntState.Approach);
        var moved = route is { Waypoints.Count: > 0 }
            ? await FollowFreeRouteAsync(frame, route, KeepApproachingAsync, token, refreshRoute: RefreshRoute).ConfigureAwait(false)
            : HuntMove.Blocked;
        logger.Info("hunt.combat.approach", new Dictionary<string, object?>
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
        });
        if (moved is HuntMove.Blocked or HuntMove.Arrived || reason == "stalled") Exclude(target);

        async Task<bool> KeepApproachingAsync(HuntWorld current, CancellationToken cancellation)
        {
            if (current.Target.Id != target || current.Target is not { Eligible: true, Health: > 0, Position: { } observed })
            {
                reason = "target_invalid";
                return false;
            }
            if (EnteredHunterMeleeRange(current))
            {
                reason = "melee_distance";
                return false;
            }
            latestPosition = observed;

            var now = _clock.GetUtcNow();
            if (current.Target.Health < _health) _lastProgress = now;
            _health = current.Target.Health;
            if (Distance(current, progress) >= .5)
            {
                progress = current.Position.Point;
                _lastProgress = now;
            }
            if (now - _lastProgress >= TargetTimeout)
            {
                reason = "stalled";
                return false;
            }

            var combat = RangedCombatFrame(await game.ReadAsync(cancellation).ConfigureAwait(false));
            if (combat.Session == current.Session && combat.Target == target && combat.ShouldApproach) return true;
            reason = combat.Session == current.Session && combat.Target == target && combat.HasReadySkill
                ? "skill_ready" : "combat_changed";
            return false;
        }

        CoordinateRoute? RefreshRoute(RoutePosition current, bool atEnd, CancellationToken cancellation)
        {
            var drift = RouteFollower.Distance(latestPosition, plannedPosition);
            var now = _clock.GetUtcNow();
            if (atEnd ? drift < .5 : drift < TargetDriftLimit || now < nextReplan) return null;

            plannedPosition = latestPosition;
            nextReplan = now + MovingScanInterval;
            replans++;
            var updated = FreeNavigation.PlanLocal(current, [plannedPosition], projectGround: false, cancellation)[0];
            if (updated is { Waypoints.Count: > 0 }) return updated;
            reason = "replan_blocked";
            return updated ?? new(current.MapId, current.Point, [], 0);
        }
    }

    private Task<HuntMove> MoveToCombatPointAsync(HuntWorld frame, HuntRoutePoint destination, decimal reach,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token)
    {
        if (!IsFreeHunt) return MoveAsync(frame, SinglePoint(frame, destination, reach), keepMoving, token);
        var route = FreeNavigation.PlanLocal(frame.Position, [destination], projectGround: false, token)[0];
        return route is null ? Task.FromResult(HuntMove.Blocked) : FollowFreeRouteAsync(frame, route, keepMoving, token);
    }

    private async Task<HuntMove> FollowFreeRouteAsync(HuntWorld frame, CoordinateRoute route,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token, decimal? targetRange = null,
        Func<RoutePosition, bool, CancellationToken, CoordinateRoute?>? refreshRoute = null)
    {
        if (route.Waypoints.Count == 0) return HuntMove.Arrived;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            RouteFollower.Distance(current.Position.Point, route.Start) > 1.5)
            return HuntMove.Interrupted;
        var request = route.ToWalkRequest() with { RefreshRoute = refreshRoute };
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
            return await MoveAsync(current, request, keepMoving, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (!token.IsCancellationRequested && error.InnerException is not AggregateException)
        {
            logger.Warn("hunt.free.move_blocked", new Dictionary<string, object?>
                { ["state"] = State, ["reason"] = error.Message });
            return HuntMove.Blocked;
        }
    }

    private sealed record FreeCandidate(NearbyMonster Monster, CoordinateRoute? Route);
}
