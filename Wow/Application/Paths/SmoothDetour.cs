using System.Diagnostics;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using static Wow.Application.Paths.RouteFollower;

namespace Wow.Application.Paths;

// Bounded A* over the already published surface. Only the movement thread may adopt a result.
internal sealed class SmoothDetour(SmoothGround ground, IAppLogger? logger, CancellationToken token) : IDisposable
{
    private readonly GroundTrace _check = ground.Open();
    private Task<Plan>? _pending;
    private CancellationTokenSource? _pendingStop;
    private long _last;
    private int _applied;
    internal void Invalidate()
    {
        _pending = null;
        _pendingStop?.Cancel();
        _pendingStop?.Dispose();
        _pendingStop = null;
    }

    private sealed record Plan(RoutePosition Origin, int Resume, HuntRoutePoint[]? Points, double Milliseconds, string? Failure);

    // Select a local rejoin point even if the current leg is one long straight. For an
    // inserted point, require a continuous link to the original next vertex on its floor.
    private static (HuntRoutePoint Goal, int Resume)? Rejoin(HuntRoutePoint start,
        IReadOnlyList<HuntRoutePoint> path, int index, GroundTrace trace, HuntMonsterObstacles live, SmoothGround ground)
    {
        for (var i = index; i < path.Count; i++)
        {
            var goal = path[i];
            var distance = Distance(start, goal);
            if (distance > 155)
            {
                var a = i == index ? start : path[i - 1];
                var length = Distance(a, goal);
                if (length < 1) return null;
                var fraction = (decimal)Math.Clamp((90 - Distance(start, a)) / length, .05, .95);
                var p = new HuntRoutePoint(a.X + fraction * (goal.X - a.X),
                    a.Y + fraction * (goal.Y - a.Y), a.Z + fraction * (goal.Z - a.Z));
                if (Distance(start, p) <= 155 && trace(p, p) is { } hit &&
                    trace(hit.End, goal) is { } next && Math.Abs(next.End.Z - goal.Z) < .8m &&
                    !live.Blocks(hit.End, goal)) return (hit.End, i);
                return null;
            }
            if (ground.CenteredCorners.Contains(goal))
                return live.Blocks(goal, goal) ? null : (goal, i + 1);
            if ((distance >= 80 || i == path.Count - 1) && !live.Blocks(goal, goal))
                return (goal, i + 1);
        }
        return null;
    }

    // A group can enter the view already inside the movement guard's look-ahead.
    // Only authorize continued walking if the whole replacement has been proved in time.
    internal sealed class Immediate(SmoothGround ground, Func<HuntMonsterObstacles> hazards, MovingHazards? motion = null)
    {
        private readonly GroundTrace _trace = ground.Open();
        private CoordinateRoute? _replacement;
        private HuntRoutePoint[]? _pendingResume;
        private HuntRoutePoint[]? _resume;
        private HuntRoutePoint _refuge;
        private int _retreats;
        private int _tries;
        internal void Invalidate()
        {
            _replacement = null;
            _pendingResume = null;
        }

        internal bool Retreating => _resume is not null;

        internal bool ContinueRetreat(RoutePosition position, bool closing)
        {
            var from = position.Point;
            var live = hazards();
            var path = _resume!;
            var gap = live.Clearance(from);
            var remaining = Distance(from, _refuge);
            if (motion?.Intercepts(from, _refuge) == true) return TryRetreat(position, path, 0);
            if (!closing && (gap >= 9 || live.Circles.Count == 0) &&
                !live.Blocks(path[^1], path[^1]) && Plan(position, path, 0)) return true;

            // Keep the same refuge while turning and walking. Extend the retreat only
            // when the moving front is still gaining or the original exit is cut off.
            var refugeGap = live.Clearance(_refuge);
            if (closing && remaining is > 1 and <= 7 && refugeGap < 6 && TryRetreat(position, path, 0)) return true;
            if (remaining <= 1 && (!closing || refugeGap >= 6) && gap > 2) return true;
            if (remaining > 1 && !live.Blocks(from, _refuge) &&
                (!closing || refugeGap > gap + 1)) return true;
            return TryRetreat(position, path, 0);
        }

