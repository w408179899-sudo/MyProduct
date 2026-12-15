using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal sealed class RadarTaxiDirectory(string npcFile, IAppLogger logger) : ITaxiDirectory
{
    private readonly RadarNpcDatabase _db = new(npcFile, logger);

    private readonly Dictionary<(uint From, uint To), double> _seconds = new();

    public double? FlightSeconds(uint from, uint to) => _seconds.TryGetValue((from, to), out var seconds) ? seconds : null;

    public IReadOnlyList<TaxiStation> Load(uint map, Guid player)
    {
        _seconds.Clear();
        var builtIn = TaxiStation.Catalog.Where(s => s.MapId == map).ToArray();
        if (!File.Exists(_db.FileName) && !File.Exists(npcFile)) return builtIn;
        try
        {
            using var db = _db.Open(1);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT origin,destination,seconds FROM taxi_durations WHERE map=$map;
                SELECT slots FROM taxi_maps WHERE player=$player AND map=$map;
                SELECT s.payload,t.slot,t.label,t.landing FROM sites s
                LEFT JOIN taxi_stations t ON s.map=t.map AND s.entry=t.entry
                WHERE s.map=$map AND instr(json_extract(s.payload, '$.Services'),'Flight') > 0;
                """;
            cmd.Parameters.AddWithValue("$map", map);
            cmd.Parameters.AddWithValue("$player", player.ToString("N"));
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                _seconds[((uint)reader.GetInt64(0), (uint)reader.GetInt64(1))] = reader.GetDouble(2);
            reader.NextResult();
            var visible = reader.Read() ? JsonSerializer.Deserialize<HashSet<int>>(reader.GetString(0)) : null;
            var stations = builtIn.ToDictionary(s => s.EntryId);
            var latest = new Dictionary<uint, DateTimeOffset>();
            reader.NextResult();
            while (reader.Read())
            {
                var npc = JsonSerializer.Deserialize<CampNpc>(reader.GetString(0));
                if (npc is not { IsValid: true } || npc.MapId != map || !npc.Services.HasFlag(CampNpcServices.Flight)) continue;
                var observed = npc.ObservedAt ?? DateTimeOffset.MinValue;
                if (latest.TryGetValue(npc.EntryId, out var previous) && previous >= observed) continue;
                latest[npc.EntryId] = observed;
                var landing = reader.IsDBNull(3) ? npc.Position : JsonSerializer.Deserialize<HuntRoutePoint>(reader.GetString(3));
                if (builtIn.Any(s => s.EntryId == npc.EntryId)) continue;
                var label = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var slot = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                // Unidentified masters are valid departures only. A shared name alone never proves unlock.
                stations[npc.EntryId] = new(npc.EntryId, map, visible?.Contains(slot) == true ? slot : 0,
                    label, "", npc.Position, landing);
            }
            if (visible is not null)
                foreach (var site in builtIn)
                    if (!visible.Contains(site.Slot)) stations[site.EntryId] = site with { Slot = 0 };
            return stations.Values.ToArray();
        }
        catch (Exception e) when (StorageError(e))
        {
            logger.Error("taxi.directory.read_failed", e);
            return builtIn;
        }
    }

    public void Observe(TaxiStation source, Guid player, int[] visible, int slot, string label)
    {
        if (player == Guid.Empty || visible.Length == 0 || visible.Any(i => i <= 0)) return;
        Write(source, cmd =>
        {
            cmd.CommandText = """
                INSERT OR REPLACE INTO taxi_maps(player,map,slots) VALUES($player,$map,$slots);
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

    public void Landed(TaxiStation station, HuntRoutePoint point, uint from, TimeSpan elapsed) => Write(station, cmd =>
    {
        cmd.CommandText = """
            INSERT INTO taxi_stations(map,entry,slot,label,landing) VALUES($map,$entry,$slot,$label,$landing)
            ON CONFLICT(map,entry) DO UPDATE SET landing=excluded.landing;
            """;
        cmd.Parameters.AddWithValue("$slot", station.Slot);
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
