using System.Diagnostics;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using static Wow.Application.Paths.RouteFollower;

namespace Wow.Application.Paths;

// The planner owns the map. This controller only receives a walk-local query over its resident mesh.
internal sealed class SmoothSteering(SmoothGround ground, IAppLogger? logger, bool pursuit = false)
{
    internal const int ApproachStartAngle = 18;
    private readonly GroundTrace _trace = ground.Open();
    private HuntRoutePoint? _last;
    private DateTimeOffset _previousTime;
    private double _speed = 7;
    private int _side;
    private int _queries, _frames, _cuts, _corrections, _stops;
    private long _ticks, _peak;
    private string? _mode;
    private int _lastIndex = -1;

    internal readonly record struct Decision(bool Advance, double Turn, string Mode, double Clearance);

    // Two decks can be within the same arrival circle across a gap. Check the chord,
    // including the projected height and the current monster exclusions.
    internal bool Connects(RouteExecutionRequest walk, HuntRoutePoint from, HuntRoutePoint to)
    {
        _queries++;
        return _trace(from, to) is { } hit && Math.Abs(hit.End.Z - to.Z) < 1 &&
            !(walk.MovementObstacles?.Invoke() ?? ground.Obstacles).Blocks(from, hit.End);
    }

    internal HuntRoutePoint? NextStand(RouteExecutionRequest walk, HuntRoutePoint from, HuntRoutePoint next)
    {
        var length = Distance(from, next);
        if (length < 1.5) return null;
        var point = Along(from, next, Math.Min(2, length - .5));
        _queries++;
        if (_trace(from, point) is not { Clearance: >= .35 } hit || from.Z - hit.End.Z is <= .69m or > 1.25m ||
            (walk.MovementObstacles?.Invoke() ?? ground.Obstacles).Blocks(from, hit.End)) return null;
        return Connects(walk, hit.End, next) ? hit.End : null;
    }

    // Run only at rest. The moving fan must first brake if the turn cannot
    // be driven safely. Never substitute a different waypoint or floor.
    internal HuntRoutePoint? LocalStep(RouteExecutionRequest walk, HuntRoutePoint from, HuntRoutePoint target, bool stalled)
    {
        var obstacles = walk.MovementObstacles?.Invoke() ?? ground.Obstacles;
        var distance = Distance(from, target);
        var heading = Math.Atan2((double)(target.Y - from.Y), (double)(target.X - from.X)) * 180 / Math.PI;
        var exit = Along(from, target, 10);
        HuntRoutePoint? best = null;
        var score = double.NegativeInfinity;
        ReadOnlySpan<int> angles = [6, 12, 18, 24, 30, 38, 46, 55, 65, 75, 90, 105, 120, 135, 150, 165, 180];
        ReadOnlySpan<double> radii = [1.8, 1.2, 3.0];
        foreach (var angle in angles)
        {
            if (stalled && angle < 55) continue;
            if (angle == 90 && best.HasValue) break;
            for (var side = 1; side >= -1; side -= 2)
            {
                if (angle == 180 && side < 0) continue;
                foreach (var radius in radii)
                {
                    var sample = Offset(from, heading + side * angle, radius);
                    if (Probe(from, sample) is not { Clearance: >= .35 } hit ||
                        Math.Abs(hit.End.Z - from.Z) > 1.25m ||
                        Probe(from, FirstStep(from, hit.End)) is null ||
                        !Rejoins(Probe(hit.End, exit), exit) ||
                        Probe(hit.End, FirstStep(hit.End, target)) is null) continue;
                    var extra = radius + Distance(hit.End, target) - distance;
                    var value = Math.Min(1.5, hit.Clearance) - extra * .45 - angle * .008;
                    if (value <= score) continue;
                    best = hit.End;
                    score = value;
                }
            }
        }
        return best;

        GroundSample? Probe(HuntRoutePoint a, HuntRoutePoint b)
        {
            _queries++;
            return _trace(a, b) is { } hit && !obstacles.Blocks(a, hit.End) ? hit : null;
        }
    }

    private static bool Rejoins(GroundSample? link, HuntRoutePoint exit) =>
        link is { } hit && Math.Abs(hit.End.Z - exit.Z) <= .75m;

