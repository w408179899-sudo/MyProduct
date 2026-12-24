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
    private const int SmartPlanLimit = 3;
    private const double SmartSwitchGain = 3;
    private const double RunYardsPerSecond = 7;
    private static readonly TimeSpan SmartReturnWindow = TimeSpan.FromSeconds(3);
    private (SkillGameSession Session, Guid From, Guid To, long Started)? _lastSmartChange;
    private double SmartRange => (double)Math.Min(settings.TargetAcquireDistance, settings.AttackDistance);

    private FreeCandidate? SmartShot(HuntWorld frame, NearbyMonster unit, HuntMonsterObstacles obstacles,
        MonsterView? view, CancellationToken token)
    {
        var point = unit.Position!.Value;
        if (PathRecordingBuffer.Distance(frame.Position.Point, point) > SmartRange || obstacles.Blocks(frame.Position.Point, point) ||
            !CanPlanShot(frame, view, point, token, out var mouse)) return null;
        return new(unit, null, DirectShot: true, MouseAvailable: mouse, AttackWalk: 0);
    }

    // Candidates are already filtered by area, safety and combat/name priority.
    private FreeCandidate? FindSmartTarget(HuntWorld frame, IEnumerable<NearbyMonster> group,
        HuntMonsterObstacles obstacles, MonsterView? view, CancellationToken token, bool excludeUnreachable,
        FreeCandidate? current = null, bool immediateOnly = false)
    {
        var origin = frame.Position.Point;
        var ordered = group.OrderBy(unit => Math.Max(0, PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value) - SmartRange)
            + obstacles.PatrolPenalty(origin, unit.Position!.Value)).ThenBy(unit => PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value))
            .ThenBy(unit => unit.Id).ToArray();
        foreach (var unit in ordered.Take(SmartPlanLimit))
            if (SmartShot(frame, unit, obstacles, view, token) is { } shot) return shot;
        if (immediateOnly) return null;

        var best = current;
        var retained = current;
        var bestCost = current?.AttackWalk ?? double.PositiveInfinity;
        var budget = current is null ? SmartPlanLimit : SmartPlanLimit - 1;
        var detours = new List<NearbyMonster>();
        foreach (var unit in ordered.OrderByDescending(unit => unit.Id == _nominated))
        {
            var target = unit.Position!.Value;
            if (PathRecordingBuffer.Distance(frame.Position.Point, target) - SmartRange > bestCost) continue;
            if (CanReachFreeTargetDirectly(frame, target, obstacles, token)) Consider(unit, null);
            else detours.Add(unit);
            if (--budget == 0) break;
        }
        if (detours.Count != 0)
        {
            var routes = FreeNavigation.PlanLocal(frame.Position, detours.Select(u => u.Position!.Value).ToArray(),
                projectGround: false, token, obstacles);
            for (var i = 0; i < detours.Count; i++)
            {
                if (routes[i] is { Waypoints.Count: > 0 } route && !obstacles.Blocks(route)) Consider(detours[i], route);
                else if (excludeUnreachable && obstacles.Circles.Count == 0) Skip(detours[i].Id);
            }
        }
        if (retained?.AttackWalk is { } remaining && bestCost + SmartSwitchGain > remaining)
            return retained;
        return best;

        void Consider(NearbyMonster unit, CoordinateRoute? route)
        {
            var target = unit.Position!.Value;
            var walk = AttackWalk(frame, target, route?.Waypoints ?? [target], 0, obstacles, token);
            var candidate = new FreeCandidate(unit, route, AttackWalk: walk);
            if (unit.Id == _nominated) retained = candidate;
            var cost = walk;
            if (settings.SmoothNavigation && unit.Id != _nominated)
            {
                // Price only the change of approach. Reach and visibility always use the
                // real position, and immediate shots have already returned above.
                var aim = route is { Waypoints.Count: > 0 } ? route.Waypoints[0] : target;
                var turnCost = TurnCost(frame, aim);
                // For the last pair, require another two seconds of savings to reverse
                // a recent choice. A much shorter path can still win immediately.
                var returnCost = _lastSmartChange is { } last && last.Session == frame.Session &&
                    last.From == unit.Id && last.To == _nominated && _clock.GetElapsedTime(last.Started) < SmartReturnWindow
                    ? 2 * RunYardsPerSecond : 0;
                cost += turnCost + returnCost;
                if (current?.AttackWalk is { } previous && walk + SmartSwitchGain <= previous && cost + SmartSwitchGain > previous)
                    logger.Info("hunt.smart.retain", new Dictionary<string, object?>
                    {
                        ["targetId"] = current.Monster.Id, ["candidateId"] = unit.Id,
                        ["remaining"] = previous, ["candidateWalk"] = walk,
                        ["turnCost"] = turnCost, ["returnCost"] = returnCost
                    });
            }
            if (cost < bestCost)
            {
                bestCost = cost;
                best = candidate;
            }
        }
    }

    private static double TurnCost(HuntWorld frame, HuntRoutePoint aim)
    {
        if (frame.ForwardYaw is not { } yaw || !double.IsFinite(yaw)) return 0;
        var from = frame.Position.Point;
        if (from.X == aim.X && from.Y == aim.Y) return 0;
        var bearing = Math.Atan2((double)(aim.Y - from.Y), (double)(aim.X - from.X)) * 180 / Math.PI;
        // ~7 yd/s and ~75 degrees/s for stationary corrections on the observed client.
        return Math.Abs(RouteFollower.ShortestYaw(bearing - yaw)) * RunYardsPerSecond / 75;
    }

    private async Task<FreeCandidate?> BetterTargetAsync(HuntWorld frame, NearbyMonster original,
        IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles, IReadOnlyList<HuntRoutePoint> route,
        int nextPoint, bool plan, CancellationToken token)
    {
        var rank = _monsterRanks.GetValueOrDefault(original.Name, int.MaxValue);
        var candidates = SelectFreeHuntCandidates(frame, nearby, obstacles).Where(unit =>
            unit.Id != original.Id && frame.CombatPriority(unit) == 0 &&
            _monsterRanks.GetValueOrDefault(unit.Name, int.MaxValue) == rank &&
            (!settings.PreferAggressiveMonster || unit.Aggressive == original.Aggressive) &&
            (plan || PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value) <= SmartRange)).ToArray();
        if (candidates.Length == 0) return null;
        var started = _clock.GetTimestamp();
        var view = candidates.Any(unit => PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value) <= SmartRange)
            ? await SelectionViewAsync(frame, token).ConfigureAwait(false) : null;
        var remaining = plan ? AttackWalk(frame, original.Position!.Value, route, nextPoint, obstacles, token) : (double?)null;
        var better = FindSmartTarget(frame, candidates, obstacles, view, token, false,
            new(original, null, AttackWalk: remaining), immediateOnly: !plan);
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
        if (settings.SmoothNavigation)
            _lastSmartChange = (frame.Session, original.Id, better.Monster.Id, _clock.GetTimestamp());
        return better;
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
