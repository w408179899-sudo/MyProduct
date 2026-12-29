using System.Numerics;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

// Local, multi-level collision grid. Only static geometry is reusable between searches.
internal sealed partial class CollisionWalkGrid
{
    private const float Step = .4f;
    private const float MaxStep = .69f;
    internal const int Margin = 72;
    internal const int DetourMargin = 112;
    // The worst-case diagonal span including both margins fits the 900,000 cell limit.
    internal const int MaxDistance = 328;
    internal const int MaxTaxiDistance = 380;
    internal int SearchMargin { get; }
    private readonly int _left, _bottom, _width, _height;
    private readonly Column?[] _columns = [];
    internal int RestoredStepCells { get; private set; }

    // Mutable columns are only used while rasterizing geometry. Searches carry
    // value keys so revisiting a sample never depends on object identity.
    private sealed class Column(float z, Column? next)
    {
        internal readonly float Z = z;
        internal readonly Column? Next = next;
        internal int Clearance = 6;
        internal bool ClearAbove;
        internal bool Restored;
    }

    private readonly record struct Cell(int Index, float Z, int Flags)
    {
        internal int Clearance => Flags & 7;
        internal bool ClearAbove => (Flags & 8) != 0;
    }

    private sealed record Sample(float Z, bool Floor, Sample? Next, float RiserBase = float.NaN);
    private readonly record struct Visit(double Cost, Cell? Previous);

    private static Vector3 World(HuntRoutePoint point) => new((float)point.X, (float)point.Y, (float)point.Z);
    private Vector3 Point(Cell c) => new((_left + c.Index % _width) * Step, (_bottom + c.Index / _width) * Step, c.Z);
    private static HuntRoutePoint ToPoint(Vector3 p) => new((decimal)p.X, (decimal)p.Y, (decimal)p.Z);
    private int Index(Vector3 p) => ((int)MathF.Round(p.Y / Step) - _bottom) * _width + (int)MathF.Round(p.X / Step) - _left;

    // Subtract world coordinates before rounding so an exact boundary stays inclusive.
    internal static bool WithinDistance(HuntRoutePoint start, HuntRoutePoint end, int limit)
    {
        var x = start.X - end.X;
        var y = start.Y - end.Y;
        var z = start.Z - end.Z;
        return x * x + y * y + z * z <= limit * limit;
    }

    internal CollisionWalkGrid(HuntRoutePoint from, HuntRoutePoint to,
        Func<float, float, float, float, TriangleGeometry> read, CancellationToken token, bool taxiLeg = false,
        bool localTravel = false)
        : this(from, to, taxiLeg, localTravel)
    {
        _columns = new Column?[_width * _height];
        var geometry = read(_left * Step, _bottom * Step, (_left + _width) * Step, (_bottom + _height) * Step);
        Build(geometry, token);
    }

    private CollisionWalkGrid(HuntRoutePoint from, HuntRoutePoint to, bool taxiLeg, bool localTravel)
    {
        // Keep the same resolution and cell cap for longer transfers. At 380 yards
        // a diagonal with 48 yards on either side occupies at most 915 x 915 cells.
        SearchMargin = localTravel ? DetourMargin : taxiLeg && !WithinDistance(from, to, MaxDistance) ? 48 : Margin;
        var padding = (int)(SearchMargin / Step);
        var min = Vector3.Min(World(from), World(to)) / Step;
        var max = Vector3.Max(World(from), World(to)) / Step;
        _left = (int)MathF.Floor(min.X) - padding;
        _bottom = (int)MathF.Floor(min.Y) - padding;
        _width = (int)MathF.Ceiling(max.X) + padding - _left + 1;
        _height = (int)MathF.Ceiling(max.Y) + padding - _bottom + 1;
        if ((long)_width * _height > 900000) throw new ArgumentOutOfRangeException(nameof(to));
    }

    internal bool Covers(HuntRoutePoint point)
    {
        var p = World(point) / Step;
        return p.X >= _left + 8 && p.X < _left + _width - 8 && p.Y >= _bottom + 8 && p.Y < _bottom + _height - 8;
    }

