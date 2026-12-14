using DotRecast.Detour;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    public static void WarmAround(string directory, RoutePosition position, NavigationMeshCache cache, CancellationToken token,
        float margin = 72)
    {
        var center = ToMesh(position.Point);
        token.ThrowIfCancellationRequested();
        using var archive = BundledNavigationArchive.Open(directory);
        var source = new WowMapGeometry(archive, position.MapId);
        var tiles = new NavigationTiles(archive, source, position.MapId, cache, token);
        foreach (var tile in Corridor(center, center, margin))
            _ = tiles.Get(tile.X, tile.Z);
    }

    public static void Prebuild(string directory, NavigationMeshCache cache, uint? mapId,
        Action<uint, int, int>? report, CancellationToken token)
    {
        using var archive = BundledNavigationArchive.Open(directory);
        var maps = mapId is uint id ? new[] { id } : archive is BundledNavigationArchive bundle
            ? bundle.Coverage.Where(map => map.Included).Select(map => map.Id).ToArray()
            : throw new ArgumentException("从游戏安装目录预生成时，请指定地图 ID。");
        foreach (var map in maps)
        {
            token.ThrowIfCancellationRequested();
            var source = new WowMapGeometry(archive, map);
            var tiles = new NavigationTiles(archive, source, map, cache, token);
            var coordinates = new HashSet<(int X, int Z)>();
            foreach (var (minX, minZ, maxX, maxZ) in source.NavigationRegions(token))
            {
                for (var z = TileIndex(minZ); z <= TileIndex(maxZ); z++)
                for (var x = TileIndex(minX); x <= TileIndex(maxX); x++)
                    coordinates.Add((x, z));
            }
            var completed = 0;
            report?.Invoke(map, completed, coordinates.Count);
            foreach (var (x, z) in coordinates.OrderBy(tile => tile.Z).ThenBy(tile => tile.X))
            {
                _ = tiles.Get(x, z);
                completed++;
                if (completed % 256 == 0) source.ClearTransientGeometry();
                if (completed % 256 == 0 || completed == coordinates.Count)
                    report?.Invoke(map, completed, coordinates.Count);
            }
        }
    }

    private sealed class NavigationTiles(IWowNavigationArchive archive, WowMapGeometry source, uint map,
        NavigationMeshCache? cache, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null, bool detailed = false,
        IReadOnlySet<(int X, int Z)>? fineTiles = null)
    {
        private readonly string? _identity = cache is null ? null : NavigationMeshCache.Identity(archive);
        private int _built;
        private int _disk;
        private int _memory;

        public DtNavMeshCreateParams? Get(int x, int z)
        {
            token.ThrowIfCancellationRequested();
            var fine = fineTiles?.Contains((x, z)) ?? detailed;
            if (monsterObstacles is { Circles.Count: > 0 })
            {
                var minX = Origin + x * TileSize;
                var minY = Origin + z * TileSize;
                var circles = monsterObstacles.Circles.Where(IntersectsTile).ToArray();
                // Runtime exclusions belong to this query. Cache only the original ground tiles.
                if (circles.Length != 0) return BuildTile(source, x, z, token, circles, fine);

                bool IntersectsTile(HuntMonsterCircle circle)
                {
                    var padding = (float)circle.Radius + MonsterVolumeClearance + Border * CellSize;
                    var center = circle.Center;
                    return (float)center.X >= minX - padding && (float)center.X <= minX + TileSize + padding &&
                        (float)center.Y >= minY - padding && (float)center.Y <= minY + TileSize + padding;
                }
            }
            if (cache is null) return BuildTile(source, x, z, token, detailed: fine);
            var identity = fine ? _identity + "-local-stairs-v1" : _identity!;
            var result = cache.Get(identity, map, x, z, () => BuildTile(source, x, z, token, detailed: fine), token);
            switch (result.Source)
            {
                case NavigationTileSource.Built: _built++; break;
                case NavigationTileSource.Disk: _disk++; break;
                case NavigationTileSource.Memory: _memory++; break;
            }
            return result.Parameters;
        }

        public DtMeshData? Make(int x, int z, DoorLinks links)
        {
            if (Get(x, z) is not { } parameters) return null;
            links.Attach(parameters);
            return DtNavMeshBuilder.CreateNavMeshData(parameters)
                ?? throw new InvalidOperationException("地图块无法生成可用的寻路网格。");
        }

        public void Report(Dictionary<string, object?> details)
        {
            if (cache is null) return;
            details["builtNavTiles"] = _built;
            details["cachedNavTilesDisk"] = _disk;
            details["cachedNavTilesMemory"] = _memory;
        }
    }

    // The extra clearance covers rasterization, contour simplification and corner arrival tolerance.
    private const float MonsterVolumeClearance = 1.25f;

    private static void AddMonsterVolumes(RcSampleInputGeomProvider input, IReadOnlyList<HuntMonsterCircle> circles)
    {
        const int sides = 32;
        foreach (var circle in circles)
        {
            var center = circle.Center;
            var radius = (float)circle.Radius + MonsterVolumeClearance;
            var vertices = new float[sides * 3];
            for (var i = 0; i < sides; i++)
            {
                var angle = 2 * MathF.PI * i / sides;
                vertices[i * 3] = (float)center.X + radius * MathF.Cos(angle);
                vertices[i * 3 + 1] = (float)center.Z;
                vertices[i * 3 + 2] = (float)center.Y + radius * MathF.Sin(angle);
            }

            input.AddConvexVolume(vertices, (float)(center.Z - circle.HalfHeight),
                (float)(center.Z + circle.HalfHeight), new RcAreaModification(0));
        }
    }
}
