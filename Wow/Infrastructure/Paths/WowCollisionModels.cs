using System.Numerics;
using static Wow.Infrastructure.Paths.WowMapBinary;

namespace Wow.Infrastructure.Paths;

internal sealed record WowCollisionModel(Vector3[] Vertices, int[] Indices, float Radius, WowModelPortal[]? Portals = null);
internal readonly record struct WowModelPortal(int Index, Vector3 Foot, Vector3 Normal);

internal sealed class WowCollisionModels(IWowNavigationArchive archive)
{
    private readonly Dictionary<uint, WowCollisionModel> _buildings = [];
    private readonly Dictionary<uint, WowCollisionModel> _doodads = [];

    public void Clear()
    {
        _buildings.Clear();
        _doodads.Clear();
    }

    public WowCollisionModel Get(uint id, bool building)
    {
        var models = building ? _buildings : _doodads;
        if (models.TryGetValue(id, out var model)) return model;
        model = building ? ReadBuilding(archive.Read(id)) : ReadDoodad(archive.Read(id));
        models.Add(id, model);
        return model;
    }

    private WowCollisionModel ReadBuilding(byte[] data)
    {
        var root = ReadChunks(data);
        var vertices = new List<Vector3>();
        var indices = new List<int>();
        foreach (var id in BuildingGroupIds(root))
        {
            var contents = ReadChunks(archive.Read(id)).Required("MOGP");
            if ((U32(contents.Span, 8) & (0x80 | 0x4000000)) != 0) continue;
            var chunks = ReadChunks(contents, 68);
            if (!chunks.TryGetValue("MOVT", out var points)) continue;
            var wideIndices = chunks.TryGetValue("MOVX", out var rawIndices);
            if (!wideIndices) rawIndices = chunks.Required("MOVI");
            var wideFlags = chunks.TryGetValue("MPY2", out var flags);
            if (!wideFlags) flags = chunks.Required("MOPY");
            var stride = wideIndices ? 4 : 2;
            var triangles = rawIndices.Length / (stride * 3);
            var flagStride = wideFlags ? 4 : 2;
            if (points.Length % 12 != 0 || rawIndices.Length % (stride * 3) != 0 || flags.Length != triangles * flagStride)
                throw new InvalidDataException("WMO 碰撞顶点或索引数量不一致。");
            var start = vertices.Count;
            for (var offset = 0; offset < points.Length; offset += 12)
                vertices.Add(Vector(points.Span, offset));
            for (var index = 0; index < triangles; index++)
            {
                var material = flags.Span[index * flagStride];
                if ((material & 0x08) == 0 && ((material & 0x20) == 0 || (material & 0x04) != 0)) continue;
                var offset = index * stride * 3;
                indices.Add(start + ModelIndex(rawIndices.Span, offset, stride, points.Length / 12));
                indices.Add(start + ModelIndex(rawIndices.Span, offset + stride, stride, points.Length / 12));
                indices.Add(start + ModelIndex(rawIndices.Span, offset + 2 * stride, stride, points.Length / 12));
            }
        }
        return Make(vertices.ToArray(), indices.ToArray()) with { Portals = ReadPortals(root) };
    }

    internal static IEnumerable<uint> BuildingGroupIds(Dictionary<string, ReadOnlyMemory<byte>> root)
    {
        var groups = root.Required("GFID");
        var groupCount = checked((int)U32(root.Required("MOHD").Span, 4));
        if (groupCount > groups.Length / 4) throw new InvalidDataException("WMO 碰撞组索引不完整。");
        for (var group = 0; group < groupCount; group++)
        {
            var id = U32(groups.Span, group * 4);
            if (id != 0) yield return id;
        }
    }

    private static WowModelPortal[] ReadPortals(Dictionary<string, ReadOnlyMemory<byte>> root)
    {
        if (!root.TryGetValue("MOPV", out var points) || !root.TryGetValue("MOPT", out var entries)) return [];
        var portals = new List<WowModelPortal>();
        for (var offset = 0; offset + 20 <= entries.Length; offset += 20)
        {
            var first = U16(entries.Span, offset);
            var count = U16(entries.Span, offset + 2);
            if (count < 3 || (first + count) * 12 > points.Length) continue;
            var normal = Vector(entries.Span, offset + 4);
            if (!float.IsFinite(normal.LengthSquared()) || Math.Abs(normal.Z) > .5f ||
                normal.X * normal.X + normal.Y * normal.Y < .25f) continue;
            var foot = Vector3.Zero;
            var minimumZ = float.PositiveInfinity;
            for (var index = 0; index < count; index++)
            {
                var point = Vector(points.Span, (first + index) * 12);
                foot += point;
                minimumZ = Math.Min(minimumZ, point.Z);
            }
            foot /= count;
            foot.Z = minimumZ;
            if (float.IsFinite(foot.LengthSquared()))
                portals.Add(new(offset / 20, foot, Vector3.Normalize(new(normal.X, normal.Y, 0))));
        }
        return portals.ToArray();
    }

    private static WowCollisionModel ReadDoodad(ReadOnlySpan<byte> bytes)
    {
        if (Slice(bytes, 0, 4).SequenceEqual("MD21"u8))
            bytes = Slice(bytes, 8, checked((int)U32(bytes, 4)));
        if (!Slice(bytes, 0, 4).SequenceEqual("MD20"u8))
            throw new InvalidDataException("M2 碰撞模型头无效。");
        var indexCount = checked((int)U32(bytes, 216));
        if (indexCount == 0) return new([], [], 0);
        var vertexCount = checked((int)U32(bytes, 224));
        var indices = Slice(bytes, checked((int)U32(bytes, 220)), checked(indexCount * 2));
        var vertices = Slice(bytes, checked((int)U32(bytes, 228)), checked(vertexCount * 12));
        if (indexCount % 3 != 0 || vertexCount == 0)
            throw new InvalidDataException("M2 碰撞顶点或索引数量无效。");
        var positions = new Vector3[vertexCount];
        var triangles = new int[indexCount];
        for (var index = 0; index < vertexCount; index++)
            positions[index] = Vector(vertices, index * 12);
        for (var index = 0; index < indexCount; index++)
            triangles[index] = ModelIndex(indices, index * 2, 2, vertexCount);
        return Make(positions, triangles);
    }

    private static int ModelIndex(ReadOnlySpan<byte> bytes, int offset, int size, int vertexCount)
    {
        var index = size == 4 ? U32(bytes, offset) : U16(bytes, offset);
        return index < vertexCount ? (int)index : throw new InvalidDataException("模型碰撞索引越界。");
    }

    private static WowCollisionModel Make(Vector3[] vertices, int[] indices) =>
        new(vertices, indices, vertices.Length == 0 ? 0 : MathF.Sqrt(vertices.Max(vertex => vertex.LengthSquared())));
}