    internal bool CanLeaveCorner(RouteExecutionRequest walk, HuntRoutePoint from, HuntRoutePoint next)
    {
        if (!Connects(walk, from, Along(from, next, 2))) return false;
        // A diagonal can skim the inside corner even when its far end is well centred.
        // Reserve lateral room at the entrance before retiring the incoming waypoint.
        _queries++;
        return _trace(from, Along(from, next, .6)) is { Clearance: >= .12 };
    }

    // A slow publication must not carry W past the last connected point. Arm the release
    // before polling, allowing for key-up latency and the distance travelled after release.
    internal int ForwardWindow(RouteFollowPose pose)
    {
        var from = pose.Position.Point;
        var speed = Math.Max(7, _speed);
        var safe = 0d;
        var limit = .58 * speed;
        if (Clear(limit)) return 500;
        for (var i = 0; i < 6; i++)
        {
            var mid = (limit + safe) * .5;
            if (Clear(mid)) safe = mid;
            else limit = mid;
        }
        return Math.Clamp((int)(1000 * safe / speed) - 80, 25, 500);

        bool Clear(double length)
        {
            _queries++;
            return _trace(from, Offset(from, pose.Camera.Yaw, length)) is not null;
        }
    }

    // A funnel vertex can sit exactly on an eroded wall. Move only ordinary vertices, and
    // require both links to be traversable from end to end on the original floor.
    internal void Center(HuntRoutePoint start, HuntRoutePoint[] points, RouteExecutionRequest walk)
    {
        var obstacles = walk.MovementObstacles?.Invoke() ?? ground.Obstacles;
        var lastMoved = -1;
        for (var i = ground.FirstSmoothLeg; i + 1 < points.Length; i++)
        {
            if (!TryCenter(i, false)) continue;
            // Moving the exit can make an earlier wall-side corner reachable from
            // both sides. Revisit only its unchanged predecessors, once each.
            for (var previous = i - 1; previous >= ground.FirstSmoothLeg && previous > lastMoved; previous--)
                if (!TryCenter(previous, true)) break;
            lastMoved = i;
        }

        bool TryCenter(int i, bool recheck)
        {
            if (walk.IsOrdinaryPlannedCorner?.Invoke(i) != true || walk.CornerReachOverride?.Invoke(i) is not null) return false;
            var a = i == 0 ? start : points[i - 1];
            var b = points[i + 1];
            var vertex = points[i];
            var original = _trace(a, vertex)?.Clearance ?? 0;
            if (original >= 1.2) return false;
            var oldLength = Distance(a, vertex) + Distance(vertex, b);
            var best = .35;
            // A narrow entrance can fall between two spokes. Keep the usual
            // choice when possible and only refine a stranded first corner.
            for (int j = 0; j < 32; j++)
            {
                if (j == 16 && (points[i] != vertex || i != 0 || Distance(start, vertex) > .2 ||
                    _trace(start, FirstStep(start, b)) is not null)) break;
                var sample = Offset(vertex, (j % 16) * 22.5 + (j >= 16 ? 11.25 : 0), 1.65);
                // Shortening a bend can move a well-centred vertex toward the inner edge.
                // Require real clearance gain before comparing path lengths.
                if (_trace(a, sample) is not { Clearance: > .55 } incoming || incoming.Clearance < original + .08 ||
                    Math.Abs(incoming.End.Z - vertex.Z) > 1.15m || obstacles.Blocks(a, incoming.End) ||
                    obstacles.Blocks(incoming.End, b) || _trace(incoming.End, b) is not { } outgoing ||
                    Math.Abs(outgoing.End.Z - b.Z) > .75m) continue;
                var length = Distance(a, incoming.End) + Distance(incoming.End, b);
                var score = incoming.Clearance - (length - oldLength) * .6;
                if (score <= best) continue;
                best = score;
                points[i] = incoming.End;
            }
            if (points[i] == vertex) return false;
            logger?.Info("route.smooth.center", new Dictionary<string, object?>
            {
                ["waypoint"] = i + 1, ["x"] = points[i].X, ["y"] = points[i].Y, ["z"] = points[i].Z,
                ["recheck"] = recheck, ["originalClearance"] = original
            });
            return true;
        }
    }

