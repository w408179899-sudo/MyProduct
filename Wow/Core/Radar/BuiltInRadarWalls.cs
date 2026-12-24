using System.Text.Json;
using Wow.Core.Accounts;

namespace Wow.Core.Radar;

internal static class BuiltInRadarWalls
{
    private sealed record Sheet(int ClientBuild, uint MapId, RadarWall[] Walls);
    private static readonly Dictionary<(int, uint), RadarWall[]> Sheets = Read();

    private static Dictionary<(int, uint), RadarWall[]> Read()
    {
        using var stream = typeof(BuiltInRadarWalls).Assembly.GetManifestResourceStream("Wow.BuiltInWalls.json")
            ?? throw new InvalidDataException("缺少内置绕障墙资源。");
        var sheets = JsonSerializer.Deserialize<Sheet[]>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return sheets.GroupBy(s => (s.ClientBuild, s.MapId))
            .ToDictionary(g => g.Key, g => g.SelectMany(s => s.Walls).DistinctBy(Key).ToArray());
    }

    private static RadarWall Key(RadarWall wall)
    {
        var a = wall.Start with { RecordedAt = null };
        var b = wall.End with { RecordedAt = null };
        return (a.X, a.Y, a.Z).CompareTo((b.X, b.Y, b.Z)) <= 0 ? new(a, b) : new(b, a);
    }

    internal static RadarWall[] For(NavigationRadarMap map) =>
        Sheets.GetValueOrDefault((map.ClientBuild, map.MapId)) ?? [];

    internal static NavigationRadarMap Merge(NavigationRadarMap map, bool includeLocal)
    {
        var seeds = For(map);
        if (seeds.Length == 0) return includeLocal || map.Walls.Length == 0 ? map : map with { Walls = [] };
        var removed = (map.RemovedBuiltInWalls ?? []).Select(Key).ToHashSet();
        var walls = seeds.Where(w => !removed.Contains(Key(w)));
        if (includeLocal) walls = walls.Concat(map.Walls);
        return map with { Walls = walls.DistinctBy(Key).ToArray() };
    }

    // The editor works on the combined map. Store only the local changes, including gaps in a seed.
    internal static NavigationRadarMap Edited(NavigationRadarMap map)
    {
        var seeds = For(map);
        if (seeds.Length == 0) return map;
        var present = map.Walls.Select(Key).ToHashSet();
        var removed = seeds.Where(w => !present.Contains(Key(w))).ToArray();
        return map with { RemovedBuiltInWalls = removed.Length == 0 ? null : removed };
    }

    internal static NavigationRadarMap LocalOnly(NavigationRadarMap map)
    {
        var keys = For(map).Select(Key).ToHashSet();
        return Edited(map) with { Walls = map.Walls.Where(w => !keys.Contains(Key(w))).DistinctBy(Key).ToArray() };
    }

    internal static ObstacleSettings Settings(ObstacleSettings settings) =>
        settings.Enabled ? settings : settings with { Enabled = true, Segments = [] };
}
