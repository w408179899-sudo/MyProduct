using System.Numerics;
using static Wow.Infrastructure.Paths.WowMapBinary;

namespace Wow.Infrastructure.Paths;

internal sealed partial class WowMapGeometry
{
    internal const float WorldOrigin = 1600f / 3 * 32;
    private readonly IWowNavigationArchive _archive;
    private readonly ReadOnlyMemory<byte> _index;
    private readonly WowCollisionModels _models;
    private readonly WowMapGeometry? _parent;
    private readonly Placement[] _globalPlacements;
    private readonly Dictionary<(int X, int Y), ClientTile?> _tiles = [];
    private TriangleGeometry? _globalGeometry;
    private readonly NavigationMeshCache? _prepared;
    private readonly uint _worldId;
    private WowMapGeometry? _coverSource;

    public WowMapGeometry(IWowNavigationArchive archive, uint worldId, NavigationMeshCache? cache = null)
    {
        var map = WowNavigationMaps.Get(worldId);
        if (archive is BundledNavigationArchive bundle) bundle.RequireMap(worldId);
        if (map.WdtId == 0) throw new InvalidDataException($"地图 {worldId} 没有客户端地面资源。");
        _archive = archive;
        _models = new(archive);
        _worldId = worldId;
        if (cache?.IsPrepared(archive, worldId) == true)
        {
            _prepared = cache;
            _globalPlacements = [];
            return;
        }
        var wdt = ReadChunks(archive.Read(map.WdtId));
        _index = ReadIndex(wdt);
        _globalPlacements = ReadPlacements(wdt, global: true);
        if (_index.IsEmpty && _globalPlacements.Length == 0)
            throw new InvalidDataException($"地图 {worldId} 没有可读取的地形或建筑。");
        _parent = map.ParentMapId < 0 ? null : new WowMapGeometry(archive, (uint)map.ParentMapId);
    }

    internal static ReadOnlyMemory<byte> ReadIndex(Dictionary<string, ReadOnlyMemory<byte>> wdt)
    {
        if (!wdt.TryGetValue("MAID", out var table)) return ReadOnlyMemory<byte>.Empty;
        if (table.Length != 64 * 64 * 32) throw new InvalidDataException("WDT 地图分块索引格式不匹配。");
        return table;
    }

    internal static (uint Terrain, uint Placements) ReadTileIds(ReadOnlySpan<byte> index, int tileIndex)
    {
        if (index.IsEmpty) return default;
        var offset = tileIndex * 32;
        return (U32(index, offset), U32(index, offset + 4));
    }

    public TriangleGeometry Read(float minX, float minY, float maxX, float maxY, CancellationToken token, bool includePortals = false)
    {
        if (_prepared is not null)
            return _prepared.ReadSurface(_archive, _worldId, minX, minY, maxX, maxY, token, includePortals);
        var geometry = new TriangleGeometry();
        if (_globalPlacements.Length != 0)
            AppendGlobalGeometry(minX, minY, maxX, maxY, geometry, token, includePortals);
        if (_index.IsEmpty && _parent is null) return geometry;
        var usedPlacements = new HashSet<Placement>();
        const float modelMargin = 80;
        for (var y = TileIndex(maxX + modelMargin); y <= TileIndex(minX - modelMargin); y++)
        for (var x = TileIndex(maxY + modelMargin); x <= TileIndex(minY - modelMargin); x++)
        {
            token.ThrowIfCancellationRequested();
            if (GetTile(x, y) is not { } tile) continue;
            tile.Terrain.Append(minX, minY, maxX, maxY, geometry);
            foreach (var model in tile.Placements)
            {
                if (model.MaxX < minX || model.MinX > maxX || model.MaxY < minY || model.MinY > maxY ||
                    !usedPlacements.Add(model)) continue;
                token.ThrowIfCancellationRequested();
                AppendPlacement(model, minX, minY, maxX, maxY, geometry, includePortals);
            }
        }
        return geometry;
    }

    private ClientTile? GetTile(int x, int y)
    {
        if (_tiles.TryGetValue((x, y), out var tile)) return tile;
        var (terrainId, modelId) = ReadTileIds(_index.Span, y * 64 + x);
        if (terrainId != 0)
        {
            var terrain = new WowTerrainTile(_archive.Read(terrainId));
            tile = new(terrain, modelId == 0 ? [] : ReadPlacements(ReadChunks(_archive.Read(modelId))));
        }
        else tile = _parent?.GetTile(x, y);
        _tiles.Add((x, y), tile);
        return tile;
    }