    internal Decision Evaluate(RouteFollowPose pose, RouteExecutionRequest walk, HuntRoutePoint[] points,
        int index, bool walking, double reach, bool approachStart = false)
    {
        var started = Stopwatch.GetTimestamp();
        var current = pose.Position.Point;
        var target = points[index];
        var distance = Distance(current, target);
        var dt = (pose.Position.CapturedAt - _previousTime).TotalSeconds;
        if (walking && _last is { } last && dt is > .015 and < .4)
        {
            var speed = Distance(current, last) / dt;
            if (speed is > 1 and < 28) _speed += .25 * (speed - _speed);
        }
        _previousTime = pose.Position.CapturedAt;
        _last = current;
        var obstacles = walk.MovementObstacles?.Invoke() ?? ground.Obstacles;
        var ordinary = index + 1 < points.Length && walk.IsOrdinaryPlannedCorner?.Invoke(index) == true &&
            walk.CornerReachOverride?.Invoke(index) is null;
        var dynamicBlock = false;
        var result = Choose();
        var elapsed = Stopwatch.GetTimestamp() - started;
        _ticks += elapsed;
        _peak = Math.Max(_peak, elapsed);
        _frames++;
        if (result.Advance) _cuts++;
        if (result.Mode != _mode || index != _lastIndex || _frames % 60 == 0)
        {
            logger?.Info("route.smooth.probe", new Dictionary<string, object?>
            {
                ["waypoint"] = index + 1, ["mode"] = result.Mode, ["held"] = walking, ["speed"] = _speed,
                ["x"] = current.X, ["y"] = current.Y, ["z"] = current.Z, ["distance"] = distance,
                ["yaw"] = pose.Camera.Yaw, ["turn"] = result.Turn, ["clearance"] = result.Clearance,
                ["hazards"] = obstacles.Circles.Count, ["elapsedMs"] = elapsed * 1000d / Stopwatch.Frequency
            });
            _mode = result.Mode;
            _lastIndex = index;
        }
        return result;

        Decision Choose()
        {
            var look = Math.Clamp(_speed * 1.2, 5, 12);
            var approach = Math.Clamp(_speed * .8, 3, 7);
            var yaw = Error(target);
            // All candidate turns share this first chord, even the precise fallback.
            // Until the next camera input is effective W still follows the current yaw.
            if (walking && distance > reach &&
                Trace(current, Offset(current, pose.Camera.Yaw, Math.Clamp(.055 * _speed, .2, .8))) is null)
                return new(false, yaw, dynamicBlock ? "blocked" : "brake", 0);
            // Approach a reachable point inside a broad arrival zone instead of chasing
            // a wall-side vertex, then making a sharp last-yard turn back to the goal.
            var goal = points[^1];
            var radius = (double)walk.ReachDistance;
            var toGoal = Distance(current, goal);
            if (walking && ordinary && radius >= 1.5 && toGoal > radius && toGoal <= look &&
                Math.Abs(goal.Z - current.Z) <= 1.5m &&
                Enumerable.Range(index, points.Length - 1 - index).All(i =>
                    walk.IsOrdinaryPlannedCorner?.Invoke(i) == true && walk.CornerReachOverride?.Invoke(i) is null))
            {
                var aimInside = Along(current, goal, toGoal - radius * .5);
                if (Trace(current, aimInside) is { Clearance: > .35 } inside &&
                    Math.Abs(inside.End.Z - goal.Z) < 1 && Trace(inside.End, goal) is { } link &&
                    Math.Abs(link.End.Z - goal.Z) < .75m && CanTurn(inside.End, out var room))
                    return new(false, Error(inside.End), "approach", room);
            }
            if (ordinary && distance <= approach && Math.Abs(target.Z - current.Z) <= 1.65m)
            {
                // Skip only after verifying the real arc and the link to the outgoing segment.
                var next = points[index + 1];
                var exit = Along(current, next, look);
                if (Distance(current, exit) > 1 && Trace(current, exit) is { Clearance: > .45 } landing &&
                    Math.Abs(landing.End.Z - exit.Z) < 1.2m && Trace(current, Along(current, exit, 1.5)) is { Clearance: > .35 } &&
                    Trace(current, next) is { } link && Math.Abs(link.End.Z - next.Z) < 1 &&
                    ClearShortcut(exit) && (!walking || CanTurn(exit, out _)))
                    return new(true, 0, "advance", landing.Clearance);
            }
            var aim = Along(current, target, look);
            if (distance <= reach) return new(false, yaw, "arrival", 0);
            if (obstacles.Blocks(current, Along(current, target, Math.Min(distance, 2))))
                return new(false, yaw, "blocked", 0);
            if (!walking)
            {
                if (Trace(current, FirstStep(current, target)) is null)
                    return new(false, yaw, dynamicBlock ? "blocked" : "unconfirmed", 0);
                // A stationary turn does not need the clearance of a moving arc.
                // Re-evaluate the published heading and surface after each batch,
                // before permitting any forward input on a slope or narrow ledge.
                var approaching = approachStart && distance >= Math.Max(5, reach + 3);
                if (approaching && Math.Abs(yaw) > ApproachStartAngle)
                    return new(false, yaw, "turn_start", 0);
                if (approaching &&
                    Trace(current, current) is { Clearance: >= 1 } &&
                    Trace(current, Along(current, target, 2)) is { Clearance: >= 1 } &&
                    Trace(current, aim) is { Clearance: >= 1 } ahead && Math.Abs(ahead.End.Z - aim.Z) <= 1)
                {
                    // W goes down before the next turn report. Reserve the initial straight
                    // travel as well as the projected arc, on the current route's surface.
                    if (CanTurn(aim, out var room, starting: true) && room >= 1)
                        return new(false, yaw, "rolling_start", room);
                }
                return new(false, yaw, "start", 0);
            }
            if (CanTurn(aim, out var space))
            {
                _side = 0;
                return new(false, yaw, space < .38 ? "narrow" : "follow", space);
            }
            // Along() interpolates Z. Across a crest its look-ahead point can be
            // outside the projection range even when the true target is connected.
            // Prove the arc and both ground links using the target's actual height
            // before considering a sideways detour. Never bypass a monster exclusion.
            if (pursuit && distance > look && !dynamicBlock && Trace(current, aim) is null &&
                !dynamicBlock && Trace(current, target) is { } direct &&
                Math.Abs(direct.End.Z - target.Z) < 1 && CanTurn(direct.End, out var directSpace))
            {
                _side = 0;
                return new(false, yaw, directSpace < .38 ? "narrow" : "follow", directSpace);
            }
            // Search a fan on either side. Each path must have a way back to this same leg.
            var best = double.NegativeInfinity;
            Decision? choice = null;
            var selected = 0;
            if (distance > 4 && Math.Abs(yaw) < 80)
            {
                var advance = Math.Min(look * .6, distance * .55);
                var reconnect = Along(current, target, Math.Min(distance, look * 1.8));
                foreach (var offset in new[] { 12, -12, 26, -26, 45, -45, 65, -65 })
                {
                    var candidate = Offset(current, pose.Camera.Yaw + yaw + offset, advance);
                    if (Trace(current, candidate) is not { Clearance: > .3 } hit ||
                        !Rejoins(Trace(hit.End, reconnect), reconnect) || !CanTurn(hit.End, out var clearance)) continue;
                    var score = Math.Min(1.5, clearance) - Math.Abs(offset) * .04 + (Math.Sign(offset) == _side ? .8 : 0);
                    if (score <= best) continue;
                    best = score;
                    selected = Math.Sign(offset);
                    choice = new(false, Error(hit.End), "detour", clearance);
                }
            }
            _side = selected;
            if (choice.HasValue) return choice.Value;
            // A distant probe can miss the floor on a long slope. Verify the next step separately.
            var step = Along(current, target, Math.Min(Math.Max(.2, distance - reach * .5), Math.Clamp(_speed * .2, .9, 2)));
            if (Trace(current, step) is null)
            {
                if (dynamicBlock) return new(false, yaw, "blocked", 0);
                // At a bevel the current heading can graze the preceding face. Look a short
                // distance to either side and prove the return to the outgoing segment.
                var exit = Along(current, target, 5);
                foreach (var offset in new[] { -6, 6, -12, 12, -20, 20, -30, 30 })
                {
                    var direction = yaw + offset;
                    if (Math.Abs(direction) > 14 || distance < 2) continue;
                    var p = Offset(current, pose.Camera.Yaw + direction, 1.8);
                    if (Trace(current, p) is { Clearance: > .2 } point && Rejoins(Trace(point.End, exit), exit))
                        return new(false, direction, "edge", point.Clearance);
                }
                return new(false, yaw, "unconfirmed", 0);
            }
            return new(false, yaw, "precise", 0);
        }

        GroundSample? Trace(HuntRoutePoint from, HuntRoutePoint to)
        {
            _queries++;
            dynamicBlock = false;
            if (_trace(from, to) is not { } hit) return null;
            // The projected height, unlike an interpolated waypoint Z, can enter a
            // moving monster's vertical range on a slope. Do not record a terrain stall.
            dynamicBlock = obstacles.Blocks(from, hit.End);
            if (dynamicBlock) return null;
            return hit;
        }

        // The ends of the shortcut can be wide while its middle cuts back
        // across the very edge the planner or Center moved us away from.
        bool ClearShortcut(HuntRoutePoint exit)
        {
            var length = Distance(current, exit);
            for (var d = .5; d < length; d += .5)
                if (Trace(current, Along(current, exit, d)) is not { Clearance: >= .55 }) return false;
            return true;
        }

        double Error(HuntRoutePoint point) => ShortestYaw(
            Math.Atan2((double)(point.Y - current.Y), (double)(point.X - current.X)) * 180 / Math.PI - pose.Camera.Yaw);

        bool CanTurn(HuntRoutePoint point, out double clearance, bool starting = false)
        {
            clearance = 2.5;
            var angle = Error(point);
            var length = Distance(current, point);
            // Include input/feedback travel before yaw starts changing, then sweep short arc chords.
            var delay = starting ? Math.Clamp(.22 * _speed, 1.6, 3) : Math.Clamp(.055 * _speed, .2, .8);
            var arc = Math.Abs(angle) / 175 * _speed;
            if (Math.Abs(angle) > 85 || Math.Abs(angle) > 10 && length < arc + delay + .3) return false;
            var previous = current;
            var steps = (int)Math.Ceiling(arc / .48);
            for (var step = 0; step <= steps && length > delay + .2; step++)
            {
                var heading = step == 0 ? pose.Camera.Yaw : pose.Camera.Yaw + angle * (step - .5) / steps;
                var sample = Offset(previous, heading, step == 0 ? delay : arc / steps);
                if (Trace(previous, sample) is not { } hit) return false;
                if (starting && walk.EscapeTurn && walk.EscapeArcClear?.Invoke(previous, hit.End) != true) return false;
                clearance = Math.Min(clearance, hit.Clearance);
                previous = hit.End;
            }
            if (Trace(previous, point) is not { } end) return false;
            if (starting && walk.EscapeTurn && walk.EscapeArcClear?.Invoke(previous, end.End) != true) return false;
            clearance = Math.Min(clearance, end.Clearance);
            return clearance >= .35 || Math.Abs(angle) <= 8;
        }
    }

