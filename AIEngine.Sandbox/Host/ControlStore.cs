using AIEngine.Core;
using Microsoft.Data.Sqlite;
using AIEngine.Runtime;
using System.Text.Json;

namespace AIEngine.Sandbox.Host;

public record Authority(long Epoch, Level Level, long Revision);
public record Permit(string Id, Binding Binding, Level From, Level To, long Until);
public record Limits(Level User, Level Verified, Level Environment, Level Health)
{
    public Level Cap => new[] { User, Verified, Environment, Health }.Min(v => Enum.IsDefined(v) ? v : Level.Off);
}

// The host, not the plugin, owns this connection. Never hold a transaction across execution.
public sealed class ControlStore : IDisposable
{
    readonly SqliteConnection db;
    readonly object sync = new();
    public ControlStore(string root)
    {
        Directory.CreateDirectory(root);
        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "host.db"),
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA synchronous=FULL";
        cmd.ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA user_version";
        long version = (long)cmd.ExecuteScalar()!;
        if (version == 0)
        {
            using var stream = typeof(ControlStore).Assembly.GetManifestResourceStream("host.sql")!;
            using var reader = new StreamReader(stream);
            cmd.CommandText = reader.ReadToEnd();
            cmd.ExecuteNonQuery();
        }
        else if (version != 1) throw new InvalidDataException("Unknown host schema");
        cmd.CommandText = """
        CREATE TABLE IF NOT EXISTS held(project TEXT,instance TEXT,resource TEXT,action_id TEXT,
          PRIMARY KEY(project,instance,resource));
        CREATE TABLE IF NOT EXISTS bindings(project TEXT,scope TEXT,description TEXT,PRIMARY KEY(project,scope));
        CREATE TABLE IF NOT EXISTS launch_profiles(project TEXT,instance TEXT,launch TEXT,parameters TEXT NOT NULL,
            PRIMARY KEY(project,instance,launch));
        """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
    static string Scope(Binding b) => System.Text.Json.JsonSerializer.Serialize(new[] { b.Instance, b.Scenario });
    static string Description(Binding b) => System.Text.Json.JsonSerializer.Serialize(b with { Epoch = 0 });
    SqliteCommand Command(SqliteTransaction tx, string sql, params object[] args)
    {
        var c = db.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$" + i, args[i]);
        return c;
    }
    int Write(SqliteTransaction tx, string sql, params object[] args)
    { using var c = Command(tx, sql, args); return c.ExecuteNonQuery(); }
    object? Get(SqliteTransaction tx, string sql, params object[] args)
    { using var c = Command(tx, sql, args); return c.ExecuteScalar(); }
    Authority Read(SqliteTransaction tx, Binding b)
    {
        using var c = Command(tx, "SELECT epoch,level,config_rev FROM control WHERE project=$0 AND scope=$1", b.Project, Scope(b));
        using var row = c.ExecuteReader();
        if (!row.Read()) throw new InvalidOperationException("Bind first");
        return new(row.GetInt64(0), (Level)row.GetInt32(1), row.GetInt64(2));
    }
    bool Matches(SqliteTransaction tx, Binding b) => Equals(Description(b), Get(tx,
        "SELECT description FROM bindings WHERE project=$0 AND scope=$1", b.Project, Scope(b)));

