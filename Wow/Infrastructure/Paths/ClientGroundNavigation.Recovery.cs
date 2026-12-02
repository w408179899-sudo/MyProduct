using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    private const float RecoveryRadius = 7;
    private static readonly Vector2[] RecoveryDirections =
        [Vector2.UnitX, new(.7071f, .7071f), Vector2.UnitY, new(-.7071f, .7071f),
            -Vector2.UnitX, new(-.7071f, -.7071f), -Vector2.UnitY, new(.7071f, -.7071f)];

    internal static CoordinateRoute? PlanRecovery(IWowNavigationArchive archive, RoutePosition position, HuntRoutePoint? goal,
        IReadOnlyCollection<HuntRoutePoint> tried, NavigationRadarMap radar,
        Func<HuntRoutePoint, bool> isClear, NavigationMeshCache? cache, CancellationToken token)
    {
        var start = ToMesh(position.Point);
        const float padding = RecoveryRadius + 2;
        var map = new WowMapGeometry(archive, position.MapId);
        var surface = new RadarSurfaceProbe(map.Read(start.X - padding, start.Z - padding,
            start.X + padding, start.Z + padding, token));
        var walls = surface.Slice(start.X - padding, start.Z - padding, start.X + padding, start.Z + padding, start.Y);
        var directions = RecoveryHeadings(position.Point, goal, walls.Concat(radar.Walls));
        var samples = (from distance in new[] { 2.5f, 4.5f, RecoveryRadius }
            from direction in directions
            select (RcVec3f?)new RcVec3f(start.X + direction.X * distance, start.Y, start.Z + direction.Y * distance)).ToArray();
        var mesh = LoadLocalMesh(archive, position.MapId, start, samples, 2f, radar.Doors, cache, token);
        var query = new DtNavMeshQuery(mesh);
        var filter = new DtQueryDefaultFilter();
        foreach (var sample in samples.OfType<RcVec3f>())
        {
            token.ThrowIfCancellationRequested();
            if (!Project(query, filter, sample, out _, out var landing, 1.25f)) continue;
            var length = HorizontalDistance(start, landing);
            if (length is < 1.8f or > RecoveryRadius + 1.2f) continue;
            var anchor = ToWorld(landing);
            if (tried.Any(point => PathRecordingBuffer.Distance(point, anchor) < 1.5) ||
                !isClear(anchor) || !surface.Check(new(position.Point, anchor), checkSideSupport: true)) continue;
            return new(position.MapId, position.Point, [anchor], length);
        }
        return null;
    }

    private static IReadOnlyList<Vector2> RecoveryHeadings(HuntRoutePoint start, HuntRoutePoint? goal, IEnumerable<RadarWall> walls)
    {
        var origin = new Vector2((float)start.X, (float)start.Y);
        var closest = float.MaxValue;
        var away = Vector2.Zero;
        foreach (var wall in walls)
        {
            if (!wall.IsOnFloor(start.Z)) continue;
            if (!ProjectToWall(origin, wall, out var point, out var normal)) continue;
            var offset = origin - point;
            var distance = offset.LengthSquared();
            if (distance >= closest || distance > RecoveryRadius * RecoveryRadius) continue;
            closest = distance;
            away = Vector2.Dot(normal, offset) >= 0 ? normal : -normal;
        }
        var toward = goal is { } target
            ? new Vector2((float)(target.X - start.X), (float)(target.Y - start.Y))
            : Vector2.Zero;
        var directions = new List<Vector2>();
        if (away != Vector2.Zero) directions.Add(away);
        if (toward.LengthSquared() > .01f) directions.Add(Vector2.Normalize(toward));
        directions.AddRange(RecoveryDirections);
        return directions;
    }

    private static IEnumerable<RcVec3f> WallLandingSamples(RcVec3f goal, IReadOnlyList<RadarWall> walls, float reach)
    {
        var origin = new Vector2(goal.X, goal.Z);
        foreach (var wall in walls)
        {
            if (!wall.IsOnFloor((decimal)goal.Y) ||
                !ProjectToWall(origin, wall, out var point, out var normal) ||
                Vector2.DistanceSquared(origin, point) > reach * reach) continue;
            yield return new(point.X + normal.X * .65f, goal.Y, point.Y + normal.Y * .65f);
            yield return new(point.X - normal.X * .65f, goal.Y, point.Y - normal.Y * .65f);
        }
    }

    private static bool ProjectToWall(Vector2 origin, RadarWall wall, out Vector2 point, out Vector2 normal)
    {
        point = default;
        normal = default;
        var a = new Vector2((float)wall.Start.X, (float)wall.Start.Y);
        var edge = new Vector2((float)wall.End.X, (float)wall.End.Y) - a;
        var length = edge.LengthSquared();
        if (length < .001f) return false;
        point = a + edge * Math.Clamp(Vector2.Dot(origin - a, edge) / length, 0, 1);
        normal = Vector2.Normalize(new(-edge.Y, edge.X));
        return true;
    }
}