    private static HuntRoutePoint Offset(HuntRoutePoint p, double degrees, double distance)
    {
        var radians = degrees * Math.PI / 180;
        return new(p.X + (decimal)(Math.Cos(radians) * distance), p.Y + (decimal)(Math.Sin(radians) * distance), p.Z);
    }

    private static HuntRoutePoint FirstStep(HuntRoutePoint from, HuntRoutePoint to) =>
        Along(from, to, Math.Min(.8, Distance(from, to) * .6));

    private static HuntRoutePoint Along(HuntRoutePoint from, HuntRoutePoint to, double distance)
    {
        var t = (decimal)Math.Min(1, distance / Math.Max(.001, Distance(from, to)));
        return new(from.X + t * (to.X - from.X), from.Y + t * (to.Y - from.Y), from.Z + t * (to.Z - from.Z));
    }

    internal void Corrected() => _corrections++;
    internal void Stopped() => _stops++;
    internal void Report(string result) => logger?.Info("route.smooth.summary", new Dictionary<string, object?>
    {
        ["result"] = result, ["frames"] = _frames, ["traces"] = _queries, ["earlyCorners"] = _cuts,
        ["corrections"] = _corrections, ["intermediateStops"] = _stops,
        ["meanMs"] = _ticks * 1000d / Stopwatch.Frequency / Math.Max(1, _frames),
        ["peakMs"] = _peak * 1000d / Stopwatch.Frequency
    });
}
