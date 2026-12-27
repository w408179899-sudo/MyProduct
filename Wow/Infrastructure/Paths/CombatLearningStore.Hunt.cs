using System.IO.Compression;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Infrastructure.Paths;

internal sealed partial class CombatLearningStore
{
    private const string HuntSchema = """
        CREATE TABLE IF NOT EXISTS HuntFrames(
          Id INTEGER PRIMARY KEY AUTOINCREMENT, Scope TEXT NOT NULL, At INTEGER NOT NULL, Data BLOB NOT NULL);
        CREATE INDEX IF NOT EXISTS HuntFramesTime ON HuntFrames(At);
        CREATE INDEX IF NOT EXISTS HuntFramesScope ON HuntFrames(Scope,Id);
        CREATE TABLE IF NOT EXISTS HuntOrigins(LocalKey TEXT PRIMARY KEY, Alias TEXT NOT NULL UNIQUE);
        """;
    private readonly Channel<(string Scope, string Role, HuntTrainingFrame Frame)> _frames =
        Channel.CreateBounded<(string, string, HuntTrainingFrame)>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly Task _huntWriter;
    private int _lostFrames;
    private int _queueDrops;

    internal void RecordHunt(string scope, HuntTrainingFrame frame, string? roleKey = null)
    {
        if (!ValidKey(scope) || !ValidKey(roleKey ?? scope))
        {
            Interlocked.Increment(ref _lostFrames);
            return;
        }
        if (!_frames.Writer.TryWrite((scope, roleKey ?? scope, frame)))
        {
            Interlocked.Increment(ref _lostFrames);
            Interlocked.Increment(ref _queueDrops);
        }
    }

