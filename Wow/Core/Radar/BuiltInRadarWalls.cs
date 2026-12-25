using System.Text.Json;
using Wow.Core.Accounts;

namespace Wow.Core.Radar;

internal static class BuiltInRadarWalls
{
    private sealed record Sheet(int ClientBuild, uint MapId, RadarWall[] Walls, RadarDoor[]? Doors);
    private static readonly Dictionary<(int, uint), Sheet> Sheets = Read();

    private static Dictionary<(int, uint), Sheet> Read()
    {
        using var stream = typeof(BuiltInRadarWalls).Assembly.GetManifestResourceStream("Wow.BuiltInWalls.json")
            ?? throw new InvalidDataException("缺少内置绕障墙资源。");
        var sheets = JsonSerializer.Deserialize<Sheet[]>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return sheets.GroupBy(s => (s.ClientBuild, s.MapId)).ToDictionary(g => g.Key, g =>
            new Sheet(g.Key.ClientBuild, g.Key.MapId,
                g.SelectMany(s => s.Walls).DistinctBy(Key).ToArray(),
                g.SelectMany(s => s.Doors ?? []).DistinctBy(Key).ToArray()));
    }

    private static RadarWall Key(RadarWall wall)
    {
        var a = wall.Start with { RecordedAt = null };
        var b = wall.End with { RecordedAt = null };
        return (a.X, a.Y, a.Z).CompareTo((b.X, b.Y, b.Z)) <= 0 ? new(a, b) : new(b, a);
    }

    private static RadarDoor Key(RadarDoor door)
    {
        var a = door.Outside with { RecordedAt = null };
        var b = door.Inside with { RecordedAt = null };
        return door.Bidirectional && (a.X, a.Y, a.Z).CompareTo((b.X, b.Y, b.Z)) > 0
            ? new(b, a) : new(a, b, door.Bidirectional);
    }

    private static Sheet? Find(NavigationRadarMap map) => Sheets.GetValueOrDefault((map.ClientBuild, map.MapId));
    internal static RadarWall[] For(NavigationRadarMap map) => Find(map)?.Walls ?? [];

    internal static NavigationRadarMap Merge(NavigationRadarMap map, bool includeLocal)
    {
        var sheet = Find(map);
        if (sheet is null) return includeLocal || map.Walls.Length == 0 ? map : map with { Walls = [] };
        // The hand-drawn wall switch does not disable door links.
        return map with
        {
            Walls = Combine(sheet.Walls, map.RemovedBuiltInWalls, includeLocal ? map.Walls : [], Key),
            Doors = Combine(sheet.Doors ?? [], map.RemovedBuiltInDoors, map.Doors, Key)
        };
    }

    private static T[] Combine<T>(T[] seeds, T[]? removed, T[] local, Func<T, T> key)
    {
        if (seeds.Length == 0) return local;
        if (removed is { Length: > 0 }) seeds = seeds.ExceptBy(removed.Select(key), key).ToArray();
        return local.Length == 0 ? seeds : seeds.UnionBy(local, key).ToArray();
    }

    private static T[]? Removed<T>(T[] seeds, T[] present, Func<T, T> key)
    {
        var deleted = seeds.ExceptBy(present.Select(key), key).ToArray();
        return deleted.Length == 0 ? null : deleted;
    }

    // The editor works on the combined map. Store only the local changes, including gaps in a seed.
    internal static NavigationRadarMap Edited(NavigationRadarMap map)
    {
        if (Find(map) is not { } sheet) return map;
        return map with
        {
            RemovedBuiltInWalls = Removed(sheet.Walls, map.Walls, Key),
            RemovedBuiltInDoors = Removed(sheet.Doors ?? [], map.Doors, Key)
        };
    }

    internal static NavigationRadarMap LocalOnly(NavigationRadarMap map)
    {
        var sheet = Find(map);
        return Edited(map) with
        {
            Walls = map.Walls.ExceptBy((sheet?.Walls ?? []).Select(Key), Key).ToArray(),
            Doors = map.Doors.ExceptBy((sheet?.Doors ?? []).Select(Key), Key).ToArray()
        };
    }

    internal static ObstacleSettings Settings(ObstacleSettings settings) =>
        settings.Enabled ? settings : settings with { Enabled = true, Segments = [] };
}
