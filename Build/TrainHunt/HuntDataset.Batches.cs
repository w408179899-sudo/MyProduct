using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    // Every file in a directory preview sees the preceding files, including overlaps and conflicts.
    internal sealed class PreviewArea : IDisposable
    {
        internal string Database { get; } = Path.Combine(Path.GetTempPath(),"hunt-"+Guid.NewGuid().ToString("N")+".sqlite");
        internal PreviewArea(string source)
        {
            try { if (File.Exists(source)) Freeze(source,Database); }
            catch { Dispose(); throw; }
        }
        public void Dispose() => File.Delete(Database);
    }

    private static void Freeze(string source,string destination)
    {
        using var from=Open(source,SqliteOpenMode.ReadOnly);
        using var to=Open(destination,SqliteOpenMode.ReadWriteCreate);
        from.BackupDatabase(to);
        using var cmd=to.CreateCommand();
        cmd.CommandText="PRAGMA journal_mode=DELETE";
        cmd.ExecuteNonQuery();
    }

    internal sealed record Batch(string Id,string Source,string[] Installations,int Roles,int Runs,
        int Added,int Duplicates,int MissingOrigin,int Health,int Surveys,int Pressure,int Choices,
        long FirstMs,long LastMs,string[] Clients,bool AlreadyImported);

    private sealed class BatchWriter : IDisposable
    {
        private readonly SqliteCommand _insert;
        private readonly SqliteCommand _cmd;
        private readonly string _source;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly Dictionary<Guid,(HuntOrigin? Origin,byte Class)> _runs = [];
        private readonly HashSet<string> _installs = [], _clients = [];
        private readonly HashSet<(Guid,Guid)> _roles = [];
        private long _first = long.MaxValue, _last;
        private int _health,_surveys,_pressure,_choices,_missing;

        internal BatchWriter(SqliteConnection db,SqliteTransaction tx,string source)
        {
            _source = source;
            _cmd = db.CreateCommand();
            _cmd.Transaction = tx;
            _cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='HuntBatchRows'";
            bool legacy = Convert.ToInt32(_cmd.ExecuteScalar()) == 0;
            _cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS HuntBatches(Id TEXT PRIMARY KEY, Source TEXT NOT NULL, Report TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS HuntBatchRows(Batch TEXT NOT NULL, Run TEXT NOT NULL, Seq INTEGER NOT NULL,
                    PRIMARY KEY(Batch,Run,Seq)) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS HuntBatchEvents ON HuntBatchRows(Run,Seq);
                CREATE TABLE IF NOT EXISTS HuntInstallations(Installation TEXT PRIMARY KEY, Source TEXT NOT NULL);
                CREATE TEMP TABLE Incoming(Run TEXT NOT NULL,Seq INTEGER NOT NULL,At INTEGER NOT NULL,Version INTEGER NOT NULL,
                    PRIMARY KEY(Run,Seq)) WITHOUT ROWID;
                """;
            _cmd.ExecuteNonQuery();
            if (legacy)
            {
                // Samples imported before batch tracking cannot be attributed retroactively.
                _cmd.CommandText = "INSERT INTO HuntBatchRows SELECT '',Run,Seq FROM Samples";
                _cmd.ExecuteNonQuery();
            }
            _insert = db.CreateCommand();
            _insert.Transaction = tx;
            _insert.CommandText = "INSERT OR IGNORE INTO Incoming VALUES($r,$s,$t,$v)";
            _insert.Parameters.Add("$r",SqliteType.Text);
            foreach (var p in new[]{"$s","$t","$v"}) _insert.Parameters.Add(p,SqliteType.Integer);
        }

        internal void Track(HuntTrainingFrame f,byte[] bytes)
        {
            if (f.At > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) throw new InvalidDataException("Invalid timestamp");
            if (_runs.TryAdd(f.Run,(f.Origin,f.ClassId)))
            {
                _cmd.Parameters.Clear();
                _cmd.CommandText = "SELECT Frame FROM Samples WHERE Run=$r LIMIT 1";
                _cmd.Parameters.AddWithValue("$r",f.Run.ToString("N"));
                if (_cmd.ExecuteScalar() is byte[] prior)
                {
                    var previous = HuntTrainingFrame.Parse(prior);
                    if (previous.Origin!=f.Origin || previous.ClassId!=f.ClassId)
                        throw new InvalidDataException("Run origin or class changed across batches");
                }
            }
            if (_runs[f.Run] != (f.Origin,f.ClassId)) throw new InvalidDataException("Inconsistent run identity");
            if (f.Origin is { } origin)
            {
                _roles.Add((origin.Installation,origin.Role));
                _clients.Add(origin.Client);
                var install = origin.Installation.ToString("N");
                if (_installs.Add(install))
                {
                    _cmd.Parameters.Clear();
                    _cmd.CommandText = """
                        INSERT OR IGNORE INTO HuntInstallations VALUES($id,$source);
                        SELECT Source FROM HuntInstallations WHERE Installation=$id;
                        """;
                    _cmd.Parameters.AddWithValue("$id",install);
                    _cmd.Parameters.AddWithValue("$source",_source);
                    if ((string?)_cmd.ExecuteScalar()!=_source)
                        throw new InvalidDataException("Installation already belongs to another customer");
                }
            }
            else _missing++;
            _first=Math.Min(_first,f.At);
            _last=Math.Max(_last,f.At);
            if (f.Health!=null) _health++;
            if (f.Visible!=null) _surveys++;
            if (f.Pressure!=null) _pressure++;
            if (f.Choice!=null) _choices++;
            _hash.AppendData(bytes);
            _hash.AppendData("\n"u8);
            _insert.Parameters[0].Value=f.Run.ToString("N");
            _insert.Parameters[1].Value=f.Seq;
            _insert.Parameters[2].Value=f.At;
            _insert.Parameters[3].Value=f.Publication;
            _insert.ExecuteNonQuery();
        }

        internal Batch Finish(int added,int duplicates)
        {
            _cmd.Parameters.Clear();
            // Validate neighbours in the combined dataset. Earlier exports may arrive after later ones.
            _cmd.CommandText = """
                SELECT i.Run,i.Seq FROM Incoming i
                JOIN Samples s ON s.Run=i.Run AND s.Seq IN (
                    (SELECT max(Seq) FROM Samples WHERE Run=i.Run AND Seq<i.Seq),
                    (SELECT min(Seq) FROM Samples WHERE Run=i.Run AND Seq>i.Seq))
                WHERE (s.Seq<i.Seq AND (json_extract(CAST(s.Frame AS TEXT),'$.At')>i.At
                    OR json_extract(CAST(s.Frame AS TEXT),'$.Publication')>=i.Version))
                   OR (s.Seq>i.Seq AND (json_extract(CAST(s.Frame AS TEXT),'$.At')<i.At
                    OR json_extract(CAST(s.Frame AS TEXT),'$.Publication')<=i.Version))
                LIMIT 1
                """;
            using (var row = _cmd.ExecuteReader())
                if (row.Read()) throw new InvalidDataException($"Non-monotonic event {row[0]}/{row[1]}");
            var id=Convert.ToHexString(_hash.GetHashAndReset());
            _cmd.CommandText="SELECT count(*) FROM HuntBatches WHERE Id=$id";
            _cmd.Parameters.AddWithValue("$id",id);
            var known = Convert.ToInt32(_cmd.ExecuteScalar())!=0;
            var batch = new Batch(id,_source,_installs.Order().ToArray(),_roles.Count,_runs.Count,added,duplicates,
                _missing,_health,_surveys,_pressure,_choices,_first,_last,_clients.Order().ToArray(),known);
            if (!known)
            {
                _cmd.CommandText="""
                    INSERT INTO HuntBatches VALUES($id,$source,$report);
                    INSERT INTO HuntBatchRows SELECT $id,Run,Seq FROM Incoming
                    """;
                _cmd.Parameters.AddWithValue("$source",_source);
                _cmd.Parameters.AddWithValue("$report",JsonSerializer.Serialize(batch));
                _cmd.ExecuteNonQuery();
            }
            return batch;
        }

        public void Dispose()
        {
            _insert.Dispose();
            _cmd.Dispose();
            _hash.Dispose();
        }
    }

    internal static IEnumerable<Batch> Batches(string dataset)
    {
        using var db = Open(dataset,SqliteOpenMode.ReadOnly);
        using var query = db.CreateCommand();
        query.CommandText="SELECT count(*) FROM sqlite_master WHERE type='table' AND name='HuntBatches'";
        if (Convert.ToInt32(query.ExecuteScalar())==0) yield break;
        query.CommandText = "SELECT Report FROM HuntBatches ORDER BY rowid";
        using var rows = query.ExecuteReader();
        while (rows.Read()) yield return JsonSerializer.Deserialize<Batch>(rows.GetString(0))!;
    }

    internal sealed record BatchPopulation(int Labelled,int Adverse,int Unknown);
    internal sealed record UndoPreview(string Id,string Source,int OriginalAdded,int Removed,int Shared,
        int RemovedRuns,int RemainingFrames,string? Model,BatchPopulation? Before,BatchPopulation? After);

    internal static UndoPreview PreviewUndo(string dataset,string id,string? model=null)
    {
        if (!File.Exists(dataset)) throw new FileNotFoundException("Missing dataset",dataset);
        if (model!=null && !Tasks.Contains(model)) throw new InvalidDataException("Unknown model family");
        using var area=new PreviewArea(dataset);
        var batch=Batches(area.Database).SingleOrDefault(x=>x.Id.Equals(id,StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Unknown batch");

        int Count(string sql,string parameter,string value)
        {
            using var db=Open(area.Database,SqliteOpenMode.ReadOnly);
            using var query=db.CreateCommand();
            query.CommandText=sql;
            query.Parameters.AddWithValue(parameter,value);
            return Convert.ToInt32(query.ExecuteScalar());
        }

        BatchPopulation? Population()
        {
            if (model==null) return null;
            int labelled=0,adverse=0,unknown=0;
            foreach (var (owner,frame,loss) in Outcomes(area.Database,model))
            {
                if (owner!=batch.Source || model==ReturnForecast.Family && frame.ReturnPath?.Choice is {Trial:false}) continue;
                if (loss.HasValue) labelled++;
                else unknown++;
                if (loss==true) adverse++;
            }
            return new(labelled,adverse,unknown);
        }

        const string runs="SELECT count(*) FROM Runs WHERE Source=$source";
        int previousRuns=Count(runs,"$source",batch.Source);
        int events=Count("SELECT count(*) FROM HuntBatchRows WHERE Batch=$id","$id",batch.Id);
        var before=Population();
        int removed=Undo(area.Database,batch.Id);
        int remaining=Count("SELECT count(*) FROM Samples JOIN Runs USING(Run) WHERE Source=$source","$source",batch.Source);
        return new(batch.Id,batch.Source,batch.Added,removed,events-removed,
            previousRuns-Count(runs,"$source",batch.Source),remaining,model,before,Population());
    }

    internal static int Undo(string dataset,string id)
    {
        if (id.Length!=64 || !id.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Expected full batch ID");
        using var db = Open(dataset,SqliteOpenMode.ReadWrite);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$batch",id.ToUpperInvariant());
        cmd.CommandText="DELETE FROM HuntBatches WHERE Id=$batch";
        if (cmd.ExecuteNonQuery()!=1) throw new InvalidDataException("Unknown batch");
        cmd.CommandText="""
            DELETE FROM Samples WHERE (Run,Seq) IN (
                SELECT b.Run,b.Seq FROM HuntBatchRows b WHERE b.Batch=$batch AND NOT EXISTS
                  (SELECT 1 FROM HuntBatchRows o WHERE o.Run=b.Run AND o.Seq=b.Seq AND o.Batch<>$batch))
            """;
        int removed=cmd.ExecuteNonQuery();
        cmd.CommandText="""
            DELETE FROM HuntBatchRows WHERE Batch=$batch;
            DELETE FROM Runs WHERE NOT EXISTS (SELECT 1 FROM Samples WHERE Run=Runs.Run);
            DELETE FROM HuntInstallations WHERE NOT EXISTS (
                SELECT 1 FROM HuntBatches b,json_each(b.Report,'$.Installations') i
                WHERE i.value=HuntInstallations.Installation);
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
        return removed;
    }

    internal static void RebuildWithout(string dataset,string excluded,string destination)
    {
        var path=Path.GetFullPath(destination);
        if (File.Exists(path)) throw new IOException("Use a new output file");
        using var from=Open(dataset,SqliteOpenMode.ReadOnly);
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var copy=Open(temp,SqliteOpenMode.ReadWriteCreate))
            {
                from.BackupDatabase(copy);
                using var cmd=copy.CreateCommand();
                cmd.CommandText="PRAGMA secure_delete=ON";
                cmd.ExecuteNonQuery();
                cmd.CommandText="SELECT count(*) FROM Runs WHERE Source=$source";
                cmd.Parameters.AddWithValue("$source",excluded);
                if (Convert.ToInt32(cmd.ExecuteScalar())==0) throw new InvalidDataException("Unknown source");
                cmd.CommandText="SELECT count(*) FROM sqlite_master WHERE type='table' AND name='HuntBatches'";
                if (Convert.ToInt32(cmd.ExecuteScalar())>0)
                {
                    cmd.CommandText="""
                        DELETE FROM HuntBatchRows WHERE Run IN (SELECT Run FROM Runs WHERE Source=$source);
                        DELETE FROM HuntBatches WHERE Source=$source;
                        DELETE FROM HuntInstallations WHERE Source=$source;
                        """;
                    cmd.ExecuteNonQuery();
                }
                cmd.CommandText="""
                    DELETE FROM Samples WHERE Run IN (SELECT Run FROM Runs WHERE Source=$source);
                    DELETE FROM Runs WHERE Source=$source;
                    VACUUM;
                    """;
                cmd.ExecuteNonQuery();
            }
            File.Move(temp,path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
