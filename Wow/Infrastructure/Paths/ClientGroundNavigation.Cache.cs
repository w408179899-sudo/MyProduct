using System.Diagnostics;
using DotRecast.Detour;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    private const string DetailedCacheSuffix = "-local-stairs-v1";
    public static void WarmHuntStart(Func<string> directory, AccountAutomationSettings settings,
        NavigationMeshCache cache, IAppLogger logger, CancellationToken token)
    {
        if (!settings.AutoHuntEnabled || !settings.SmoothNavigation) return;
        var anchor = settings.Mode switch
        {
            HuntMode.Stationary => settings.StationaryCenter,
            HuntMode.Path => settings.HuntAreas.FirstOrDefault()?.Center,
            _ => settings.FreeHunt.Start
        };
        if (anchor is null) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var path = directory();
            if (string.IsNullOrWhiteSpace(path)) return;
            // Free hunts can leave the centre by several tiles while pursuing a chain
            // of targets. Warm from the centre outwards under the same startup budget.
            var radius = settings.Mode == HuntMode.Free ? TileSize * 3.5f : TileSize;
            WarmGround(path, anchor.MapId, anchor.Point, cache, budget.Token, radius, true, logger);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            logger.Warn("navigation.cache.warmup_timeout", new Dictionary<string, object?> { ["map"] = anchor.MapId });
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
            or ArgumentException or UnauthorizedAccessException)
        {
            logger.Warn("navigation.cache.warmup_failed", new Dictionary<string, object?>
                { ["map"] = anchor.MapId, ["reason"] = error.Message });
        }
    }

    public static void WarmAround(string directory, RoutePosition position, NavigationMeshCache cache, CancellationToken token,
        float margin = 72, IAppLogger? logger = null) =>
        WarmGround(directory, position.MapId, position.Point, cache, token, margin, false, logger);

    private static void WarmGround(string directory, uint map, HuntRoutePoint point, NavigationMeshCache cache,
        CancellationToken token, float margin, bool includeDetailed, IAppLogger? logger)
    {
        var started = Stopwatch.GetTimestamp();
        var before = cache.Statistics;
        var center = ToMesh(point);
        token.ThrowIfCancellationRequested();
        using var archive = BundledNavigationArchive.Open(directory);
        var source = new WowMapGeometry(archive, map);
        var tiles = new NavigationTiles(archive, source, map, cache, token);
        var fine = includeDetailed ? new NavigationTiles(archive, source, map, cache, token, detailed: true) : null;
        foreach (var tile in Corridor(center, center, margin).OrderBy(t =>
            Math.Abs(t.X - TileIndex(center.X)) + Math.Abs(t.Z - TileIndex(center.Z))))
        {
            _ = tiles.Get(tile.X, tile.Z);
            _ = fine?.Get(tile.X, tile.Z);
        }
        var after = cache.Statistics;
        logger?.Info("navigation.cache.warmed", new Dictionary<string, object?>
        {
            ["map"] = map, ["includeDetailed"] = includeDetailed, ["margin"] = margin,
            ["elapsedMs"] = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1),
            ["builtNavTiles"] = after.Builds - before.Builds, ["cachedNavTilesDisk"] = after.DiskHits - before.DiskHits,
            ["cachedNavTilesMemory"] = after.MemoryHits - before.MemoryHits, ["decodes"] = after.Decodes - before.Decodes,
            ["sharedWaits"] = after.SharedWaits - before.SharedWaits, ["storageErrors"] = after.StorageErrors - before.StorageErrors
        });
    }

    public static void Prebuild(string directory, NavigationMeshCache cache, uint? mapId,
        Action<uint, int, int>? report, CancellationToken token, bool includeDetailed = false)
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
            var fine = includeDetailed ? new NavigationTiles(archive, source, map, cache, token, detailed: true) : null;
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
                _ = fine?.Get(x, z);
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
        private readonly string? _legacyIdentity = cache is not null && archive is BundledNavigationArchive bundle
            ? bundle.LegacyCacheIdentity : null;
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
            var identity = fine ? _identity + DetailedCacheSuffix : _identity!;
            var legacy = fine && _legacyIdentity is not null ? _legacyIdentity + DetailedCacheSuffix : _legacyIdentity;
            var result = cache.Get(identity, map, x, z, () => BuildTile(source, x, z, token, detailed: fine), token, legacy);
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
