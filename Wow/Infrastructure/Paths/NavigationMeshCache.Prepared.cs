using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using DotRecast.Detour;

namespace Wow.Infrastructure.Paths;

internal sealed partial class NavigationMeshCache
{
    // A ready file is the commit point for one complete map. Never infer coverage from
    // individual .bin files left by a cancelled prebuild or another data revision.
    private const string PreparedRevision = "prepared-v1";
    private sealed record PreparedMap(string Root, string Directory, HashSet<(int X, int Z)> Tiles,
        HashSet<(int X, int Z)> Inherited);
    private readonly ConcurrentDictionary<(string Identity, uint Map), PreparedMap> _prepared = new();

    private static string MapFolder(string basePath, string identity, uint map) =>
        Path.Combine(basePath, Revision, PreparedRevision, identity, map.ToString(CultureInfo.InvariantCulture));

    internal static string SharedPreparedRoot(string directory)
    {
        using var archive = BundledNavigationArchive.Open(directory);
        return Path.Combine(Wow.Infrastructure.Config.WowDataPaths.Current.NavigationCache, "complete", Identity(archive));
    }

    internal string PreparedDirectory(IWowNavigationArchive archive, uint map) =>
        Prepared(archive, map)?.Directory ?? MapFolder(root, Identity(archive), map);

    internal bool IsPrepared(IWowNavigationArchive archive, uint map) => Prepared(archive, map) is not null;

    internal int PreparedTileCount(IWowNavigationArchive archive, uint map) => Prepared(archive, map)?.Tiles.Count ?? 0;

    internal bool ContainsPreparedTile(IWowNavigationArchive archive, uint map, int x, int z) =>
        Prepared(archive, map)?.Tiles.Contains((x, z)) == true;

    internal uint SourceMap(IWowNavigationArchive archive, uint map, int x, int z) =>
        Prepared(archive, map)?.Inherited.Contains((x,z)) == true ? checked((uint)WowNavigationMaps.Get(map).ParentMapId) : map;

    internal bool CanInherit(IWowNavigationArchive archive, uint parent, int x, int z) =>
        Prepared(archive, parent, forInheritance: true)?.Tiles.Contains((x,z)) == true;

    private PreparedMap? Prepared(IWowNavigationArchive archive, uint map, bool forInheritance = false)
    {
        // Runtime profiles in on-demand mode must also ignore installed prepared maps.
        if (profileRoot is not null && !preparedOnly) return null;
        if (archive is BundledNavigationArchive source) source.RequireMap(map);
        var identity = Identity(archive);
        if (_prepared.TryGetValue((identity, map), out var ready)) return ready;
        if (requireStorage && !forInheritance) return null;
        var store = Stores().FirstOrDefault(path => File.Exists(Path.Combine(MapFolder(path, identity, map), "ready.bin")));
        if (store is null)
        {
            if (preparedOnly)
                throw new InvalidDataException($"地图 {map} 尚未预生成。请先运行 --prepare-navigation 生成完整地图缓存。");
            return null;
        }
        var directory = MapFolder(store, identity, map);
        var file = Path.Combine(directory, "ready.bin");
        IEnumerable<string> Stores()
        {
            // Prefer the shared version even if an installation has its own copy.
            if (preparedOnly && profileRoot is not null && !forInheritance)
                yield return Path.Combine(root, "complete", identity);
            yield return root;
            if (bundledRoot is not null) yield return bundledRoot;
            if (preparedOnly && profileRoot is not null && archive is BundledNavigationArchive bundle)
                yield return Path.Combine(bundle.MapDirectory, "navigation-mesh");
        }
        var bytes = File.ReadAllBytes(file);
        if (bytes.Length < 40 || bytes.Length > 2_000_000 ||
            !SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32)).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length - 32)))
            throw new InvalidDataException($"地图 {map} 预生成索引损坏，请重新预生成。");
        using var stream = new MemoryStream(bytes, 0, bytes.Length - 32, writable: false);
        using var reader = new BinaryReader(stream);
        var hasParent = WowNavigationMaps.Get(map).ParentMapId >= 0;
        var recordSize = hasParent ? 9 : 8;
        if (reader.ReadString() != identity || reader.ReadUInt32() != map ||
            reader.ReadInt32() * (long)recordSize != stream.Length - stream.Position)
            throw new InvalidDataException($"地图 {map} 预生成范围不匹配。");
        var tiles = new HashSet<(int, int)>();
        var inherited = new HashSet<(int, int)>();
        while (stream.Position < stream.Length)
        {
            var tile = (reader.ReadInt32(), reader.ReadInt32());
            if (!tiles.Add(tile)) throw new InvalidDataException("预生成范围含重复区块。");
            if (hasParent && reader.ReadBoolean()) inherited.Add(tile);
        }
        return _prepared.GetOrAdd((identity, map), new PreparedMap(store, directory, tiles, inherited));
    }

    internal void CommitMap(IWowNavigationArchive archive, uint map, (int X, int Z)[] tiles,
        IReadOnlySet<(int X, int Z)>? inherited = null)
    {
        if (!requireStorage) throw new InvalidOperationException("完整预生成必须使用持久缓存。");
        var identity = Identity(archive);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(identity);
        writer.Write(map);
        writer.Write(tiles.Length);
        var hasParent = WowNavigationMaps.Get(map).ParentMapId >= 0;
        foreach (var (x, z) in tiles)
        {
            writer.Write(x);
            writer.Write(z);
            if (hasParent) writer.Write(inherited?.Contains((x,z)) == true);
        }
        writer.Write(SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        WriteAtomically(Path.Combine(MapFolder(root, identity, map), "ready.bin"), stream.ToArray());
    }

    internal (DtNavMeshCreateParams? Parameters, NavigationTileSource Source) ReadPrepared(
        IWowNavigationArchive archive, string identity, uint map, int x, int z, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var prepared = Prepared(archive, map) ?? throw new InvalidOperationException("未加载预生成导航地图。");
        if (!prepared.Tiles.Contains((x, z))) return (null, NavigationTileSource.Memory);
        var key = new TileKey(identity, SourceMap(archive, map, x, z), x, z);
        var layer = identity.EndsWith(ClientGroundNavigation.DetailedCacheSuffix, StringComparison.Ordinal)
            ? SharedLayer.Detailed : SharedLayer.Normal;
        if (SharedTileFor(archive, map, x, z, layer) is { } block)
            return (QueryParameters(block, key), NavigationTileSource.Memory);
        if (ReadMemory(key) is { } hit) return (Copy(hit.Parameters), NavigationTileSource.Memory);
        var gate = _gates[(int)((uint)key.GetHashCode() % _gates.Length)];
        gate.Wait(token);
        try
        {
            if (ReadMemory(key) is { } concurrent) return (Copy(concurrent.Parameters), NavigationTileSource.Memory);
            var store = prepared.Root;
            if (!TryRead(TilePath(store, key), key, out var bytes, out var parameters))
                throw new InvalidDataException($"地图 {map} 的预生成导航块 ({x}, {z}) 缺失或损坏，请重新预生成。");
            Interlocked.Increment(ref _diskHits);
            Remember(key, parameters, bytes!.Length);
            return (parameters, NavigationTileSource.Disk);
        }
        finally { gate.Release(); }
    }
}
