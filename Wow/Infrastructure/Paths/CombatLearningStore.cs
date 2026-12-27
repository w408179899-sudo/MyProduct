using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Paths;

internal sealed partial class CombatLearningStore : ICombatSink, IAsyncDisposable
{
    private readonly Channel<CombatRecord> _queue = Channel.CreateBounded<CombatRecord>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly string _directory;
    private readonly IAppLogger _logger;
    private readonly Task _writer;
    private int _dropped;

    internal CombatLearningStore(string directory, IAppLogger logger)
    {
        _directory = directory;
        _logger = logger;
        _writer = DrainAsync();
        _huntWriter = DrainHuntAsync();
    }

    // Old installs have only bounded replay. The first profiled save commits the current
    // fit including that replay; subsequent starts load it directly and never apply it twice.
    internal (string? Key, RogueLearningModel? Model) Resume(Guid account, Guid player)
    {
        string? key = null;
        try
        {
            var model = RogueLearningModel.Load();
            var initial = model.Samples;
            if (account == Guid.Empty || player == Guid.Empty || initial == 0) return (null, model);
            using var bytes = new MemoryStream();
            bytes.Write(account.ToByteArray());
            bytes.Write(player.ToByteArray());
            model.Save(bytes);
            key = Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
            var file = Path.Combine(_directory, "combat-learning.db");
            if (!File.Exists(file)) return (key, model);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            db.Open();
            if (HasProfiles(db) && LoadRogue(db, key) is { } persisted)
            {
                Log("combat.learning.resumed", new() { ["baseline"] = initial, ["source"] = "checkpoint",
                    ["learned"] = persisted.Samples - initial, ["rejected"] = 0 });
                return (key, persisted);
            }
            using var command = db.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='RogueHistory'";
            if (command.ExecuteScalar() is null) return (key, model);
            command.CommandText = """
                SELECT Steps,DurationMs FROM (
                    SELECT b.Steps,b.DurationMs,b.EndedAt,b.BattleId
                    FROM RogueHistory h JOIN Battles b ON b.BattleId=h.BattleId
                    WHERE h.Scope=$scope AND b.ClassId=4 AND b.Contested=0 AND b.Outcome='kill'
                        AND b.EndedAt BETWEEN $cutoff AND $now AND b.DurationMs BETWEEN 1 AND 600000
                        AND length(CAST(b.Steps AS BLOB)) BETWEEN 2 AND 1048576
                    ORDER BY h.EndedAt DESC,h.BattleId DESC LIMIT 512
                ) ORDER BY EndedAt,BattleId
                """;
            var now = DateTimeOffset.UtcNow;
            command.Parameters.AddWithValue("$scope", key);
            command.Parameters.AddWithValue("$cutoff", now.AddDays(-7).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
            using var rows = command.ExecuteReader();
            int battles = 0, rejected = 0;
            while (rows.Read())
            {
                CombatStep[]? steps;
                try { steps=CombatTrainingValidation.StoredSteps(rows.GetString(0),requireComplete:false); }
                catch (Exception e) when(e is JsonException or InvalidDataException or InvalidOperationException)
                { rejected++; continue; }
                if (steps is not { Length: > 0 and <= 128 } || steps.Any(s => s is null || s.Exclusion is not null))
                {
                    rejected++;
                    continue;
                }
                foreach (var sample in RogueLearningModel.TrainingRows(steps, rows.GetInt64(1)))
                    model.Observe(sample.State, sample.SpellId, sample.RemainingMs);
                battles++;
            }
            Log("combat.learning.resumed", new() { ["baseline"] = initial, ["battles"] = battles,
                ["learned"] = model.Samples - initial, ["rejected"] = rejected }, warning: rejected != 0);
            return (key, model);
        }
        catch (Exception error)
        {
            Log("combat.learning.resume_failed", new() { ["errorType"] = error.GetType().Name }, warning: true);
            // The session will reload the baseline, discarding any partial replay.
            return (key, null);
        }
    }

    public void Enqueue(CombatRecord record)
    {
        if (!_queue.Writer.TryWrite(record)) Interlocked.Increment(ref _dropped);
    }

    public ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _frames.Writer.TryComplete();
        return new ValueTask(Task.WhenAll(_writer, _huntWriter));
    }

