using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    // A large polygon can contain both a monster and a perfectly safe route around it.
    // Prefer other corridors during A*, but never exclude a polygon on that basis.
    private sealed class ObstacleCostFilter(HuntMonsterObstacles obstacles, CancellationToken token) : IDtQueryFilter
    {
        private readonly DtQueryDefaultFilter _filter = new();

        public bool PassFilter(long reference, DtMeshTile tile, DtPoly polygon) =>
            _filter.PassFilter(reference, tile, polygon);

        public float GetCost(RcVec3f start, RcVec3f end, long prior, DtMeshTile priorTile, DtPoly priorPoly,
            long current, DtMeshTile currentTile, DtPoly currentPoly, long next, DtMeshTile nextTile, DtPoly nextPoly)
        {
            token.ThrowIfCancellationRequested();
            var distance = RcVec3f.Distance(start, end);
            return obstacles.Blocks(ToWorld(start), ToWorld(end)) ? distance + 1000 : distance;
        }
    }

    // Funnel corners may still cut across a circle even if the corridor was safe.
    // Repair only obstructed legs, keeping the existing door pairs indivisible.
    private static bool AvoidObstacles(DtNavMesh mesh, DtNavMeshQuery query, IDtQueryFilter filter, RcVec3f start,
        List<RcVec3f> points, HashSet<RcVec3f>? doors, List<int>? exits, HuntMonsterObstacles obstacles,
        CancellationToken token)
    {
        for (var i = 0; i < points.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var from = i == 0 ? start : points[i - 1];
            if (!obstacles.Blocks(ToWorld(from), ToWorld(points[i]))) continue;
            if (exits?.Contains(i) == true) return false;
            var last = i;
            while (obstacles.Blocks(ToWorld(points[last]), ToWorld(points[last])))
            {
                if (doors?.Contains(points[last]) == true || ++last == points.Count) return false;
            }
            var corners = Bypass(mesh, query, filter, from, points[last], obstacles, token);
            if (corners is null) return false;
            points.RemoveRange(i, last - i);
            points.InsertRange(i, corners);
            if (exits is not null)
                for (var j = 0; j < exits.Count; j++)
                    if (exits[j] > last) exits[j] += corners.Count - (last - i);
            i += corners.Count;
        }
        return true;
    }

    private readonly record struct GroundNode(long Polygon, RcVec3f Ground);

    // Query a small visibility graph on the already loaded Detour surface. Every new
    // segment must satisfy both the exact cylinder test and same-floor mesh raycast.
    private static List<RcVec3f>? Bypass(DtNavMesh mesh, DtNavMeshQuery query, IDtQueryFilter filter, RcVec3f start, RcVec3f end,
        HuntMonsterObstacles obstacles, CancellationToken token)
    {
        if (!Project(query, filter, start, out var startRef, out var a) ||
            !Project(query, filter, end, out var endRef, out var b)) return null;
        var from = ToWorld(start);
        var to = ToWorld(end);
        var blockers = obstacles.Circles.Where(c => HuntMonsterObstacles.Intersects(from, to, c)).ToHashSet();
        var nodes = new List<GroundNode> { new(startRef, a), new(endRef, b) };
        foreach (var circle in blockers) Sample(circle, 1.25f);
        var path = Search();
        if (path is not null) return path;

        // Include the entire connected chain, e.g. a wall represented by overlapping
        // circles. Collinear interior samples constrain edges but need no ring nodes.
        var pending = new Queue<HuntMonsterCircle>(blockers);
        var circles = obstacles.Circles;
        while (pending.TryDequeue(out var current))
        {
            token.ThrowIfCancellationRequested();
            foreach (var other in circles)
            {
                if (blockers.Contains(other)) continue;
                var dx = other.Center.X - current.Center.X;
                var dy = other.Center.Y - current.Center.Y;
                var reach = other.Radius + current.Radius + 3;
                if (dx * dx + dy * dy > reach * reach ||
                    Math.Abs(other.Center.Z - current.Center.Z) > other.HalfHeight + current.HalfHeight) continue;
                blockers.Add(other);
                pending.Enqueue(other);
            }
        }
        for (var i = 0; i < circles.Count; i++)
            if (blockers.Contains(circles[i]) && !IsInterior(i)) Sample(circles[i], .2f);
        return Search();

        bool IsInterior(int index)
        {
            if (index == 0 || index + 1 == circles.Count) return false;
            var (p, q, r) = (circles[index - 1], circles[index], circles[index + 1]);
            return p.Radius == q.Radius && q.Radius == r.Radius &&
                Math.Abs(p.Center.X - q.Center.X) <= q.Radius && Math.Abs(p.Center.Y - q.Center.Y) <= q.Radius &&
                Math.Abs(p.Center.X + r.Center.X - 2 * q.Center.X) < .001m &&
                Math.Abs(p.Center.Y + r.Center.Y - 2 * q.Center.Y) < .001m &&
                Math.Abs(p.Center.Z + r.Center.Z - 2 * q.Center.Z) < .001m;
        }

        void Sample(HuntMonsterCircle circle, float gap)
        {
            token.ThrowIfCancellationRequested();
            var sides = circle.Radius <= 10 ? 16 : 24;
            var center = ToMesh(circle.Center);
            var radius = ((float)circle.Radius + gap) / MathF.Cos(MathF.PI / sides);
            for (var i = 0; i < sides; i++)
            {
                var (sin, cos) = MathF.SinCos(2 * MathF.PI * i / sides);
                var sample = new RcVec3f(center.X + cos * radius, center.Y, center.Z + sin * radius);
                if (!Project(query, filter, sample, out var polygon, out var ground,
                        Math.Max(2.5f, (float)circle.HalfHeight), .25f)) continue;
                var point = ToWorld(ground);
                if (!obstacles.Blocks(point, point)) nodes.Add(new(polygon, ground));
            }
        }

        List<RcVec3f>? Search()
        {
            var queue = new PriorityQueue<int, float>();
            var distance = new float[nodes.Count];
            var parent = new int[nodes.Count];
            var closed = new bool[nodes.Count];
            Array.Fill(distance, float.PositiveInfinity);
            distance[0] = 0;
            queue.Enqueue(0, 0);
            while (queue.TryDequeue(out var current, out _))
            {
                token.ThrowIfCancellationRequested();
                if (closed[current]) continue;
                if (current == 1)
                {
                    var result = new List<RcVec3f>();
                    for (var i = parent[1]; i != 0; i = parent[i]) result.Add(nodes[i].Ground);
                    result.Reverse();
                    return result;
                }
                closed[current] = true;
                var source = nodes[current];
                var origin = current == 0 ? from : ToWorld(source.Ground);
                for (var next = 1; next < nodes.Count; next++)
                {
                    if (closed[next]) continue;
                    var target = nodes[next];
                    var cost = distance[current] + RcVec3f.Distance(source.Ground, target.Ground);
                    if (cost >= distance[next] || obstacles.Blocks(origin, next == 1 ? to : ToWorld(target.Ground)) ||
                        !ConnectedGround(mesh, query, filter, source.Polygon, source.Ground, target.Polygon, target.Ground))
                        continue;
                    distance[next] = cost;
                    parent[next] = current;
                    queue.Enqueue(next, cost + RcVec3f.Distance(target.Ground, b));
                }
            }
            return null;
        }
    }
}
