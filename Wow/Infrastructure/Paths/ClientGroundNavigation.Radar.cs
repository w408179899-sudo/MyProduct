using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    public static RadarScene Inspect(string directory, RoutePosition position, decimal floor, HuntRoutePoint? goal,
        IReadOnlyList<RadarDoor> doors, CancellationToken token, NavigationMeshCache? cache = null, RadarBounds? viewport = null)
    {
        if (viewport is { Width: <= 0 } or { Height: <= 0 }) throw new ArgumentOutOfRangeException(nameof(viewport));
        using var archive = BundledNavigationArchive.Open(directory);
        if (viewport is { OverviewStep: > 0 } wide)
        {
            if (cache?.IsPrepared(archive, position.MapId) == true)
            {
                var image = RadarOverview.Read(cache, archive, position.MapId, wide, floor, token)
                    ?? throw new InvalidDataException("预生成雷达总览缺失，请重新预生成地图。");
                return new RadarScene(position.MapId, [], [], [], [], false) { Overview = image };
            }
            // Legacy installations have no map-wide index. Keep the nearby mesh visible
            // during a long route without starting an unbounded cold build.
            var x = (float)position.Point.X;
            var y = (float)position.Point.Y;
            if (x < wide.MinX || x > wide.MaxX || y < wide.MinY || y > wide.MaxY)
            {
                x = (wide.MinX + wide.MaxX) / 2;
                y = (wide.MinY + wide.MaxY) / 2;
            }
            viewport = new RadarBounds(x - 200, y - 200, x + 200, y + 200);
        }
        var source = new WowMapGeometry(archive, position.MapId, cache);
        var tileSource = new NavigationTiles(archive, source, position.MapId, cache, token);
        var start = ToMesh(position.Point);
        var nearbyTarget = viewport is null && goal is { } target && HorizontalDistance(start, ToMesh(target)) <= 180;
        var distantRoute = !nearbyTarget && viewport is null && goal is { } destination
            ? Plan(archive, position, destination, token, doors: doors, cache: cache)
            : null;
        var end = nearbyTarget ? ToMesh(goal!.Value) : start;
        const float margin = 72;
        var (minX, minY, maxX, maxY) = viewport ?? new RadarBounds(Math.Min(start.X, end.X) - margin,
            Math.Min(start.Z, end.Z) - margin, Math.Max(start.X, end.X) + margin, Math.Max(start.Z, end.Z) + margin);
        var nav = NewMesh();
        var links = new DoorLinks(source, doors, token);
        var tiles = viewport is { } bounds ? RadarViewTiles(bounds) : Corridor(start, end, margin);
        foreach (var tile in tiles)
        {
            token.ThrowIfCancellationRequested();
            if (tileSource.Make(tile.X, tile.Z, links) is { } mesh && !nav.AddTile(mesh, 0, 0, out _).Succeeded())
                throw new InvalidOperationException("无法拼接雷达导航网格。");
        }
        links.EnableConnected(nav);
        var geometry = source.Read(minX, minY, maxX, maxY, token, includePortals: true);
        var probe = new RadarSurfaceProbe(geometry);
        var outline = probe.Slice(minX, minY, maxX, maxY, (float)floor, token);
        var candidates = DiscoverDoors(source, nav, geometry.Portals, token);
        RcVec3f[] route = [];
        var outcome = nearbyTarget ? FindPath(nav, start, end, out route, [], allowPartial: true, token: token) : SearchOutcome.NoCorridor;
        if (outcome == SearchOutcome.PartialCorridor && AddDiscoveredDoors(tileSource, nav, links, candidates, token) > 0)
            outcome = FindPath(nav, start, end, out route, [], allowPartial: true, token: token);
        var polygons = ReadRadarPolygons(source, nav, minX, minY, maxX, maxY, token);
        return new(position.MapId, polygons, outline, candidates.Where(candidate => Math.Abs(candidate.Center.Z - floor) <= 3).ToArray(),
            distantRoute?.Waypoints.ToArray() ?? route.Select(ToWorld).ToArray(), distantRoute is not null || outcome == SearchOutcome.Reached);
    }

    private static IEnumerable<(int X, int Z)> RadarViewTiles(RadarBounds bounds)
    {
        for (var z = TileIndex(bounds.MinY); z <= TileIndex(bounds.MaxY); z++)
        for (var x = TileIndex(bounds.MinX); x <= TileIndex(bounds.MaxX); x++)
            yield return (x, z);
    }

    public static RadarDoor? ValidateDoor(string directory, uint mapId, RadarDoor door, CancellationToken token,
        NavigationMeshCache? cache = null)
    {
        var outside = ToMesh(door.Outside);
        var inside = ToMesh(door.Inside);
        if (HorizontalDistance(outside, inside) is < .4f or > 12 || Math.Abs(outside.Y - inside.Y) > 2f) return null;
        using var archive = BundledNavigationArchive.Open(directory);
        var source = new WowMapGeometry(archive, mapId, cache);
        var tileSource = new NavigationTiles(archive, source, mapId, cache, token);
        var nav = NewMesh();
        var links = new DoorLinks(source, null, token);
        foreach (var tile in Corridor(outside, inside, 3))
        {
            token.ThrowIfCancellationRequested();
            if (tileSource.Make(tile.X, tile.Z, links) is { } mesh && !nav.AddTile(mesh, 0, 0, out _).Succeeded())
                throw new InvalidOperationException("无法拼接门口两侧的导航网格。");
        }
        var query = new DtNavMeshQuery(nav);
        var filter = new DtQueryDefaultFilter();
        // Radar clicks have a floor height. Validate the exact passage after both ends snap to nearby ground.
        return Project(query, filter, outside, out _, out var a, 1.45f) && Project(query, filter, inside, out _, out var b, 1.45f)
            ? ProbeDoor(source, new(ToWorld(a), ToWorld(b), door.Bidirectional), token)
            : null;
    }

    private static RadarDoor? ProbeDoor(WowMapGeometry source, RadarDoor door, CancellationToken token)
    {
        var a = ToMesh(door.Outside);
        var b = ToMesh(door.Inside);
        if (HorizontalDistance(a, b) is < .4f or > 12 || Math.Abs(a.Y - b.Y) > 2f) return null;
        const float pad = 1f;
        var geometry = source.Read(Math.Min(a.X, b.X) - pad, Math.Min(a.Z, b.Z) - pad,
            Math.Max(a.X, b.X) + pad, Math.Max(a.Z, b.Z) + pad, token);
        return new RadarSurfaceProbe(geometry).Check(door, allowDoorThreshold: true) ? door : null;
    }

    private static RadarPolygon[] ReadRadarPolygons(WowMapGeometry source, DtNavMesh nav, float minX, float minY, float maxX, float maxY,
        CancellationToken token)
    {
        var components = new MeshComponents(nav, token);
        var result = new List<RadarPolygon>();
        var neighbors = new List<(int Index, long Reference)>();
        foreach (var tile in MeshTiles(nav))
        {
            token.ThrowIfCancellationRequested();
            var origin = nav.GetPolyRefBase(tile);
            foreach (var polygon in tile.data.polys)
            {
                if (polygon.GetPolyType() != 0) continue;
                var reference = origin | (uint)polygon.index;
                var boundary = new HuntRoutePoint[polygon.vertCount];
                for (var i = 0; i < boundary.Length; i++) boundary[i] = ToWorld(Vertex(tile, polygon, i));
                if (boundary.Max(p => p.X) < (decimal)minX || boundary.Min(p => p.X) > (decimal)maxX ||
                    boundary.Max(p => p.Y) < (decimal)minY || boundary.Min(p => p.Y) > (decimal)maxY) continue;
                var underground = source.HasTerrainCover((float)boundary.Average(p => p.X),
                    (float)boundary.Average(p => p.Y), (float)boundary.Average(p => p.Z));
                if (underground)
                    for (var link = polygon.firstLink; link >= 0; link = tile.links[link].next)
                        neighbors.Add((result.Count, tile.links[link].refs));
                var detail = tile.data.detailMeshes[polygon.index];
                var samples = new HuntRoutePoint[detail.vertCount];
                for (var i = 0; i < samples.Length; i++)
                {
                    var offset = (detail.vertBase + i) * 3;
                    var vertices = tile.data.detailVerts;
                    samples[i] = ToWorld(new(vertices[offset], vertices[offset + 1], vertices[offset + 2]));
                }
                // The fourth value in each Detour triangle holds edge flags.
                var triangles = new byte[detail.triCount * 3];
                for (var i = 0; i < detail.triCount; i++)
                    for (var j = 0; j < 3; j++)
                        triangles[i * 3 + j] = checked((byte)tile.data.detailTris[(detail.triBase + i) * 4 + j]);
                result.Add(new(reference, components.Get(reference), boundary, underground)
                    { Samples = samples, Triangles = triangles });
            }
        }
        var surface = result.Where(p => !p.Underground).Select(p => p.Reference).ToHashSet();
        foreach (var (index, adjacent) in neighbors)
            if (surface.Contains(adjacent)) result[index] = result[index] with { Transition = true };
        return result.ToArray();
    }

    private static IEnumerable<DtMeshTile> MeshTiles(DtNavMesh nav)
    {
        for (var index = 0; index < nav.GetMaxTiles(); index++)
            if (nav.GetTile(index) is { data.header: not null } tile) yield return tile;
    }

    private static RcVec3f Vertex(DtMeshTile tile, DtPoly polygon, int index)
    {
        var offset = polygon.verts[index] * 3;
        var verts = tile.data.verts;
        return new(verts[offset], verts[offset + 1], verts[offset + 2]);
    }

    private static RadarDoorCandidate[] DiscoverDoors(WowMapGeometry source, DtNavMesh nav, IEnumerable<RadarModelPortal> portals,
        CancellationToken token)
    {
        var query = new DtNavMeshQuery(nav);
        var filter = new DtQueryDefaultFilter();
        var components = new MeshComponents(nav, token);
        var result = new List<RadarDoorCandidate>();
        foreach (var portal in portals.DistinctBy(p => (p.ModelId, p.InstanceId, p.Index)))
        {
            token.ThrowIfCancellationRequested();
            var normal = Vector3.Normalize(portal.Normal);
            var outside = Anchors(-normal);
            var inside = Anchors(normal);
            RadarDoor? passage = null;
            var bridges = false;
            var pairs = from a in outside from b in inside
                        orderby a.Component != b.Component descending, HorizontalDistance(a.Point, b.Point)
                        select (a, b);
            foreach (var (a, b) in pairs)
            {
                var requested = new RadarDoor(ToWorld(a.Point), ToWorld(b.Point));
                if (ProbeDoor(source, requested, token) is not { } valid) continue;
                passage = valid;
                bridges = a.Component != b.Component;
                break;
            }
            result.Add(new(portal.ModelId, portal.InstanceId, portal.Index, RadarSurfaceProbe.ToWorld(portal.Foot), passage, bridges));

            List<(RcVec3f Point, int Component)> Anchors(Vector3 direction)
            {
                var anchors = new List<(RcVec3f, int)>();
                for (var distance = 2; distance <= 6; distance++)
                {
                    var raw = portal.Foot + direction * distance;
                    var point = new RcVec3f(raw.X, raw.Y, raw.Z);
                    query.FindNearestPoly(point, new(.65f, 1.45f, .65f), filter, out var reference, out var projected, out _);
                    if (reference == 0 || HorizontalDistance(point, projected) > .65f || Math.Abs(point.Y - projected.Y) > 1.45f) continue;
                    anchors.Add((projected, components.Get(reference)));
                }
                return anchors;
            }
        }
        return result.ToArray();
    }

    private static List<RadarModelPortal> NearbyPortals(WowMapGeometry source, RcVec3f a, RcVec3f b, CancellationToken token)
    {
        var portals = new List<RadarModelPortal>();
        Collect(a);
        if (a != b) Collect(b);
        return portals;

        void Collect(RcVec3f endpoint)
        {
            const float radius = 32;
            var geometry = source.Read(endpoint.X - radius, endpoint.Z - radius, endpoint.X + radius, endpoint.Z + radius,
                token, includePortals: true);
            portals.AddRange(geometry.Portals.Where(portal => Math.Abs(portal.Foot.Y - endpoint.Y) <= 3));
        }
    }

    private static int AddDiscoveredDoors(NavigationTiles tileSource, DtNavMesh nav, DoorLinks links,
        RadarDoorCandidate[] discovered, CancellationToken token)
    {
        var tiles = new HashSet<(int X, int Z)>();
        foreach (var candidate in discovered)
        {
            if (!candidate.Bridges || candidate.WalkablePassage is not { } door) continue;
            var origin = ToMesh(door.Outside);
            var tile = (X: TileIndex(origin.X), Z: TileIndex(origin.Z));
            if (nav.GetTileRefAt(tile.X, tile.Z, 0) != 0 && links.Add(door)) tiles.Add(tile);
        }
        foreach (var tile in tiles)
        {
            token.ThrowIfCancellationRequested();
            if (tileSource.Make(tile.X, tile.Z, links) is not { } mesh || !nav.UpdateTile(mesh, 0).Succeeded())
                throw new InvalidOperationException("无法将建筑门口接入导航网格。");
        }
        return tiles.Count == 0 ? 0 : links.EnableConnected(nav);
    }

    private sealed class MeshComponents(DtNavMesh nav, CancellationToken token)
    {
        private readonly Dictionary<long, int> _components = new();
        private int _next;

        public int Get(long reference)
        {
            if (_components.TryGetValue(reference, out var component)) return component;
            component = ++_next;
            var pending = new Queue<long>();
            _components.Add(reference, component);
            pending.Enqueue(reference);
            while (pending.TryDequeue(out var current))
            {
                token.ThrowIfCancellationRequested();
                nav.GetTileAndPolyByRefUnsafe(current, out var tile, out var polygon);
                for (var index = polygon.firstLink; index >= 0; index = tile.links[index].next)
                {
                    var adjacent = tile.links[index].refs;
                    if (adjacent == 0 || _components.ContainsKey(adjacent)) continue;
                    nav.GetPolyFlags(adjacent, out var flags);
                    if (flags == 0) continue;
                    _components.Add(adjacent, component);
                    pending.Enqueue(adjacent);
                }
            }
            return component;
        }
    }

    private sealed class DoorLinks(WowMapGeometry source, IReadOnlyList<RadarDoor>? doors, CancellationToken token)
    {
        private readonly Dictionary<long, (RcVec3f Start, RcVec3f End, bool Valid)> _verified = [];
        private readonly List<RadarDoor> _doors = doors?.ToList() ?? [];

        public bool Add(RadarDoor door)
        {
            if (_doors.Contains(door)) return false;
            _doors.Add(door);
            return true;
        }

        public void Attach(DtNavMeshCreateParams mesh)
        {
            if (_doors.Count == 0) return;
            var links = new List<(RcVec3f Start, RcVec3f End, bool BothWays)>();
            foreach (var door in _doors)
            {
                token.ThrowIfCancellationRequested();
                var start = ToMesh(door.Outside);
                if (TileIndex(start.X) != mesh.tileX || TileIndex(start.Z) != mesh.tileZ ||
                    ProbeDoor(source, door, token) is not { } passable) continue;
                links.Add((ToMesh(passable.Outside), ToMesh(passable.Inside), passable.Bidirectional));
            }
            mesh.offMeshConCount = links.Count;
            if (links.Count == 0) return;
            mesh.offMeshConVerts = links.SelectMany(d => new[] { d.Start.X, d.Start.Y, d.Start.Z, d.End.X, d.End.Y, d.End.Z }).ToArray();
            mesh.offMeshConRad = links.Select(_ => .95f).ToArray();
            mesh.offMeshConFlags = links.Select(_ => 1).ToArray();
            mesh.offMeshConAreas = links.Select(_ => 1).ToArray();
            mesh.offMeshConDir = links.Select(d => d.BothWays ? 1 : 0).ToArray();
            mesh.offMeshConUserID = new int[links.Count];
        }

        public int EnableConnected(DtNavMesh nav)
        {
            if (_doors.Count == 0) return 0;
            var enabled = 0;
            foreach (var tile in MeshTiles(nav))
            foreach (var connection in tile.data.offMeshCons ?? [])
            {
                token.ThrowIfCancellationRequested();
                var polygon = tile.data.polys[connection.poly];
                var reference = nav.GetPolyRefBase(tile) | (uint)connection.poly;
                var start = Vertex(tile, polygon, 0);
                var end = Vertex(tile, polygon, 1);
                var hasStart = false;
                var hasEnd = false;
                for (var index = polygon.firstLink; index >= 0; index = tile.links[index].next)
                {
                    var link = tile.links[index];
                    if (link.refs == 0) continue;
                    hasStart |= link.edge == 0;
                    hasEnd |= link.edge == 1;
                }
                var valid = hasStart && hasEnd;
                if (valid)
                {
                    if (!_verified.TryGetValue(reference, out var cached) || cached.Start != start || cached.End != end)
                    {
                        valid = ProbeDoor(source, new(ToWorld(start), ToWorld(end)), token) is not null;
                        _verified[reference] = (start, end, valid);
                    }
                    else valid = cached.Valid;
                }
                nav.SetPolyFlags(reference, valid ? 1 : 0);
                if (valid) enabled++;
            }
            return enabled;
        }
    }
}
