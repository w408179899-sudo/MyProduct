using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Wow.Infrastructure.Paths;

internal sealed record CombatProfileBattle(DateTimeOffset EndedAt, long EntryId, string Outcome, long DurationMs, byte[]? Timeline);

internal sealed partial class CombatLearningStore
{
    private T Inspect<T>(Func<SqliteConnection, T> read, T absent, T onError)
    {
        try
        {
            var file = Path.Combine(_directory, "combat-learning.db");
            if (!File.Exists(file)) return absent;
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            return HasProfiles(db) ? read(db) : absent;
        }
        catch (Exception error)
        {
            Log("combat.learning.profile_read_failed", new() { ["errorType"] = error.GetType().Name }, warning: true);
            return onError;
        }
    }

    internal (long Revision, byte[]? State) Restore(string key)
    {
        if (!ValidKey(key)) return default;
        return Inspect<(long, byte[]?)>(db =>
        {
            var row = ReadProfile(db, null, key);
            if (row is null) return default;
            _restored[key] = row.Revision;
            return (row.Revision, row.Current?.State);
        }, default, default);
    }

    internal bool Frozen(string key) => Control(key).Frozen;

    internal (long Revision,bool Frozen) Control(string key) => !ValidKey(key) ? (0L,true) : Inspect(db =>
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Revision,Frozen FROM CombatProfiles WHERE Scope=$scope";
        cmd.Parameters.AddWithValue("$scope", key);
        using var row=cmd.ExecuteReader();
        return row.Read() ? (row.GetInt64(0),row.GetBoolean(1)) : (0L,false);
    }, absent: (0L,false), onError: (0L,true));

    internal IReadOnlyList<CombatProfileStatus> Profiles(Guid account)
    {
        if (account == Guid.Empty) return [];
        return Inspect<IReadOnlyList<CombatProfileStatus>>(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT p.*, (SELECT t.Data FROM CombatTimeline t WHERE t.Scope=p.Scope AND t.EndedAt >= $cutoff
                    AND t.Data IS NOT NULL ORDER BY t.EndedAt DESC,t.rowid DESC LIMIT 1) AS LatestTimeline
                FROM CombatProfiles p WHERE p.Scope GLOB $prefix AND (p.State IS NOT NULL OR p.Battles>0 OR p.Frozen)
                ORDER BY p.UpdatedAt DESC, p.Scope
                """;
            cmd.Parameters.AddWithValue("$prefix", AccountPrefix(account) + "*");
            cmd.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds());
            using var rows = cmd.ExecuteReader();
            var result = new List<CombatProfileStatus>();
            while (rows.Read())
            {
                var p = ReadRow(rows);
                result.Add(new(p.Key, p.ClassId, p.Revision, p.Frozen, DateTimeOffset.FromUnixTimeMilliseconds(p.UpdatedAt),
                    p.Battles, p.Kills, p.Current?.State)
                    { Version = p.Version, LatestTimeline = Blob(rows, "LatestTimeline", MaxTimeline) });
            }
            return result;
        }, [], []);
    }

    internal IReadOnlyList<CombatProfileBattle> Recent(string key)
    {
        if (!ValidKey(key)) return [];
        return Inspect<IReadOnlyList<CombatProfileBattle>>(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT b.EndedAt,b.EntryId,b.Outcome,b.DurationMs,t.Data
                FROM CombatTimeline t JOIN Battles b ON t.BattleId=b.BattleId
                WHERE t.Scope=$scope AND t.EndedAt>=$cutoff ORDER BY t.EndedAt DESC,t.rowid DESC LIMIT 12
                """;
            cmd.Parameters.AddWithValue("$scope", key);
            cmd.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds());
            using var rows = cmd.ExecuteReader();
            var result = new List<CombatProfileBattle>();
            while (rows.Read())
                result.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(rows.GetInt64(0)), rows.GetInt64(1),
                    rows.GetString(2), rows.GetInt64(3), Blob(rows, "Data", MaxTimeline)));
            return result;
        }, [], []);
    }

    // Explicit allowlist: never export the partition key, raw timeline or model payload.
    internal string? Export(string key)
    {
        if (!ValidKey(key)) return null;
        return Inspect<string?>(db =>
        {
            var row = ReadProfile(db, null, key);
            if (row is null) return null;
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT b.DurationMs,b.Contested,b.Outcome='kill' AS Killed,b.Outcome='death' AS Died
                FROM CombatTimeline t JOIN Battles b ON t.BattleId=b.BattleId
                WHERE t.Scope=$scope AND t.EndedAt>=$cutoff ORDER BY t.EndedAt DESC,t.rowid DESC LIMIT 50
                """;
            cmd.Parameters.AddWithValue("$scope", key);
            cmd.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds());
            using var entries = cmd.ExecuteReader();
            var recent = new List<object>();
            while (entries.Read())
                recent.Add(new { durationMs = entries.GetInt64(0), excluded = entries.GetBoolean(1),
                    killed = entries.GetBoolean(2), died = entries.GetBoolean(3) });
            return JsonSerializer.Serialize(new
            {
                row.ClassId, row.Version, row.Revision, row.Frozen, row.Battles, row.Kills,
                stateBytes = row.Current?.State.Length ?? 0, hasBackup = row.Previous is not null, recent
            }, new JsonSerializerOptions { WriteIndented = true });
        }, null, null);
    }

    internal bool SetFrozen(string key, bool frozen, long? expectedRevision = null) =>
        Change(key, frozen ? "freeze" : "resume", row => row with { Frozen = frozen }, expectedRevision);

    internal bool Reset(string key, long? expectedRevision = null) => Change(key, "reset", row =>
        row with { Current = null, Previous = null, Battles = 0, Kills = 0, Frozen = false }, expectedRevision);

    internal bool Rollback(string key) => Change(key, "rollback", row => row.Previous is null ? null :
        row with { Current = row.Previous, Previous = null, Frozen = true });

    internal bool Rollback(string key, Func<byte[], byte[]> rollback, long? expectedRevision = null) => Change(key, "rollback", row =>
    {
        if (row.Current is not { } current || rollback(current.State) is not { Length: > 0 and <= MaxState } state)
            return null;
        return row with { Current = current with { State = state }, Previous = null, Frozen = true };
    }, expectedRevision);

    private bool Change(string key, string action, Func<ProfileRow, ProfileRow?> transform, long? expectedRevision = null)
    {
        if (!ValidKey(key) || !File.Exists(Path.Combine(_directory, "combat-learning.db"))) return false;
        try
        {
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            if (ReadProfile(db, tx, key) is not { } stored ||
                expectedRevision.HasValue && expectedRevision != stored.Revision || transform(stored) is not { } next) return false;
            if (action == "reset")
            {
                using var delete = db.CreateCommand();
                delete.Transaction = tx;
                delete.CommandText = """
                    DELETE FROM Battles WHERE BattleId IN (SELECT BattleId FROM CombatTimeline WHERE Scope=$scope);
                    DELETE FROM CombatTimeline WHERE Scope=$scope;
                    DELETE FROM HuntFrames WHERE Scope=$scope;
                    DELETE FROM RogueHistory WHERE Scope=$history;
                    """;
                delete.Parameters.AddWithValue("$scope", key);
                delete.Parameters.AddWithValue("$history", (object?)stored.HistoryKey ?? DBNull.Value);
                delete.ExecuteNonQuery();
            }
            // Keep a monotonic revision even for a reset tombstone, so a delayed worker cannot resurrect it.
            var revision = checked(stored.Revision + 1);
            Put(db, tx, next with { Revision = revision, Writer = "",
                Current = next.Current is null ? null : next.Current with { Revision = revision } });
            tx.Commit();
            Log("combat.learning.admin", new() { ["action"] = action, ["revision"] = revision });
            return true;
        }
        catch (Exception error)
        {
            Log("combat.learning.admin_failed", new() { ["action"] = action, ["errorType"] = error.GetType().Name },
                warning: true);
            return false;
        }
    }
}
