namespace Wow.Infrastructure.Paths;

internal sealed partial class NavigationMeshCache
{
    // Keep construction files private to this invocation. Publish only the three
    // verified files a runtime reader needs, with the coverage marker last.
    internal static void PrepareShared(string directory, string destination, uint? mapId,
        Action<string> report, CancellationToken token, int parallelism)
    {
        using var archive = BundledNavigationArchive.Open(directory);
        using var writer = new NavigationMeshCache(destination, requireStorage: true);
        var identity = Identity(archive);
        var maps = mapId is uint id ? new[] { id } : archive is BundledNavigationArchive bundle
            ? bundle.Coverage.Where(map => map.Included).Select(map => map.Id).Order().ToArray()
            : throw new ArgumentException("从游戏安装目录预生成时，请指定地图 ID。");
        foreach (var map in maps)
        {
            token.ThrowIfCancellationRequested();
            var output = MapFolder(destination, identity, map);
            var ready = Path.Combine(output, "ready.bin");
            using var lease = writer.LockPreparation(ready, token);
            if (File.Exists(ready))
            {
                try
                {
                    Verify(directory, destination, map, report, token);
                    continue;
                }
                catch (Exception error) when (error is InvalidDataException or FileNotFoundException or EndOfStreamException)
                {
                    report($"地图 {map} 需要修复。{error.Message}");
                }
            }
            var stage = Path.Combine(destination, ".build-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                using var cache = new NavigationMeshCache(stage, bundledRoot: destination, memoryTileLimit: 0, requireStorage: true);
                ClientGroundNavigation.Prebuild(directory, cache, map,
                    (id, done, total) => report($"{id}: {done}/{total}"), token, parallelism: parallelism, complete: true);
                Verify(directory, stage, map, report, token, parentRoot: destination);
                token.ThrowIfCancellationRequested();
                var source = MapFolder(stage, identity, map);
                Directory.CreateDirectory(Path.Combine(output, "overview"));
                Move(ImageName);
                Move(Path.Combine("overview", RadarOverview.Packed));
                Move("ready.bin");
                report($"published map={map} built={cache.Statistics.Builds}");
                void Move(string name) => File.Move(Path.Combine(source, name), Path.Combine(output, name), true);
            }
            finally { Directory.Delete(stage, recursive: true); }
        }
    }
}
