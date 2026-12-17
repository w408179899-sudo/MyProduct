using System.Numerics;
using DotRecast.Detour;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    internal static EscapeStep? PlanEscape(IWowNavigationArchive archive, RoutePosition start, HuntRoutePoint? goal,
        HuntEscape memory, Func<HuntRoutePoint, bool> clear, Func<HuntRoutePoint, bool> connected,
        NavigationMeshCache? cache, CancellationToken token, Dictionary<string, object?> trace)
    {
        void Count(string key) => trace[key] = trace.TryGetValue(key, out var n) ? (int)n! + 1 : 1;
        EscapeStep? Reject(string key)
        {
            Count(key);
            return null;
        }
        var origin = start.Point;
        var a = ToMesh(origin);
        var map = new WowMapGeometry(archive, start.MapId);
        var surface = new RadarSurfaceProbe(map.Read(a.X - 7, a.Z - 7, a.X + 7, a.Z + 7, token));
        if (memory.Previous(origin) is { } previous)
        {
            trace["previous"] = previous;
            if (Step(previous, EscapeKind.Trail) is { } trail) return trail;
        }

        var filter = new DtQueryDefaultFilter();
        var candidates = new List<(double Score, EscapeStep Step)>();
        var directions = Enumerable.Range(0, 24).Select(i =>
            new Vector3(MathF.Cos(i * MathF.PI / 12), 0, MathF.Sin(i * MathF.PI / 12))).ToArray();
        var center = RadarSurfaceProbe.ToMesh(origin);
        var inner = 0;
        foreach (var radius in new[] { 40, 60, 100 })
        {
            trace["radius"] = radius;
            var query = new DtNavMeshQuery(LoadLocalMesh(archive, start.MapId, a, [a], radius, null, cache, token));
            foreach (var direction in directions)
            {
                token.ThrowIfCancellationRequested();
                for (var r = inner + 5; r <= radius; r += 5)
                {
                    var sample = center + direction * r;
                    Count("samples");
                    if (!Project(query, filter, new(sample.X, sample.Y, sample.Z), out _, out var landing,
                        Math.Min(10, r * .32f + 1))) continue;
                    var exit = ToWorld(landing);
                    Count("projected");
                    if (Step(exit, EscapeKind.Exit) is not { } step) break;
                    var score = PathRecordingBuffer.Distance(origin, exit) + 2 * Math.Abs(a.Y - landing.Y)
                        + .15 * PathRecordingBuffer.Distance(exit, goal ?? origin);
                    candidates.Add((score, step with { Exit = exit }));
                    break;
                }
            }
            if (candidates.Count > 0) break;
            inner = radius;
        }
        trace["candidates"] = candidates.Count;
        var rank = 0;
        foreach (var candidate in candidates.OrderBy(c => c.Score).Take(3))
        {
            if (candidate.Step.Exit is not { } exit) continue;
            var key = $"exit{++rank}";
            trace[key] = exit;
            trace[key + "Score"] = Math.Round(candidate.Score, 2);
            var reachable = connected(exit);
            trace[key + "Connected"] = reachable;
            if (reachable) return candidate.Step;
        }

        // The exit is only a heading. Never walk a long unverified segment.
        foreach (var target in directions.Select(d => RadarSurfaceProbe.ToWorld(center + d * 5))
                     .OrderBy(p => PathRecordingBuffer.Distance(p, goal ?? origin)))
        {
            token.ThrowIfCancellationRequested();
            if (Step(target, EscapeKind.Explore) is not { } step) continue;
            // Do not retry a rejected landing as blind exploration.
            if (candidates.Any(c => c.Step.Exit is { } exit && PathRecordingBuffer.Distance(exit, step.Point) < 3))
            {
                Count("rejectedLanding");
                continue;
            }
            return step;
        }
        return memory.Parent is { } parent ? Step(parent, EscapeKind.Backtrack) : null;

        EscapeStep? Step(HuntRoutePoint target, EscapeKind kind)
        {
            if (memory.Failed(origin, target)) return Reject("failedHeading");
            var from = RadarSurfaceProbe.ToMesh(origin);
            var delta = RadarSurfaceProbe.ToMesh(target) - from;
            delta.Y = 0;
            var length = delta.Length();
            if (length < 1) return Reject("tooClose");
            var end = from + delta * Math.Min(1, 5 / length);
            var floor = from;
            var count = (int)Math.Ceiling(Math.Min(5, length) / .4);
            // No navmesh required between the samples. Require continuous ground underfoot.
            for (var i = 1; i <= count; i++)
            {
                var p = Vector3.Lerp(from, end, (float)i / count) with { Y = floor.Y };
                if (!surface.FindFloor(p, .6f, out floor, minimumCosine: .55f))
                {
                    trace.TryAdd("firstUnsupported", RadarSurfaceProbe.ToWorld(p));
                    return Reject("unsupported");
                }
                if (floor.Y - p.Y > .36f) return Reject("steepRise");
            }
            var point = RadarSurfaceProbe.ToWorld(floor);
            if (kind is EscapeKind.Trail or EscapeKind.Backtrack && Math.Abs(point.Z - target.Z) > 1) return Reject("wrongFloor");
            if (kind is EscapeKind.Exit or EscapeKind.Explore && memory.Visited(point)) return Reject("revisited");
            if (!clear(point)) return null;
            return new(point, kind);
        }
    }
}
