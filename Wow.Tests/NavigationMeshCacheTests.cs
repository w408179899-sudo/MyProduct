using System.Diagnostics;
using System.IO.Compression;
using DotRecast.Detour;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Infrastructure.Config;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class NavigationMeshCacheTests
{
    public static void PersistsAndRecovers()
    {
        using var folder = new TemporaryFolder();
        var cache = new NavigationMeshCache(folder.Path);
        var fresh = cache.Get("map-version-a", 1, 3, 9, MakeTile, default);
        Check(fresh.Source == NavigationTileSource.Built && fresh.Parameters is not null, "A new tile was not built.");
        fresh.Parameters!.verts[0] = 99;
        fresh.Parameters.offMeshConCount = 1;
        var warm = cache.Get("map-version-a", 1, 3, 9, UnexpectedBuild, default);
        Check(warm.Source == NavigationTileSource.Memory && warm.Parameters is { offMeshConCount: 0 } &&
            warm.Parameters.verts[0] == 0, "The memory tile retained mutable route or door data.");
        warm.Parameters!.polyFlags[0] = 0;
        warm.Parameters.detailVerts[3] = 45;
        var repeat = cache.Get("map-version-a", 1, 3, 9, UnexpectedBuild, default);
        Check(repeat.Parameters is { } pristine && pristine.polyFlags[0] == 1 && pristine.detailVerts[3] == 0 &&
            cache.Statistics is { Builds: 1, MemoryHits: 2, Decodes: 0 }, "A warm read decoded again or leaked mutations.");

        var restarted = new NavigationMeshCache(folder.Path);
        var disk = restarted.Get("map-version-a", 1, 3, 9, UnexpectedBuild, default);
        Check(disk.Source == NavigationTileSource.Disk && disk.Parameters is { tileX: 3, tileZ: 9 } &&
            disk.Parameters.detailVerts.SequenceEqual(MakeTile().detailVerts) &&
            DtNavMeshBuilder.CreateNavMeshData(disk.Parameters) is not null, "The saved tile did not round-trip.");
        disk.Parameters!.verts[0] = 47;
        Check(restarted.Get("map-version-a", 1, 3, 9, UnexpectedBuild, default).Parameters!.verts[0] == 0 &&
            restarted.Statistics is { DiskHits: 1, Decodes: 1, MemoryHits: 1 }, "A disk tile was decoded twice or aliased.");

        var file = Directory.GetFiles(folder.Path, "*.bin", SearchOption.AllDirectories).Single();
        var bytes = File.ReadAllBytes(file);
        bytes[20] ^= 1;
        File.WriteAllBytes(file, bytes);
        var repaired = new NavigationMeshCache(folder.Path).Get("map-version-a", 1, 3, 9, MakeTile, default);
        Check(repaired.Source == NavigationTileSource.Built, "A corrupt tile was not rebuilt.");
        Check(new NavigationMeshCache(folder.Path).Get("map-version-a", 1, 3, 9, UnexpectedBuild, default)
            .Source == NavigationTileSource.Disk, "The repaired tile was not published.");
        Check(restarted.Get("map-version-b", 1, 3, 9, MakeTile, default).Source == NavigationTileSource.Built &&
            restarted.Get("map-version-a", 2, 3, 9, MakeTile, default).Source == NavigationTileSource.Built,
            "Different map resources shared a tile.");
    }

    public static void SharesPrebuiltTilesAndBoundsMemory()
    {
        using var folder = new TemporaryFolder();
        var bundled = Path.Combine(folder.Path, "portable");
        var local = Path.Combine(folder.Path, "local");
        var publisher = new NavigationMeshCache(bundled, memoryTileLimit: 0, requireStorage: true);
        _ = publisher.Get("map-version", 1, 3, 9, MakeTile, default);
        _ = publisher.Get("map-version", 1, 4, 9, () => null, default);
        var cache = new NavigationMeshCache(local, bundled, memoryTileLimit: 1);
        Check(cache.Get("map-version", 1, 3, 9, UnexpectedBuild, default).Source == NavigationTileSource.Disk,
            "The client did not use shipped tiles.");
        var empty = cache.Get("map-version", 1, 4, 9, UnexpectedBuild, default);
        Check(empty.Source == NavigationTileSource.Disk && empty.Parameters is null,
            "A tile with no walkable ground was not reused.");
        Check(cache.Get("map-version", 1, 4, 9, UnexpectedBuild, default).Source == NavigationTileSource.Memory &&
            cache.Get("map-version", 1, 3, 9, UnexpectedBuild, default).Source == NavigationTileSource.Disk,
            "The memory limit did not evict the least recently used tile.");
        Check(!Directory.Exists(local), "Reading shipped tiles unexpectedly created a local copy.");

        var position = new RoutePosition(1, new(-334.927m, -2304.128m, 96.412m), DateTimeOffset.UtcNow);
        cache.SaveHint(bundled, position);
        Check(new NavigationMeshCache(local).ReadHint() == new NavigationWarmHint(bundled, position),
            "The startup position was not persisted.");
        File.WriteAllText(Path.Combine(local, "recent.json"), "{");
        Check(cache.ReadHint() is null, "A corrupt startup position was accepted.");
    }

    public static void CoordinatesBuildsAndCancellation()
    {
        using var folder = new TemporaryFolder();
        var cache = new NavigationMeshCache(folder.Path);
        var buildCount = 0;
        Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            cache.Get("map-version", 1, 3, 9, () =>
            {
                Interlocked.Increment(ref buildCount);
                return MakeTile();
            }, default)))).GetAwaiter().GetResult();
        Check(buildCount == 1, "Concurrent requests built the same tile more than once.");

        using var cancellation = new CancellationTokenSource();
        try
        {
            cache.Get("map-version", 1, 8, 9, () =>
            {
                cancellation.Cancel();
                return null;
            }, cancellation.Token);
            throw new InvalidOperationException("The canceled tile was published.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        Check(cache.Get("map-version", 1, 8, 9, () => null, default).Source == NavigationTileSource.Built &&
            !Directory.EnumerateFiles(folder.Path, "*.tmp", SearchOption.AllDirectories).Any(),
            "Canceled work poisoned a subsequent build or left a partial file.");

        var blockedRoot = Path.Combine(folder.Path, "blocked");
        File.WriteAllText(blockedRoot, "This path is a file.");
        var blocked = new NavigationMeshCache(blockedRoot);
        Check(blocked.Get("map-version", 1, 3, 9, MakeTile, default).Parameters is not null &&
            blocked.Get("map-version", 1, 3, 9, UnexpectedBuild, default).Source == NavigationTileSource.Memory &&
            blocked.Statistics is { StorageErrors: 1, Decodes: 0 }, "A storage failure blocked live planning or went unreported.");
    }

    public static void SharesBetweenProcesses()
    {
        using var folder = new TemporaryFolder();
        var cache = new NavigationMeshCache(folder.Path);
        _ = cache.Get("map-version", 1, 3, 9, () =>
        {
            Check(Reader("cancel") == 0, "Another process began building a tile already in progress.");
            Check(!Directory.EnumerateFiles(folder.Path, "*.bin", SearchOption.AllDirectories).Any(),
                "Waiting for another builder must never publish a placeholder.");
            return MakeTile();
        }, default);
        Check(Reader("disk") == 0, "The second process did not reuse the completed tile.");

        int Reader(string expected)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(NavigationMeshCacheTests).Assembly.Location);
            start.ArgumentList.Add("--navigation-cache-reader");
            start.ArgumentList.Add(folder.Path);
            start.ArgumentList.Add(expected);
            using var child = Process.Start(start)!;
            if (!child.WaitForExit(10_000))
            {
                child.Kill();
                child.WaitForExit();
                throw new TimeoutException("Cache reader did not honor cancellation.");
            }
            return child.ExitCode;
        }
    }

    internal static int RunReader(string root, string expected)
    {
        using var cancel = new CancellationTokenSource(expected == "cancel" ? 250 : 5000);
        var cache = new NavigationMeshCache(root);
        try
        {
            var result = cache.Get("map-version", 1, 3, 9, MakeTile, cancel.Token);
            return expected == "disk" && result.Source == NavigationTileSource.Disk && result.Parameters?.vertCount == 3 ? 0 : 1;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested && expected == "cancel")
        {
            return cache.Statistics is { SharedWaits: 1, Builds: 0 } ? 0 : 1;
        }
    }

    public static void SharesUnchangedGeometry()
    {
        using var folder = new TemporaryFolder();
        using var first = Bundle("first", "Original", 123);
        using var copy = Bundle("second", "Renamed", 123);
        using var changed = Bundle("third", "Original", 124);
        Check(NavigationMeshCache.Identity(first) == NavigationMeshCache.Identity(copy),
            "Changing only the map display metadata invalidated the terrain cache.");
        Check(NavigationMeshCache.Identity(first) != NavigationMeshCache.Identity(changed),
            "Different tile geometry shared a cache key.");
        var previous = ((BundledNavigationArchive)first).LegacyCacheIdentity;
        var firstRoot = new WowDataPaths(Path.Combine(folder.Path, "profile1"));
        var secondRoot = new WowDataPaths(Path.Combine(folder.Path, "profile2"));
        var shared = Path.Combine(folder.Path, "shared");
        var portable = Path.Combine(folder.Path, "first", "navigation-mesh");
        _ = new NavigationMeshCache(portable).Get(previous, 1, 3, 9, MakeTile, default);
        _ = new NavigationMeshCache(firstRoot.NavigationCache).Get(previous, 1, 5, 9, () => null, default);
        var primary = NavigationMeshCache.ForRuntime(firstRoot, Path.Combine(folder.Path, "first"), shared);
        var secondary = NavigationMeshCache.ForRuntime(secondRoot, Path.Combine(folder.Path, "second"), shared);
        var geometry = NavigationMeshCache.Identity(first);
        Check(primary.Get(geometry, 1, 3, 9, UnexpectedBuild, default, previous).Source == NavigationTileSource.Disk &&
            primary.Get(geometry, 1, 5, 9, UnexpectedBuild, default, previous).Source == NavigationTileSource.Disk &&
            Directory.EnumerateFiles(portable, "*.bin", SearchOption.AllDirectories).Count() == 1,
            "A shipped or legacy cache was overwritten or ignored.");
        Check(secondary.Get(geometry, 1, 3, 9, UnexpectedBuild, default).Source == NavigationTileSource.Disk &&
            secondary.Get(geometry, 1, 5, 9, UnexpectedBuild, default).Source == NavigationTileSource.Disk,
            "The other installation could not use shared tiles.");
        primary.SaveHint("local", new(1, new(0, 0, 0), DateTimeOffset.UnixEpoch));
        Check(primary.ReadHint() is not null && secondary.ReadHint() is null, "Profile positions leaked across installs.");

        IWowNavigationArchive Bundle(string name, string title, byte vertex)
        {
            var path = Directory.CreateDirectory(Path.Combine(folder.Path, name)).FullName;
            using (var zip = ZipFile.Open(Path.Combine(path, BundledNavigationArchive.FileName), ZipArchiveMode.Create))
            {
                BundledNavigationArchive.WriteManifest(zip);
                BundledNavigationArchive.WriteMaps(zip, [new(1, title, 1, 0)]);
                using var geometry = zip.CreateEntry(BundledNavigationArchive.EntryName(7)).Open();
                geometry.WriteByte(vertex);
            }
            return BundledNavigationArchive.Open(path);
        }
    }

    public static void WarmsHuntCenter()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 100, 0, 100, 7)], (directory, cache) =>
        {
            var logger = new InMemoryAppLogger();
            var center = new FreeHuntStart(34, new(-32, -32, 7));
            var settings = new AccountAutomationSettings
                { AutoHuntEnabled = true, SmoothNavigation = true, Mode = HuntMode.Free, FreeHunt = new() { Start = center } };
            string Never() => throw new InvalidOperationException("Unexpected preheat.");
            ClientGroundNavigation.WarmHuntStart(Never, settings with { SmoothNavigation = false }, cache, logger, default);
            ClientGroundNavigation.WarmHuntStart(Never, settings with { AutoHuntEnabled = false }, cache, logger, default);
            Check(cache.Statistics == default, "An unused planner read map data.");
            ClientGroundNavigation.WarmHuntStart(() => directory, settings, cache, logger, default);
            var warm = cache.Statistics;
            Check(warm.Builds > 0 && logger.Entries.Any(e => e.EventName == "navigation.cache.warmed"),
                "Warm-up produced neither a mesh nor diagnostics.");
            ClientGroundNavigation.WarmHuntStart(() => directory, settings with
                { Mode = HuntMode.Stationary, StationaryCenter = center }, cache, logger, default);
            using var archive = BundledNavigationArchive.Open(directory);
            var position = new RoutePosition(center.MapId, center.Point, DateTimeOffset.UnixEpoch);
            foreach (var fine in new[] { false, true })
                Check(ClientGroundNavigation.Plan(archive, position, new(-33, -32, 7), default, cache: cache,
                    detailed: fine).Waypoints.Count > 0, "Warm ground is not walkable.");
            Check(cache.Statistics is { Decodes: 0, DiskHits: 0 } hot && hot.Builds == warm.Builds && hot.MemoryHits > 0,
                "A warmed ordinary or detailed tile was built or decoded again.");
        });
    }

    public static void TracesWithoutMapAccess()
    {
        var start = new RoutePosition(34, new(-32, -32, 7), DateTimeOffset.UnixEpoch);
        var goal = new HuntRoutePoint(-78, -32, 7);
        SmoothGround ground = null!, localGround = null!;
        GroundTrace pursuit = null!;
        NavigationMeshCache cache = null!;
        string directory = null!;
        NavigationBundleTests.WithHuntPlatforms([(0, 100, 0, 100, 7)], (folder, tiles) =>
        {
            using var archive = BundledNavigationArchive.Open(folder);
            var route = ClientGroundNavigation.Plan(archive, start, goal, default, cache: tiles,
                smoothPassage: static (_, _) => true);
            pursuit = ClientGroundNavigation.OpenPursuitTrace(archive, start, goal, tiles,
                static (_, to) => to.Y < -30, default) ?? throw new InvalidOperationException("Missing pursuit trace.");
            var local = ClientGroundNavigation.PlanLocal(archive, start, [goal], false, null, tiles, default,
                smoothPassage: static (_, _) => true).Single();
            Check(local?.SmoothGround is not null && ClientGroundNavigation.PlanLocal(archive, start, [goal], true,
                null, tiles, default).Single()?.SmoothGround is null, "Local smooth ground must be opt-in.");
            localGround = local!.SmoothGround!;
            ground = route.SmoothGround ?? throw new InvalidOperationException("No prepared navigation surface.");
            cache = tiles;
            directory = folder;
        });

        // The fixture has closed the archive and removed both the bundle and tile cache.
        var before = cache.Statistics;
        Check(!Directory.Exists(directory) && before.Builds > 0, "The cold test did not exercise map construction.");
        Parallel.For(0, 2, index =>
        {
            var trace = (index == 0 ? ground : localGround).Open();
            for (var i = 0; i < 500; i++)
            {
                var to = goal with { Y = goal.Y + (index == 0 ? 1 : -1) * (i % 15) };
                Check(trace(start.Point, to) is { Clearance: > 0 } sample &&
                    Math.Abs(sample.End.Z - goal.Z) < .5m, "A prepared trace lost its walkable floor.");
            }
            Check(trace(start.Point, goal with { X = -115 }) is null, "A hot query crossed a map edge.");
        });
        Check(pursuit(start.Point, goal) is not null && pursuit(start.Point, goal with { Y = -27 }) is null,
            "Pursuit probes must retain wall checks after closing the archive.");
        Check(cache.Statistics == before && !Directory.Exists(directory),
            "A real-time trace loaded, decoded, rebuilt or touched a tile.");
    }

    public static void PrebuildsBothResolutions()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 100, 0, 100, 7)], (folder, _) =>
        {
            var output = Path.Combine(folder, "navigation-mesh");
            NavigationCacheStatistics Generate(bool detailed)
            {
                var cache = new NavigationMeshCache(output, memoryTileLimit: 0, requireStorage: true);
                ClientGroundNavigation.Prebuild(folder, cache, 34, null, default, includeDetailed: detailed);
                return cache.Statistics;
            }
            var ordinary = Generate(false);
            var both = Generate(true);
            var reuse = Generate(true);
            Check(ordinary.Builds > 0 && both.DiskHits == ordinary.Builds && both.Builds == ordinary.Builds &&
                reuse.DiskHits == ordinary.Builds * 2 && reuse.Builds == 0,
                "Adding fine tiles invalidated the ordinary prebuild or did not survive a restart.");
        });
    }

    internal static void PublishShared()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 390, 0, 63, 7)], (folder, _) =>
        {
            using var archive = (BundledNavigationArchive)BundledNavigationArchive.Open(folder);
            var shared = Path.Combine(folder, "shared");
            var root = Path.Combine(shared, "complete", NavigationMeshCache.Identity(archive));
            var reports = new List<string>();
            void Publish() => NavigationMeshCache.PrepareShared(folder, root, 34, reports.Add, default, 2);
            Publish();
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            Check(files.Length == 3 && files.Select(Path.GetFileName).ToHashSet().SetEquals(
                [NavigationMeshCache.ImageName, "ready.bin", RadarOverview.Packed]), "共享目录只能包含已校验的成品。");
            var primary = new WowDataPaths(Path.Combine(folder, "account1"));
            var secondary = new WowDataPaths(Path.Combine(folder, "account2"));
            using var first = NavigationMeshCache.ForRuntime(primary, folder, shared, usePreparedMap: true);
            var directory = first.PreparedDirectory(archive, 34);
            var start = new RoutePosition(34, new(-10, -30, 7), DateTimeOffset.UnixEpoch);
            void CheckRoute(NavigationMeshCache cache)
            {
                var route = ClientGroundNavigation.Plan(archive, start, new(-379, -30, 7), default, cache: cache);
                Check(route.Length > 355 && cache.Statistics.Builds == 0 && archive.ResourceReads == 0,
                    "账号启动后未直接使用预生成地图。");
            }
            CheckRoute(first);
            reports.Clear();
            Publish();
            Check(reports.All(r => !r.StartsWith("published", StringComparison.Ordinal)), "重复准备不应重建有效地图。");
            NavigationMeshCache.WriteAtomically(Path.Combine(directory, NavigationMeshCache.ImageName), [1, 2, 3]);
            Publish();
            CheckRoute(first);
            var fallback = Path.Combine(folder, "navigation-mesh", Path.GetRelativePath(root, directory));
            Directory.CreateDirectory(fallback);
            File.WriteAllBytes(Path.Combine(fallback, "ready.bin"), [1]);
            using var second = NavigationMeshCache.ForRuntime(secondary, folder, shared, usePreparedMap: true);
            Check(directory == second.PreparedDirectory(archive, 34), "独立安装目录覆盖了统一地图。");
            CheckRoute(second);

            var store = new JsonManagerSettingsStore(primary.Settings);
            Check(!store.Load().UsePreparedNavigationMap, "默认应按需生成地图。");
            store.Save(store.Load() with { UsePreparedNavigationMap = false });
            using var legacy = NavigationMeshCache.ForRuntime(primary, folder, shared, store.ReadPublished().UsePreparedNavigationMap);
            Check(!legacy.PreparedOnly && !legacy.IsPrepared(archive, 34), "关闭后应忽略共享地图和损坏的安装目录副本。");
            var route = ClientGroundNavigation.Plan(archive, start, new(-379, -30, 7), default, cache: legacy);
            Check(route.Length > 355 && legacy.Statistics.Builds > 0, "关闭后应按需构建网格并完成寻路。");
        });
    }

    internal static void PreparedRoutes()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 390, 0, 63, 7)], (folder, _) =>
        {
            var shared = Path.Combine(folder, "shared");
            var package = new WowDataPaths(Path.Combine(folder, "profile"));
            NavigationMeshCache Runtime() => NavigationMeshCache.ForRuntime(package, folder, shared, usePreparedMap: true);
            using var archive = (BundledNavigationArchive)BundledNavigationArchive.Open(folder);
            var root = Path.Combine(shared, "complete", NavigationMeshCache.Identity(archive));
            var position = new RoutePosition(34, new(-10, -30, 7), DateTimeOffset.UnixEpoch);
            var goal = new HuntRoutePoint(-379, -30, 7);
            CoordinateRoute Plan(NavigationMeshCache cache, bool fine = false) =>
                ClientGroundNavigation.Plan(archive, position, goal, default, cache: cache, detailed: fine);
            void Prepare() => ClientGroundNavigation.Prebuild(folder, new(root, requireStorage: true), 34, null,
                default, parallelism: 2, complete: true);

            using var cold = Runtime();
            Reject(() => Plan(cold));
            Check(!Directory.Exists(root), "运行时遇到未预制的地图，不应创建网格。");
            Prepare();
            NavigationMeshCache.Verify(folder, root, 34, _ => { }, default);
            var settings = new AccountAutomationSettings
            {
                AutoHuntEnabled = true, SmoothNavigation = false, Mode = HuntMode.Free,
                FreeHunt = new() { Start = new(34, position.Point) }
            };
            ClientGroundNavigation.WarmHuntStart(() => folder, settings, cold, new InMemoryAppLogger(), default);
            Check(cold.Statistics is { DiskHits: > 0, Decodes: 0, Builds: 0 }, "共享预热不应构建网格或分配私有解码缓存。");
            var regular = Plan(cold);
            var fine = Plan(cold, true);
            var initial = cold.Statistics;
            Check(regular.Length > 355 && fine.Length > 355 && initial.Builds == 0 && initial.DiskHits > 0,
                "未使用预制区块进行跨区寻路。");
            for (var i = 0; i < 15; i++)
                Check(Plan(cold, i % 2 == 1).Length > 355, "重复查询未能抵达。");
            var probe = new WowMapGeometry(archive, 34, cold);
            Check(cold.Statistics.Decodes == initial.Decodes && cold.Statistics.MemoryHits > initial.MemoryHits &&
                probe.Read(-320, -31, -40, -29, default).VertexCount > 0 &&
                archive.ResourceReads == 0, "已准备的路径或地面探照仍在读取原始地形。");
            using var second = Runtime();
            Check(second.IsPrepared(archive, 34), "跨进程索引不可读。");
            var surface = Directory.EnumerateFiles(Path.Combine(cold.PreparedDirectory(archive, 34), "surface"), "*.bin")
                .OrderByDescending(file => new FileInfo(file).Length).First();
            File.WriteAllBytes(surface, [0, 0, 0]);
            var image = Path.Combine(cold.PreparedDirectory(archive, 34), NavigationMeshCache.ImageName);
            var corrupt = File.ReadAllBytes(image);
            corrupt[^1] ^= 1;
            NavigationMeshCache.WriteAtomically(image, corrupt);
            Reject(() => NavigationMeshCache.Verify(folder, root, 34, _ => { }, default));
            Prepare();
            var ordinary = Directory.EnumerateDirectories(Path.Combine(root, "recast-2026.3.1-v1"), "zip-*")
                .Single(dir => !dir.EndsWith(ClientGroundNavigation.DetailedCacheSuffix, StringComparison.Ordinal));
            foreach (var file in Directory.GetFiles(ordinary, "*.bin", SearchOption.AllDirectories)) File.Delete(file);
            using (var restart = Runtime()) Check(Plan(restart).Length > 355, "共享地图不能依赖中间构建文件。");
            File.Delete(image);
            using var empty = Runtime();
            Reject(() => Plan(empty));
            Check(empty.Statistics.Builds == 0 && !Directory.EnumerateFiles(ordinary, "*.bin", SearchOption.AllDirectories).Any(),
                "运行时重建了缺失的导航区块。");
            Prepare();
            using (var repaired = Runtime()) Check(Plan(repaired).Length > 355, "离线重新预制未修复缺块。");
            var ready = Path.Combine(cold.PreparedDirectory(archive, 34), "ready.bin");
            File.WriteAllBytes(ready, [1, 2, 3]);
            using var invalid = Runtime();
            Reject(() => Plan(invalid));
        });

        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("预制包缺失或损坏时不能临时建图。");
        }
    }

    private static DtNavMeshCreateParams MakeTile() => new()
    {
        tileX = 3, tileZ = 9, vertCount = 3, polyCount = 1, nvp = 3,
        verts = [0, 0, 0, 0, 0, 4, 4, 0, 0],
        polys = [0, 1, 2, 0xffff, 0xffff, 0xffff], polyFlags = [1], polyAreas = [1],
        detailMeshes = [0, 3, 0, 1], detailVerts = [0, 0, 0, 0, 0, 2, 2, 0, 0],
        detailVertsCount = 3, detailTris = [0, 1, 2, 0], detailTriCount = 1,
        cs = .5f, ch = .2f, walkableHeight = 2f, walkableRadius = 1.1f, walkableClimb = .6f,
        bmin = new(0, 0, 0), bmax = new(2, 1, 2), buildBvTree = true
    };

    private static DtNavMeshCreateParams UnexpectedBuild() => throw new InvalidOperationException("Expected a cache hit.");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("wow-navigation-cache-");
        public string Path => _folder.FullName;
        public void Dispose() => _folder.Delete(recursive: true);
    }
}
