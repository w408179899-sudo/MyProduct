using System.Diagnostics;
using DotRecast.Detour;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    internal const string DetailedCacheSuffix = "-local-stairs-v1";
    public static void WarmHuntStart(Func<string> directory, AccountAutomationSettings settings,
        NavigationMeshCache cache, IAppLogger logger, CancellationToken token)
    {
        if (!settings.AutoHuntEnabled || !settings.SmoothNavigation && !cache.PreparedOnly) return;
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
        var source = new WowMapGeometry(archive, map, cache);
        var tiles = new NavigationTiles(archive, source, map, cache, token);
        var fine = includeDetailed ? new NavigationTiles(archive, source, map, cache, token, detailed: true) : null;
        var prepared = cache.IsPrepared(archive, map);
        foreach (var tile in Corridor(center, center, margin).OrderBy(t =>
            Math.Abs(t.X - TileIndex(center.X)) + Math.Abs(t.Z - TileIndex(center.Z))))
        {
            token.ThrowIfCancellationRequested();
            if (prepared)
            {
                // Touch the shared pages once without allocating Detour query arrays.
                _ = cache.SharedTileFor(archive, map, tile.X, tile.Z, SharedLayer.Normal);
                if (includeDetailed)
                {
                    _ = cache.SharedTileFor(archive, map, tile.X, tile.Z, SharedLayer.Detailed);
                    _ = cache.SharedTileFor(archive, map, tile.X, tile.Z, SharedLayer.Collision);
                }
                continue;
            }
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
        Action<uint, int, int>? report, CancellationToken token, bool includeDetailed = false, int parallelism = 1, bool complete = false)
    {
        using var archive = BundledNavigationArchive.Open(directory);
        if (complete) includeDetailed = true;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parallelism);
        var maps = mapId is uint id ? new[] { id } : archive is BundledNavigationArchive bundle
            ? bundle.Coverage.Where(map => map.Included).Select(map => map.Id).ToArray()
            : throw new ArgumentException("从游戏安装目录预生成时，请指定地图 ID。");
        foreach (var map in maps)
        {
            token.ThrowIfCancellationRequested();
            using var preparation = complete
                ? cache.LockPreparation(Path.Combine(cache.PreparedDirectory(archive, map), "ready.bin"), token) : null;
            var source = new WowMapGeometry(archive, map);
            var tiles = new NavigationTiles(archive, source, map, cache, token);
            var fine = includeDetailed ? new NavigationTiles(archive, source, map, cache, token, detailed: true) : null;
            var completed = 0;
            var ordered = MapTiles(source, token);
            report?.Invoke(map, completed, ordered.Length);
            var parent = WowNavigationMaps.Get(map).ParentMapId;
            var inherited = complete && parent >= 0 ? ordered.Where(t =>
                source.InheritsRegion(Origin + t.X * TileSize, Origin + t.Z * TileSize, TileSize) &&
                cache.CanInherit(archive, (uint)parent, t.X, t.Z)).ToHashSet() : [];
            const int batch = 32;
            var cursor = 0;
            var workers = Math.Min(parallelism, Math.Max(1, (ordered.Length + 63) / 64));
            if (workers == 1) Run(0);
            else Parallel.For(0, workers, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = workers }, Run);

            if (complete)
            {
                RadarOverview.Complete(cache, archive, map, token, ordered);
                token.ThrowIfCancellationRequested();
                cache.Pack(archive, map, ordered, inherited, token);
                cache.CommitMap(archive, map, ordered, inherited);
            }

            void Run(int worker)
            {
                using var other = worker == 0 ? null : BundledNavigationArchive.Open(directory);
                var local = other is null ? source : new WowMapGeometry(other, map);
                var normal = other is null ? tiles : new NavigationTiles(other, local, map, cache, token);
                var detailed = other is null ? fine : includeDetailed
                    ? new NavigationTiles(other, local, map, cache, token, detailed: true) : null;
                var processed = 0;
                while (true)
                {
                    var first = Interlocked.Add(ref cursor, batch) - batch;
                    if (first >= ordered.Length) return;
                    for (int i = first; i < Math.Min(first + batch, ordered.Length); i++)
                        Prepare(ordered[i].X, ordered[i].Z);
                }

                void Prepare(int x, int z)
                {
                    token.ThrowIfCancellationRequested();
                    var shared = inherited.Contains((x,z));
                    var tile = shared ? null : normal.Get(x, z);
                    if (!shared) _ = detailed?.Get(x, z);
                    if (shared)
                    {
                        RadarOverview.CopyInherited(cache, other ?? archive, (uint)parent, map, x, z, token);
                    }
                    else if (complete)
                    {
                        cache.PrepareSurface(other ?? archive, local, map, x, z, token);
                        cache.PrepareCollision(other ?? archive, local, map, x, z, token);
                        RadarOverview.Prepare(cache, other ?? archive, local, map, x, z, tile, token);
                    }
                    var done = Interlocked.Increment(ref completed);
                    if (++processed % 256 == 0) local.ClearTransientGeometry();
                    if (done % 256 == 0 || done == ordered.Length)
                        report?.Invoke(map, done, ordered.Length);
                }
            }
        }
    }

    internal static (int X, int Z)[] MapTiles(WowMapGeometry source, CancellationToken token)
    {
        var coordinates = new HashSet<(int X, int Z)>();
        foreach (var (minX, minZ, maxX, maxZ) in source.NavigationRegions(token))
        {
            for (var z = TileIndex(minZ); z <= TileIndex(maxZ); z++)
            for (var x = TileIndex(minX); x <= TileIndex(maxX); x++)
                coordinates.Add((x, z));
        }
        return coordinates.OrderBy(tile => tile.Z).ThenBy(tile => tile.X).ToArray();
    }

    private sealed class NavigationTiles(IWowNavigationArchive archive, WowMapGeometry source, uint map,
        NavigationMeshCache? cache, CancellationToken token, bool detailed = false,
        IReadOnlySet<(int X, int Z)>? fineTiles = null)
    {
        private readonly string? _identity = cache is null ? null : NavigationMeshCache.Identity(archive);
        private readonly string? _legacyIdentity = cache is not null && archive is BundledNavigationArchive bundle
            ? bundle.LegacyCacheIdentity : null;
        private readonly bool _prepared = cache?.IsPrepared(archive, map) == true;
        private int _built;
        private int _disk;
        private int _memory;

        public DtNavMeshCreateParams? Get(int x, int z)
        {
            token.ThrowIfCancellationRequested();
            var fine = fineTiles?.Contains((x, z)) ?? detailed;
            if (cache is null) return BuildTile(source, x, z, token, detailed: fine);
            var identity = fine ? _identity + DetailedCacheSuffix : _identity!;
            var legacy = fine && _legacyIdentity is not null ? _legacyIdentity + DetailedCacheSuffix : _legacyIdentity;
            var result = _prepared ? cache.ReadPrepared(archive, identity, map, x, z, token)
                : cache.Get(identity, map, x, z, () => BuildTile(source, x, z, token, detailed: fine), token, legacy);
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

}
