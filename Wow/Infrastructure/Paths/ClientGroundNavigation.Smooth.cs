using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    // The search is finished. No tiles or door flags are changed after publishing the mesh.
    // Keep only the static mesh and wall policy, never the archive, tile loader or search query.
    private static CoordinateRoute PrepareGround(CoordinateRoute route, DtNavMesh mesh,
        Func<HuntRoutePoint, HuntRoutePoint, bool>? passage, HuntMonsterObstacles? obstacles, CancellationToken token)
    {
        if (passage is null || !route.SupportsSmoothGround ||
            route.Waypoints.Count == 0) return route;
        token.ThrowIfCancellationRequested();
        var query = new DtNavMeshQuery(mesh);
        var filter = new DtQueryDefaultFilter();
        bool OnGround(HuntRoutePoint point) => Project(query, filter, ToMesh(point), out _, out _, 1.2f, .25f);
        var first = 0;
        if (!OnGround(route.Start))
        {
            // An indoor start can lie outside the eroded mesh. Keep the original
            // precise departure and resume only at a mapped exit on verified ground.
            if (!route.ThroughDoor) return route;
            var exit = route.DoorExits.FirstOrDefault(i => i + 1 < route.Waypoints.Count && OnGround(route.Waypoints[i]), -1);
            if (exit < 0) return route;
            first = exit + 1;
        }
        var ground = new SmoothGround(() => OpenTrace(mesh, passage), obstacles?.ForSteering ?? HuntMonsterObstacles.Empty,
            route.CanReplanGround) { FirstSmoothLeg = first };
        return route with { SmoothGround = ground };
    }

    internal static SmoothGround? PrepareFixedGround(IWowNavigationArchive archive, CoordinateRoute route,
        NavigationMeshCache? cache, Func<HuntRoutePoint, HuntRoutePoint, bool> passage,
        HuntMonsterObstacles? obstacles, CancellationToken token)
    {
        var targets = route.Waypoints.Select(p => (RcVec3f?)ToMesh(p)).ToArray();
        var mesh = LoadLocalMesh(archive, route.MapId, ToMesh(route.Start), targets, 4, null, cache, token,
            detailed: true, sequential: true);
        var trace = OpenTrace(mesh, passage);
        var precise = route.JumpWaypoints.ToHashSet();
        var from = route.Start;
        for (var i = 0; i < route.Waypoints.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var to = route.Waypoints[i];
            if (trace(from, to) is not { } hit || Math.Abs(hit.End.Z - to.Z) > 1) precise.Add(i);
            from = to;
        }
        if (precise.Count == route.Waypoints.Count) return null;
        return new SmoothGround(() => OpenTrace(mesh, passage), obstacles?.ForSteering ?? HuntMonsterObstacles.Empty,
            AllowReplan: false) { PreciseLegs = precise };
    }

    internal static GroundTrace? OpenPursuitTrace(IWowNavigationArchive archive, RoutePosition start,
        HuntRoutePoint target, NavigationMeshCache? cache, Func<HuntRoutePoint, HuntRoutePoint, bool> passage,
        CancellationToken token)
    {
        if (!InMapBounds(start.Point) || !InMapBounds(target)) return null;
        var mesh = LoadLocalMesh(archive, start.MapId, ToMesh(start.Point), [ToMesh(target)], 12, null, cache, token);
        var trace = OpenTrace(mesh, passage);
        return trace(start.Point, target) is { } hit && Math.Abs(hit.End.Z - target.Z) <= 1 ? trace : null;
    }

    private static GroundTrace OpenTrace(DtNavMesh mesh, Func<HuntRoutePoint, HuntRoutePoint, bool> passage)
    {
        var query = new DtNavMeshQuery(mesh);
        var filter = new DtQueryDefaultFilter();
        return (from, to) =>
        {
            if (!InMapBounds(from) || !InMapBounds(to) ||
                !Project(query, filter, ToMesh(from), out var origin, out var start, 1.2f, .25f) ||
                !Project(query, filter, ToMesh(to), out var goal, out var end, 2f, .10f) ||
                !ConnectedGround(mesh, query, filter, origin, start, goal, end)) return null;
            var landing = ToWorld(end);
            if (!passage(from, landing)) return null;
            return new GroundSample(landing, WallClearance(query, filter, goal, end));
        };
    }

    private static bool ConnectedGround(DtNavMesh mesh, DtNavMeshQuery query, IDtQueryFilter filter,
        long origin, RcVec3f start, long goal, RcVec3f end)
    {
        Span<long> polygons = stackalloc long[512];
        if (!query.Raycast(origin, start, end, filter, out var hit, out _, polygons, out var count, polygons.Length).Succeeded() ||
            count == 0 || (1 - hit) * HorizontalDistance(start, end) > .015f) return false;
        var last = polygons[count - 1];
        if (last == goal) return true;
        // Funnel endpoints lie on shared vertices. Either adjacent poly can win FindNearestPoly.
        mesh.ClosestPointOnPoly(last, end, out var onLast, out _);
        return HorizontalDistance(onLast, end) <= .015f && Math.Abs(onLast.Y - end.Y) < .15f;
    }
}