    // Only a raised start may use the extra vertical clearance. Never change
    // adjacency, climb limits, or the height accepted at an ordinary waypoint.
    private Cell? Departure(Vector3 a)
    {
        var i = Index(a);
        if (At(i, a.Z) is { } normal) return normal;
        const float limit = 1.25f;
        if (At(i, a.Z, limit) is not { ClearAbove: true } floor || floor.Z >= a.Z) return null;
        // The actual XY lies between four samples. Require the same continuous
        // surface at all four, rather than snapping sideways across a gap.
        var center = Point(floor);
        var dx = a.X >= center.X ? 1 : -1;
        var dy = a.Y >= center.Y ? _width : -_width;
        bool Supports(int j) => At(j, floor.Z, ClientGroundNavigation.AgentClimb) is { ClearAbove: true } cell &&
            Math.Abs(cell.Z - a.Z) <= limit;
        return Supports(i + dx) && Supports(i + dy) && Supports(i + dx + dy) ? floor : null;
    }

    internal float? DepartureHeight(HuntRoutePoint point)
    {
        var from = World(point);
        return Covers(point) ? Departure(from)?.Z : null;
    }

    internal GroundSample? Trace(HuntRoutePoint from, HuntRoutePoint to, bool departure = false)
    {
        if (!Covers(from) || !Covers(to)) return null;
        var a = World(from);
        var b = World(to);
        if ((departure ? Departure(a) : At(Index(a), a.Z)) is not { } previous) return null;
        var samples = Math.Max(1, (int)Math.Ceiling(Vector3.Distance(a, b) / (Step / 3)));
        var margin = previous.Clearance;
        for (var i = 1; i <= samples; i++)
        {
            var index = Index(Vector3.Lerp(a, b, (float)i / samples));
            if (index == previous.Index) continue;
            if (At(index, previous.Z) is not { } cell) return null;
            var dx = index % _width - previous.Index % _width;
            var dy = index / _width - previous.Index / _width;
            if (dx != 0 && dy != 0 && !CanCrossCorner(previous, cell, dx, dy)) return null;
            margin = Math.Min(margin, cell.Clearance);
            previous = cell;
        }
        return Math.Abs(b.Z - previous.Z) > 1.25f ? null :
            new GroundSample(to with { Z = (decimal)previous.Z }, (margin - 1) * Step);
    }

