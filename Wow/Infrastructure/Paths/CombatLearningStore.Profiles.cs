using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Paths;

internal sealed record CombatProfileStatus(string Key, byte ClassId, long Revision, bool Frozen,
    DateTimeOffset UpdatedAt, long Battles, long Kills, byte[]? State)
{
    internal string Version { get; init; } = "";
    internal byte[]? LatestTimeline { get; init; }
}

internal sealed partial class CombatLearningStore
{
    private const string ProfileSchema = """
        CREATE TABLE IF NOT EXISTS CombatProfiles(
            Scope TEXT PRIMARY KEY, ClassId INTEGER NOT NULL, Version TEXT NOT NULL,
            Revision INTEGER NOT NULL, Writer TEXT NOT NULL, UpdatedAt INTEGER NOT NULL,
            Frozen INTEGER NOT NULL, Battles INTEGER NOT NULL, Kills INTEGER NOT NULL,
            HistoryKey TEXT, State BLOB, Rogue BLOB, Digest BLOB,
            PrevRevision INTEGER, PrevState BLOB, PrevRogue BLOB, PrevDigest BLOB);
        CREATE INDEX IF NOT EXISTS CombatProfilesByHistory ON CombatProfiles(HistoryKey,UpdatedAt);
        CREATE TABLE IF NOT EXISTS CombatTimeline(
            BattleId TEXT PRIMARY KEY, Scope TEXT NOT NULL, EndedAt INTEGER NOT NULL, Data BLOB);
        CREATE INDEX IF NOT EXISTS TimelineByTime ON CombatTimeline(EndedAt);
        CREATE INDEX IF NOT EXISTS TimelineByScope ON CombatTimeline(Scope,EndedAt);
        """;
    private const int MaxState = 4 * 1024 * 1024, MaxTimeline = 512 * 1024, MaxRogue = 512 * 1024;
    private readonly ConcurrentDictionary<string, long> _restored = new();
    private readonly string _writerId = Guid.NewGuid().ToString("N");
    private int _conflicts;

    private sealed record Checkpoint(long Revision, byte[] State, byte[]? Rogue);
    private sealed record ProfileRow(string Key, byte ClassId, string Version, long Revision, string Writer,
        long UpdatedAt, bool Frozen, long Battles, long Kills, string? HistoryKey,
        Checkpoint? Current, Checkpoint? Previous);

    private static string AccountPrefix(Guid account) =>
        Convert.ToHexString(SHA256.HashData(account.ToByteArray()).AsSpan(0, 12));

    internal static string? Profile(Guid account, Guid player, byte classId, string version)
    {
        if (account == Guid.Empty || player == Guid.Empty || classId == 0 ||
            string.IsNullOrWhiteSpace(version) || version.Length > 256) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(account.ToByteArray());
        hash.AppendData(player.ToByteArray());
        hash.AppendData(new[] { classId });
        hash.AppendData(Encoding.UTF8.GetBytes(version));
        return AccountPrefix(account) + Convert.ToHexString(hash.GetHashAndReset().AsSpan(0, 20));
    }

    private static bool ValidKey(string? key) => key is { Length: 64 } && key.All(char.IsAsciiHexDigit);

