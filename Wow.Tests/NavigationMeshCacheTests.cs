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
