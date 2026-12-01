using System.Collections.Concurrent;
using System.Text.Json;
using Wow.Core.Accounts;
using Wow.Core.Radar;
using Wow.Infrastructure.Config;

namespace Wow.Infrastructure.Paths;

internal sealed class JsonNavigationRadarStore(string directory, int clientBuild) : INavigationRadarStore
{
    private const decimal WorldLimit = (decimal)WowMapGeometry.WorldOrigin;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConcurrentDictionary<uint, CachedMap> _cache = new();

    public NavigationRadarMap Load(uint mapId)
    {
        var path = MapPath(mapId);
        if (!AtomicJsonFile.Exists(path)) return new(mapId, clientBuild, [], []);
        var info = new FileInfo(path);
        var stamp = (info.LastWriteTimeUtc, info.Length);
        if (_cache.TryGetValue(mapId, out var cached) && cached.Stamp == stamp) return cached.Map;
        using var file = AtomicJsonFile.OpenRead(path);
        try
        {
            var map = JsonSerializer.Deserialize<NavigationRadarMap>(file, Json);
            if (map is null || map.MapId != mapId || map.ClientBuild != clientBuild)
                throw new InvalidDataException("雷达地图与当前客户端或地图编号不一致。");
            Validate(map);
            _cache[mapId] = new(stamp, map);
            return map;
        }
        catch (JsonException error) { throw new InvalidDataException("雷达地图文件格式无效。", error); }
    }

    public async Task<NavigationRadarMap> SaveAsync(NavigationRadarMap map, CancellationToken token)
    {
        Validate(map);
        if (map.ClientBuild != clientBuild) throw new InvalidOperationException("雷达地图客户端构建不一致。");
        Directory.CreateDirectory(directory);
        var path = MapPath(map.MapId);
        await using var gate = await AtomicJsonFile.AcquireWriteLockAsync(path, token).ConfigureAwait(false);
        _cache.TryRemove(map.MapId, out _);
        var current = Load(map.MapId);
        if (current.Revision != map.Revision)
            throw new InvalidOperationException("这张雷达地图已在别处修改，请重新打开后再保存。");
        var saved = map with { Revision = Guid.NewGuid() };
        await AtomicJsonFile.WriteAsync(path, saved, Json, token).ConfigureAwait(false);
        _cache.TryRemove(map.MapId, out _);
        return saved;
    }

    private string MapPath(uint mapId) => Path.Combine(directory, FormattableString.Invariant($"{clientBuild}-{mapId}.json"));

    internal static void Validate(NavigationRadarMap map)
    {
        if (map.Walls is null || map.Doors is null ||
            map.Walls.Any(w => !Valid(w.Start) || !Valid(w.End) || (w.Start.X, w.Start.Y) == (w.End.X, w.End.Y)) ||
            map.Doors.Any(d => !Valid(d.Outside) || !Valid(d.Inside) || (d.Outside.X, d.Outside.Y) == (d.Inside.X, d.Inside.Y)))
            throw new InvalidDataException("雷达地图包含无效的线段或门口。");
    }

    private static bool Valid(HuntRoutePoint point) =>
        point.X is > -WorldLimit and < WorldLimit && point.Y is > -WorldLimit and < WorldLimit && point.Z is > -20_000 and < 20_000;

    private sealed record CachedMap((DateTime Date, long Length) Stamp, NavigationRadarMap Map);
}
