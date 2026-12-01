using System.IO.Compression;
using static Wow.Infrastructure.Paths.WowMapBinary;

namespace Wow.Infrastructure.Paths;

internal sealed record NavigationMapCoverage(uint Id, string Name, int TerrainTiles, int GlobalModels, string? Issue = null)
{
    public bool Included => Issue is null;
}

internal sealed record NavigationExportResult(int Resources, IReadOnlyList<NavigationMapCoverage> Maps);

internal static class NavigationDataExporter
{
    public static NavigationExportResult Export(IWowNavigationArchive source, string directory, Action<string>? progress,
        CancellationToken token, IReadOnlyList<WowNavigationMap>? maps = null)
    {
        var target = Path.Combine(Path.GetFullPath(directory), BundledNavigationArchive.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (File.Exists(target)) throw new IOException($"寻路数据包已存在：{target}");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var copied = new HashSet<uint>();
        var modelFiles = new HashSet<(uint Id, bool Building)>();
        var placementFiles = new HashSet<uint>();
        var coverage = new List<NavigationMapCoverage>();
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                BundledNavigationArchive.WriteManifest(zip);
                foreach (var map in maps ?? WowNavigationMaps.All)
                {
                    token.ThrowIfCancellationRequested();
                    NavigationMapCoverage result;
                    try { result = ExportMap(map); }
                    catch (CascResourceException error) when (error.NativeErrorCode is 2 or 3 or 6002)
                    {
                        var reason = error.NativeErrorCode == 6002 ? "资源已加密" : "客户端缺少资源";
                        result = new(map.Id, map.Name, 0, 0, $"{reason}。{error.Message}");
                    }
                    catch (InvalidDataException error) { result = new(map.Id, map.Name, 0, 0, error.Message); }
                    coverage.Add(result);
                    progress?.Invoke(result.Included
                        ? $"地图 {map.Id} {map.Name} 已导出，累计 {copied.Count} 项资源。"
                        : $"地图 {map.Id} {map.Name}：{result.Issue}");
                }
                if (!coverage.Any(map => map.Included))
                    throw new InvalidDataException("客户端没有可导出的寻路地图。");
                BundledNavigationArchive.WriteMaps(zip, coverage);

                NavigationMapCoverage ExportMap(WowNavigationMap map)
                {
                    if (map.WdtId == 0) return new(map.Id, map.Name, 0, 0, "地图表没有 WDT 地面资源。");
                    if (map.ParentMapId >= 0 && !coverage.Any(parent => parent.Id == map.ParentMapId && parent.Included))
                        return new(map.Id, map.Name, 0, 0, $"依赖的父地图 {map.ParentMapId} 未导出。");
                    var wdt = source.Read(map.WdtId);
                    var chunks = ReadChunks(wdt);
                    Copy(map.WdtId, wdt);
                    var global = WowMapGeometry.ReferencedModels(chunks, global: true).ToArray();
                    foreach (var reference in global) CopyModel(reference);
                    var index = WowMapGeometry.ReadIndex(chunks);
                    var terrainTiles = 0;
                    if (!index.IsEmpty)
                    {
                        for (var tile = 0; tile < 64 * 64; tile++)
                        {
                            token.ThrowIfCancellationRequested();
                            var (terrain, placements) = WowMapGeometry.ReadTileIds(index.Span, tile);
                            if (terrain == 0) continue;
                            terrainTiles++;
                            Copy(terrain);
                            if (placements == 0 || placementFiles.Contains(placements)) continue;
                            var objects = source.Read(placements);
                            Copy(placements, objects);
                            foreach (var reference in WowMapGeometry.ReferencedModels(ReadChunks(objects))) CopyModel(reference);
                            placementFiles.Add(placements);
                        }
                    }
                    return terrainTiles == 0 && global.Length == 0 && map.ParentMapId < 0
                        ? new(map.Id, map.Name, 0, 0, "WDT 未引用可用的地形或碰撞模型。")
                        : new(map.Id, map.Name, terrainTiles, global.Length);
                }

                void CopyModel((uint Id, bool Building) reference)
                {
                    token.ThrowIfCancellationRequested();
                    if (modelFiles.Contains(reference)) return;
                    if (reference.Building)
                    {
                        var root = source.Read(reference.Id);
                        Copy(reference.Id, root);
                        foreach (var group in WowCollisionModels.BuildingGroupIds(ReadChunks(root)))
                        {
                            token.ThrowIfCancellationRequested();
                            Copy(group);
                        }
                    }
                    else Copy(reference.Id);
                    modelFiles.Add(reference);
                }

                void Copy(uint id, byte[]? data = null)
                {
                    if (copied.Contains(id)) return;
                    var bytes = data ?? source.Read(id);
                    using (var entry = zip.CreateEntry(BundledNavigationArchive.EntryName(id), CompressionLevel.Fastest).Open())
                        entry.Write(bytes);
                    copied.Add(id);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, target);
            return new(copied.Count, coverage);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
