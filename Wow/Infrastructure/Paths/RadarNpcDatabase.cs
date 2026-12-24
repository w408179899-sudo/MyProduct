using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Paths;

internal sealed class RadarNpcDatabase(string legacyFile, IAppLogger? log = null)
{
    internal string FileName => Path.ChangeExtension(legacyFile, ".db");

    internal SqliteConnection Open(int timeoutSeconds = 3)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FileName))!);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = FileName, Pooling = false, DefaultTimeout = timeoutSeconds
        }.ToString());
        try
        {
            connection.Open();
            using var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TABLE IF NOT EXISTS sites(
                    map INTEGER NOT NULL, guid TEXT NOT NULL, entry INTEGER NOT NULL,
                    x REAL NOT NULL, y REAL NOT NULL, z REAL NOT NULL, payload TEXT NOT NULL,
                    PRIMARY KEY(map, guid));
                CREATE INDEX IF NOT EXISTS by_template ON sites(map, entry, x);
                CREATE TABLE IF NOT EXISTS taxi_durations(
                    map INTEGER NOT NULL, origin INTEGER NOT NULL, destination INTEGER NOT NULL, seconds REAL NOT NULL,
                    PRIMARY KEY(map, origin, destination));
                CREATE TABLE IF NOT EXISTS taxi_maps(
                    player TEXT NOT NULL, map INTEGER NOT NULL, slots TEXT NOT NULL, PRIMARY KEY(player, map));
                CREATE TABLE IF NOT EXISTS taxi_stations(
                    map INTEGER NOT NULL, entry INTEGER NOT NULL, slot INTEGER NOT NULL, label TEXT NOT NULL,
                    landing TEXT, PRIMARY KEY(map, entry));
                CREATE TABLE IF NOT EXISTS taxi_evidence(
                    player TEXT NOT NULL, map INTEGER NOT NULL, entry INTEGER NOT NULL, origin INTEGER NOT NULL,
                    slot INTEGER NOT NULL, observed INTEGER NOT NULL, PRIMARY KEY(player,map,entry,origin));
                CREATE TABLE IF NOT EXISTS taxi_icons(
                    map INTEGER NOT NULL, slot INTEGER NOT NULL, label TEXT NOT NULL,
                    x INTEGER NOT NULL, y INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL,
                    PRIMARY KEY(map,slot,label));
                CREATE TABLE IF NOT EXISTS taxi_hover(
                    map INTEGER NOT NULL, entry INTEGER NOT NULL, slot INTEGER NOT NULL, label TEXT NOT NULL,
                    x INTEGER NOT NULL, y INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL,
                    PRIMARY KEY(map,entry));
                CREATE TABLE IF NOT EXISTS imports(stamp INTEGER PRIMARY KEY);
                CREATE TABLE IF NOT EXISTS observations(block TEXT PRIMARY KEY, observed INTEGER, count INTEGER);
                """;
            setup.ExecuteNonQuery();
            if (File.Exists(legacyFile))
            {
                try { Import(connection); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    log?.Error("radar.npc.import_failed", error);
                }
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void Import(SqliteConnection connection)
    {
        var stamp = File.GetLastWriteTimeUtc(legacyFile);
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT 1 FROM imports WHERE stamp=$stamp";
        check.Parameters.AddWithValue("$stamp", stamp.Ticks);
        if (check.ExecuteScalar() is not null) return;
        var old = new JsonCampNpcStore(legacyFile).Load();
        using var transaction = connection.BeginTransaction();
        Merge(connection, transaction, old, stamp);
        Remember(connection, transaction, old, stamp, null);
        check.Transaction = transaction;
        check.CommandText = "INSERT OR IGNORE INTO imports VALUES($stamp)";
        check.ExecuteNonQuery();
        transaction.Commit();
    }

    internal void ImportBuiltIn()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var mark = connection.CreateCommand();
        mark.Transaction = transaction;
        // Negative versions are reserved for embedded data. Legacy files use UTC ticks.
        mark.CommandText = "INSERT OR IGNORE INTO imports VALUES($stamp)";
        mark.Parameters.AddWithValue("$stamp", BuiltInStamp.Value);
        if (mark.ExecuteNonQuery() == 0) return;
        Merge(connection, transaction, BuiltIn.Value, default, fillMissingOnly: true);
        transaction.Commit();
    }

    private static Stream OpenBuiltIn() =>
        typeof(RadarNpcDatabase).Assembly.GetManifestResourceStream("Wow.CampNpcs.json.gz")
            ?? throw new InvalidDataException("缺少内置 NPC 资料。");

    private static readonly Lazy<long> BuiltInStamp = new(() =>
    {
        using var resource = OpenBuiltIn();
        var hash = System.Security.Cryptography.SHA256.HashData(resource);
        return System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(hash) | long.MinValue;
    });

    private static readonly Lazy<CampNpc[]> BuiltIn = new(() =>
    {
        using var resource = OpenBuiltIn();
        using var gzip = new System.IO.Compression.GZipStream(resource, System.IO.Compression.CompressionMode.Decompress);
        var sites = JsonSerializer.Deserialize<CampNpc[]>(gzip);
        if (sites is not { Length: > 0 }) throw new InvalidDataException("内置 NPC 资料为空。");
        return sites;
    });

    internal static MaintenanceDirectory MaintenanceSites(string? file, IAppLogger? logger, uint map,
        IReadOnlyList<CampNpc> live)
    {
        var seeds = BuiltIn.Value.Where(n => n.MapId == map).ToArray();
        if (file is not null)
        {
            try
            {
                // Read each trip so other accounts' newly saved stations are immediately eligible.
                var saved = new RadarNpcDatabase(file, logger).Load(map);
                // An unchanged import retains its original timestamp. A moved site replaces its seed.
                if (saved.Length > 0)
                    return new(map, live, saved.Except(seeds).ToArray(), seeds.Intersect(saved).ToArray());
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                SqliteException or JsonException or InvalidDataException)
            {
                logger?.Error("hunt.maintenance.directory_failed", error);
            }
        }
        return new(map, live, [], seeds);
    }

    internal CampNpc[] Load(uint map)
    {
        if (!File.Exists(FileName) && !File.Exists(legacyFile)) return [];
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT payload FROM sites WHERE map=$map";
        cmd.Parameters.AddWithValue("$map", (long)map);
        using var reader = cmd.ExecuteReader();
        var results = new List<CampNpc>();
        while (reader.Read()) results.Add(Decode(reader.GetString(0)));
        return results.ToArray();
    }

    internal static string Block(uint map, HuntRoutePoint p) =>
        $"{WowNavigationMaps.DataBuild.Revision}_{map}_{Math.Floor(p.X / 50)}_{Math.Floor(p.Y / 50)}_{Math.Floor(p.Z / 4)}";

    internal bool Observed(string block)
    {
        if (!File.Exists(FileName) && !File.Exists(legacyFile)) return false;
        using var connection = Open(1);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM observations WHERE block=$block";
        cmd.Parameters.AddWithValue("$block", block);
        return cmd.ExecuteScalar() is not null;
    }

    private static void Remember(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<CampNpc> sites, DateTimeOffset time, string? origin)
    {
        var counts = sites.GroupBy(s => Block(s.MapId, s.Position)).ToDictionary(g => g.Key, g => g.Count());
        if (origin is not null && sites.Count > 0) counts.TryAdd(origin, sites.Count);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "INSERT OR IGNORE INTO observations VALUES($block, $observed, $count)";
        foreach (var (block, count) in counts)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$block", block);
            cmd.Parameters.AddWithValue("$observed", time.UtcTicks);
            cmd.Parameters.AddWithValue("$count", count);
            cmd.ExecuteNonQuery();
        }
    }

    internal CampNpcSaveResult Save(IReadOnlyList<CampNpc> sites, DateTimeOffset time, string? origin = null,
        bool recordBlocks = true)
    {
        if (sites.Count == 0) return new(0, 0, 0);
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        List<(CampNpc Site, string Change)>? changes = log is null ? null : new();
        var result = Merge(connection, transaction, sites, time, changes);
        if (recordBlocks) Remember(connection, transaction, sites, time, origin);
        transaction.Commit();
        if (changes is not null)
            foreach (var (site, change) in changes)
                log!.Info("taxi.directory.station_changed", new Dictionary<string, object?>
                {
                    ["mapId"] = site.MapId, ["entryId"] = site.EntryId, ["change"] = change,
                    ["x"] = site.Position.X, ["y"] = site.Position.Y, ["z"] = site.Position.Z,
                    ["observedAt"] = time
                });
        return result;
    }

    private static CampNpc Decode(string json) => JsonSerializer.Deserialize<CampNpc>(json) is { IsValid: true } npc
        ? npc : throw new InvalidDataException("NPC 资料无效。");

    private static CampNpcSaveResult Merge(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<CampNpc> sites, DateTimeOffset time, List<(CampNpc Site, string Change)>? changes = null,
        bool fillMissingOnly = false)
    {
        var current = sites.Select(s => (s.MapId, s.ObjectId)).ToHashSet();
        var added = 0;
        var updated = 0;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        foreach (var site in sites)
        {
            if (!site.IsValid) throw new InvalidDataException("NPC 资料无效。");
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$map", (long)site.MapId);
            cmd.Parameters.AddWithValue("$guid", site.ObjectId.ToString("N"));
            cmd.Parameters.AddWithValue("$entry", (long)site.EntryId);
            cmd.Parameters.AddWithValue("$x", (double)site.Position.X);
            cmd.Parameters.AddWithValue("$y", (double)site.Position.Y);
            cmd.Parameters.AddWithValue("$z", (double)site.Position.Z);
            cmd.CommandText = "SELECT payload FROM sites WHERE map=$map AND guid=$guid";
            var old = cmd.ExecuteScalar() is string json ? Decode(json) : null;
            if (old is null)
            {
                cmd.CommandText = """
                    SELECT payload FROM sites WHERE map=$map AND entry=$entry
                    AND x BETWEEN $x-3 AND $x+3 AND y BETWEEN $y-3 AND $y+3 AND z BETWEEN $z-3 AND $z+3
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var candidate = Decode(reader.GetString(0));
                    if (current.Contains((candidate.MapId, candidate.ObjectId)) ||
                        PathRecordingBuffer.Distance(candidate.Position, site.Position) > 3) continue;
                    if (fillMissingOnly) { old = candidate; break; }
                    if (old is not null) { old = null; break; }
                    old = candidate;
                }
            }
            if (old is not null)
            {
                if (fillMissingOnly) continue;
                if (old.ObservedAt > time || old.ObjectId == site.ObjectId && old.EntryId == site.EntryId &&
                    old.Name == site.Name && old.Services == site.Services &&
                    PathRecordingBuffer.Distance(old.Position, site.Position) <= .35) continue;
                cmd.CommandText = """
                    UPDATE sites SET guid=$guid, entry=$entry, x=$x, y=$y, z=$z, payload=$payload
                    WHERE map=$map AND guid=$old
                    """;
                cmd.Parameters.AddWithValue("$old", old.ObjectId.ToString("N"));
                updated++;
            }
            else
            {
                cmd.CommandText = "INSERT INTO sites VALUES($map,$guid,$entry,$x,$y,$z,$payload)";
                added++;
            }
            // Passive merchant observations do not sample profession titles.
            var services = old?.EntryId == site.EntryId && old.Name == site.Name
                ? site.Services | (old.Services & CampNpcServices.Skinning) : site.Services;
            cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(fillMissingOnly
                ? site : site with { ObservedAt = time, Services = services }));
            cmd.ExecuteNonQuery();
            if (site.Services.HasFlag(CampNpcServices.Flight))
                changes?.Add((site, old is null ? "added" : "updated"));
            if (old?.Services.HasFlag(CampNpcServices.Flight) == true &&
                (old.EntryId != site.EntryId || !site.Services.HasFlag(CampNpcServices.Flight)))
                changes?.Add((old, "removed"));
        }
        return new(sites.Count, added, updated);
    }
}