    private async Task DrainAsync()
    {
        var batch = new List<CombatRecord>(16);
        SqliteConnection? connection = null;
        var written = 0;
        var failed = 0;
        var expired = 0;
        try
        {
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < 16 && _queue.Reader.TryRead(out var next)) batch.Add(next);
                try
                {
                    (int Written, int Expired) stats;
                    try
                    {
                        connection ??= Open();
                        stats = Save(connection, batch);
                    }
                    catch (SqliteException busy) when (busy.SqliteErrorCode is 5 or 6)
                    {
                        // Workers can open the shared file together. BattleId also makes a retry idempotent.
                        connection?.Dispose();
                        connection = null;
                        await Task.Delay(Random.Shared.Next(40, 160)).ConfigureAwait(false);
                        connection = Open();
                        stats = Save(connection, batch);
                    }
                    written += stats.Written;
                    expired += stats.Expired;
                    if (written == stats.Written && written > 0)
                        Log("combat.learning.store_ready", new() { ["retentionDays"] = 7 });
                }
                catch (Exception error)
                {
                    failed += batch.Count;
                    connection?.Dispose();
                    connection = null;
                    Log("combat.learning.store_failed", new()
                    {
                        ["failed"] = batch.Count, ["errorType"] = error.GetType().Name,
                        ["sqliteCode"] = (error as SqliteException)?.SqliteExtendedErrorCode
                    }, warning: true);
                }
            }
        }
        finally
        {
            connection?.Dispose();
            var dropped = Volatile.Read(ref _dropped);
            Log("combat.learning.store_closed", new()
            {
                ["written"] = written, ["expired"] = expired, ["failed"] = failed, ["dropped"] = dropped,
                ["checkpointConflicts"] = _conflicts
            }, warning: dropped != 0 || failed != 0);
        }
    }

    private void Log(string name, Dictionary<string, object?> fields, bool warning = false)
    {
        try
        {
            if (warning) _logger.Warn(name, fields);
            else _logger.Info(name, fields);
        }
        catch (Exception) { /* A failed log destination must not terminate the hunt. */ }
    }

    private SqliteConnection Open(int timeoutSeconds=1)
    {
        Directory.CreateDirectory(_directory);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, "combat-learning.db"), Pooling = false, DefaultTimeout = timeoutSeconds
        }.ToString());
        try
        {
            connection.Open();
            using var schema = connection.CreateCommand();
            schema.CommandText = """
                PRAGMA busy_timeout=1000;
                PRAGMA journal_mode=WAL;
                PRAGMA cache_size=-512;
                CREATE TABLE IF NOT EXISTS Battles(
                    BattleId TEXT NOT NULL PRIMARY KEY, EndedAt INTEGER NOT NULL, ClassId INTEGER NOT NULL,
                    PlayerLevel INTEGER, EntryId INTEGER NOT NULL, TargetLevel INTEGER, MaxHealth INTEGER NOT NULL,
                    DurationMs INTEGER NOT NULL, Outcome TEXT NOT NULL, Contested INTEGER NOT NULL, Steps TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS BattlesByTime ON Battles(EndedAt);
                CREATE TABLE IF NOT EXISTS RogueHistory(
                    BattleId TEXT NOT NULL PRIMARY KEY, Scope TEXT NOT NULL, EndedAt INTEGER NOT NULL);
                CREATE INDEX IF NOT EXISTS RogueHistoryByScope ON RogueHistory(Scope,EndedAt,BattleId);
                CREATE INDEX IF NOT EXISTS RogueHistoryByTime ON RogueHistory(EndedAt);
                CREATE TABLE IF NOT EXISTS MonsterProfiles(
                    EntryId INTEGER NOT NULL, TargetLevel INTEGER NOT NULL, Samples INTEGER NOT NULL,
                    MinHealth INTEGER NOT NULL, MaxHealth INTEGER NOT NULL, HealthSum INTEGER NOT NULL,
                    LastSeen INTEGER NOT NULL, PRIMARY KEY(EntryId, TargetLevel));
                """;
            schema.ExecuteNonQuery();
            schema.CommandText = ProfileSchema;
            schema.ExecuteNonQuery();
            schema.CommandText = HuntSchema;
            schema.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static string Encode(CombatStep[] steps)
    {
        // An unrepresentable optional diagnostic cannot invalidate the other records in a batch.
        return JsonSerializer.Serialize(steps.Select(step => step.Distance is { } d && !double.IsFinite(d)
            ? step with { Distance = null } : step));
    }

    // Run on the storage worker, before taking the SQLite write lock. Estimates are
    // local replay diagnostics. They are not part of the customer training schema.
    private CombatRecord PrepareTimeline(CombatRecord record)
    {
        if(record.Timeline is not {Length: > MaxTimeline} raw) return record;
        try
        {
            if(raw.Length<=4*1024*1024 &&
               JsonSerializer.Deserialize<BattleTimeline>(raw) is {Format:1, ObservationVersion:2,
                   Sequences.Count:>0,Observations:not null,Effects:not null} timeline &&
               timeline.Sequences.All(s=>s is not null))
            {
                for(int i=0;i<timeline.Sequences.Count;i++)
                    timeline.Sequences[i]=timeline.Sequences[i] with {Estimates=[]};
                var compact=JsonSerializer.SerializeToUtf8Bytes(timeline);
                if(compact.Length<=MaxTimeline)
                {
                    Log("combat.learning.timeline_compacted",new() { ["battleId"]=record.BattleId,
                        ["originalBytes"]=raw.Length, ["bytes"]=compact.Length });
                    return record with {Timeline=compact};
                }
            }
        }
        catch(Exception ex) when(ex is JsonException or NotSupportedException or ArgumentException) { }
        Log("combat.learning.timeline_omitted",new() { ["battleId"]=record.BattleId,
            ["bytes"]=raw.Length,["limit"]=MaxTimeline },warning:true);
        return record with {Timeline=null};
    }

    private (int Written, int Expired) Save(SqliteConnection connection, List<CombatRecord> batch)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
        // Finish JSON encoding outside the shared SQLite write lock.
        var payloads = batch.Select(PrepareTimeline).Select(record => (record, steps: Encode(record.Steps),
            trainable: record is { ClassId: 4, Outcome: "kill", Contested: false, HistoryKey.Length: 64 } &&
                record.Steps is { Length: > 0 and <= 128 } && record.Steps.All(s => s.Exclusion is null) &&
                RogueLearningModel.TrainingRows(record.Steps, record.DurationMs).Any())).ToArray();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Battles WHERE EndedAt < $cutoff";
        command.Parameters.AddWithValue("$cutoff", cutoff);
        var expired = command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM RogueHistory WHERE EndedAt < $cutoff";
        command.ExecuteNonQuery();
        command.CommandText = "DELETE FROM CombatTimeline WHERE EndedAt < $cutoff";
        command.ExecuteNonQuery();
        var written = 0;
        foreach (var (record, steps, trainable) in payloads)
        {
            var endedAt = record.EndedAt.ToUnixTimeMilliseconds();
            if (endedAt < cutoff) continue;
            command.CommandText = """
                INSERT INTO Battles(BattleId,EndedAt,ClassId,PlayerLevel,EntryId,TargetLevel,MaxHealth,
                    DurationMs,Outcome,Contested,Steps)
                VALUES($id,$ended,$class,$player,$entry,$level,$hp,$duration,$outcome,$contested,$steps)
                ON CONFLICT(BattleId) DO NOTHING
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", record.BattleId.ToString("N"));
            command.Parameters.AddWithValue("$ended", endedAt);
            command.Parameters.AddWithValue("$class", record.ClassId);
            command.Parameters.AddWithValue("$player", (object?)record.PlayerLevel ?? DBNull.Value);
            command.Parameters.AddWithValue("$entry", record.EntryId);
            command.Parameters.AddWithValue("$level", (object?)record.TargetLevel ?? DBNull.Value);
            command.Parameters.AddWithValue("$hp", record.MaxHealth);
            command.Parameters.AddWithValue("$duration", record.DurationMs);
            command.Parameters.AddWithValue("$outcome", record.Outcome);
            command.Parameters.AddWithValue("$contested", record.Contested);
            command.Parameters.AddWithValue("$steps", steps);
            if (command.ExecuteNonQuery() == 0) continue;
            var saved=SaveProfile(connection,transaction,record,trainable);
            if(saved==ProfileSave.Rejected)
            {
                // The insert above affected exactly one new row in this transaction.
                // Never expose a declined writer as a legacy, unscoped training source.
                command.CommandText="DELETE FROM Battles WHERE BattleId=$id";
                command.ExecuteNonQuery();
                continue;
            }
            written++;
            if (saved==ProfileSave.WithHistory && trainable)
            {
                command.CommandText = "INSERT INTO RogueHistory(BattleId,Scope,EndedAt) VALUES($id,$scope,$ended)";
                command.Parameters.AddWithValue("$scope", record.HistoryKey!);
                command.ExecuteNonQuery();
            }
            // Only observed maximum health is shared across classes. Keep kill times on individual encounters.
            if (record.Contested || record.Outcome != "kill" || record.EntryId == 0 ||
                record.TargetLevel is not > 0 || record.MaxHealth <= 0) continue;
            command.CommandText = """
                INSERT INTO MonsterProfiles(EntryId,TargetLevel,Samples,MinHealth,MaxHealth,HealthSum,LastSeen)
                VALUES($entry,$level,1,$hp,$hp,$hp,$ended)
                ON CONFLICT(EntryId,TargetLevel) DO UPDATE SET Samples=Samples+1,
                    MinHealth=MIN(MinHealth,$hp), MaxHealth=MAX(MaxHealth,$hp),
                    HealthSum=HealthSum+$hp, LastSeen=MAX(LastSeen,$ended)
                """;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return (written, expired);
    }
}
