using DotRecast.Detour;
using Wow.Core.Paths;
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

        var restarted = new NavigationMeshCache(folder.Path);
        var disk = restarted.Get("map-version-a", 1, 3, 9, UnexpectedBuild, default);
        Check(disk.Source == NavigationTileSource.Disk && disk.Parameters is { tileX: 3, tileZ: 9 } &&
            disk.Parameters.detailVerts.SequenceEqual(MakeTile().detailVerts) &&
            DtNavMeshBuilder.CreateNavMeshData(disk.Parameters) is not null, "The saved tile did not round-trip.");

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
        Check(new NavigationMeshCache(blockedRoot).Get("map-version", 1, 3, 9, MakeTile, default).Parameters is not null,
            "A cache write failure blocked live planning.");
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
