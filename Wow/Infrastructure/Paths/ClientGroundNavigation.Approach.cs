using DotRecast.Detour;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    // Called only for the selected route. Retain the target, special crossings and
    // arrival contract. A string of short funnel edges often represents a single bend.
    internal static CoordinateRoute RefineApproach(CoordinateRoute route, HuntMonsterObstacles obstacles,
        Func<SmoothGround?> finer, CancellationToken token)
    {
        var points = route.Waypoints;
        if (route.SmoothGround is not { AllowReplan: true } original || route.DetailedGround || !route.CanReplanGround ||
            route.CenteredCorners.Count != 0 || points.Count is < 3 or > 64) return route;
        var source = original.Open();
        var bends = new List<(int First, int Last)>();
        for (var i = 0; i + 2 < points.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var first = i;
            while (i + 2 < points.Count && Distance(points[i], points[i + 1]) <= 3) i++;
            if (first != i && Enumerable.Range(first, i - first + 1).Any(j =>
                    source(points[j], points[j]) is { Clearance: < .45 }))
                bends.Add((first, i));
        }
        if (bends.Count == 0) return route;

        var fine = finer();
        var ground = fine ?? original;
        var trace = ground.Open();
        var result = points.ToList();
        // Bound optional probes independently of the number of vertices in a funnel.
        var samplesLeft = 2048;
        // Edit backwards so indices of bends still to be considered remain valid.
        for (var k = bends.Count - 1; k >= 0 && samplesLeft > 0; k--)
        {
            var (first, last) = bends[k];
            var a = first == 0 ? route.Start : result[first - 1];
            var b = result[last + 1];
            if (Clearance(a, b) >= .85)
            {
                result.RemoveRange(first, last - first + 1);
                continue;
            }

            var best = double.NegativeInfinity;
            HuntRoutePoint? via = null;
            for (var i = first; i <= last && samplesLeft > 0; i++)
            {
                token.ThrowIfCancellationRequested();
                var vertex = points[i];
                Consider(vertex);
                for (var j = 0; j < 8; j++)
                {
                    var angle = j * Math.PI / 4;
                    Consider(vertex with { X = vertex.X + (decimal)(.85 * Math.Cos(angle)),
                        Y = vertex.Y + (decimal)(.85 * Math.Sin(angle)) });
                }
            }
            if (via is null) continue;
            result[first] = via.Value;
            result.RemoveRange(first + 1, last - first);

            void Consider(HuntRoutePoint candidate)
            {
                if (trace(candidate, candidate) is not { Clearance: >= .85 } hit ||
                    Math.Abs(hit.End.Z - candidate.Z) >= 1) return;
                var incoming = Clearance(a, hit.End);
                if (incoming < .55) return;
                var room = Math.Min(incoming, Clearance(hit.End, b));
                if (room < .55) return;
                var score = room + .25 * Math.Min(1.5, hit.Clearance) - .12 * (Distance(a, hit.End) + Distance(hit.End, b));
                if (score <= best) return;
                via = hit.End;
                best = score;
            }
        }
        if (result.Count == points.Count) return route;
        var previous = route.Start;
        var length = 0d;
        foreach (var point in result)
        {
            token.ThrowIfCancellationRequested();
            // Unchanged links may have different heights or connectivity on the finer floor.
            if (trace(previous, point) is not { } hit || Math.Abs(hit.End.Z - point.Z) >= 1 ||
                obstacles.Blocks(previous, hit.End)) return route;
            length += Distance(previous, point);
            previous = point;
        }
        var updated = route with { Waypoints = result.ToArray(), Length = length, DetailedGround = fine is not null,
            SmoothGround = ground with { Obstacles = obstacles } };
        return length <= route.Length * 1.1 + 1 && updated.CanReplanGround && !obstacles.Blocks(updated)
            ? updated : route;

        static double Distance(HuntRoutePoint a, HuntRoutePoint b) => PathRecordingBuffer.Distance(a, b);

        // Check the whole chord first. A clear endpoint alone says nothing about
        // how close the middle of a diagonal passes to the inside edge.
        double Clearance(HuntRoutePoint from, HuntRoutePoint to)
        {
            var length = Distance(from, to);
            if (length > 32 || samplesLeft <= 0 || trace(from, to) is not { } hit || Math.Abs(hit.End.Z - to.Z) >= 1 ||
                obstacles.Blocks(from, hit.End)) return 0;
            var min = hit.Clearance;
            var steps = (int)Math.Ceiling(length / .5);
            for (var i = 1; i < steps && min >= .55; i++)
            {
                var t = (decimal)i / steps;
                var p = new HuntRoutePoint(from.X + (to.X - from.X) * t, from.Y + (to.Y - from.Y) * t,
                    from.Z + (to.Z - from.Z) * t);
                if (--samplesLeft < 0 || trace(from, p) is not { } sample || obstacles.Blocks(from, sample.End)) return 0;
                min = Math.Min(min, sample.Clearance);
            }
            return min;
        }
    }

    internal static SmoothGround? ResidentApproach(IWowNavigationArchive archive, NavigationMeshCache cache,
        CoordinateRoute route, Func<HuntRoutePoint, HuntRoutePoint, bool> passage, CancellationToken token)
    {
        var key = NavigationMeshCache.Identity(archive) + DetailedCacheSuffix;
        var mesh = NewMesh();
        var covered = new HashSet<(int X, int Z)>();
        var prior = ToMesh(route.Start);
        foreach (var point in route.Waypoints)
        {
            var next = ToMesh(point);
            foreach (var tile in Corridor(prior, next, 6))
            {
                token.ThrowIfCancellationRequested();
                if (!covered.Add(tile)) continue;
                if (covered.Count > 16 || cache.GetResident(key, route.MapId, tile.X, tile.Z) is not { } parameters ||
                    DtNavMeshBuilder.CreateNavMeshData(parameters) is not { } data ||
                    !mesh.AddTile(data, 0, 0, out _).Succeeded()) return null;
            }
            prior = next;
        }
        return route.SmoothGround! with { Open = () => OpenTrace(mesh, passage) };
    }
}