    // A phase may override only a handful of ADTs. Cover the model lookup margin
    // (80 yards), the collision halo (3.2) and the Recast border (3) before sharing.
    internal bool InheritsRegion(float left, float bottom, float span)
    {
        if (_parent is null || _globalPlacements.Length != 0 || _parent._globalPlacements.Length != 0) return false;
        const float padding = 85;
        for (int y = TileIndex(left + span + padding); y <= TileIndex(left - padding); y++)
        for (int x = TileIndex(bottom + span + padding); x <= TileIndex(bottom - padding); x++)
            if (ReadTileIds(_index.Span, y * 64 + x).Terrain != 0) return false;
        return true;
    }

    internal void ClearTransientGeometry()
    {
        _tiles.Clear();
        _models.Clear();
        _parent?.ClearTransientGeometry();
    }

    internal IEnumerable<(float MinX, float MinZ, float MaxX, float MaxZ)> NavigationRegions(CancellationToken token, float padding = 85)
    {
        const float width = 1600f / 3;
        if (_globalPlacements.Length != 0)
        {
            var geometry = _globalGeometry ??= BuildGlobalGeometry(token);
            if (geometry.VertexCount != 0)
            {
                var minX = float.PositiveInfinity;
                var minZ = float.PositiveInfinity;
                var maxX = float.NegativeInfinity;
                var maxZ = float.NegativeInfinity;
                for (var i = 0; i < geometry.Vertices.Count; i += 3)
                {
                    minX = Math.Min(minX, geometry.Vertices[i]);
                    maxX = Math.Max(maxX, geometry.Vertices[i]);
                    minZ = Math.Min(minZ, geometry.Vertices[i + 2]);
                    maxZ = Math.Max(maxZ, geometry.Vertices[i + 2]);
                }
                yield return (minX - padding, minZ - padding, maxX + padding, maxZ + padding);
            }
        }
        for (var tile = 0; tile < 64 * 64 && !_index.IsEmpty; tile++)
        {
            token.ThrowIfCancellationRequested();
            if (ReadTileIds(_index.Span, tile).Terrain == 0) continue;
            var x = WorldOrigin - tile / 64 * width;
            var z = WorldOrigin - tile % 64 * width;
            yield return (x - width - padding, z - width - padding, x + padding, z + padding);
        }
        if (_parent is not null)
            foreach (var area in _parent.NavigationRegions(token, padding)) yield return area;
    }

    private void AppendGlobalGeometry(float minX, float minY, float maxX, float maxY, TriangleGeometry target,
        CancellationToken token, bool includePortals)
    {
        var source = _globalGeometry ??= BuildGlobalGeometry(token);
        var vertices = source.Vertices;
        var remap = new Dictionary<int, int>();
        for (var i = 0; i < source.Triangles.Count; i += 3)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var a = source.Triangles[i];
            var b = source.Triangles[i + 1];
            var c = source.Triangles[i + 2];
            if (Outside(0, minX, maxX) || Outside(2, minY, maxY)) continue;
            target.AddTriangle(CopyVertex(a), CopyVertex(b), CopyVertex(c));

            bool Outside(int axis, float min, float max)
            {
                var av = vertices[3 * a + axis];
                var bv = vertices[3 * b + axis];
                var cv = vertices[3 * c + axis];
                return (av < min && bv < min && cv < min) || (av > max && bv > max && cv > max);
            }
        }
        if (includePortals)
            target.Portals.AddRange(source.Portals.Where(portal => portal.Foot.X >= minX && portal.Foot.X <= maxX &&
                portal.Foot.Z >= minY && portal.Foot.Z <= maxY));

