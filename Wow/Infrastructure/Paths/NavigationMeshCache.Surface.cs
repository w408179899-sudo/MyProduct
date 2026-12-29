using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Wow.Infrastructure.Paths;

internal sealed partial class NavigationMeshCache
{
    // These are the original world-space faces, not the simplified Recast polygons.
    // Door, recovery, arrival and radar probes need actual walls and portal normals.
    private const float SpanYards = 96;
    private const int MaxSurfaceBytes = 128 * 1024 * 1024;
    private readonly Dictionary<string, LinkedListNode<(string Path, TriangleGeometry Tile, int Size)>> _surfaces = [];
    private readonly LinkedList<(string Path, TriangleGeometry Tile, int Size)> _recentSurfaces = [];
    private int _surfaceBytes;
    private static string SurfacePath(string folder, int x, int z) =>
        Path.Combine(folder, "surface", FormattableString.Invariant($"{x}-{z}.bin"));

    private static byte[] SurfaceKey(string identity, uint map, int x, int z) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"surface-v1/{identity}/{map}/{x}/{z}")));

    internal void PrepareSurface(IWowNavigationArchive archive, WowMapGeometry source, uint map, int x, int z,
        CancellationToken token)
    {
        var path = SurfacePath(PreparedDirectory(archive, map), x, z);
        var key = SurfaceKey(Identity(archive), map, x, z);
        if (File.Exists(path) && new FileInfo(path).Length <= MaxSurfaceBytes && Valid(File.ReadAllBytes(path), key)) return;
        var left = x * SpanYards - WowMapGeometry.WorldOrigin;
        var bottom = z * SpanYards - WowMapGeometry.WorldOrigin;
        var tile = source.Read(left, bottom, left + SpanYards, bottom + SpanYards, token, includePortals: true);
        using var output = new MemoryStream();
        output.Write(key);
        using (var writer = new BinaryWriter(new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true)))
        {
            writer.Write(tile.VertexCount);
            writer.Write(tile.Triangles.Count);
            writer.Write(tile.Portals.Count);
            writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(tile.Vertices)));
            writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(tile.Triangles)));
            writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(tile.Portals)));
        }
        output.Write(SHA256.HashData(output.GetBuffer().AsSpan(0, (int)output.Length)));
        if (output.Length > MaxSurfaceBytes || SurfaceSize(tile) > MaxSurfaceBytes)
            throw new InvalidDataException($"碰撞表面过大 {map}/{x}/{z}。");
        token.ThrowIfCancellationRequested();
        WriteAtomically(path, output.ToArray());
    }

    private static int SurfaceSize(TriangleGeometry tile) =>
        checked((tile.Vertices.Count + tile.Triangles.Count) * 4 + tile.Portals.Count * 36);

    private static bool Valid(byte[] bytes, byte[] key) => bytes.Length > 64 && bytes.AsSpan(0, 32).SequenceEqual(key) &&
        SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32)).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length - 32));

    private TriangleGeometry LoadSurface(string path, string identity, uint map, int x, int z)
    {
        lock (_surfaces)
        {
            if (_surfaces.TryGetValue(path, out var found))
            {
                _recentSurfaces.Remove(found);
                _recentSurfaces.AddFirst(found);
                Interlocked.Increment(ref _memoryHits);
                return found.Value.Tile;
            }
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxSurfaceBytes)
                throw new InvalidDataException($"缺少预生成的碰撞表面 {map}/{x}/{z}。");
            var data = File.ReadAllBytes(path);
            if (!Valid(data, SurfaceKey(identity, map, x, z))) throw new InvalidDataException($"碰撞表面校验失败 {map}/{x}/{z}。");
            using var reader = new BinaryReader(new DeflateStream(new MemoryStream(data, 32, data.Length - 64), CompressionMode.Decompress));
            var vertices = reader.ReadInt32();
            var indices = reader.ReadInt32();
            var portals = reader.ReadInt32();
            if (vertices < 0 || indices < 0 || portals < 0 || indices % 3 != 0 ||
                12L * vertices + 4L * indices + 36L * portals > MaxSurfaceBytes)
                throw new InvalidDataException("碰撞表面长度无效。");
            var tile = new TriangleGeometry();
            Read(tile.Vertices, vertices * 3);
            Read(tile.Triangles, indices);
            Read(tile.Portals, portals);
            if (reader.BaseStream.ReadByte() != -1 || tile.Triangles.Any(i => (uint)i >= vertices))
                throw new InvalidDataException("碰撞表面索引无效。");
            Interlocked.Increment(ref _diskHits);
            Interlocked.Increment(ref _decodes);
            if (memoryTileLimit <= 0) return tile;
            var size = SurfaceSize(tile);
            _surfaces.Add(path, _recentSurfaces.AddFirst((path, tile, size)));
            _surfaceBytes += size;
            while (_surfaces.Count > memoryTileLimit || _surfaceBytes > MaxMemoryBytes)
            {
                var last = _recentSurfaces.Last!.Value;
                _surfaces.Remove(last.Path);
                _surfaceBytes -= last.Size;
                _recentSurfaces.RemoveLast();
            }
            return tile;

            void Read<T>(List<T> values, int length) where T : unmanaged
            {
                CollectionsMarshal.SetCount(values, length);
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(values)));
            }
        }
    }

    internal TriangleGeometry ReadSurface(IWowNavigationArchive archive, uint map, float minX, float minZ, float maxX,
        float maxZ, CancellationToken token, bool includePortals)
    {
        var result = new TriangleGeometry();
        var directory = PreparedDirectory(archive, map);
        var identity = Identity(archive);
        var seen = new HashSet<(Vector3, Vector3, Vector3)>();
        var portals = new HashSet<RadarModelPortal>();
        static int Index(float coordinate) => Math.Clamp((int)MathF.Floor((coordinate + WowMapGeometry.WorldOrigin) / SpanYards), 0, 355);
        for (int z = Index(minZ); z <= Index(maxZ); z++)
        for (int x = Index(minX); x <= Index(maxX); x++)
        {
            token.ThrowIfCancellationRequested();
            if (!ContainsPreparedTile(archive, map, x, z)) continue;
            if (SharedTileFor(archive, map, x, z, SharedLayer.Surface) is { } shared)
            {
                try
                {
                    var data = shared.Data;
                    var counts = MemoryMarshal.Cast<byte, int>(data[..12]);
                    var points = MemoryMarshal.Cast<byte, Vector3>(data.Slice(12, checked(counts[0] * 12)));
                    data = data[(12 + counts[0] * 12)..];
                    var indices = MemoryMarshal.Cast<byte, int>(data[..checked(counts[1] * 4)]);
                    var gates = MemoryMarshal.Cast<byte, RadarModelPortal>(data[(counts[1] * 4)..]);
                    if (gates.Length != counts[2]) throw new InvalidDataException("碰撞表面的出入口数量无效。");
                    Append(points, indices, gates);
                }
                finally { GC.KeepAlive(shared.Owner); }
            }
            else
            {
                var sourceMap = SourceMap(archive, map, x, z);
                var folder = sourceMap == map ? directory : PreparedDirectory(archive, sourceMap);
                var tile = LoadSurface(SurfacePath(folder, x, z), identity, sourceMap, x, z);
                Append(MemoryMarshal.Cast<float, Vector3>(CollectionsMarshal.AsSpan(tile.Vertices)),
                    CollectionsMarshal.AsSpan(tile.Triangles), CollectionsMarshal.AsSpan(tile.Portals));
            }
        }
        return result;

        void Append(ReadOnlySpan<Vector3> points, ReadOnlySpan<int> indices, ReadOnlySpan<RadarModelPortal> gates)
        {
            for (int i = 0; i < indices.Length; i += 3)
            {
                var a = points[indices[i]];
                var b = points[indices[i + 1]];
                var c = points[indices[i + 2]];
                var lower = Vector3.Min(Vector3.Min(a, b), c);
                var upper = Vector3.Max(Vector3.Max(a, b), c);
                if (lower.X > maxX || lower.Z > maxZ || upper.X < minX || upper.Z < minZ || !seen.Add((a,b,c))) continue;
                int start = result.VertexCount;
                result.AddVertex(a);
                result.AddVertex(b);
                result.AddVertex(c);
                result.AddTriangle(start, start + 1, start + 2);
            }
            if (includePortals)
                foreach (var portal in gates)
                    if (portal.Foot.X >= minX && portal.Foot.X <= maxX && portal.Foot.Z >= minZ &&
                        portal.Foot.Z <= maxZ && portals.Add(portal)) result.Portals.Add(portal);
        }
    }
}
