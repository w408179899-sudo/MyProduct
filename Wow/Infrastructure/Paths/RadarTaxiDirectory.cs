using System.Drawing;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal sealed class RadarTaxiDirectory(string npcFile, IAppLogger logger) : ITaxiDirectory
{
    private sealed class Landing
    {
        public required decimal X { get; init; }
        public required decimal Y { get; init; }
        public required decimal Z { get; init; }
    }

    private static readonly TaxiStation[] Seeds = TaxiStationSeeds.All;

    private readonly RadarNpcDatabase _db = new(npcFile, logger);

    private readonly Dictionary<(uint From, uint To), double> _seconds = new();

    public double? FlightSeconds(uint from, uint to) =>
        _seconds.TryGetValue((from, to), out var seconds) ? seconds : TaxiStationSeeds.FlightSeconds(from, to);

    public IReadOnlyList<TaxiStation> Load(uint map, Guid player)
    {
        _seconds.Clear();
        var builtIn = Seeds.Where(s => s.MapId == map).ToArray();
        if (!File.Exists(_db.FileName) && !File.Exists(npcFile)) return builtIn;
        try
        {
            using var db = _db.Open(1);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT origin,destination,seconds FROM taxi_durations WHERE map=$map;
                SELECT slots FROM taxi_maps WHERE player=$player AND map=$map;
                SELECT entry,slot FROM taxi_evidence WHERE player=$player AND map=$map AND slot>0
                    ORDER BY origin=0, observed;
                SELECT entry,slot,label,x,y,width,height FROM taxi_hover WHERE map=$map
                    AND width BETWEEN 8 AND 24 AND height BETWEEN 8 AND 24
                    AND x BETWEEN 0 AND 1280-width AND y BETWEEN 0 AND 720-height;
                SELECT slot,label,x,y,width,height FROM taxi_icons WHERE map=$map
                    AND width BETWEEN 8 AND 24 AND height BETWEEN 8 AND 24
                    AND x BETWEEN 0 AND 1280-width AND y BETWEEN 0 AND 720-height;
                SELECT s.payload FROM sites s
                WHERE s.map=$map AND json_valid(s.payload) AND instr(json_extract(s.payload, '$.Services'),'Flight') > 0;
                SELECT entry,slot,label,landing FROM taxi_stations WHERE map=$map;
                """;
            cmd.Parameters.AddWithValue("$map", map);
            cmd.Parameters.AddWithValue("$player", player.ToString("N"));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (reader.GetDouble(2) is >= 5 and <= 1800)
                    _seconds[((uint)reader.GetInt64(0), (uint)reader.GetInt64(1))] = reader.GetDouble(2);
            reader.NextResult();
            var visible = new HashSet<int>();
            if (reader.Read())
            {
                try { visible = JsonSerializer.Deserialize<HashSet<int>>(reader.GetString(0)) ?? []; }
                catch (JsonException error) { logger.Error("taxi.directory.invalid_slots", error); }
            }
            reader.NextResult();
            var confirmed = new Dictionary<uint, int>();
            while (reader.Read()) confirmed[(uint)reader.GetInt64(0)] = reader.GetInt32(1);
            reader.NextResult();
            var hints = new Dictionary<uint, (int Slot, string Name, Rectangle Bounds)>();
            while (reader.Read())
                hints[(uint)reader.GetInt64(0)] = (reader.GetInt32(1), reader.GetString(2),
                    new(reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6)));
            reader.NextResult();
            var icons = TaxiStationSeeds.Icons(map).ToDictionary(i => (i.Slot, i.Label), i => i.Bounds);
            while (reader.Read())
                icons[(reader.GetInt32(0), reader.GetString(1))] =
                    new(reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5));
            var stations = builtIn.ToDictionary(s => s.EntryId);
            reader.NextResult();
            var latest = new Dictionary<uint, DateTimeOffset>();
            while (reader.Read())
            {
                CampNpc? npc;
                try { npc = JsonSerializer.Deserialize<CampNpc>(reader.GetString(0)); }
                catch (JsonException error) { logger.Error("taxi.directory.invalid_site", error); continue; }
                if (npc is not { IsValid: true } || npc.MapId != map || !npc.Services.HasFlag(CampNpcServices.Flight)) continue;
                var observed = npc.ObservedAt ?? DateTimeOffset.MinValue;
                if (latest.TryGetValue(npc.EntryId, out var previous) && previous >= observed) continue;
                latest[npc.EntryId] = observed;
                stations[npc.EntryId] = stations.TryGetValue(npc.EntryId, out var seed)
                    ? seed with { Master = npc.Position, Landing = seed.Landing == seed.Master ? npc.Position : seed.Landing }
                    : new(npc.EntryId, map, 0, "", "", npc.Position, npc.Position);
            }
            // A purchased destination can be learned before the local radar ever sees its master.
            reader.NextResult();
            while (reader.Read())
            {
                var entry = (uint)reader.GetInt64(0);
                if (!stations.TryGetValue(entry, out var station)) continue;
                var slot = reader.GetInt32(1);
                var label = reader.GetString(2);
                if (slot > 0 && !string.IsNullOrWhiteSpace(label))
                    station = station with
                    {
                        ChineseName = station.MatchesName(label) ? station.ChineseName : label,
                        HintSlot = slot,
                        HoverHint = slot == station.HintSlot && station.MatchesName(label) ? station.HoverHint : default
                    };
                if (!reader.IsDBNull(3))
                {
                    try
                    {
                        var point = JsonSerializer.Deserialize<Landing>(reader.GetString(3));
                        if (point is { X: > -20000 and < 20000, Y: > -20000 and < 20000, Z: > -20000 and < 20000 }
                            and not { X: 0, Y: 0, Z: 0 })
                            station = station with { Landing = new(point.X, point.Y, point.Z) };
                    }
                    catch (JsonException error) { logger.Error("taxi.directory.invalid_landing", error); }
                }
                stations[entry] = station;
            }
            foreach (var site in stations.Values.ToArray())
            {
                var verified = confirmed.TryGetValue(site.EntryId, out var slot);
                // An unbound icon cannot create a station or give a character access to one.
                var searchSlot = verified ? slot : site.HintSlot;
                var hint = searchSlot == site.HintSlot ? site.HoverHint : default;
                foreach (var (key, bounds) in icons)
                    if (key.Item1 == searchSlot && site.MatchesName(key.Item2)) hint = bounds;
                if (hints.TryGetValue(site.EntryId, out var local) && site.MatchesName(local.Name) && local.Slot == searchSlot)
                    hint = local.Bounds;
                stations[site.EntryId] = site with
                {
                    Slot = verified ? slot : visible.Contains(site.HintSlot) ? site.HintSlot : 0,
                    Verified = verified, HoverHint = hint
                };
            }
            return stations.Values.ToArray();
        }
        catch (Exception e) when (StorageError(e))
        {
            logger.Error("taxi.directory.read_failed", e);
            return builtIn;
        }
    }

    private int _lastSurveySlot;

    public IReadOnlyList<TaxiIcon> MissingIcons(uint map, IReadOnlyList<TaxiIcon> visible)
    {
        var known = Seeds.Where(s => s.MapId == map && !s.HoverHint.IsEmpty)
            .Select(s => new TaxiIcon(s.HintSlot, s.HoverHint)).ToHashSet();
        foreach (var icon in TaxiStationSeeds.Icons(map)) known.Add(new(icon.Slot, icon.Bounds));
        if (visible.All(known.Contains)) return [];
        try
        {
            using var db = _db.Open(1);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT slot,x,y,width,height FROM taxi_icons WHERE map=$map
                UNION ALL SELECT slot,x,y,width,height FROM taxi_hover WHERE map=$map;
                """;
            cmd.Parameters.AddWithValue("$map", map);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                known.Add(new(reader.GetInt32(0), new(reader.GetInt32(1), reader.GetInt32(2),
                    reader.GetInt32(3), reader.GetInt32(4))));
        }
        catch (Exception e) when (StorageError(e))
        {
            logger.Error("taxi.survey.read_failed", e);
            return [];
        }
        // Rotate past an unavailable tooltip so it cannot starve later slots.
        var missing = visible.Where(i => !known.Contains(i)).OrderBy(i => i.Slot <= _lastSurveySlot)
            .ThenBy(i => i.Slot).Take(2).ToArray();
        if (missing.Length > 0) _lastSurveySlot = missing[^1].Slot;
        return missing;
    }

    public void SaveIcon(TaxiStation source, TaxiIcon icon, string label)
    {
        if (icon.Slot <= 0 || string.IsNullOrWhiteSpace(label) || icon.Bounds.IsEmpty) return;
        Write(source, cmd =>
        {
            cmd.CommandText = """
                INSERT OR REPLACE INTO taxi_icons(map,slot,label,x,y,width,height)
                VALUES($map,$slot,$label,$x,$y,$w,$h);
                """;
            cmd.Parameters.AddWithValue("$slot", icon.Slot);
            cmd.Parameters.AddWithValue("$label", label);
            cmd.Parameters.AddWithValue("$x", icon.Bounds.X);
            cmd.Parameters.AddWithValue("$y", icon.Bounds.Y);
            cmd.Parameters.AddWithValue("$w", icon.Bounds.Width);
            cmd.Parameters.AddWithValue("$h", icon.Bounds.Height);
        });
    }

    public void Observe(TaxiStation source, Guid player, int[] visible, int slot, string label)
    {
        if (player == Guid.Empty || visible.Length == 0 || visible.Any(i => i <= 0)) return;
        Write(source, cmd =>
        {
            cmd.CommandText = """
                INSERT INTO taxi_maps(player,map,slots) VALUES($player,$map,$slots)
                ON CONFLICT(player,map) DO UPDATE SET slots=(
                    SELECT json_group_array(value) FROM (
                        SELECT value FROM json_each(CASE WHEN json_valid(taxi_maps.slots) THEN taxi_maps.slots ELSE '[]' END)
                        WHERE type='integer' AND value>0
                        UNION SELECT value FROM json_each(excluded.slots)
                    )
                );
                """;
            cmd.Parameters.AddWithValue("$player", player.ToString("N"));
            cmd.Parameters.AddWithValue("$slots", JsonSerializer.Serialize(visible));
            if (slot <= 0 || !visible.Contains(slot) || string.IsNullOrWhiteSpace(label)) return;
            cmd.CommandText += """
                INSERT INTO taxi_stations(map,entry,slot,label) VALUES($map,$entry,$slot,$label)
                ON CONFLICT(map,entry) DO UPDATE SET slot=excluded.slot,label=excluded.label;
                """;
            cmd.Parameters.AddWithValue("$slot", slot);
            cmd.Parameters.AddWithValue("$label", label);
        });
    }

    public void Confirm(TaxiStation station, Guid player, int slot, Rectangle bounds, uint origin = 0)
    {
        if (player == Guid.Empty || origin == 0 && (slot <= 0 || string.IsNullOrWhiteSpace(station.ChineseName))) return;
        Write(station, cmd =>
        {
            cmd.Parameters.AddWithValue("$player", player.ToString("N"));
            cmd.Parameters.AddWithValue("$origin", origin);
            if (origin != 0)
            {
                // The planned slot can be zero or obsolete. Reuse the verified button for this player.
                cmd.CommandText = """
                    INSERT OR REPLACE INTO taxi_evidence(player,map,entry,origin,slot,observed)
                    SELECT player,map,entry,$origin,slot,unixepoch() FROM taxi_evidence
                    WHERE player=$player AND map=$map AND entry=$entry AND origin=0;
                    """;
                return;
            }
            cmd.CommandText = """
                INSERT OR REPLACE INTO taxi_evidence(player,map,entry,origin,slot,observed)
                    VALUES($player,$map,$entry,$origin,$slot,unixepoch());
                INSERT INTO taxi_stations(map,entry,slot,label) VALUES($map,$entry,$slot,$label)
                ON CONFLICT(map,entry) DO UPDATE SET slot=excluded.slot,label=excluded.label;
                """;
            cmd.Parameters.AddWithValue("$slot", slot);
            cmd.Parameters.AddWithValue("$label", station.ChineseName);
            if (bounds.IsEmpty) return;
            cmd.CommandText += """
                INSERT OR REPLACE INTO taxi_hover(map,entry,slot,label,x,y,width,height)
                    VALUES($map,$entry,$slot,$label,$x,$y,$w,$h);
                """;
            cmd.Parameters.AddWithValue("$x", bounds.X);
            cmd.Parameters.AddWithValue("$y", bounds.Y);
            cmd.Parameters.AddWithValue("$w", bounds.Width);
            cmd.Parameters.AddWithValue("$h", bounds.Height);
        });
    }

    public void Landed(TaxiStation station, HuntRoutePoint point, uint from, TimeSpan elapsed) => Write(station, cmd =>
    {
        cmd.CommandText = """
            INSERT INTO taxi_stations(map,entry,slot,label,landing) VALUES($map,$entry,$slot,$label,$landing)
            ON CONFLICT(map,entry) DO UPDATE SET landing=excluded.landing;
            """;
        cmd.Parameters.AddWithValue("$slot", station.SearchSlot);
        cmd.Parameters.AddWithValue("$label", station.ChineseName);
        cmd.Parameters.AddWithValue("$landing", JsonSerializer.Serialize(point));
        if (from == 0 || from == station.EntryId || elapsed.TotalSeconds is < 5 or > 1800) return;
        cmd.CommandText += """
            INSERT OR REPLACE INTO taxi_durations(map,origin,destination,seconds) VALUES($map,$from,$entry,$seconds);
            """;
        cmd.Parameters.AddWithValue("$from", from);
        cmd.Parameters.AddWithValue("$seconds", elapsed.TotalSeconds);
    });

    private void Write(TaxiStation site, Action<SqliteCommand> configure)
    {
        try
        {
            using var db = _db.Open(1);
            using var transaction = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = transaction;
            cmd.Parameters.AddWithValue("$map", site.MapId);
            cmd.Parameters.AddWithValue("$entry", site.EntryId);
            configure(cmd);
            cmd.ExecuteNonQuery();
            transaction.Commit();
        }
        catch (Exception e) when (StorageError(e)) { logger.Error("taxi.directory.save_failed", e); }
    }

    private static bool StorageError(Exception e) =>
        e is IOException or SqliteException or UnauthorizedAccessException or JsonException;
}
