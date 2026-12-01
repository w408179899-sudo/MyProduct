using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal enum NavigationTileSource { Built, Disk, Memory }

internal sealed record NavigationWarmHint(string Directory, RoutePosition Position);

internal sealed class NavigationMeshCache(string root, string? bundledRoot = null, int memoryTileLimit = 384,
    bool requireStorage = false)
{
    // Bump when collision interpretation, voxel settings or the cache record format changes.
    private const string Revision = "recast-2026.3.1-v1";
    private const uint Magic = 0x574F574E;
    private const int MaxTileBytes = 8 * 1024 * 1024;
    private const int MaxMemoryBytes = 64 * 1024 * 1024;
    private readonly Dictionary<TileKey, LinkedListNode<(TileKey Key, byte[] Data)>> _memory = [];
    private readonly LinkedList<(TileKey Key, byte[] Data)> _recent = [];
    private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly string _hintPath = Path.Combine(root, "recent.json");
    private int _memoryBytes;

    public static string Identity(IWowNavigationArchive archive) => archive switch
    {
        BundledNavigationArchive bundle => bundle.CacheIdentity,
        CascArchive casc => casc.CacheIdentity,
        _ => throw new InvalidOperationException("寻路数据源缺少缓存标识。")
    };

    internal (DtNavMeshCreateParams? Parameters, NavigationTileSource Source) Get(string identity,
        uint map, int x, int z, Func<DtNavMeshCreateParams?> build, CancellationToken token)
    {
        var key = new TileKey(identity, map, x, z);
        token.ThrowIfCancellationRequested();
        if (ReadMemory(key) is { } hit) return (Decode(hit, key), NavigationTileSource.Memory);
        var gate = _gates[(int)((uint)key.GetHashCode() % _gates.Length)];
        gate.Wait(token);
        try
        {
            if (ReadMemory(key) is { } shared) return (Decode(shared, key), NavigationTileSource.Memory);
            var local = TilePath(root, key);
            var bundled = bundledRoot is null ? null : TilePath(bundledRoot, key);
            if (TryRead(local, key, out var bytes, out var parameters) ||
                bundled is not null && TryRead(bundled, key, out bytes, out parameters))
            {
                Remember(key, bytes!);
                return (parameters, NavigationTileSource.Disk);
            }
            parameters = build();
            token.ThrowIfCancellationRequested();
            bytes = Encode(parameters, key);
            try { WriteAtomically(local, bytes); }
            catch (Exception error) when (!requireStorage && error is (IOException or UnauthorizedAccessException))
            {
                // Cache storage is optional for live planning. The tile is still valid in memory.
            }
            Remember(key, bytes);
            return (parameters, NavigationTileSource.Built);
        }
        finally { gate.Release(); }
    }

    public NavigationWarmHint? ReadHint()
    {
        try
        {
            if (File.Exists(_hintPath)) return JsonSerializer.Deserialize<NavigationWarmHint>(File.ReadAllBytes(_hintPath));
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        return null;
    }

    public void SaveHint(string directory, RoutePosition position)
    {
        try { WriteAtomically(_hintPath, JsonSerializer.SerializeToUtf8Bytes(new NavigationWarmHint(directory, position))); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private byte[]? ReadMemory(TileKey key)
    {
        lock (_memory)
        {
            if (!_memory.TryGetValue(key, out var node)) return null;
            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value.Data;
        }
    }

    private void Remember(TileKey key, byte[] bytes)
    {
        if (memoryTileLimit <= 0 || bytes.Length > MaxMemoryBytes) return;
        lock (_memory)
        {
            _memory.Add(key, _recent.AddFirst((key, bytes)));
            _memoryBytes += bytes.Length;
            while (_memory.Count > memoryTileLimit || _memoryBytes > MaxMemoryBytes)
            {
                _memoryBytes -= _recent.Last!.Value.Data.Length;
                _memory.Remove(_recent.Last!.Value.Key);
                _recent.RemoveLast();
            }
        }
    }

    private static string TilePath(string directory, TileKey key) => Path.Combine(directory, Revision, key.Identity,
        key.Map.ToString(CultureInfo.InvariantCulture), FormattableString.Invariant($"{key.X}-{key.Z}.bin"));

    private static bool TryRead(string path, TileKey key, out byte[]? bytes, out DtNavMeshCreateParams? parameters)
    {
        bytes = null;
        parameters = null;
        try
        {
            if (!File.Exists(path)) return false;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is < 49 or > MaxTileBytes) return false;
            bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
            file.ReadExactly(bytes);
            var content = bytes.AsSpan(0, bytes.Length - 32);
            if (!SHA256.HashData(content).AsSpan().SequenceEqual(bytes.AsSpan(content.Length))) return false;
            parameters = Decode(bytes, key);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static byte[] Encode(DtNavMeshCreateParams? tile, TileKey key)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write(key.Map);
        writer.Write(key.X);
        writer.Write(key.Z);
        writer.Write(tile is not null);
        if (tile is not null)
        {
            writer.Write(tile.nvp);
            writer.Write(tile.vertCount);
            writer.Write(tile.polyCount);
            writer.Write(tile.detailVertsCount);
            writer.Write(tile.detailTriCount);
            writer.Write(tile.cs);
            writer.Write(tile.ch);
            writer.Write(tile.walkableHeight);
            writer.Write(tile.walkableRadius);
            writer.Write(tile.walkableClimb);
            WriteVector(tile.bmin);
            WriteVector(tile.bmax);
            WriteArray(tile.verts.AsSpan(0, tile.vertCount * 3));
            WriteArray(tile.polys.AsSpan(0, tile.polyCount * tile.nvp * 2));
            WriteArray(tile.polyFlags.AsSpan(0, tile.polyCount));
            WriteArray(tile.polyAreas.AsSpan(0, tile.polyCount));
            WriteArray(tile.detailMeshes.AsSpan(0, tile.polyCount * 4));
            WriteArray(tile.detailVerts.AsSpan(0, tile.detailVertsCount * 3));
            WriteArray(tile.detailTris.AsSpan(0, tile.detailTriCount * 4));
        }
        writer.Flush();
        writer.Write(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        return stream.ToArray();

        void WriteArray<T>(Span<T> values) where T : unmanaged => writer.Write(MemoryMarshal.AsBytes(values));
        void WriteVector(RcVec3f value) { writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z); }
    }

    private static DtNavMeshCreateParams? Decode(byte[] bytes, TileKey key)
    {
        using var stream = new MemoryStream(bytes, 0, bytes.Length - 32, writable: false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != Magic || reader.ReadUInt32() != key.Map ||
            reader.ReadInt32() != key.X || reader.ReadInt32() != key.Z)
            throw new InvalidDataException("导航网格缓存区块标识无效。");
        if (!reader.ReadBoolean()) return null;
        var nvp = reader.ReadInt32();
        var vertices = reader.ReadInt32();
        var polygons = reader.ReadInt32();
        var detailVertices = reader.ReadInt32();
        var detailTriangles = reader.ReadInt32();
        if (nvp is < 3 or > 6 || vertices is < 1 or >= 65535 || polygons is < 1 or > 16384 ||
            detailVertices is < 0 or > MaxTileBytes / 12 || detailTriangles is < 0 or > MaxTileBytes / 16)
            throw new InvalidDataException("导航网格缓存计数无效。");
        var tile = new DtNavMeshCreateParams
        {
            nvp = nvp, vertCount = vertices, polyCount = polygons, detailVertsCount = detailVertices,
            detailTriCount = detailTriangles, tileX = key.X, tileZ = key.Z, buildBvTree = true,
            cs = reader.ReadSingle(), ch = reader.ReadSingle(), walkableHeight = reader.ReadSingle(),
            walkableRadius = reader.ReadSingle(), walkableClimb = reader.ReadSingle(),
            bmin = ReadVector(), bmax = ReadVector(),
            verts = ReadArray<int>(vertices * 3), polys = ReadArray<int>(polygons * nvp * 2),
            polyFlags = ReadArray<int>(polygons), polyAreas = ReadArray<int>(polygons),
            detailMeshes = ReadArray<int>(polygons * 4), detailVerts = ReadArray<float>(detailVertices * 3),
            detailTris = ReadArray<int>(detailTriangles * 4)
        };
        if (stream.Position != stream.Length) throw new InvalidDataException("导航网格缓存长度无效。");
        return tile;

        T[] ReadArray<T>(int size) where T : unmanaged
        {
            if (size > (stream.Length - stream.Position) / 4) throw new InvalidDataException("导航网格缓存不完整。");
            var values = new T[size];
            stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
            return values;
        }
        RcVec3f ReadVector() => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
    }

    private readonly record struct TileKey(string Identity, uint Map, int X, int Z);
}