        internal bool TryRetreat(RoutePosition position, IReadOnlyList<HuntRoutePoint> path, int index)
        {
            if (_retreats >= 3 || index >= path.Count) return false;
            var from = position.Point;
            var live = hazards();
            var initial = live.Clearance(from);
            var best = double.NegativeInfinity;
            HuntRoutePoint? refuge = null;
            // Check a full turn, including the path behind the character. Score the
            // worst clearance along each ray and never trade a safe start for a shortcut.
            // An oblique bridge can fall entirely between two rays. Include the
            // reverse of the current leg, subject to exactly the same clearance checks.
            for (var i = 0; i <= 24; i++)
            {
                var angle = i == 24
                    ? Math.Atan2((double)(from.Y - path[index].Y), (double)(from.X - path[index].X))
                    : i * Math.PI / 12;
                var dx = (decimal)Math.Cos(angle);
                var dy = (decimal)Math.Sin(angle);
                ReadOnlySpan<int> lengths = [15, 10, 6, 3];
                foreach (var length in lengths)
                {
                    var aim = new HuntRoutePoint(from.X + dx * length, from.Y + dy * length, from.Z);
                    if (motion?.Intercepts(from, aim) == true || _trace(from, aim) is not { Clearance: > .3 } hit ||
                        Math.Abs(hit.End.Z - from.Z) > 2.5m || live.Blocks(from, hit.End)) continue;
                    var end = live.Clearance(hit.End);
                    if (!double.IsFinite(end) || end < initial + Math.Min(1.5, length * .3)) continue;
                    var half = new HuntRoutePoint((from.X + hit.End.X) / 2, (from.Y + hit.End.Y) / 2, from.Z);
                    if (_trace(from, half) is not { } middle || live.Blocks(from, middle.End) ||
                        live.Blocks(middle.End, hit.End) || live.Clearance(middle.End) <= initial) continue;
                    var score = end + Math.Min(2, hit.Clearance) - .1 * length;
                    if (score > best) { best = score; refuge = hit.End; }
                    break;
                }
            }
            if (refuge is not { } target) return false;
            _pendingResume = _resume ?? path.Skip(index).ToArray();
            _replacement = Route(position, [target], ground) with { TemporaryRetreat = true };
            return true;
        }

        internal bool TryPlan(RoutePosition position, IReadOnlyList<HuntRoutePoint> path, int index)
            => ++_tries <= 8 && Plan(position, path, index);

        private bool Plan(RoutePosition position, IReadOnlyList<HuntRoutePoint> path, int index)
        {
            _replacement = null;
            var live = hazards();
            var from = position.Point;
            // A narrow bridge can have no 2.5-yard grid neighbour. Try the original
            // next waypoint first after a retreat, retaining every subsequent corner.
            if (_resume is not null && index < path.Count && !live.Blocks(from, path, index) &&
                motion?.Intercepts(from, path[index]) != true &&
                _trace(from, path[index]) is { } direct && Math.Abs(direct.End.Z - path[index].Z) < .8m)
            {
                _replacement = Route(position, path.Skip(index).ToArray(), ground);
                return true;
            }
            if (Rejoin(from, path, index, _trace, live, ground) is not { } join) return false;
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(55));
            try
            {
                var points = Search(from, join.Goal, _trace, live, deadline.Token);
                if (points is not { Length: > 0 } || deadline.IsCancellationRequested) return false;
                HuntRoutePoint[] repaired = [.. points, .. path.Skip(join.Resume)];
                if (live.Blocks(from, repaired) || motion?.Intercepts(from, repaired[0]) == true) return false;
                _replacement = Route(position, repaired, ground);
                return true;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return false; }
        }

