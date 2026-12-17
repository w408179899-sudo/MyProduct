using System.Numerics;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

// Local, multi-level collision grid. Only static geometry is reusable between searches.
internal sealed class CollisionWalkGrid
{
    private const float Step = .4f;
    private const float MaxStep = .69f;
    internal const int Margin = 72;
    internal const int MaxDistance = 320;
    private const int Padding = (int)(Margin / Step);
    private readonly int _left, _bottom, _width, _height;
    private readonly Cell?[] _columns;

    private sealed class Cell(int index, float z, Cell? next)
    {
        internal readonly int Index = index;
        internal readonly float Z = z;
        internal readonly Cell? Next = next;
        internal int Clearance = 6;
    }

    private sealed record Sample(float Z, bool Floor, Sample? Next);
    private readonly record struct Visit(double Cost, Cell? Previous);

    private static Vector3 World(HuntRoutePoint point) => new((float)point.X, (float)point.Y, (float)point.Z);
    private Vector3 Point(Cell c) => new((_left + c.Index % _width) * Step, (_bottom + c.Index / _width) * Step, c.Z);
    private static HuntRoutePoint ToPoint(Vector3 p) => new((decimal)p.X, (decimal)p.Y, (decimal)p.Z);
    private int Index(Vector3 p) => ((int)MathF.Round(p.Y / Step) - _bottom) * _width + (int)MathF.Round(p.X / Step) - _left;

    internal CollisionWalkGrid(HuntRoutePoint from, HuntRoutePoint to,
        Func<float, float, float, float, TriangleGeometry> read, CancellationToken token)
    {
        var min = Vector3.Min(World(from), World(to)) / Step;
        var max = Vector3.Max(World(from), World(to)) / Step;
        _left = (int)MathF.Floor(min.X) - Padding;
        _bottom = (int)MathF.Floor(min.Y) - Padding;
        _width = (int)MathF.Ceiling(max.X) + Padding - _left + 1;
        _height = (int)MathF.Ceiling(max.Y) + Padding - _bottom + 1;
        if ((long)_width * _height > 900000) throw new ArgumentOutOfRangeException(nameof(to));
        _columns = new Cell?[_width * _height];
        var geometry = read(_left * Step, _bottom * Step, (_left + _width) * Step, (_bottom + _height) * Step);
        Build(geometry, token);
    }

    internal bool Covers(HuntRoutePoint point)
    {
        var p = World(point) / Step;
        return p.X >= _left + 8 && p.X < _left + _width - 8 && p.Y >= _bottom + 8 && p.Y < _bottom + _height - 8;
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
                            samples[index] = new(low, false, samples[index]);
                            samples[index] = new(high, false, samples[index]);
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

        for (var i = 0; i < samples.Length; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            for (var s = samples[i]; s != null; s = s.Next)
            {
                if (!s.Floor || At(i, s.Z, .1f) != null) continue;
                var clear = true;
                for (var hit = samples[i]; hit != null; hit = hit.Next)
                    if (hit.Z - s.Z is > .48f and < 2.1f) { clear = false; break; }
                if (clear) _columns[i] = new(i, s.Z, _columns[i]);
            }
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
        Cell? best = null;
        for (var c = _columns[index]; c != null; c = c.Next)
        {
            var dz = Math.Abs(c.Z - z);
            if (dz > tolerance) continue;
            best = c;
            tolerance = dz;
        }
        return best;
    }

    internal CoordinateRoute? Search(RoutePosition start, HuntRoutePoint destination, double radius,
        HuntMonsterObstacles? obstacles, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var from = World(start.Point);
        var goal = World(destination);
        if (!Covers(start.Point) || !Covers(destination) || At(Index(from), from.Z) is not { } first) return null;
        var visited = new Dictionary<Cell, Visit> { [first] = new(0, null) };
        var open = new PriorityQueue<Cell, double>();
        open.Enqueue(first, 0);
        var avoid = obstacles is { Circles.Count: > 0 };
        Cell? end = null;
        // The caller has already reserved the follower's braking distance. Do not
        // steer into a solid mailbox or counter when a usable stand is reached.
        var standRadius = Math.Min(radius, 3.15);
        var iterations = 0;
        while (open.TryDequeue(out var cell, out var priority))
        {
            if ((iterations++ & 255) == 0) token.ThrowIfCancellationRequested();
            var here = Point(cell);
            var remaining = Vector3.Distance(here, goal);
            var cost = visited[cell].Cost;
            if (priority > cost + remaining + .001) continue;
            if (remaining <= radius && Math.Abs(here.Z - goal.Z) <= 2.5f && cell != first)
            {
                if (end == null || remaining < Vector3.Distance(Point(end), goal)) end = cell;
                if (remaining <= standRadius) break;
            }
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                var next = At(cell.Index + dx + dy * _width, cell.Z);
                if (next == null) continue;
                if (dx != 0 && dy != 0 &&
                    (At(cell.Index + dx, cell.Z) == null || At(cell.Index + dy * _width, cell.Z) == null)) continue;
                var there = Point(next);
                var gap = 6 - next.Clearance;
                var total = cost + Vector3.Distance(here, there) * (1 + gap * gap * gap * .08 + 2 * Math.Abs(next.Z - cell.Z));
                if (visited.TryGetValue(next, out var previous) && previous.Cost <= total) continue;
                if (avoid && obstacles!.Blocks(ToPoint(here), ToPoint(there))) continue;
                visited[next] = new(total, cell);
                open.Enqueue(next, total + Vector3.Distance(there, goal));
            }
        }
        if (end == null) return null;

        var path = new List<Cell>();
        for (Cell? c = end; c != null; c = visited[c].Previous) path.Add(c);
        path.Reverse();
        var points = new List<HuntRoutePoint>();
        var prior = start.Point;
        double length = 0;
        for (var i = 0; i < path.Count - 1;)
        {
            token.ThrowIfCancellationRequested();
            var j = Math.Min(i + 48, path.Count - 1);
            while (j > i + 1 && !Clear(i, j)) j--;
            var p = ToPoint(Point(path[j]));
            length += PathRecordingBuffer.Distance(prior, p);
            points.Add(p);
            prior = p;
            i = j;
        }
        if (points.Count == 0 || PathRecordingBuffer.Distance(prior, destination) > radius) return null;
        return new(start.MapId, start.Point, points, length) { DetailedGround = true, ProjectedGoal = prior };

        bool Clear(int i, int j)
        {
            var a = World(prior);
            var b = Point(path[j]);
            if (avoid && obstacles!.Blocks(prior, ToPoint(b))) return false;
            var last = path[i];
            for (var k = 1; k <= (j - i) * 3; k++)
            {
                var p = Vector3.Lerp(a, b, (float)k / ((j - i) * 3));
                var reference = path[i + (k + 1) / 3];
                var deviation = .34f + .1f * reference.Clearance;
                if (Vector3.DistanceSquared(Point(reference), p) > deviation * deviation) return false;
                var current = At(Index(p), p.Z);
                if (current == null || Math.Abs(last.Z - current.Z) > MaxStep ||
                    current.Clearance + 1 < reference.Clearance) return false;
                last = current;
            }
            return last == path[j];
        }
    }
}
