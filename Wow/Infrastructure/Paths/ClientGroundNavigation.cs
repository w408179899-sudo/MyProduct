using System.Diagnostics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    private const float CellSize = .50f;
    private const float CellHeight = .20f;
    private const int CellsPerTile = 192;
    private const float TileSize = CellsPerTile * CellSize;
    private const float Origin = -WowMapGeometry.WorldOrigin;
    private const float AgentRadius = 1.1f;
    private const float AgentHeight = 2f;
    private const float AgentClimb = .60f;
    private const int PolygonVertices = 6;
    private const int TileBudget = 768;
    private const int Border = 6;
    private static readonly int WorldTileCount = (int)Math.Ceiling(-2 * Origin / TileSize);
    private static readonly RcConfig Config = new(true, CellsPerTile, CellsPerTile, Border,
        RcPartition.WATERSHED, CellSize, CellHeight, 42, AgentHeight, AgentRadius, AgentClimb,
        1.0f, 4.0f, 12, 1.0f, PolygonVertices, 6, 1, true, true, true, new RcAreaModification(1), true);

    public static CoordinateRoute Plan(string selectedDirectory, RoutePosition position, HuntRoutePoint goal, CancellationToken token,
        Action<IReadOnlyDictionary<string, object?>>? reportSearch = null, IReadOnlyList<RadarDoor>? doors = null)
    {
        var start = ToMesh(position.Point);
        var end = ToMesh(goal);
        token.ThrowIfCancellationRequested();
        var path = WowClientDirectory.RequireMatching(selectedDirectory);
        using var archive = new CascArchive(path);
        var source = new WowMapGeometry(archive, position.MapId);
        var nav = NewMesh();
        var links = new DoorLinks(source, doors, token);
        var built = new HashSet<(int X, int Z)>();
        var meshTiles = 0;
        var triedDoors = false;
        foreach (var margin in new[] { 72f, 180f, 360f, 720f })
        {
            var started = Stopwatch.StartNew();
            var tiles = Corridor(start, end, margin).Where(tile => !built.Contains(tile)).ToArray();
            if (built.Count + tiles.Length > TileBudget)
                throw new InvalidOperationException("寻路区域太大，请先输入更近的中途坐标。");
            foreach (var tile in tiles)
            {
                token.ThrowIfCancellationRequested();
                var mesh = BuildTile(source, tile.X, tile.Z, token, links);
                if (mesh is not null)
                {
                    if (!nav.AddTile(mesh, 0, 0, out _).Succeeded())
                        throw new InvalidOperationException("无法拼接地面导航网格。");
                    meshTiles++;
                }
                built.Add(tile);
            }
            token.ThrowIfCancellationRequested();
            var details = new Dictionary<string, object?>();
            details["validatedDoorCount"] = links.EnableConnected(nav);
            var outcome = FindPath(nav, start, end, out var route, details);
            if (outcome == SearchOutcome.PartialCorridor && !triedDoors)
            {
                triedDoors = true;
                var candidates = DiscoverDoors(source, nav, NearbyPortals(source, start, end, token), token);
                var active = AddDiscoveredDoors(source, nav, links, candidates, token);
                if (active > 0)
                {
                    details["validatedDoorCount"] = active;
                    outcome = FindPath(nav, start, end, out route, details);
                }
                details["portalCandidates"] = candidates.Length;
                details["portalBridges"] = candidates.Count(door => door.Bridges);
            }
            details["outcome"] = outcome.ToString();
            details["searchMargin"] = margin;
            details["addedTileCount"] = tiles.Length;
            details["testedTileCount"] = built.Count;
            details["meshTileCount"] = meshTiles;
            details["attemptMs"] = started.ElapsedMilliseconds;
            reportSearch?.Invoke(details);
            if (outcome == SearchOutcome.Reached)
                return new(position.MapId, position.Point, route.Select(ToWorld).ToArray(), Measure(start, route),
                    details.TryGetValue("doorCrossings", out var crossings) && crossings is int count && count > 0);
            if (outcome == SearchOutcome.StartOutside)
                throw new InvalidOperationException("当前位置附近没有可走的地面，请先移动到开阔地。");
            if (outcome == SearchOutcome.EndOutside)
                throw new InvalidOperationException("目标坐标附近没有可走的地面，请检查 XYZ。");
        }
        throw new InvalidOperationException("目标没有可达的同层地面路线，请检查目标坐标和 Z 高度。");
    }

    private static DtNavMesh NewMesh()
    {
        var nav = new DtNavMesh();
        if (!nav.Init(new DtNavMeshParams
        {
            orig = new(Origin, 0, Origin), tileWidth = TileSize, tileHeight = TileSize,
            maxTiles = TileBudget, maxPolys = 16_384
        }, PolygonVertices).Succeeded())
            throw new InvalidOperationException("无法初始化地面导航网格。");
        return nav;
    }

    private static DtMeshData? BuildTile(WowMapGeometry source, int x, int z, CancellationToken token, DoorLinks links)
    {
        const float pad = CellSize * Border;
        var minX = Origin + x * TileSize;
        var minZ = Origin + z * TileSize;
        var geometry = source.Read(minX - pad, minZ - pad, minX + TileSize + pad, minZ + TileSize + pad, token);
        if (geometry.Triangles.Count == 0) return null;
        var input = new RcSampleInputGeomProvider(geometry.Vertices, geometry.Triangles);
        var boundsMin = new RcVec3f(Origin, input.GetMeshBoundsMin().Y - 2, Origin);
        var boundsMax = new RcVec3f(-Origin, input.GetMeshBoundsMax().Y + 2, -Origin);
        var result = new RcBuilder().Build(input, new RcBuilderConfig(Config, boundsMin, boundsMax, x, z), false);
        var mesh = result.Mesh;
        if (mesh.npolys == 0) return null;
        Array.Fill(mesh.flags, 1);
        var detail = result.MeshDetail;
        var parameters = new DtNavMeshCreateParams
        {
            verts = mesh.verts, vertCount = mesh.nverts, polys = mesh.polys, nvp = mesh.nvp,
            polyFlags = mesh.flags, polyAreas = mesh.areas, polyCount = mesh.npolys,
            detailMeshes = detail.meshes, detailVerts = detail.verts, detailVertsCount = detail.nverts,
            detailTris = detail.tris, detailTriCount = detail.ntris, tileX = x, tileZ = z,
            bmin = mesh.bmin, bmax = mesh.bmax, cs = mesh.cs, ch = mesh.ch,
            walkableHeight = AgentHeight, walkableRadius = AgentRadius, walkableClimb = AgentClimb, buildBvTree = true
        };
        links.Attach(parameters);
        return DtNavMeshBuilder.CreateNavMeshData(parameters)
            ?? throw new InvalidOperationException("地图块无法生成可用的寻路网格。");
    }

    private static SearchOutcome FindPath(DtNavMesh nav, RcVec3f start, RcVec3f end, out RcVec3f[] waypoints,
        Dictionary<string, object?> details, bool allowPartial = false)
    {
        waypoints = [];
        var query = new DtNavMeshQuery(nav);
        var filter = new DtQueryDefaultFilter();
        var startAccepted = Project(query, filter, start, out var startRef, out var a);
        var endAccepted = Project(query, filter, end, out var endRef, out var b);
        RecordProjection("start", start, startRef, a, startAccepted);
        RecordProjection("target", end, endRef, b, endAccepted);
        if (!startAccepted) return SearchOutcome.StartOutside;
        if (!endAccepted) return SearchOutcome.EndOutside;
        var corridor = new long[16_384];
        var found = query.FindPath(startRef, endRef, a, b, filter, corridor, out var count, corridor.Length);
        details["pathQuerySucceeded"] = found.Succeeded();
        details["corridorPolygons"] = count;
        details["corridorLastPolygon"] = count == 0 ? 0 : corridor[count - 1];
        if (!found.Succeeded() || count == 0) return SearchOutcome.NoCorridor;
        var partial = corridor[count - 1] != endRef;
        if (partial)
        {
            if (!allowPartial) return SearchOutcome.PartialCorridor;
            nav.ClosestPointOnPoly(corridor[count - 1], b, out b, out _);
        }
        var straight = new DtStraightPath[count * 2 + 2];
        var result = query.FindStraightPath(a, b, corridor, count, straight, out var corners, straight.Length, 0);
        details["straightQuerySucceeded"] = result.Succeeded();
        details["straightPointCount"] = corners;
        details["straightLastFlags"] = corners == 0 ? 0 : straight[corners - 1].flags;
        if (!result.Succeeded() || corners == 0 || (straight[corners - 1].flags & 2) == 0) return SearchOutcome.NoStraightPath;
        if (!partial && startRef == endRef && HorizontalDistance(start, b) <= .60f && Math.Abs(start.Y - b.Y) <= 1.65f)
            return SearchOutcome.Reached;
        var points = new List<RcVec3f>();
        var doorCrossings = 0;
        for (var i = 0; i < corners; i++)
        {
            var point = straight[i];
            if (i != 0 || corners == 1) AddPoint(point.pos);
            if ((point.flags & 4) == 0) continue;
            var index = Array.IndexOf(corridor, point.refs, 0, count);
            RcVec3f entrance = default;
            RcVec3f exit = default;
            if (index > 0 && nav.GetOffMeshConnectionPolyEndPoints(corridor[index - 1], point.refs,
                ref entrance, ref exit).Succeeded())
            {
                AddPoint(entrance);
                AddPoint(exit);
                doorCrossings++;
            }
        }
        details["doorCrossings"] = doorCrossings;
        waypoints = points.ToArray();
        return partial ? SearchOutcome.PartialCorridor : SearchOutcome.Reached;

        void AddPoint(RcVec3f point)
        {
            if (points.Count == 0 || points[^1] != point) points.Add(point);
        }

        void RecordProjection(string prefix, RcVec3f original, long polygon, RcVec3f point, bool accepted)
        {
            details[prefix + "Polygon"] = polygon;
            details[prefix + "Projected"] = accepted;
            if (polygon == 0) return;
            details[prefix + "ProjectedX"] = point.X;
            details[prefix + "ProjectedY"] = point.Z;
            details[prefix + "ProjectedZ"] = point.Y;
            details[prefix + "ProjectionXY"] = HorizontalDistance(original, point);
            details[prefix + "ProjectionZ"] = point.Y - original.Y;
        }
    }

    private static bool Project(DtNavMeshQuery query, IDtQueryFilter filter, RcVec3f point, out long polygon, out RcVec3f projected,
        float heightTolerance = 2.5f)
    {
        query.FindNearestPoly(point, new(1.2f, heightTolerance, 1.2f), filter, out polygon, out projected, out _);
        return polygon != 0 && HorizontalDistance(projected, point) <= 1.2f && Math.Abs(projected.Y - point.Y) <= heightTolerance;
    }

    private static IEnumerable<(int X, int Z)> Corridor(RcVec3f a, RcVec3f b, float margin)
    {
        var radius = margin + TileSize * .71f;
        var dx = b.X - a.X;
        var dz = b.Z - a.Z;
        var length = dx * dx + dz * dz;
        for (var z = TileIndex(Math.Min(a.Z, b.Z) - margin); z <= TileIndex(Math.Max(a.Z, b.Z) + margin); z++)
        for (var x = TileIndex(Math.Min(a.X, b.X) - margin); x <= TileIndex(Math.Max(a.X, b.X) + margin); x++)
        {
            var cx = Origin + (x + .5f) * TileSize;
            var cz = Origin + (z + .5f) * TileSize;
            var t = length <= .01f ? 0 : Math.Clamp(((cx - a.X) * dx + (cz - a.Z) * dz) / length, 0, 1);
            var ex = cx - a.X - t * dx;
            var ez = cz - a.Z - t * dz;
            if (ex * ex + ez * ez <= radius * radius) yield return (x, z);
        }
    }

    private static int TileIndex(float axis) => Math.Clamp((int)Math.Floor((axis - Origin) / TileSize), 0, WorldTileCount - 1);
    private static RcVec3f ToMesh(HuntRoutePoint p)
    {
        if (Math.Abs(p.X) >= (decimal)WowMapGeometry.WorldOrigin || Math.Abs(p.Y) >= (decimal)WowMapGeometry.WorldOrigin ||
            Math.Abs(p.Z) >= 20_000)
            throw new ArgumentOutOfRangeException(nameof(p), "坐标超出地图范围。");
        return new((float)p.X, (float)p.Z, (float)p.Y);
    }
    private static HuntRoutePoint ToWorld(RcVec3f p) => new((decimal)p.X, (decimal)p.Z, (decimal)p.Y);
    private static float HorizontalDistance(RcVec3f a, RcVec3f b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

    private static double Measure(RcVec3f a, RcVec3f[] points)
    {
        double length = 0;
        foreach (var b in points)
        {
            var horizontal = HorizontalDistance(a, b);
            var climb = a.Y - b.Y;
            length += Math.Sqrt(horizontal * horizontal + climb * climb);
            a = b;
        }
        return length;
    }

    private enum SearchOutcome { Reached, StartOutside, EndOutside, NoCorridor, PartialCorridor, NoStraightPath }
}