    private static Guid HuntAlias(SqliteConnection db, SqliteTransaction tx, string key)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO HuntOrigins(LocalKey,Alias) VALUES($key,$new);
            SELECT Alias FROM HuntOrigins WHERE LocalKey=$key;
            """;
        cmd.Parameters.AddWithValue("$key",key);
        cmd.Parameters.AddWithValue("$new",Guid.NewGuid().ToString("N"));
        return Guid.ParseExact((string)cmd.ExecuteScalar()!,"N");
    }

    private async Task DrainHuntAsync()
    {
        SqliteConnection? db = null;
        var batch = new List<(string Scope, string Role, HuntTrainingFrame Frame)>(64);
        var origins = new Dictionary<string,HuntOrigin>();
        var client = typeof(CombatLearningStore).Assembly.GetName().Version?.ToString() ?? "0.0";
        var cleanup = DateTimeOffset.MinValue;
        long written = 0;
        try
        {
            while (await _frames.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                if (batch.Count < 64 && _frames.Reader.Count < 32)
                    await Task.Delay(500).ConfigureAwait(false);
                batch.Clear();
                while (batch.Count < 64 && _frames.Reader.TryRead(out var item)) batch.Add(item);
                var queueDrops = Interlocked.Exchange(ref _queueDrops, 0);
                if (queueDrops > 0)
                    Log("hunt.training.queue_dropped", new() { ["count"] = queueDrops }, warning: true);
                int rejected = 0;
                try
                {
                    db ??= Open(timeoutSeconds:5);
                    foreach (var role in batch.Select(x=>x.Role).Distinct())
                    {
                        if (origins.ContainsKey(role)) continue;
                        using var init = db.BeginTransaction();
                        var origin = new HuntOrigin(HuntAlias(db,init,"installation"),HuntAlias(db,init,role),client)
                        {SequenceSha256=CombatSequenceModel.SeedSha256};
                        init.Commit();
                        origins.Add(role,origin);
                    }

                    // Compress before acquiring the SQLite writer lock shared by all workers.
                    var ready = new List<(string Scope, long At, byte[] Data)>(batch.Count);
                    foreach (var item in batch)
                    {
                        byte[] packed;
                        try
                        {
                            packed = (item.Frame with { Origin = origins[item.Role] }).Pack();
                        }
                        catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
                        {
                            rejected++;
                            Interlocked.Increment(ref _lostFrames);
                            continue;
                        }
                        ready.Add((item.Scope,item.Frame.At,packed));
                    }
                    using var tx = db.BeginTransaction();
                    using var cmd = db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO HuntFrames(Scope,At,Data) VALUES($scope,$at,$data)";
                    var scope = cmd.Parameters.Add("$scope", SqliteType.Text);
                    var at = cmd.Parameters.Add("$at", SqliteType.Integer);
                    var data = cmd.Parameters.Add("$data", SqliteType.Blob);
                    foreach (var item in ready)
                    {
                        scope.Value = item.Scope;
                        at.Value = item.At;
                        data.Value = item.Data;
                        cmd.ExecuteNonQuery();
                    }
                    var now = DateTimeOffset.UtcNow;
                    if (now >= cleanup)
                    {
                        cmd.Parameters.Clear();
                        cmd.CommandText = """
                            DELETE FROM HuntFrames WHERE At < $cutoff;
                            DELETE FROM HuntFrames WHERE Id <= (SELECT Id FROM HuntFrames ORDER BY Id DESC LIMIT 1 OFFSET 500000)
                            """;
                        cmd.Parameters.AddWithValue("$cutoff", now.AddDays(-7).ToUnixTimeMilliseconds());
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                    if (now >= cleanup) cleanup = now.AddMinutes(5);
                    int accepted = batch.Count - rejected;
                    if (rejected > 0)
                        Log("hunt.training.rejected", new() { ["count"] = rejected }, warning: true);
                    if (written == 0 && accepted > 0) Log("hunt.training.ready", new() { ["format"] = 3 });
                    written += accepted;
                }
                catch (Exception error)
                {
                    Interlocked.Add(ref _lostFrames, batch.Count - rejected);
                    db?.Dispose();
                    origins.Clear();
                    db = null;
                    Log("hunt.training.failed", new() { ["errorType"] = error.GetType().Name }, warning: true);
                }
            }
        }
        finally
        {
            db?.Dispose();
            var queueDrops = Interlocked.Exchange(ref _queueDrops, 0);
            if (queueDrops > 0)
                Log("hunt.training.queue_dropped", new() { ["count"] = queueDrops }, warning: true);
            var dropped = Volatile.Read(ref _lostFrames);
            if (written + dropped != 0)
                Log("hunt.training.closed", new() { ["written"] = written, ["dropped"] = dropped }, dropped > 0);
        }
    }

    internal sealed class HuntExport(string temp,string destination,int count,long first,long last,int battles) : IDisposable
    {
        internal int Count => count;
        internal int Battles => battles;
        internal DateTimeOffset First => DateTimeOffset.FromUnixTimeMilliseconds(first).ToLocalTime();
        internal DateTimeOffset Last => DateTimeOffset.FromUnixTimeMilliseconds(last).ToLocalTime();
        internal long Bytes => count==0 ? 0 : new FileInfo(temp).Length;
        internal int Save()
        {
            if (count > 0) File.Move(temp,destination,overwrite:true);
            return count;
        }
        public void Dispose() => File.Delete(temp);
    }

    internal int ExportHunt(Guid? account, string destination)
    {
        using var prepared = PrepareHuntExport(account,destination);
        return prepared.Save();
    }

    // The preview and the saved file come from the same read transaction, including during live writes.
    internal HuntExport PrepareHuntExport(Guid? account, string destination)
    {
        if (!destination.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase) || account == Guid.Empty)
            throw new ArgumentException("Expected a hunt training destination");
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        long first=long.MaxValue,last=0;
        var battles = new HashSet<Guid>();
        try
        {
            var count = Inspect(db =>
            {
                using var query = db.CreateCommand();
                query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='HuntFrames'";
                if (Convert.ToInt32(query.ExecuteScalar()) == 0) return 0;
                query.CommandText = """
                    SELECT Data FROM HuntFrames WHERE At >= $cutoff AND ($all=1 OR substr(Scope,1,24)=$account)
                    ORDER BY Id
                    """;
                query.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds());
                query.Parameters.AddWithValue("$all", account is null ? 1 : 0);
                query.Parameters.AddWithValue("$account", account is Guid id ? AccountPrefix(id) : "");
                using var reader = query.ExecuteReader();
                using var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var zip = new GZipStream(file, CompressionLevel.Fastest);
                var rows = 0;
                while (reader.Read())
                {
                    var frame = HuntTrainingFrame.Unpack((byte[])reader[0]);
                    first = Math.Min(first,frame.At);
                    last = Math.Max(last,frame.At);
                    if (frame.Battle is { } battle && battle!=Guid.Empty) battles.Add(battle);
                    if (frame.Skills!=null)
                        foreach (var skill in frame.Skills) battles.Add(skill.Battle);
                    JsonSerializer.Serialize(zip, frame);
                    zip.WriteByte(10);
                    rows++;
                }
                return rows;
            }, 0, -1);
            if (count < 0) throw new InvalidDataException("Cannot export hunt training frames");
            return new(temp,destination,count,count==0 ? 0 : first,last,battles.Count);
        }
        catch { File.Delete(temp); throw; }
    }
}