    private void Build(TriangleGeometry mesh, CancellationToken token)
    {
        var spans = new List<(int, float, float)>();
        var samples = new Sample?[_columns.Length];
        Vector3 Vertex(int i)
        {
            var k = mesh.Triangles[i] * 3;
            // Client mesh axes are X, height, Y. Work in local grid units horizontally.
            return new(mesh.Vertices[k] / Step - _left, mesh.Vertices[k + 2] / Step - _bottom, mesh.Vertices[k + 1]);
        }
        for (var i = 0; i < mesh.Triangles.Count; i += 3)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var a = Vertex(i);
            var b = Vertex(i + 1);
            var c = Vertex(i + 2);
            var min = Vector3.Min(a, Vector3.Min(b, c));
            var max = Vector3.Max(a, Vector3.Max(b, c));
            var n = Vector3.Cross(b - a, c - a);
            if (n.LengthSquared() < 1e-10f) continue;
            var steep = n.Z * n.Z * Step * Step < .8f * (n.X * n.X + n.Y * n.Y);
            var floor = !steep && n.Z < 0;
            // Only the padded edge of a low riser may overlap the lower tread.
            // Actual surface intersections and tall faces retain the full headroom check.
            var riserBase = steep && max.Z - min.Z is > .48f and <= ClientGroundNavigation.AgentClimb
                ? min.Z : float.NaN;
            for (var y = Math.Max(1, (int)min.Y - 1); y <= Math.Min(_height - 2, max.Y + 1); y++)
            {
                token.ThrowIfCancellationRequested();
                for (var x = Math.Max(1, (int)min.X - 1); x <= Math.Min(_width - 2, max.X + 1); x++)
                {
                    var index = y * _width + x;
                    if (steep)
                    {
                        // Vertical faces have zero projected area. Include both sides of their height span.
                        float low = float.PositiveInfinity, high = float.NegativeInfinity;
                        Edge(a, b);
                        Edge(b, c);
                        Edge(c, a);
                        if (low <= high)
                        {
                            samples[index] = new(low, false, samples[index], riserBase);
                            samples[index] = new(high, false, samples[index], riserBase);
                            if (high - low > 1.5f)
                                spans.Add((index, low, high));
                        }
                        void Edge(Vector3 p, Vector3 q)
                        {
                            var v = new Vector2(q.X - p.X, q.Y - p.Y);
                            var d = new Vector2(x - p.X, y - p.Y);
                            var t = Math.Clamp(Vector2.Dot(v, d) / Math.Max(.00001f, v.LengthSquared()), 0, 1);
                            if ((d - v * t).LengthSquared() > .65f) return;
                            var z = p.Z + (q.Z - p.Z) * t;
                            low = Math.Min(low, z);
                            high = Math.Max(high, z);
                        }
                    }
                    if (Math.Abs(n.Z) < .00001f) continue;
                    var p = new Vector3(x, y, 0);
                    if (Vector3.Cross(b - a, p - a).Z * n.Z < 0 || Vector3.Cross(c - b, p - b).Z * n.Z < 0 ||
                        Vector3.Cross(a - c, p - c).Z * n.Z < 0) continue;
                    var z = a.Z - ((x - a.X) * n.X + (y - a.Y) * n.Y) / n.Z;
                    samples[index] = new(z, floor, samples[index]);
                }
            }
        }
        foreach (var (index, low, high) in spans)
        {
            token.ThrowIfCancellationRequested();
            for (var s = samples[index]; s != null; s = s.Next)
                if (s.Floor && low < s.Z + 2.1f && high > s.Z + .48f)
                    samples[index] = new(s.Z + 1, false, samples[index]);
        }

        var steps = new List<(int Index, float Floor, float Lip)>();
        for (var i = 0; i < samples.Length; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            for (var s = samples[i]; s != null; s = s.Next)
            {
                if (!s.Floor || At(i, s.Z, .1f) != null) continue;
                var clear = true;
                var clearAbove = true;
                var lip = s.Z;
                for (var hit = samples[i]; hit != null; hit = hit.Next)
                {
                    if (hit.Z - s.Z is > .1f and < 3.35f) clearAbove = false;
                    if (hit.Z - s.Z is <= .48f or >= 2.1f) continue;
                    if (Math.Abs(hit.RiserBase - s.Z) <= .02f && hit.Z - s.Z <= ClientGroundNavigation.AgentClimb)
                        lip = Math.Max(lip, hit.Z);
                    else { clear = false; break; }
                }
                if (!clear) continue;
                if (lip > s.Z) steps.Add((i, s.Z, lip));
                else _columns[i] = new(s.Z, _columns[i]) { ClearAbove = clearAbove };
            }
        }

        // Require clear treads on opposite sides of the lip. Resolve all candidates
        // against the original columns so two unverified edges cannot support each other.
        var supported = new List<(int Index, float Floor)>();
        foreach (var (index, z, lip) in steps)
        {
            token.ThrowIfCancellationRequested();
            bool Landing(int offset) => At(index + offset, z) is { } cell && cell.Z >= lip - .02f &&
                At(index - offset, z, .1f) != null;
            if (Landing(1) || Landing(-1) || Landing(_width) || Landing(-_width))
                supported.Add((index, z));
        }
        foreach (var (index, z) in supported)
        {
            if (At(index, z, .1f) != null) continue;
            _columns[index] = new(z, _columns[index]) { Restored = true };
            RestoredStepCells++;
        }