        int CopyVertex(int oldIndex)
        {
            if (remap.TryGetValue(oldIndex, out var existing)) return existing;
            var index = target.VertexCount;
            remap.Add(oldIndex, index);
            var offset = 3 * oldIndex;
            target.AddVertex(new(vertices[offset], vertices[offset + 1], vertices[offset + 2]));
            return index;
        }
    }

    private TriangleGeometry BuildGlobalGeometry(CancellationToken token)
    {
        var result = new TriangleGeometry();
        foreach (var placement in _globalPlacements)
        {
            token.ThrowIfCancellationRequested();
            AppendPlacement(placement, -WorldOrigin, -WorldOrigin, WorldOrigin, WorldOrigin, result, includePortals: true);
        }
        return result;
    }

    private void AppendPlacement(Placement placement, float minX, float minY, float maxX, float maxY, TriangleGeometry geometry,
        bool includePortals)
    {
        var model = _models.Get(placement.ModelId, placement.Building);
        var pos = placement.Position;
        var radius = model.Radius * placement.Scale;
        if (model.Indices.Length == 0 || pos.X + radius < minX || pos.X - radius > maxX ||
            pos.Z + radius < minY || pos.Z - radius > maxY) return;

        const float radians = MathF.PI / 180;
        var rotation = Matrix4x4.CreateRotationX(placement.Rotation.Z * radians) *
            Matrix4x4.CreateRotationY(placement.Rotation.X * radians) *
            Matrix4x4.CreateRotationZ(placement.Rotation.Y * radians);
        var first = geometry.VertexCount;
        foreach (var vertex in model.Vertices)
            geometry.AddVertex(ToWorld(vertex));
        // The navigation axes swap height and the second horizontal axis, reversing winding.
        for (var i = 0; i < model.Indices.Length; i += 3)
            geometry.AddTriangle(first + model.Indices[i], first + model.Indices[i + 2], first + model.Indices[i + 1]);

        if (includePortals && model.Portals is { Length: > 0 } portals)
        {
            foreach (var portal in portals)
            {
                var foot = ToWorld(portal.Foot);
                if (foot.X < minX || foot.X > maxX || foot.Z < minY || foot.Z > maxY) continue;
                var normal = Vector3.TransformNormal(portal.Normal, rotation);
                geometry.Portals.Add(new(placement.ModelId, placement.InstanceId, portal.Index, foot, new(-normal.X, 0, -normal.Y)));
            }
        }

        Vector3 ToWorld(Vector3 vertex)
        {
            var rotated = Vector3.Transform(vertex * placement.Scale, rotation);
            return new(pos.X - rotated.X, pos.Y + rotated.Z, pos.Z - rotated.Y);
        }
    }

    internal static IEnumerable<(uint ModelId, bool Building)> ReferencedModels(Dictionary<string, ReadOnlyMemory<byte>> chunks,
        bool global = false) => ReadPlacements(chunks, global).Select(placement => (placement.ModelId, placement.Building)).Distinct();

    private static Placement[] ReadPlacements(Dictionary<string, ReadOnlyMemory<byte>> chunks, bool global = false)
    {
        var placements = new List<Placement>();
        if (chunks.TryGetValue("MDDF", out var doodads))
        {
            const int size = 36;
            for (var offset = 0; offset < doodads.Length; offset += size)
            {
                var entry = Slice(doodads.Span, offset, size);
                if ((U16(entry, 34) & 0x40) == 0)
                    throw new InvalidDataException("该 ADT 包含旧版 M2 引用格式。");
                var position = PlacementPoint(Vector(entry, 8), global);
                var scale = U16(entry, 32) / 1024f;
                var estimatedRadius = 80 * Math.Max(1, scale);
                placements.Add(new(U32(entry, 0), U32(entry, 4), false, position, Vector(entry, 20), scale,
                    position.X - estimatedRadius, position.Z - estimatedRadius, position.X + estimatedRadius, position.Z + estimatedRadius));
            }
        }

        if (chunks.TryGetValue("MODF", out var buildings))
        {
            const int size = 64;
            for (var offset = 0; offset < buildings.Length; offset += size)
            {
                var entry = Slice(buildings.Span, offset, size);
                var flags = U16(entry, 56);
                if ((flags & 8) == 0)
                    throw new InvalidDataException("该 ADT 包含旧版 WMO 引用格式。");
                if ((flags & 1) != 0) continue;
                var min = PlacementPoint(Vector(entry, 44), global);
                var max = PlacementPoint(Vector(entry, 32), global);
                placements.Add(new(U32(entry, 0), U32(entry, 4), true, PlacementPoint(Vector(entry, 8), global), Vector(entry, 20),
                    (flags & 4) == 0 ? 1f : U16(entry, 62) / 1024f, min.X, min.Z, max.X, max.Z));
            }
        }
        return placements.ToArray();
    }

    private static int TileIndex(float worldAxis) =>
        Math.Clamp((int)MathF.Floor((WorldOrigin - worldAxis) / (1600f / 3)), 0, 63);

    private static Vector3 PlacementPoint(Vector3 raw, bool global)
    {
        var origin = global ? 0 : WorldOrigin;
        return new(origin - raw.Z, raw.Y, origin - raw.X);
    }
    private sealed record ClientTile(WowTerrainTile Terrain, Placement[] Placements);
    private readonly record struct Placement(uint ModelId, uint InstanceId, bool Building, Vector3 Position, Vector3 Rotation,
        float Scale, float MinX, float MinY, float MaxX, float MaxY);
}
