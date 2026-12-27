using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan SmartScanInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan SmartPlanInterval = TimeSpan.FromMilliseconds(500);
    private const int SmartPlanBatch = 3;
    private const int SmartPlanLimit = 24;
    private static readonly TimeSpan SmartPlanningBudget = TimeSpan.FromMilliseconds(50);
    private const double SmartReverseGain = 4;
    private const double SmartSwitchGain = 2;
    private const double RunYardsPerSecond = 7;
    private const double PreferenceMargin = RunYardsPerSecond * .2;
    private static readonly TimeSpan SmartReturnWindow = TimeSpan.FromSeconds(1);
    private (SkillGameSession Session, Guid From, Guid To, long Started)? _lastSmartChange;
    private double SmartRange => _snap.Melee ? settings.MeleeReach :
        (double)Math.Min(settings.TargetAcquireDistance, settings.AttackDistance);

    private FreeCandidate? SmartShot(HuntWorld frame, NearbyMonster unit, HuntMonsterObstacles obstacles,
        MonsterView? view, CancellationToken token)
    {
        if (_snap.Melee) return null;
        var point = unit.Position!.Value;
        if (PathRecordingBuffer.Distance(frame.Position.Point, point) > SmartRange || obstacles.Blocks(frame.Position.Point, point) ||
            !CanPlanShot(frame, view, point, token, out var mouse)) return null;
        return new(unit, null, DirectShot: true, MouseAvailable: mouse, AttackWalk: 0);
    }

    // Candidates are already filtered by area, safety and combat/name priority.
    private FreeCandidate? FindSmartTarget(HuntWorld frame, IEnumerable<NearbyMonster> group,
        HuntMonsterObstacles obstacles, MonsterView? view, CancellationToken token, bool excludeUnreachable,
        FreeCandidate? current = null, bool immediateOnly = false, IReadOnlyList<NearbyMonster>? environment = null, Action<FreeCandidate>? observeAlternative = null)
    {
        var origin = frame.Position.Point;
        var ordered = group.OrderBy(unit => Math.Max(0, PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value) - SmartRange)
            + obstacles.PatrolPenalty(origin, unit.Position!.Value)).ThenBy(unit => PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value))
            .ThenBy(unit => unit.Id).ToArray();
        // Keep a vetoed target as a fallback
        // if the other candidates turn out to be unreachable.
        FreeCandidate? fallback = null;
        var compareOther = current is null && HasDeferredSelections(frame) && ordered.Length > 1 &&
            settings.FreeHunt.Allows(frame.PlayerLevel, ordered[0].Level) &&
            ordered.Any(unit => !_selectionDeferred.ContainsKey(unit.Id));
        bool Deferred(NearbyMonster unit) => compareOther && _selectionDeferred.ContainsKey(unit.Id);
        if (compareOther) ordered = ordered.OrderBy(Deferred).ToArray();
        // Never reroll an approach or reprioritize clearing a low-level aggressor.
        var style = current is null && _nominated == Guid.Empty && _engaged == Guid.Empty &&
            ordered.Length > 1 && settings.FreeHunt.Allows(frame.PlayerLevel, ordered[0].Level)
            ? CombatStyle(frame, ordered[0].Id) : default;
        var score = (collectTargets || targetModel != null) && environment != null && settings.Mode == HuntMode.Free &&
            !settings.ContestMonster && current == null && _nominated == Guid.Empty && _engaged == Guid.Empty &&
            frame.PlayerHealth is { Current: > 0, Maximum: > 0 };
        var preference = style is { Enabled: true, Targeting: true };
        List<FreeCandidate>? options = score || preference ? new(SmartPlanLimit) : null;
        FreeCandidate Decide(FreeCandidate original)
        {
            // Keep model and preference choices inside the same distance band.
            var nearest = original.DirectShot ? PathRecordingBuffer.Distance(origin, original.Monster.Position!.Value)
                : options!.Min(o => o.AttackWalk!.Value);
            options!.RemoveAll(o => original.DirectShot
                ? PathRecordingBuffer.Distance(origin, o.Monster.Position!.Value) > nearest
                : o.AttackWalk > nearest + PreferenceMargin);
            var baseline = preference ? PreferredTarget(frame,view,obstacles,original,options!,style) : original;
            return score ? RankNearby(frame,baseline,options!,environment!,obstacles) : baseline;
        }
        var started = System.Diagnostics.Stopwatch.StartNew();
        var shots = 0;
        foreach (var unit in ordered.Where(u => !_snap.Melee &&
                     PathRecordingBuffer.Distance(origin, u.Position!.Value) <= SmartRange)
                 .OrderBy(Deferred).ThenBy(u => PathRecordingBuffer.Distance(origin, u.Position!.Value)))
        {
            token.ThrowIfCancellationRequested();
            if (shots >= SmartPlanLimit || shots >= SmartPlanBatch && started.Elapsed >= SmartPlanningBudget) break;
            shots++;
            if (options is { Count: > 0 } &&
                PathRecordingBuffer.Distance(origin, unit.Position!.Value) >
                PathRecordingBuffer.Distance(origin, options[0].Monster.Position!.Value)) break;
            if (SmartShot(frame, unit, obstacles, view, token) is not { } shot) continue;
            if (Deferred(unit)) { fallback ??= shot; continue; }
            if (options is null) return shot;
            options.Add(shot);
            if (!score && !preference && targetModel == null && placeModel == null && respawnModel == null) return Decide(shot);
        }
        if (options is { Count: > 0 }) return Decide(options[0]);
        if (immediateOnly) return null;

        var best = current;
        var bestCost = current?.AttackWalk ?? double.PositiveInfinity;
        var detours = new List<NearbyMonster>(SmartPlanBatch);
        var planned = 0;
        // Only a lower bound can rule out the next route. A wall can make the first
        // batch much more expensive than a slightly farther, unobstructed target.
        foreach (var unit in ordered.OrderByDescending(unit => unit.Id == _nominated && !Deferred(unit)))
        {
            token.ThrowIfCancellationRequested();
            if (fallback is not null && Deferred(unit)) continue;
            var target = unit.Position!.Value;
            var lower = Math.Max(0, PathRecordingBuffer.Distance(origin, target) - SmartRange)
                + obstacles.PatrolPenalty(origin, target);
            if (lower > bestCost + PreferenceMargin) continue;
            if (planned >= SmartPlanLimit || planned >= SmartPlanBatch && started.Elapsed >= SmartPlanningBudget) break;
            if (CanReachFreeTargetDirectly(frame, target, obstacles, token)) Consider(unit, null);
            else detours.Add(unit);
            if (++planned % SmartPlanBatch == 0) FlushDetours();
        }
        FlushDetours();
        return best is not null && options is { Count: > 0 } ? Decide(best) : best ?? fallback;

        void FlushDetours()
        {
            if (detours.Count == 0) return;
            var routes = FreeNavigation.PlanLocal(frame.Position, detours.Select(u => u.Position!.Value).ToArray(),
                projectGround: false, token, obstacles);
            for (var i = 0; i < detours.Count; i++)
            {
                if (routes[i] is { Waypoints.Count: > 0 } route && !obstacles.Blocks(route)) Consider(detours[i], route);
                else if (excludeUnreachable && obstacles.Circles.Count == 0) Skip(detours[i].Id);
            }
            detours.Clear();
        }

        void Consider(NearbyMonster unit, CoordinateRoute? route)
        {
            var target = unit.Position!.Value;
            var walk = AttackWalk(frame, target, route?.Waypoints ?? [target], 0, obstacles, token);
            var candidate = new FreeCandidate(unit, route, AttackWalk: walk);
            if (Deferred(unit)) { fallback ??= candidate; return; }
            options?.Add(candidate);
            var aim = route is { Waypoints.Count: > 0 } ? route.Waypoints[0] : target;
            var turn = settings.SmoothNavigation && unit.Id != _nominated ? TurnCost(origin, aim, frame.ForwardYaw) : 0;
            var cost = walk + turn;
            candidate = candidate with { DecisionCost = cost };
            observeAlternative?.Invoke(candidate);
            if (current?.AttackWalk is { } previous)
            {
                var reverse = _lastSmartChange is { } last && last.Session == frame.Session &&
                    last.From == unit.Id && last.To == current.Monster.Id && _clock.GetElapsedTime(last.Started) < SmartReturnWindow;
                var required = reverse ? SmartReverseGain : SmartSwitchGain;
                if (walk + required > previous)
                {
                    if (walk < previous)
                        logger.Info("hunt.smart.retain", new Dictionary<string, object?>
                        {
                            ["targetId"] = current.Monster.Id, ["candidateId"] = unit.Id,
                            ["remaining"] = previous, ["candidateWalk"] = walk,
                            ["turnCost"] = turn, ["requiredGain"] = required, ["reverse"] = reverse
                        });
                    return;
                }
            }
            if (cost < bestCost)
            {
                bestCost = cost;
                best = candidate;
            }
        }
    }

    private FreeCandidate PreferredTarget(HuntWorld frame, MonsterView? view, HuntMonsterObstacles obstacles,
        FreeCandidate baseline, List<FreeCandidate> options, CombatPreferences style)
    {
        if (options.Count < 2 || baseline.Route is { CanReplanGround: false }) return baseline;
        var origin = frame.Position.Point;
        var original = baseline.Monster.Position!.Value;
        var distance = PathRecordingBuffer.Distance(origin, original);
        var anchor = CurrentCenter;
        var walk = baseline.AttackWalk!.Value;
        // Movement callbacks set ForwardYaw. At rest reuse the already published
        // selection view if present, without requesting it from keyboard-only modes.
        var heading = frame.ForwardYaw;
        if (heading is null && view?.Camera.Forward is { } forward && (forward.X != 0 || forward.Y != 0))
            heading = Math.Atan2(forward.Y, forward.X) * 180 / Math.PI;
        var aim = baseline.Route?.Waypoints[0] ?? original;
        // With no view the angle between the two approaches bounds the extra
        // turn. Use this only for the cost limit, never to infer a preference.
        var knownHeading = heading is { } yaw && double.IsFinite(yaw);
        if (!knownHeading) heading = Bearing(origin, aim);
        var turn = TurnCost(origin, aim, heading);
        var selected = baseline;
        var selectedCost = walk + turn;
        var bestGain = 0d;
        FreeCandidate? alternative = null;
        var count = 1;
        foreach (var option in options)
        {
            if (option == baseline || option.MouseAvailable != baseline.MouseAvailable ||
                option.Monster.Aggressive != baseline.Monster.Aggressive ||
                option.Route is { CanReplanGround: false }) continue;
            var point = option.Monster.Position!.Value;
            var candidateDistance = PathRecordingBuffer.Distance(origin, point);
            var candidateWalk = option.AttackWalk!.Value;
            var candidateTurn = TurnCost(origin, option.Route?.Waypoints[0] ?? point, heading);
            // Bound extra walking even when a shorter turn would compensate for it.
            if (candidateDistance > distance + PreferenceMargin || candidateWalk > walk + PreferenceMargin ||
                candidateWalk + candidateTurn > walk + turn + PreferenceMargin ||
                obstacles.PatrolPenalty(origin, point) > 0) continue;
            count++;
            alternative ??= option;
            var towardCenter = anchor is not null && anchor.MapId == frame.Position.MapId
                ? PathRecordingBuffer.Distance(anchor.Point, original) - PathRecordingBuffer.Distance(anchor.Point, point) : 0;
            var gain = (distance - candidateDistance) * style.Distance / 100 +
                (walk - candidateWalk) * (.25 + style.Engage / 100d) +
                (knownHeading ? Math.Clamp(turn - candidateTurn, -2, 2) * style.Direction / 100 : 0) +
                Math.Clamp(towardCenter, -2, 2) * style.Center / 100;
            if (gain <= bestGain) continue;
            bestGain = gain;
            selected = option;
            selectedCost = candidateWalk + candidateTurn;
        }
        if (count > 1 && !settings.ContestMonster && settings.Mode == HuntMode.Free &&
            (selected == baseline ? alternative : baseline) is { } other &&
            learning?.PreferAlternative(frame, selected.Monster, other.Monster, selected.DirectShot) == true)
        {
            selected = other;
            selectedCost = other.AttackWalk!.Value +
                TurnCost(origin, other.Route?.Waypoints[0] ?? other.Monster.Position!.Value, heading);
        }
        if (count > 1)
            logger.Info("hunt.smart.preference", new Dictionary<string, object?>
            {
                ["baselineId"] = baseline.Monster.Id, ["targetId"] = selected.Monster.Id,
                ["candidates"] = count, ["direct"] = baseline.DirectShot, ["switch"] = selected != baseline,
                ["headingKnown"] = knownHeading,
                ["baselineCost"] = Math.Round(walk + turn, 2), ["selectedCost"] = Math.Round(selectedCost, 2)
            });
        return selected;
    }

    private static double Bearing(HuntRoutePoint from, HuntRoutePoint aim) =>
        Math.Atan2((double)(aim.Y - from.Y), (double)(aim.X - from.X)) * 180 / Math.PI;

    private static double TurnCost(HuntRoutePoint from, HuntRoutePoint aim, double? heading)
    {
        if (heading is not { } yaw || !double.IsFinite(yaw)) return 0;
        if (from.X == aim.X && from.Y == aim.Y) return 0;
        return Math.Abs(RouteFollower.ShortestYaw(Bearing(from, aim) - yaw)) / 180;
    }

    private async Task<FreeCandidate?> BetterTargetAsync(HuntWorld frame, NearbyMonster original,
        IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles, IReadOnlyList<HuntRoutePoint> route,
        int nextPoint, bool plan, CancellationToken token, bool surveyComplete)
    {
        var rank = _monsterRanks.GetValueOrDefault(original.Name, int.MaxValue);
        var deferred = HasDeferredSelections(frame);
        var candidates = SelectFreeHuntCandidates(frame, nearby, obstacles).Where(unit =>
            unit.Id != original.Id && frame.CombatPriority(unit) == 0 && !(deferred && _selectionDeferred.ContainsKey(unit.Id)) &&
            _monsterRanks.GetValueOrDefault(unit.Name, int.MaxValue) == rank &&
            (!settings.PreferAggressiveMonster || unit.Aggressive == original.Aggressive) &&
            (plan || PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value) <= SmartRange)).ToArray();
        if (candidates.Length == 0) return null;
        var started = _clock.GetTimestamp();
        var view = candidates.Any(unit => PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value) <= SmartRange)
            ? await SelectionViewAsync(frame, token).ConfigureAwait(false) : null;
        var remaining = plan ? AttackWalk(frame, original.Position!.Value, route, nextPoint, obstacles, token) : (double?)null;
        FreeCandidate? alternative = null;
        void ObserveAlternative(FreeCandidate candidate)
        {
            if (candidate.Monster.Id != original.Id && candidate.DecisionCost != null &&
                (alternative == null || candidate.DecisionCost < alternative.DecisionCost))
                alternative = candidate;
        }
        var better = FindSmartTarget(frame, candidates, obstacles, view, token, false,
            new(original, null, AttackWalk: remaining), immediateOnly: !plan,
            observeAlternative: collectTargets && plan ? ObserveAlternative : null);
        if (_retainedApproach is not { Costs.ModelVeto: true } && better?.Monster.Id == original.Id &&
            remaining is >= 0 and < 100000 &&
            alternative?.AttackWalk is >= 0 and < 100000 && _initiatedTarget == original.Id &&
            MatchesLowAggressorPriority(frame, alternative.Monster, Guid.Empty, nearby, obstacles))
            _retainedApproach = new(game.WorldGeneration, original.Id,
                new(remaining.Value, alternative.AttackWalk.Value) { DecisionCost = alternative.DecisionCost }, surveyComplete);
        var change = better is not null && better.Monster.Id != original.Id &&
            MatchesLowAggressorPriority(frame, better.Monster, Guid.Empty, nearby, obstacles);
        if (change || plan)
            logger.Info("hunt.smart.compare", new Dictionary<string, object?>
            {
                ["targetId"] = original.Id, ["candidateId"] = better?.Monster.Id, ["switch"] = change,
                ["remaining"] = remaining, ["candidateWalk"] = better?.AttackWalk,
                ["planningMs"] = _clock.GetElapsedTime(started).TotalMilliseconds
            });
        if (!change || better is null) return null;
        return better with { PreviousWalk = remaining };
    }

    // Intersect each walking segment with the 3D range sphere, then probe sight inside it.
    // Keep the original route intact for doors, jumps and movement confirmation.
    private double AttackWalk(HuntWorld frame, HuntRoutePoint target, IReadOnlyList<HuntRoutePoint> points,
        int index, HuntMonsterObstacles obstacles, CancellationToken token)
    {
        var start = frame.Position.Point;
        var cost = obstacles.PatrolPenalty(start, target);
        var probes = 12;
        for (; index < points.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var end = points[index];
            var length = PathRecordingBuffer.Distance(start, end);
            if (length < .001) continue;
            var a = PathRecordingBuffer.Distance(start, target);
            var b = PathRecordingBuffer.Distance(end, target);
            var along = (a * a + length * length - b * b) / (2 * length);
            var square = SmartRange * SmartRange - a * a + along * along;
            if (square >= 0 && probes > 0)
            {
                var half = Math.Sqrt(square);
                var exit = Math.Min(length, along + half);
                for (var d = Math.Max(0, along - half); d <= exit && probes > 0; d = Math.Min(exit, d + 1))
                {
                    var t = (decimal)(d / length);
                    var point = new HuntRoutePoint(start.X + t * (end.X - start.X),
                        start.Y + t * (end.Y - start.Y), start.Z + t * (end.Z - start.Z));
                    probes--;
                    if (!obstacles.Blocks(point, target) &&
                        FreeNavigation.CheckAttackSight(frame.Position with { Point = point }, target, token) == AttackSight.Clear)
                        return cost + d;
                    if (d >= exit) break;
                }
            }
            cost += length;
            start = end;
        }
        return cost;
    }
}
