using System.Numerics;
using static Wow.Infrastructure.Paths.WowMapBinary;

namespace Wow.Infrastructure.Paths;

internal sealed class WowTerrainTile
{
    private const float Cell = 1600f / 3 / 128;
    private readonly Chunk[] _chunks;
    private readonly ReadOnlyMemory<byte> _liquid;

    public WowTerrainTile(byte[] bytes)
    {
        var chunks = new List<Chunk>(256);
        foreach (var (kind, content) in Chunks(bytes))
        {
            if (kind == "MH2O") _liquid = content;
            if (kind != "MCNK") continue;
            var world = Vector(content.Span, 0x68);
            var heights = ReadChunks(content, 128).Required("MCVT");
            var liquidIndex = checked((int)(U32(content.Span, 8) * 16 + U32(content.Span, 4)));
            chunks.Add(new(world, content, heights, liquidIndex));
        }
        if (chunks.Count != 256 || chunks.Select(chunk => chunk.LiquidIndex).Distinct().Count() != 256 ||
            chunks.Any(chunk => chunk.LiquidIndex is < 0 or >= 256))
            throw new InvalidDataException("ADT 地形块不完整。");
        _chunks = chunks.ToArray();
    }

    public void Append(float minX, float minY, float maxX, float maxY, TriangleGeometry geometry)
    {
        foreach (var chunk in _chunks)
        {
            var world = chunk.WorldTop;
            if (world.X < minX || world.X - 8 * Cell > maxX ||
                world.Y < minY || world.Y - 8 * Cell > maxY) continue;
            AppendChunk(chunk, geometry);
        }
    }

    private void AppendChunk(Chunk chunk, TriangleGeometry geometry)
    {
        var world = chunk.WorldTop;
        var first = geometry.VertexCount;
        for (var row = 0; row <= 8; row++)
        {
            for (var column = 0; column <= 8; column++)
                AddPoint(row, column, row * 17 + column);
            if (row == 8) break;
            for (var column = 0; column < 8; column++)
                AddPoint(row + .5f, column + .5f, row * 17 + 9 + column);
        }

        var flags = U32(chunk.Header.Span, 0);
        var fineHoles = (flags & 0x10000) != 0;
        var coarseHoles = U16(chunk.Header.Span, 0x3c);
        for (var row = 0; row < 8; row++)
        for (var column = 0; column < 8; column++)
        {
            var hole = fineHoles ? (chunk.Header.Span[0x14 + row] >> column) & 1 :
                (coarseHoles >> (row / 2 * 4 + column / 2)) & 1;
            var center = row * 17 + 9 + column;
            if (hole != 0 || UnderLiquid(chunk.LiquidIndex, row, column, world.Z + Float(chunk.Heights.Span, center * 4)))
                continue;
            var a = first + row * 17 + column;
            var midpoint = first + center;
            geometry.AddTriangle(a, a + 1, midpoint);
            geometry.AddTriangle(a + 1, a + 18, midpoint);
            geometry.AddTriangle(a + 18, a + 17, midpoint);
            geometry.AddTriangle(a + 17, a, midpoint);
        }

        void AddPoint(float row, float column, int index) =>
            geometry.AddVertex(new(world.X - row * Cell, world.Z + Float(chunk.Heights.Span, index * 4), world.Y - column * Cell));
    }

    private bool UnderLiquid(int index, int row, int column, float groundZ)
    {
        if (_liquid.IsEmpty) return false;
        var liquid = _liquid.Span;
        var offset = checked((int)U32(liquid, index * 12));
        var layers = checked((int)U32(liquid, index * 12 + 4));
        for (var layer = 0; layer < layers; layer++, offset += 24)
        {
            var instance = Slice(liquid, offset, 24);
            var x = column - instance[12];
            var y = row - instance[13];
            var width = instance[14];
            var height = instance[15];
            if (x < 0 || y < 0 || x >= width || y >= height) continue;
            var tile = x + y * width;
            var bitmap = checked((int)U32(instance, 16));
            if (bitmap != 0 && ((Slice(liquid, bitmap + tile / 8, 1)[0] >> (tile % 8)) & 1) == 0) continue;
            if (groundZ < Math.Max(Float(instance, 4), Float(instance, 8)) - .25f) return true;
        }
        return false;
    }

    private sealed record Chunk(Vector3 WorldTop, ReadOnlyMemory<byte> Header, ReadOnlyMemory<byte> Heights, int LiquidIndex);
}

internal sealed class TriangleGeometry
{
    public List<float> Vertices { get; } = [];
    public List<int> Triangles { get; } = [];
    public List<RadarModelPortal> Portals { get; } = [];
    public int VertexCount => Vertices.Count / 3;

    public void AddVertex(Vector3 point)
    {
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z))
            throw new InvalidDataException("地图碰撞坐标无效。");
        Vertices.Add(point.X);
        Vertices.Add(point.Y);
        Vertices.Add(point.Z);
    }

    public void AddTriangle(int a, int b, int c)
    {
        Triangles.Add(a);
        Triangles.Add(b);
        Triangles.Add(c);
    }
}

internal readonly record struct RadarModelPortal(uint ModelId, uint InstanceId, int Index, Vector3 Foot, Vector3 Normal);