    // A launch survives communication reconnects; a new host start supplies a fresh launch ID.
    public Profile ProfileForLaunch(string project, string instance, string launch, int? seed = null)
    {
        if (string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(instance) || string.IsNullOrWhiteSpace(launch))
            throw new ArgumentException("Missing launch identity");
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            var raw = Get(tx, "SELECT parameters FROM launch_profiles WHERE project=$0 AND instance=$1 AND launch=$2", project, instance, launch) as string;
            if (raw != null)
            {
                var profile = JsonSerializer.Deserialize<Profile>(raw) ?? throw new InvalidDataException("Missing profile");
                if (seed.HasValue && seed != profile.Seed) throw new InvalidOperationException("Cannot reseed a running instance");
                if (profile.Weights.Length != 3 || profile.Weights.Any(w => !double.IsFinite(w) || w < 0) || Math.Abs(profile.Weights.Sum() - 1) > 1e-9)
                    throw new InvalidDataException("Invalid persisted weights");
                return profile;
            }
            var created = ProfileFactory.Create(seed);
            Write(tx, "INSERT INTO launch_profiles VALUES($0,$1,$2,$3)", project, instance, launch, JsonSerializer.Serialize(created));
            tx.Commit(); return created;
        }
    }

    public Dictionary<string, string> Pending(string project, string instance)
    {
        lock (sync)
        {
            using var tx = db.BeginTransaction(deferred: true);
            using var q = Command(tx, "SELECT action_id,status FROM ledger WHERE project=$0 AND instance=$1 AND status IN ('Submitting','Submitted','Unknown')", project, instance);
            using var r = q.ExecuteReader();
            var pending = new Dictionary<string, string>();
            while (r.Read()) pending.Add(r.GetString(0), r.GetString(1));
            return pending;
        }
    }

    public Authority Bind(Binding b, Level start = Level.Off)
    {
        if (!Enum.IsDefined(start) || start > Level.Shadow) throw new ArgumentOutOfRangeException(nameof(start));
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            Write(tx, """
            INSERT INTO control VALUES($0,$1,1,$2,1)
            ON CONFLICT(project,scope) DO UPDATE SET epoch=epoch+1,level=$2,config_rev=config_rev+1
            """, b.Project, Scope(b), (int)start);
            Write(tx, "UPDATE ledger SET status='Unknown',revision=revision+1 WHERE project=$0 AND scope=$1 AND status='Submitting'", b.Project, Scope(b));
            Write(tx, "INSERT OR REPLACE INTO bindings VALUES($0,$1,$2)", b.Project, Scope(b), Description(b));
            var result = Read(tx, b); tx.Commit(); return result;
        }
    }
    public Authority Change(Binding b, Limits limits, long now, Permit? trusted = null)
    {
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            var current = Read(tx, b);
            if (current.Epoch != b.Epoch || !Matches(tx, b)) return current;
            var cap = limits.Cap;
            var next = current.Level > cap ? cap : current.Level;
            if (next < cap && trusted is { } p && p.Binding == b && p.Until > now &&
                p.From == current.Level && (int)p.To == (int)p.From + 1 && !string.IsNullOrWhiteSpace(p.Id) &&
                Write(tx, "INSERT OR IGNORE INTO consumed_permits VALUES($0,$1,$2,$3)", b.Project, p.Id, Scope(b), b.Epoch) == 1)
                next = p.To;
            if (next != current.Level)
                Write(tx, "UPDATE control SET level=$2,epoch=epoch+1 WHERE project=$0 AND scope=$1",
                    b.Project, Scope(b), (int)next);
            var result = Read(tx, b); tx.Commit(); return result;
        }
    }
    public bool TryClaim(Request r, Advice a, string actionId, Func<long> clock)
    {
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            var b = r.Scope;
            var current = Read(tx, b);
            if (current.Epoch != b.Epoch || current.Level < Level.Trial || !Matches(tx, b) ||
               Guard.Check(r, a, b, clock()) != Reject.None) return false;
            var selected = r.Candidates.Single(c => c.Id == a.Id);
            foreach (var resource in selected.Resources.Distinct().Order(StringComparer.Ordinal))
                if (Write(tx, "INSERT OR IGNORE INTO held VALUES($0,$1,$2,$3)", b.Project, b.Instance, resource, actionId) != 1) return false;
            if (Write(tx, """
              INSERT OR IGNORE INTO ledger(project,instance,session,scope,epoch,request,action_id,intent_json,status)
              VALUES($0,$1,$2,$3,$4,$5,$6,$7,'Submitting')
              """, b.Project, b.Instance, b.Session, Scope(b), b.Epoch, r.Id, actionId,
                System.Text.Json.JsonSerializer.Serialize(selected)) != 1 || clock() >= r.DeadlineTick) return false;
            tx.Commit(); return true;
        }
    }
    public bool Record(Binding b, string action, string receipt, string state, string body)
    {
        if (state is not ("Submitted" or "Unknown" or "Confirmed" or "Failed" or "Cancelled") ||
            string.IsNullOrWhiteSpace(receipt) || string.IsNullOrWhiteSpace(body)) return false;
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            if (Write(tx, """
              UPDATE ledger SET status=$4,revision=revision+1 WHERE project=$0 AND instance=$1 AND session=$2 AND action_id=$3
              AND scope=$5 AND epoch=$6
              AND (status='Submitting' OR status='Submitted' AND $4!='Submitted' OR status='Unknown' AND $4 IN ('Confirmed','Failed','Cancelled'))
              """, b.Project, b.Instance, b.Session, action, state, Scope(b), b.Epoch) != 1) return false;
            if (Write(tx, "INSERT OR IGNORE INTO evidence VALUES($0,$1,$2,$3)", b.Project, receipt, action, body) != 1) return false;
            if (state is "Confirmed" or "Failed" or "Cancelled")
                Write(tx, "DELETE FROM held WHERE project=$0 AND action_id=$1", b.Project, action);
            tx.Commit(); return true;
        }
    }
    public void Dispose() => db.Dispose();
}