        // Penalize edges and narrow corners, keeping door thresholds traversable.
        int[] offsets = [1, -1, _width, -_width, _width+1, _width-1, -_width+1, -_width-1];
        for (var layer = 1; layer <= 5; layer++)
        for (var i = 0; i < _columns.Length; i++)
        {
            if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
            for (var cell = _columns[i]; cell != null; cell = cell.Next)
            {
                if (cell.Clearance < 6) continue;
                foreach (var offset in offsets)
                    if ((At(i + offset, cell.Z)?.Clearance ?? 0) < layer) { cell.Clearance = layer; break; }
            }
        }
    }

    private Cell? At(int index, float z, float tolerance = MaxStep)
    {
        if (_tiles != null) return PreparedCell(index, z, tolerance);
        Column? best = null;
        for (var c = _columns[index]; c != null; c = c.Next)
        {
            var dz = Math.Abs(c.Z - z);
            if (dz > tolerance) continue;
            best = c;
            tolerance = dz;
        }
        return best is null ? null : new(index, best.Z, best.Clearance | (best.ClearAbove ? 8 : 0));
    }

    // Each side of a diagonal must join both ends at a walkable height.
    private bool CanCrossCorner(Cell start, Cell end, int dx, int dy) =>
        At(start.Index + dx, start.Z) is { } x && Math.Abs(x.Z - end.Z) <= MaxStep &&
        At(start.Index + dy * _width, start.Z) is { } y && Math.Abs(y.Z - end.Z) <= MaxStep;

    internal CoordinateRoute? Search(RoutePosition start, HuntRoutePoint destination, double radius,
        HuntMonsterObstacles? obstacles, CancellationToken token, bool verifyDeparture = false,
        Func<HuntRoutePoint, bool>? acceptLanding = null)
    {
        token.ThrowIfCancellationRequested();
        var from = World(start.Point);
        var goal = World(destination);
        if (!Covers(start.Point) || !Covers(destination) || Departure(from) is not { } first) return null;
        var correcting = verifyDeparture || Math.Abs(first.Z - from.Z) > MaxStep;
        var visited = new Dictionary<Cell, Visit> { [first] = new(0, null) };
        var open = new PriorityQueue<Cell, double>();
        open.Enqueue(first, 0);
        var avoid = obstacles is { Circles.Count: > 0 };
        // A neighbour moves by at most one grid step on each axis. Pad by an extra
        // step for coordinate rounding. Only distant edges can skip the exact circle test.
        var bounds = avoid ? obstacles!.Circles.Select(c =>
        {
            var r = (float)c.Radius + 2 * Step;
            var p = World(c.Center);
            return new Vector4(p.X - r, p.Y - r, p.X + r, p.Y + r);
        }).ToArray() : [];
        Cell? end = null;
        // The caller has already reserved the follower's braking distance. Do not
        // steer into a solid mailbox or counter when a usable stand is reached.
        var standRadius = Math.Min(radius, acceptLanding is null ? 3.15 : .85);
        var bestCost = double.PositiveInfinity;
        var nearest = double.PositiveInfinity;
        var iterations = 0;
        while (open.TryDequeue(out var cell, out var priority))
        {
            if ((iterations++ & 255) == 0) token.ThrowIfCancellationRequested();
            var here = Point(cell);
            var remaining = Vector3.Distance(here, goal);
            var cost = visited[cell].Cost;
            if (priority > cost + remaining + .001) continue;
            if (priority > bestCost + 2 * radius) break;
            // Use the float estimate only to skip distant cells. Decide whether to stop
            // using the same coordinates and distance as the final waypoint check.
            if (cell != first && remaining <= radius + Step)
            {
                var candidate = ToPoint(here);
                var gap = PathRecordingBuffer.Distance(candidate, destination);
                if (gap <= radius && gap < nearest && Math.Abs(candidate.Z - destination.Z) <= 2.5m &&
                    acceptLanding?.Invoke(candidate) != false)
                {
                    end = cell;
                    nearest = gap;
                    if (acceptLanding is not null) bestCost = Math.Min(bestCost, priority);
                    if (gap <= standRadius) break;
                }
            }
            var nearby = false;
            foreach (var b in bounds)
                if (here.X >= b.X && here.Y >= b.Y && here.X <= b.Z && here.Y <= b.W)
                {
                    nearby = true;
                    break;
                }
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                if (At(cell.Index + dx + dy * _width, cell.Z) is not { } next) continue;
                if (dx != 0 && dy != 0 && !CanCrossCorner(cell, next, dx, dy)) continue;
                var there = Point(next);
                var gap = 6 - next.Clearance;
                var total = cost + Vector3.Distance(here, there) * (1 + gap * gap * gap * .08 + 2 * Math.Abs(next.Z - cell.Z));
                if (visited.TryGetValue(next, out var previous) && previous.Cost <= total) continue;
                if (nearby && obstacles!.Blocks(ToPoint(here), ToPoint(there))) continue;
                visited[next] = new(total, cell);
                open.Enqueue(next, total + Vector3.Distance(there, goal));
            }
        }
        if (end == null) return null;

        var path = new List<Cell>();
        for (Cell? c = end; c is { } current; c = visited[current].Previous) path.Add(current);
        path.Reverse();
        var points = new List<HuntRoutePoint>();
        var prior = start.Point;
        double length = 0;
        var begin = 0;
        if (correcting)
        {
            // Search only the connected path that already reaches the goal.
            // Require a directly walkable first segment, even when smoothing is off.
            foreach (var range in new[] { 1f, 3f, 5f })
            {
                for (var k = 1; k < path.Count; k++)
                {
                    token.ThrowIfCancellationRequested();
                    var next = Point(path[k]);
                    var horizontal = Vector2.Distance(new(from.X, from.Y), new(next.X, next.Y));
                    if (horizontal > range) break;
                    if (horizontal < .7f || path[k].Clearance < 2) continue;
                    var stand = ToPoint(next);
                    if (Math.Abs(next.Z - from.Z) > 1.25f ||
                        Trace(start.Point, stand, true) is not { } hit || Math.Abs(hit.End.Z - stand.Z) > .1m ||
                        obstacles?.Blocks(start.Point, stand) == true || obstacles?.Blocks(stand, stand) == true) continue;
                    begin = k;
                    break;
                }
                if (begin != 0) break;
            }
            if (begin == 0) return null;
            prior = ToPoint(Point(path[begin]));
            points.Add(prior);
            length = PathRecordingBuffer.Distance(start.Point, prior);
        }
        for (var i = begin; i < path.Count - 1;)
        {
            token.ThrowIfCancellationRequested();
            var j = Math.Min(i + 48, path.Count - 1);
            while (j > i && !Clear(i, j)) j--;
            if (j == i) return null;
            var p = ToPoint(Point(path[j]));
            length += PathRecordingBuffer.Distance(prior, p);
            points.Add(p);
            prior = p;
            i = j;
        }
        if (points.Count == 0 || PathRecordingBuffer.Distance(prior, destination) > radius) return null;
        return new(start.MapId, start.Point, points, length)
        {
            DetailedGround = true, ProjectedGoal = prior,
            StartCorrection = correcting ? points[0] : null,
            PreciseCorners = correcting ? [points[0]] : []
        };

        bool Clear(int i, int j)
        {
            var a = World(prior);
            var b = Point(path[j]);
            var target = ToPoint(b);
            if (avoid && obstacles!.Blocks(prior, target)) return false;
            // Check the actual segment the follower will trace, including the first
            // edge from an off-centre start. A shortcut can clip a missing side cell.
            if (Trace(prior, target) is not { } hit || Math.Abs(hit.End.Z - target.Z) > .1m) return false;
            if (j == i + 1) return true;
            var last = path[i];
            for (var k = 1; k <= (j - i) * 3; k++)
            {
                var p = Vector3.Lerp(a, b, (float)k / ((j - i) * 3));
                var reference = path[i + (k + 1) / 3];
                var deviation = .34f + .1f * reference.Clearance;
                if (Vector3.DistanceSquared(Point(reference), p) > deviation * deviation) return false;
                if (At(Index(p), p.Z) is not { } current || Math.Abs(last.Z - current.Z) > MaxStep ||
                    current.Clearance + 1 < reference.Clearance) return false;
                last = current;
            }
            return last == path[j];
        }
    }
}
