using System.Numerics;
using static Wow.Infrastructure.Paths.WowMapBinary;
using Wow.Core.Localization;

namespace Wow.Infrastructure.Paths;

internal sealed class WowMapGeometry(CascArchive archive, uint worldId)
{
    internal const float WorldOrigin = 1600f / 3 * 32;
    private readonly ReadOnlyMemory<byte> _index = LoadIndex(archive, worldId);
    private readonly WowCollisionModels _models = new(archive);
    private readonly Dictionary<(int X, int Y), ClientTile?> _tiles = [];

    private static ReadOnlyMemory<byte> LoadIndex(CascArchive archive, uint worldId)
    {
        var id = worldId switch
        {
            0 => 775971u, // Azeroth
            1 => 782779u, // Kalimdor
            _ => throw new InvalidOperationException(UiText.Format("地图 {0} 暂无地面寻路数据。", worldId))
        };
        var table = ReadChunks(archive.Read(id)).Required("MAID");
        if (table.Length != 64 * 64 * 32) throw new InvalidDataException("WDT 地图分块索引格式不匹配。");
        return table;
    }

    public TriangleGeometry Read(float minX, float minY, float maxX, float maxY, CancellationToken token, bool includePortals = false)
    {
        var geometry = new TriangleGeometry();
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
        var offset = (y * 64 + x) * 32;
        var terrainId = U32(_index.Span, offset);
        if (terrainId != 0)
        {
            var terrain = new WowTerrainTile(archive.Read(terrainId));
            var modelId = U32(_index.Span, offset + 4);
            tile = new(terrain, modelId == 0 ? [] : ReadPlacements(archive.Read(modelId)));
        }
        _tiles.Add((x, y), tile);
        return tile;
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

    private static Placement[] ReadPlacements(byte[] data)
    {
        var chunks = ReadChunks(data);
        var placements = new List<Placement>();
        if (chunks.TryGetValue("MDDF", out var doodads))
        {
            const int size = 36;
            for (var offset = 0; offset < doodads.Length; offset += size)
            {
                var entry = Slice(doodads.Span, offset, size);
                if ((U16(entry, 34) & 0x40) == 0)
                    throw new InvalidDataException("该 ADT 包含旧版 M2 引用格式。");
                var position = PlacementPoint(Vector(entry, 8));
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
                var min = PlacementPoint(Vector(entry, 44));
                var max = PlacementPoint(Vector(entry, 32));
                placements.Add(new(U32(entry, 0), U32(entry, 4), true, PlacementPoint(Vector(entry, 8)), Vector(entry, 20),
                    (flags & 4) == 0 ? 1f : U16(entry, 62) / 1024f, min.X, min.Z, max.X, max.Z));
            }
        }
        return placements.ToArray();
    }

    private static int TileIndex(float worldAxis) =>
        Math.Clamp((int)MathF.Floor((WorldOrigin - worldAxis) / (1600f / 3)), 0, 63);

    private static Vector3 PlacementPoint(Vector3 raw) => new(WorldOrigin - raw.Z, raw.Y, WorldOrigin - raw.X);
    private sealed record ClientTile(WowTerrainTile Terrain, Placement[] Placements);
    private readonly record struct Placement(uint ModelId, uint InstanceId, bool Building, Vector3 Position, Vector3 Rotation,
        float Scale, float MinX, float MinY, float MaxX, float MaxY);
}
