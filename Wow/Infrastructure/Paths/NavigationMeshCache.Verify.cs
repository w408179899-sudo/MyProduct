using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

internal sealed partial class NavigationMeshCache
{
    // Offline audit. Re-enumerate the expected regions from the source rather than
    // trusting a ready file, and exercise the same readers a new process will use.
    internal static void Verify(string directory, string cacheRoot, uint? mapId, Action<string> report, CancellationToken token,
        string? parentRoot = null)
    {
        using var archive = BundledNavigationArchive.Open(directory);
        using var cache = new NavigationMeshCache(cacheRoot, bundledRoot: parentRoot, memoryTileLimit: 0, preparedOnly: true);
        var maps = mapId is uint id ? new[] { id } : archive is BundledNavigationArchive bundle
            ? bundle.Coverage.Where(m => m.Included).Select(m => m.Id).ToArray()
            : throw new ArgumentException("验证游戏目录时需要地图编号。");
        var identity = Identity(archive);
        var total = 0;
        var reused = 0;
        var visited = new HashSet<uint>();
        var world = WowMapGeometry.WorldOrigin;
        foreach (var map in maps)
        {
            token.ThrowIfCancellationRequested();
            var source = new WowMapGeometry(archive, map);
            var expected = ClientGroundNavigation.MapTiles(source, token);
            var prepared = cache.Prepared(archive, map)!;
            if (expected.Length != prepared.Tiles.Count)
                throw new InvalidDataException($"地图 {map} 预生成区块数量不符。");
            var shared = 0;
            var fine = identity + ClientGroundNavigation.DetailedCacheSuffix;
            foreach (var (x, z) in expected)
            {
                token.ThrowIfCancellationRequested();
                if (!prepared.Tiles.Contains((x,z))) throw new InvalidDataException($"预生成地图缺块 {map}/{x}/{z}。");
                var owner = cache.SourceMap(archive, map, x, z);
                if (owner != map)
                {
                    if (!source.InheritsRegion(x * SpanYards - world, z * SpanYards - world, SpanYards) ||
                        !cache.ContainsPreparedTile(archive, owner, x, z))
                        throw new InvalidDataException($"地图 {map} 的区块 {x}/{z} 不可继承。");
                    shared++;
                    if (visited.Contains(owner)) continue;
                }
                cache.ReadPrepared(archive, identity, map, x, z, token);
                cache.ReadPrepared(archive, fine, map, x, z, token);
                if (cache.SharedTileFor(archive, map, x, z, SharedLayer.Collision) is null ||
                    cache.SharedTileFor(archive, map, x, z, SharedLayer.Surface) is null)
                    throw new InvalidDataException($"地图 {map} 的碰撞或表面校验失败 {x}/{z}。");
            }
            if (RadarOverview.Read(cache, archive, map, new RadarBounds(-world, -world, world, world), 0, token) is null)
                throw new InvalidDataException($"地图 {map} 缺少雷达总览。");
            total += expected.Length;
            reused += shared;
            visited.Add(map);
            cache.ReleaseViews();
            report($"verified map={map} tiles={expected.Length} inherited={shared}");
        }
        report($"maps={maps.Length} tiles={total} inherited={reused} disk={cache.Statistics.DiskHits} builds={cache.Statistics.Builds}");
    }
}
