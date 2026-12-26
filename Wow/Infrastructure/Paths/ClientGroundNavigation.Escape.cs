using DotRecast.Detour;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    internal static EscapeStep? PlanEscape(IWowNavigationArchive archive, RoutePosition start, HuntRoutePoint? goal,
        HuntEscape memory, Func<HuntRoutePoint, bool> clear,
        NavigationMeshCache? cache, CancellationToken token, Dictionary<string, object?> trace)
    {
        void Count(string key) => trace[key] = trace.TryGetValue(key, out var n) ? (int)n! + 1 : 1;
        const int radius = 30;
        var origin = start.Point;
        token.ThrowIfCancellationRequested();

        // Recorded positions are evidence of prior movement, even outside the ground mesh.
        if (memory.Previous(origin) is { } previous)
        {
            trace["previous"] = previous;
            if (Allowed(previous)) return new(previous, EscapeKind.Trail);
        }

        // Project only the destination. Neither the approach nor the onward route needs a mesh path.
        trace["radius"] = radius;
        var center = ToMesh(origin);
        var query = new DtNavMeshQuery(LoadLocalMesh(archive, start.MapId, center, [center], radius, null, cache, token));
        var filter = new DtQueryDefaultFilter();
        var bestScore = double.PositiveInfinity;
        HuntRoutePoint? best = null;
        var candidates = 0;
        for (var x = -radius; x <= radius; x++)
        for (var y = -radius; y <= radius; y++)
        {
            if (x * x + y * y > radius * radius) continue;
            token.ThrowIfCancellationRequested();
            Count("samples");
            if (!Project(query, filter, new(center.X + x, center.Y, center.Z + y), out _, out var landing, 10)) continue;
            Count("projected");
            var point = ToWorld(landing);
            var distance = PathRecordingBuffer.Distance(origin, point);
            if (distance > radius || HorizontalDistance(center, landing) < 1 || memory.Visited(point)) continue;
            var score = distance + 2 * Math.Abs(center.Y - landing.Y)
                + .15 * PathRecordingBuffer.Distance(point, goal ?? origin);
            if (!Allowed(point)) continue;
            candidates++;
            if (score >= bestScore) continue;
            bestScore = score;
            best = point;
        }
        trace["candidates"] = candidates;
        if (best is { } exit) return new(exit, EscapeKind.Exit, exit);
        return memory.Parent is { } parent && PathRecordingBuffer.Distance(origin, parent) is >= 1 and <= radius
            && Allowed(parent) ? new(parent, EscapeKind.Backtrack) : null;

        bool Allowed(HuntRoutePoint target)
        {
            if (!memory.Failed(origin, target)) return clear(target);
            Count("failedHeading");
            return false;
        }
    }
}
