using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Wow.Core.Paths;
using Wow.Infrastructure.Config;

namespace Wow.Infrastructure.Paths;

internal enum NavigationTileSource { Built, Disk, Memory }

internal sealed record NavigationWarmHint(string Directory, RoutePosition Position);

internal readonly record struct NavigationCacheStatistics(long MemoryHits, long DiskHits, long Builds,
    long Decodes, long SharedWaits, long StorageErrors);

internal sealed partial class NavigationMeshCache(string root, string? bundledRoot = null, int memoryTileLimit = 384,
    bool requireStorage = false, string? profileRoot = null, bool preparedOnly = false) : IDisposable
{
    // Bump when collision interpretation, voxel settings or the cache record format changes.
    private const string Revision = "recast-2026.3.1-v1";
    private const uint Magic = 0x574F574E;
    private const int MaxTileBytes = 8 * 1024 * 1024;
    private const int MaxMemoryBytes = 64 * 1024 * 1024;
    private sealed record MemoryTile(TileKey Key, DtNavMeshCreateParams? Parameters, int Size);
    private readonly Dictionary<TileKey, LinkedListNode<MemoryTile>> _memory = [];
    private readonly LinkedList<MemoryTile> _recent = [];
    private readonly SemaphoreSlim[] _gates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly string _hintPath = Path.Combine(profileRoot ?? root, "recent.json");
    private int _memoryBytes;
    private long _memoryHits, _diskHits, _builds, _decodes, _sharedWaits, _storageErrors;

    // All installations and their worker processes use the same per-user terrain store.
    // Account-specific warm-up hints stay in the profile that recorded them.
    public static NavigationMeshCache ForRuntime(WowDataPaths paths, string installRoot, string? sharedRoot = null,
        bool usePreparedMap = false) =>
        new(sharedRoot ?? WowDataPaths.Current.NavigationCache, Path.Combine(installRoot, "navigation-mesh"),
            profileRoot: paths.NavigationCache, preparedOnly: usePreparedMap);

    internal bool PreparedOnly => preparedOnly;

    public NavigationCacheStatistics Statistics => new(Interlocked.Read(ref _memoryHits), Interlocked.Read(ref _diskHits),
        Interlocked.Read(ref _builds), Interlocked.Read(ref _decodes), Interlocked.Read(ref _sharedWaits),
        Interlocked.Read(ref _storageErrors));

    public static string Identity(IWowNavigationArchive archive) => archive switch
    {
        BundledNavigationArchive bundle => bundle.CacheIdentity,
        CascArchive casc => casc.CacheIdentity,
        _ => throw new InvalidOperationException("寻路数据源缺少缓存标识。")
    };

    // Optional refinements during pursuit may use a warmed tile, never start a load.
    internal DtNavMeshCreateParams? GetResidentDetail(IWowNavigationArchive archive, uint map, int x, int z)
    {
        var identity = Identity(archive) + ClientGroundNavigation.DetailedCacheSuffix;
        var owner = SourceMap(archive, map, x, z);
        if (SharedTileFor(archive, map, x, z, SharedLayer.Detailed, residentOnly: true) is { } block)
            return QueryParameters(block, new TileKey(identity, owner, x, z));
        return GetResident(identity, owner, x, z);
    }

    internal DtNavMeshCreateParams? GetResident(string identity, uint map, int x, int z) =>
        Copy(ReadMemory(new TileKey(identity, map, x, z))?.Parameters);

    internal (DtNavMeshCreateParams? Parameters, NavigationTileSource Source) Get(string identity,
        uint map, int x, int z, Func<DtNavMeshCreateParams?> build, CancellationToken token, string? legacyIdentity = null)
    {
        var key = new TileKey(identity, map, x, z);
        token.ThrowIfCancellationRequested();
        if (ReadMemory(key) is { } hit) return (Copy(hit.Parameters), NavigationTileSource.Memory);
        var gate = _gates[(int)((uint)key.GetHashCode() % _gates.Length)];
        gate.Wait(token);
        try
        {
            if (ReadMemory(key) is { } shared) return (Copy(shared.Parameters), NavigationTileSource.Memory);
            var local = TilePath(root, key);
            if (TryRead(local, key, out var bytes, out var parameters))
                return FromDisk();

            // Only cold builders contend. A second process may have published the tile
            // after the optimistic read. Always check again while holding the tile lock.
            using var owner = AcquireTile(local, token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (TryRead(local, key, out bytes, out parameters)) return FromDisk();
                foreach (var path in FallbackPaths(key, legacyIdentity))
                {
                    if (!TryRead(path, key, out bytes, out parameters)) continue;
                    token.ThrowIfCancellationRequested();
                    if (owner is not null && (profileRoot is not null || requireStorage)) Publish(local, bytes!);
                    return FromDisk();
                }
                parameters = build();
                token.ThrowIfCancellationRequested();
                bytes = Encode(parameters, key);
                if (owner is not null) Publish(local, bytes);
                Interlocked.Increment(ref _builds);
                Remember(key, parameters, bytes.Length);
                return (parameters, NavigationTileSource.Built);
            }
            finally { owner?.ReleaseMutex(); }

            (DtNavMeshCreateParams?, NavigationTileSource) FromDisk()
            {
                Interlocked.Increment(ref _diskHits);
                Remember(key, parameters, bytes!.Length);
                return (parameters, NavigationTileSource.Disk);
            }
        }
        finally { gate.Release(); }
    }

    private IEnumerable<string> FallbackPaths(TileKey key, string? legacyIdentity)
    {
        var localProfile = profileRoot is not null && !profileRoot.Equals(root, StringComparison.OrdinalIgnoreCase);
        if (localProfile) yield return TilePath(profileRoot!, key);
        if (bundledRoot is not null) yield return TilePath(bundledRoot, key);
        if (legacyIdentity is null || legacyIdentity == key.Identity) yield break;
        var old = key with { Identity = legacyIdentity };
        yield return TilePath(root, old);
        if (localProfile) yield return TilePath(profileRoot!, old);
        if (bundledRoot is not null) yield return TilePath(bundledRoot, old);
    }

    internal IDisposable LockPreparation(string path, CancellationToken token)
    {
        var mutex = AcquireTile(path, token) ?? throw new IOException("无法锁定待预生成的区块。");
        return new Lease(mutex);
    }

    private sealed class Lease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    private Mutex? AcquireTile(string path, CancellationToken token)
    {
        var name = @"Global\WOWwow.Navigation." + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
        Mutex mutex;
        try { mutex = new Mutex(false, name); }
        catch (Exception error) when (!requireStorage && error is (IOException or UnauthorizedAccessException))
        {
            Interlocked.Increment(ref _storageErrors);
            return null;
        }
        try
        {
            if (mutex.WaitOne(0)) return mutex;
            Interlocked.Increment(ref _sharedWaits);
            // A suspended peer must not stall a live route indefinitely. On timeout use
            // the process-local cache only. An explicit prebuild waits for its output.
            var timeout = requireStorage ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(5);
            var result = WaitHandle.WaitAny([token.WaitHandle, mutex], timeout);
            if (result == 0) throw new OperationCanceledException(token);
            if (result == 1) return mutex;
            mutex.Dispose();
            Interlocked.Increment(ref _storageErrors);
            return null;
        }
        catch (AbandonedMutexException) { return mutex; }
        catch { mutex.Dispose(); throw; }
    }

    private void Publish(string path, byte[] bytes)
    {
        try { WriteAtomically(path, bytes); }
        catch (Exception error) when (!requireStorage && error is (IOException or UnauthorizedAccessException))
        {
            // Cache storage is optional for live planning. The tile is still valid in memory.
            Interlocked.Increment(ref _storageErrors);
        }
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

    private MemoryTile? ReadMemory(TileKey key)
    {
        lock (_memory)
        {
            if (!_memory.TryGetValue(key, out var node)) return null;
            _recent.Remove(node);
            _recent.AddFirst(node);
            Interlocked.Increment(ref _memoryHits);
            return node.Value;
        }
    }

    private void Remember(TileKey key, DtNavMeshCreateParams? parameters, int size)
    {
        if (memoryTileLimit <= 0 || size > MaxMemoryBytes) return;
        var tile = new MemoryTile(key, Copy(parameters), size);
        lock (_memory)
        {
            _memory.Add(key, _recent.AddFirst(tile));
            _memoryBytes += size;
            while (_memory.Count > memoryTileLimit || _memoryBytes > MaxMemoryBytes)
            {
                _memoryBytes -= _recent.Last!.Value.Size;
                _memory.Remove(_recent.Last!.Value.Key);
                _recent.RemoveLast();
            }
        }
    }

    // Keep only the static mesh. Door links and mutable arrays belong to each request.
    private static DtNavMeshCreateParams? Copy(DtNavMeshCreateParams? tile) => tile is null ? null : new()
    {
        nvp = tile.nvp, vertCount = tile.vertCount, polyCount = tile.polyCount,
        detailVertsCount = tile.detailVertsCount, detailTriCount = tile.detailTriCount,
        tileX = tile.tileX, tileZ = tile.tileZ, buildBvTree = true,
        cs = tile.cs, ch = tile.ch, walkableHeight = tile.walkableHeight, walkableRadius = tile.walkableRadius,
        walkableClimb = tile.walkableClimb, bmin = tile.bmin, bmax = tile.bmax,
        verts = tile.verts[..(tile.vertCount * 3)], polys = tile.polys[..(tile.polyCount * tile.nvp * 2)],
        polyFlags = tile.polyFlags[..tile.polyCount], polyAreas = tile.polyAreas[..tile.polyCount],
        detailMeshes = tile.detailMeshes[..(tile.polyCount * 4)], detailVerts = tile.detailVerts[..(tile.detailVertsCount * 3)],
        detailTris = tile.detailTris[..(tile.detailTriCount * 4)]
    };

    private static string TilePath(string directory, TileKey key) => Path.Combine(directory, Revision, key.Identity,
        key.Map.ToString(CultureInfo.InvariantCulture), FormattableString.Invariant($"{key.X}-{key.Z}.bin"));

    private bool TryRead(string path, TileKey key, out byte[]? bytes, out DtNavMeshCreateParams? parameters)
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
            Interlocked.Increment(ref _decodes);
            parameters = Decode(bytes, key);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    internal static void WriteAtomically(string path, byte[] bytes)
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
        return Decode(stream, key);
    }

    private static DtNavMeshCreateParams? Decode(Stream stream, TileKey key)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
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