    private static byte[] Digest(string key, string? history, Checkpoint item)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes(key));
        if (history is not null) hash.AppendData(Encoding.ASCII.GetBytes(history));
        hash.AppendData(BitConverter.GetBytes(item.Revision));
        hash.AppendData(BitConverter.GetBytes(item.State.Length));
        hash.AppendData(item.State);
        if (item.Rogue is not null) hash.AppendData(item.Rogue);
        return hash.GetHashAndReset();
    }

    private static bool HasProfiles(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='CombatProfiles'";
        return cmd.ExecuteScalar() is not null;
    }

    private static byte[]? Blob(SqliteDataReader row, string column, int max)
    {
        var i = row.GetOrdinal(column);
        if (row.IsDBNull(i) || row.GetFieldType(i) != typeof(byte[])) return null;
        var bytes = row.GetBytes(i, 0, null, 0, 0);
        return bytes > 0 && bytes <= max ? row.GetFieldValue<byte[]>(i) : null;
    }

    // Keep long-term JSON statistics compact. Limit expansion before allocating.
    private static byte[]? Pack(Checkpoint? entry)
    {
        if (entry is null) return null;
        var buffer = ArrayPool<byte>.Shared.Rent(4 + BrotliEncoder.GetMaxCompressedLength(entry.State.Length));
        try
        {
            BitConverter.TryWriteBytes(buffer, entry.State.Length);
            if (!BrotliEncoder.TryCompress(entry.State, buffer.AsSpan(4), out var written, quality: 1, window: 18))
                throw new InvalidDataException("Cannot compress combat profile.");
            return buffer[..(written + 4)];
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static Checkpoint? ValidCheckpoint(SqliteDataReader row, string key, string prefix)
    {
        var packed = Blob(row, prefix + "State", BrotliEncoder.GetMaxCompressedLength(MaxState) + 4);
        var digest = Blob(row, prefix + "Digest", 32);
        if (packed is not { Length: > 4 } || digest is null || row[prefix + "Revision"] is not long revision || revision < 1)
            return null;
        var length = BitConverter.ToInt32(packed);
        if (length is <= 0 or > MaxState) return null;
        var state = new byte[length];
        if (!BrotliDecoder.TryDecompress(packed.AsSpan(4), state, out var count) || count != length) return null;
        var checkpoint = new Checkpoint(revision, state, Blob(row, prefix + "Rogue", MaxRogue));
        return Digest(key, row["HistoryKey"] as string, checkpoint).AsSpan().SequenceEqual(digest) ? checkpoint : null;
    }

    private ProfileRow ReadRow(SqliteDataReader row)
    {
        var key = (string)row["Scope"];
        var revision = (long)row["Revision"];
        var current = ValidCheckpoint(row, key, "");
        var previous = ValidCheckpoint(row, key, "Prev");
        if (previous?.Revision >= revision) previous = null;
        if (current is null && (row["State"] is not DBNull || row["Digest"] is not DBNull || previous is not null))
        {
            Log("combat.learning.checkpoint_invalid", new() { ["revision"] = revision,
                ["fallback"] = previous is null ? "baseline" : "previous" }, warning: true);
            current = previous is null ? null : previous with { Revision = revision };
            previous = null;
        }
        return new(key, checked((byte)(long)row["ClassId"]), (string)row["Version"], revision,
            (string)row["Writer"], (long)row["UpdatedAt"], (long)row["Frozen"] != 0,
            (long)row["Battles"], (long)row["Kills"], row["HistoryKey"] as string, current, previous);
    }

    private ProfileRow? ReadProfile(SqliteConnection db, SqliteTransaction? tx, string key)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT * FROM CombatProfiles WHERE Scope=$scope";
        cmd.Parameters.AddWithValue("$scope", key);
        using var row = cmd.ExecuteReader();
        return row.Read() ? ReadRow(row) : null;
    }

    private RogueLearningModel? LoadRogue(SqliteConnection db, string history)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM CombatProfiles WHERE HistoryKey=$history AND ClassId=4
                ORDER BY UpdatedAt DESC,rowid DESC LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$history", history);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var saved = ReadRow(reader);
        if (saved.Current?.Rogue is { } active)
        {
            var restored = RogueLearningModel.Read(new MemoryStream(active, writable: false));
            if (restored.Samples > 0) return restored;
        }
        // History rows cannot be replayed on top of a restored checkpoint, or after a reset.
        // A profile with no checkpoint yet may still have pre-upgrade observations to import.
        return saved.Revision == 0 || saved.Current is { Rogue: null } ? null : RogueLearningModel.Load();
    }

    private static void Put(SqliteConnection db, SqliteTransaction tx, ProfileRow row)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO CombatProfiles(Scope,ClassId,Version,Revision,Writer,UpdatedAt,
                Frozen,Battles,Kills,HistoryKey,State,Rogue,Digest,PrevRevision,PrevState,PrevRogue,PrevDigest)
            VALUES($key,$class,$version,$revision,$writer,$time,$frozen,$battles,$kills,$history,
                $state,$rogue,$digest,$prevRevision,$prevState,$prevRogue,$prevDigest)
            """;
        void Add(string name, object? value) => cmd.Parameters.AddWithValue("$" + name, value ?? DBNull.Value);
        Add("key", row.Key);
        Add("class", row.ClassId);
        Add("version", row.Version);
        Add("revision", row.Revision);
        Add("writer", row.Writer);
        Add("time", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Add("frozen", row.Frozen);
        Add("battles", row.Battles);
        Add("kills", row.Kills);
        Add("history", row.HistoryKey);
        Add("state", Pack(row.Current));
        Add("rogue", row.Current?.Rogue);
        Add("digest", row.Current is null ? null : Digest(row.Key, row.HistoryKey, row.Current));
        Add("prevRevision", row.Previous?.Revision);
        Add("prevState", Pack(row.Previous));
        Add("prevRogue", row.Previous?.Rogue);
        Add("prevDigest", row.Previous is null ? null : Digest(row.Key, row.HistoryKey, row.Previous));
        cmd.ExecuteNonQuery();
    }

    // The SQLite write transaction covers the unique battle, timeline and both fits.
    // A later writer can take over only from the revision it actually restored. A stale
    // writer cannot catch up by incrementing its own revision after a conflict.
    private enum ProfileSave { Rejected, Recorded, WithHistory }

    private ProfileSave SaveProfile(SqliteConnection db, SqliteTransaction tx, CombatRecord battle, bool trainable)
    {
        if (battle.ProfileKey is not { } key) return ProfileSave.WithHistory;
        if (!ValidKey(key) || battle.ClassId == 0 || battle.ProfileVersion?.Length > 256) return ProfileSave.Rejected;
        var stored = ReadProfile(db, tx, key) ?? new ProfileRow(key, battle.ClassId, battle.ProfileVersion ?? "",
            0, "", 0, false, 0, 0, null, null, null);
        var policy = battle.EvolutionState;
        var history = battle.ClassId == 4 && ValidKey(battle.HistoryKey) ? battle.HistoryKey : null;
        if (stored.ClassId != battle.ClassId || stored.Version != (battle.ProfileVersion ?? "") ||
            (stored.HistoryKey is not null && history is not null && stored.HistoryKey != history) ||
            (policy is null && stored.Writer!=_writerId && battle.ProfileRevision<stored.Revision) ||
            (policy is not null && (policy.Length is 0 or > MaxState || battle.ProfileRevision <= stored.Revision ||
                stored.Frozen || (stored.Writer != _writerId && _restored.GetValueOrDefault(key) != stored.Revision))))
        {
            _conflicts++;
            if (_conflicts == 1 || _conflicts % 50 == 0)
                Log("combat.learning.checkpoint_declined", new() { ["persisted"] = stored.Revision,
                    ["offered"] = battle.ProfileRevision, ["frozen"] = stored.Frozen, ["count"] = _conflicts }, warning: true);
            return ProfileSave.Rejected;
        }
        var next = stored with { Battles = stored.Battles + 1, Kills = stored.Kills + (battle.Outcome == "kill" ? 1 : 0),
            HistoryKey = history ?? stored.HistoryKey };
        if (policy is not null)
        {
            var rogue = stored.Current?.Rogue;
            if (trainable && battle.RogueCheckpoint is { Length: > 0 and <= MaxRogue } checkpoint &&
                RogueLearningModel.Read(new MemoryStream(checkpoint, writable: false)).Samples > 0)
                rogue = checkpoint;
            next = next with { Revision = battle.ProfileRevision, Writer = _writerId,
                Current = new(battle.ProfileRevision, policy, rogue), Previous = stored.Current };
        }
        Put(db, tx, next);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO CombatTimeline(BattleId,Scope,EndedAt,Data) VALUES($id,$scope,$ended,$data)";
        cmd.Parameters.AddWithValue("$id", battle.BattleId.ToString("N"));
        cmd.Parameters.AddWithValue("$scope", key);
        cmd.Parameters.AddWithValue("$ended", battle.EndedAt.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$data", battle.Timeline is { Length: > 0 and <= MaxTimeline } bytes
            ? bytes : DBNull.Value);
        cmd.ExecuteNonQuery();
        return policy is not null ? ProfileSave.WithHistory : ProfileSave.Recorded;
    }
}