        internal CoordinateRoute? Take(RoutePosition current)
        {
            if (_replacement is not { } plan) return null;
            _replacement = null;
            if (current.MapId != plan.MapId || Distance(current.Point, plan.Start) > 2 ||
                motion?.Intercepts(current.Point, plan.Waypoints[0]) == true ||
                hazards().Blocks(current.Point, plan.Waypoints) ||
                _trace(current.Point, plan.Waypoints[0]) is not { } first ||
                Math.Abs(first.End.Z - plan.Waypoints[0].Z) > .8m) throw new RouteHazardException();
            if (_resume is not null && !plan.TemporaryRetreat) _retreats = 0;
            _resume = _pendingResume;
            _pendingResume = null;
            if (plan.TemporaryRetreat)
            {
                _refuge = plan.Waypoints[0];
                _retreats++;
            }
            return plan;
        }
    }

    private static CoordinateRoute Route(RoutePosition position, HuntRoutePoint[] path, SmoothGround ground)
    {
        double length = 0;
        var previous = position.Point;
        foreach (var p in path) { length += PathRecordingBuffer.Distance(previous, p); previous = p; }
        return new(position.MapId, position.Point, path, length)
            { SmoothGround = ground, CenteredCorners = ground.CenteredCorners };
    }

    internal CoordinateRoute? Update(RoutePosition position, HuntRoutePoint[] points, int index, HuntMonsterObstacles live)
    {
        if (live.Circles.Count == 0)
        {
            Invalidate();
            return null;
        }
        if (_pending is { IsCompleted: false }) return null;
        var start = position.Point;
        if (_pending is { } task)
        {
            var result = task.GetAwaiter().GetResult();
            Invalidate();
            var next = result.Points;
            var valid = next is { Length: > 0 } && result.Resume >= index &&
                position.MapId == result.Origin.MapId && Distance(start, result.Origin.Point) <= 3 &&
                Math.Abs(start.Z - result.Origin.Point.Z) < 1.5m &&
                !live.Blocks(start, next) && !live.Blocks(next[^1], points, result.Resume) &&
                _check(start, next[0]) is { } landing &&
                Math.Abs(landing.End.Z - next[0].Z) < 1 && BlockedAhead(start, points, index, live);
            logger?.Info("route.smooth.replan", new Dictionary<string, object?>
            {
                ["accepted"] = valid, ["elapsedMs"] = result.Milliseconds, ["waypoint"] = index + 1,
                ["resumeIndex"] = result.Resume, ["count"] = next?.Length, ["failure"] = result.Failure,
                ["x"] = start.X, ["y"] = start.Y
            });
            if (!valid) return null;
            _applied++;
            HuntRoutePoint[] path = [.. next!, .. points.AsSpan(result.Resume)];
            return Route(position, path, ground);
        }

        if (_applied >= 12 || _last != 0 && Stopwatch.GetElapsedTime(_last).TotalMilliseconds < 500 ||
            !BlockedAhead(start, points, index, live)) return null;
        _last = Stopwatch.GetTimestamp();
        if (Rejoin(start, points, index, _check, live, ground) is not { } join ||
            live.Blocks(join.Goal, points, join.Resume)) return null;
        _pendingStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _pendingStop.CancelAfter(TimeSpan.FromMilliseconds(320));
        var cancellation = _pendingStop.Token;
        _pending = Task.Run(() =>
        {
            var watch = Stopwatch.StartNew();
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var path = Search(start, join.Goal, ground.Open(), live, cancellation);
                cancellation.ThrowIfCancellationRequested();
                return new Plan(position, join.Resume, path, watch.Elapsed.TotalMilliseconds, path is null ? "no_path" : null);
            }
            catch (Exception ex)
            {
                return new Plan(position, join.Resume, null, watch.Elapsed.TotalMilliseconds, ex.GetType().Name);
            }
        });
        return null;
    }

    private static bool BlockedAhead(HuntRoutePoint start, HuntRoutePoint[] points, int index, HuntMonsterObstacles live)
    {
        var remaining = 85d;
        for (var i = index; i < points.Length && remaining > 0; i++)
        {
            var p = points[i];
            var length = Distance(start, p);
            if (length > remaining)
            {
                var f = (decimal)(remaining / length);
                p = new(start.X + f * (p.X - start.X), start.Y + f * (p.Y - start.Y),
                    start.Z + f * (p.Z - start.Z));
            }
            if (live.Blocks(start, p)) return true;
            remaining -= length;
            start = p;
        }
        return false;
    }

    private sealed record Node(int X, int Y, HuntRoutePoint Point, double Cost, Node? Parent);

    internal static HuntRoutePoint[]? Search(HuntRoutePoint start, HuntRoutePoint end, GroundTrace trace,
        HuntMonsterObstacles live, CancellationToken token)
    {
        if (live.Blocks(end, end)) return null;
        // Reserve room for tracking error around moving groups when both endpoints allow it.
        // An actor already inside a newly appeared circle may only move outwards.
        var margin = Math.Min(2, Math.Min(live.Clearance(start), live.Clearance(end)) - .25);
        if (margin > .1 && live.Circles.Count != 0)
            live = live.WithExitLimits(live.Circles.Distinct().ToDictionary(c => c, c => c.Radius + (decimal)margin));
        var queue = new PriorityQueue<Node, double>();
        var seen = new Dictionary<(int, int, int), double>();
        queue.Enqueue(new(0, 0, start, 0, null), 0);
        const decimal step = 2.5m;
        var expanded = 0;
        while (expanded++ < 3200 && queue.TryDequeue(out var node, out _))
        {
            token.ThrowIfCancellationRequested();
            var from = node.Point;
            var remaining = Distance(from, end);
            if (remaining <= 5 && Link(from, end))
            {
                var path = new List<HuntRoutePoint> { end };
                for (var cursor = node; cursor.Parent is not null; cursor = cursor.Parent)
                {
                    if (!Link(cursor.Parent.Point, path[^1])) path.Add(cursor.Point);
                }
                path.Reverse();
                return path.ToArray();
            }
            for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                var x = node.X + dx;
                var y = node.Y + dy;
                var to = new HuntRoutePoint(start.X + step * x, start.Y + step * y, from.Z);
                if (trace(from, to) is not { } hit || live.Blocks(from, hit.End)) continue;
                var p = hit.End;
                var cost = node.Cost + Distance(from, p) + Math.Max(0, 1 - hit.Clearance) +
                    Math.Max(0, 3 - live.Clearance(p));
                var key = (x, y, (int)Math.Round(p.Z));
                if (seen.TryGetValue(key, out var prior) && prior <= cost) continue;
                seen[key] = cost;
                queue.Enqueue(new(x, y, p, cost, node), cost + Distance(p, end) * 1.12);
            }
        }
        return null;

        bool Link(HuntRoutePoint a, HuntRoutePoint b) =>
            !live.Blocks(a, b) && trace(a, b) is { } hit && Math.Abs(hit.End.Z - b.Z) < 1;
    }

    public void Dispose() => Invalidate();
}
