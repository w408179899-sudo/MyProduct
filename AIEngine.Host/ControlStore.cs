using AIEngine.Core;
using Microsoft.Data.Sqlite;
using AIEngine.Runtime;
using System.Text.Json;

namespace AIEngine.Host;

public record Authority(long Epoch, Level Level, long Revision);
public record Permit(string Id, Binding Binding, Level From, Level To, long Until);
public sealed record TrialReview(long ExpectedRevision, int MaxSubmissions, string Baseline, string AbortCondition,
    string EvidenceId, GatePlan? Plan = null, OutcomePair[]? Outcomes = null, string? HandoffReceipt = null);
public record Limits(Level User, Level Verified, Level Environment, Level Health)
{
    public Level Cap => new[] { User, Verified, Environment, Health }.Min(v => Enum.IsDefined(v) ? v : Level.Off);
}

// The host, not the plugin, owns this connection. Never hold a transaction across execution.
public sealed partial class ControlStore : IDisposable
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
        CREATE TABLE IF NOT EXISTS receipt_states(project TEXT,receipt TEXT,action_id TEXT,state TEXT,revision INTEGER,
            PRIMARY KEY(project,receipt),FOREIGN KEY(project,receipt) REFERENCES evidence(project,receipt));
        CREATE TABLE IF NOT EXISTS receipt_conflicts(project TEXT,receipt TEXT,action_id TEXT,state TEXT,digest TEXT,
            PRIMARY KEY(project,receipt,action_id,state,digest));
        CREATE TABLE IF NOT EXISTS action_origin(project TEXT,action_id TEXT,binding TEXT NOT NULL,origin TEXT NOT NULL,level INTEGER NOT NULL,confirmed_by TEXT,
            PRIMARY KEY(project,action_id),FOREIGN KEY(project,action_id) REFERENCES ledger(project,action_id));
        CREATE INDEX IF NOT EXISTS handoff_binding ON action_origin(project,binding,level,origin);
        CREATE TABLE IF NOT EXISTS wait_windows(project TEXT,instance TEXT,session TEXT,request TEXT,
            scope TEXT,epoch INTEGER,choice TEXT,source TEXT,clock TEXT,hz INTEGER,start_tick INTEGER,end_tick INTEGER,
            PRIMARY KEY(project,instance,session,request));
        CREATE TABLE IF NOT EXISTS held(project TEXT,instance TEXT,resource TEXT,action_id TEXT,
          PRIMARY KEY(project,instance,resource));
        CREATE TABLE IF NOT EXISTS bindings(project TEXT,scope TEXT,description TEXT,PRIMARY KEY(project,scope));
        CREATE TABLE IF NOT EXISTS host_commands(project TEXT,command TEXT,input TEXT,result TEXT,PRIMARY KEY(project,command));
        CREATE TABLE IF NOT EXISTS approvals(project TEXT,permit TEXT,scope TEXT,revision INTEGER,body TEXT,evidence TEXT,
            PRIMARY KEY(project,permit));
        CREATE TABLE IF NOT EXISTS active_budget(project TEXT,scope TEXT,epoch INTEGER,remaining INTEGER,expires INTEGER,
            PRIMARY KEY(project,scope));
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
                if (profile.Generator != "weights-v1" || profile.ConfigDigest != null && profile.ConfigDigest != ProfileFactory.ConfigDigest)
                    throw new InvalidDataException("Incompatible profile generator");
                if (profile.Weights.IsDefault || profile.Weights.Length != 3 || profile.Weights.Any(w => !double.IsFinite(w) || w < 0) || Math.Abs(profile.Weights.Sum() - 1) > 1e-9)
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

    internal AdminResult Disable(Binding live, AdminRequest r)
    {
        if (r.Id == Guid.Empty || r.Protocol != 1 || r.Method != "disable" || r.CommandId == Guid.Empty ||
            r.Project != live.Project || r.Instance != live.Instance) throw new ArgumentException("Invalid host command");
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            var input = JsonSerializer.Serialize(r with { Id = Guid.Empty });
            var key = r.CommandId.ToString("N");
            var previous = Get(tx, "SELECT input FROM host_commands WHERE project=$0 AND command=$1", live.Project, key);
            if (previous is string prior)
                return prior != input ? new("Conflict", live.Epoch, "", "Command ID reused") :
                    JsonSerializer.Deserialize<AdminResult>((string)Get(tx, "SELECT result FROM host_commands WHERE project=$0 AND command=$1", live.Project, key)!)!;
            var current = Read(tx, live);
            var response = new AdminResult("Conflict", current.Epoch, "", "Read host state again");
            if (r.Session == live.Session && r.ExpectedRevision == live.Epoch && current.Epoch == live.Epoch && Matches(tx, live))
            {
                Write(tx, "UPDATE control SET level=0,epoch=epoch+1,config_rev=config_rev+1 WHERE project=$0 AND scope=$1", live.Project, Scope(live));
                Write(tx, "UPDATE bindings SET description=$2 WHERE project=$0 AND scope=$1", live.Project, Scope(live), Description(live with { Policy = "mechanical" }));
                response = new("OK", live.Epoch + 1, "Off", "");
            }
            Write(tx, "INSERT INTO host_commands VALUES($0,$1,$2,$3)", live.Project, key, input, JsonSerializer.Serialize(response));
            tx.Commit(); return response;
        }
    }

    public Authority Bind(Binding b, Level start = Level.Off) => BindIfCurrent(b, start, null)!;
    internal Authority? BindIfCurrent(Binding b, Level start, Binding? expected)
    {
        if (!Enum.IsDefined(start) || start > Level.Shadow) throw new ArgumentOutOfRangeException(nameof(start));
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            if (expected != null && (expected.Project != b.Project || Scope(expected) != Scope(b) ||
                !Matches(tx, expected) || Read(tx, expected).Epoch != expected.Epoch)) return null;
            Write(tx, """
            INSERT INTO control VALUES($0,$1,1,$2,1)
            ON CONFLICT(project,scope) DO UPDATE SET epoch=epoch+1,level=$2,config_rev=config_rev+1
            """, b.Project, Scope(b), (int)start);
            Write(tx, "UPDATE ledger SET status='Unknown',revision=revision+1 WHERE project=$0 AND scope=$1 AND status='Submitting'", b.Project, Scope(b));
            Write(tx, "INSERT OR REPLACE INTO bindings VALUES($0,$1,$2)", b.Project, Scope(b), Description(b));
            var result = Read(tx, b); tx.Commit(); return result;
        }
    }
    bool HasHandoff(SqliteTransaction tx, Binding b, string receipt) => Get(tx, """
        SELECT 1 FROM action_origin m JOIN action_origin a ON a.project=m.project AND a.binding=m.binding
        JOIN ledger first ON first.project=a.project AND first.action_id=a.action_id
        JOIN ledger last ON last.project=m.project AND last.action_id=m.action_id
        WHERE m.project=$0 AND m.binding=$1 AND a.level=$2 AND m.level=$2 AND m.confirmed_by=$3
        AND m.origin='mechanical' AND a.origin='ai' AND a.confirmed_by IS NOT NULL AND a.rowid<m.rowid
        AND NOT EXISTS(SELECT 1 FROM receipt_conflicts c WHERE c.project=$0 AND
            (c.action_id=a.action_id OR c.action_id=m.action_id OR c.receipt=a.confirmed_by OR c.receipt=m.confirmed_by))
        AND first.status='Confirmed' AND last.status='Confirmed'
        AND NOT EXISTS (SELECT 1 FROM ledger WHERE project=$0 AND instance=$4 AND status IN ('Submitting','Submitted','Unknown'))
        LIMIT 1
        """, b.Project, JsonSerializer.Serialize(b), (int)Level.Lead, receipt, b.Instance) != null;

    // Only the trusted host calls this entry point. Neither the pipe nor a model receives the store.
    public bool Register(Permit permit, TrialReview review, long now)
    {
        var b = permit.Binding;
        if (string.IsNullOrWhiteSpace(permit.Id) || permit.Until <= now || permit.From < Level.Shadow || permit.To > Level.Control ||
           (int)permit.To != (int)permit.From + 1 || review.MaxSubmissions < 1 ||
           string.IsNullOrWhiteSpace(review.Baseline) || string.IsNullOrWhiteSpace(review.AbortCondition) ||
           string.IsNullOrWhiteSpace(review.EvidenceId)) return false;
        if (permit.To >= Level.Lead && (review.Plan == null || review.Outcomes == null || review.Plan.Expires < permit.Until ||
            PairedGate.Assess(review.Plan, review.Outcomes, now).Verdict != "pass")) return false;
        if (permit.To == Level.Control && string.IsNullOrWhiteSpace(review.HandoffReceipt)) return false;
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            var current = Read(tx, b);
            if (current.Epoch != b.Epoch || current.Level != permit.From || current.Revision != review.ExpectedRevision || !Matches(tx, b)) return false;
            if (permit.To == Level.Control && !HasHandoff(tx, b, review.HandoffReceipt!)) return false;
            if (Write(tx, "INSERT OR IGNORE INTO approvals VALUES($0,$1,$2,$3,$4,$5)",
                b.Project, permit.Id, Scope(b), current.Revision, JsonSerializer.Serialize(permit), JsonSerializer.Serialize(review)) != 1) return false;
            tx.Commit(); return true;
        }
    }
    public Authority Change(Binding b, Limits limits, long now, Permit? trusted = null) => ChangeIfCurrent(b, limits, now, trusted, false)!;
    internal Authority? ChangeIfCurrent(Binding b, Limits limits, long now, Permit? trusted, bool strict = true)
    {
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            var current = Read(tx, b);
            if (current.Epoch != b.Epoch || !Matches(tx, b)) return strict ? null : current;
            var cap = limits.Cap;
            var next = current.Level > cap ? cap : current.Level;
            if (next < cap && trusted is { } p && p.Binding == b && p.Until > now &&
                p.From == current.Level && (int)p.To == (int)p.From + 1 && !string.IsNullOrWhiteSpace(p.Id) &&
                Get(tx, "SELECT evidence FROM approvals WHERE project=$0 AND permit=$1 AND scope=$2 AND revision=$3 AND body=$4",
                    b.Project, p.Id, Scope(b), current.Revision, JsonSerializer.Serialize(p)) is string evidence &&
                (p.To != Level.Control || HasHandoff(tx, b, JsonSerializer.Deserialize<TrialReview>(evidence)!.HandoffReceipt ?? "")) &&
                Write(tx, "INSERT OR IGNORE INTO consumed_permits VALUES($0,$1,$2,$3)", b.Project, p.Id, Scope(b), b.Epoch) == 1)
            {
                next = p.To;
                var review = JsonSerializer.Deserialize<TrialReview>(evidence)!;
                Write(tx, "INSERT OR REPLACE INTO active_budget VALUES($0,$1,$2,$3,$4)", b.Project, Scope(b), b.Epoch + 1, review.MaxSubmissions, p.Until);
            }
            if (next < current.Level && next >= Level.Trial)
                Write(tx, "UPDATE active_budget SET epoch=$2 WHERE project=$0 AND scope=$1 AND epoch=$3", b.Project, Scope(b), b.Epoch + 1, b.Epoch);
            if (next != current.Level)
                Write(tx, "UPDATE control SET level=$2,epoch=epoch+1 WHERE project=$0 AND scope=$1",
                    b.Project, Scope(b), (int)next);
            var result = Read(tx, b); tx.Commit(); return result;
        }
    }
    public Authority? Inspect(Binding b)
    {
        lock (sync)
        {
            using var tx = db.BeginTransaction(deferred: true);
            return Matches(tx, b) ? Read(tx, b) : null;
        }
    }
    internal bool Eligible(Binding b, long now)
    {
        lock (sync)
        {
            using var tx = db.BeginTransaction(deferred: true);
            return Matches(tx, b) && Get(tx, """
                SELECT 1 FROM active_budget JOIN control USING(project,scope,epoch)
                WHERE project=$0 AND scope=$1 AND epoch=$2 AND remaining>0 AND expires>$3
                """, b.Project, Scope(b), b.Epoch, now) != null;
        }
    }
    public bool TryClaim(Request r, Advice a, string actionId, Func<long> clock) =>
        Claim(r, a, actionId, clock, false);
    internal bool ClaimMechanical(Request r, string choice, string actionId, Func<long> clock) =>
        Claim(r, new Advice(r.Id, r.Scope, r.State.Id, choice, Reject.None, null, null), actionId, clock, true);

    internal bool RegisterWait(Request r, Candidate choice, Advice? advisor, Func<long> clock) =>
        Claim(r, advisor ?? new Advice(r.Id, r.Scope, r.State.Id, choice.Id, Reject.None, null, null), r.Id, clock, advisor == null, true);

    bool Claim(Request r, Advice a, string actionId, Func<long> clock, bool mechanical, bool waiting = false)
    {
        if (string.IsNullOrWhiteSpace(actionId) || !AdvisorSlot.Valid(r)) return false;
        lock (sync)
        {
            using var tx = db.BeginTransaction();
            var b = r.Scope;
            var current = Read(tx, b);
            if (current.Epoch != b.Epoch || !mechanical && current.Level < Level.Trial || !Matches(tx, b) ||
               Guard.Check(r, a, b, clock()) != Reject.None) return false;
            if (!mechanical && Write(tx, """
                UPDATE active_budget SET remaining=remaining-1
                WHERE project=$0 AND scope=$1 AND epoch=$2 AND remaining>0 AND expires>$3
                """, b.Project, Scope(b), b.Epoch, clock()) != 1) return false;
            var selected = r.Candidates.Single(c => c.Id == a.Id);
            if (selected.Kind == "plan" || waiting != (selected.Kind == "wait") ||
                Get(tx, "SELECT 1 FROM wait_windows WHERE project=$0 AND instance=$1 AND session=$2 AND request=$3",
                    b.Project, b.Instance, b.Session, r.Id) != null) return false;
            if (waiting)
            {
                var now = clock();
                if (now < r.State.Tick || now >= r.DeadlineTick || selected.Resources.Length != 0 ||
                    Get(tx, "SELECT 1 FROM ledger WHERE project=$0 AND instance=$1 AND session=$2 AND request=$3",
                        b.Project, b.Instance, b.Session, r.Id) != null) return false;
                long until = r.DeadlineTick;
                if (Wire.Parse(selected.ParametersJson).TryGetProperty("untilTick", out var end) &&
                    (end.ValueKind != System.Text.Json.JsonValueKind.Number || !end.TryGetInt64(out until) ||
                    until <= now || until > r.DeadlineTick)) return false;
                if (!mechanical && Get(tx, "SELECT 1 FROM active_budget WHERE project=$0 AND scope=$1 AND epoch=$2 AND expires>=$3",
                    b.Project, Scope(b), b.Epoch, until) == null) return false;
                Write(tx, "INSERT INTO wait_windows VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)",
                    b.Project, b.Instance, b.Session, r.Id, Scope(b), b.Epoch, selected.Id, mechanical ? "mechanical" : "ai", r.State.Clock, r.State.Hz, now, until);
                var committedAt = clock();
                if (committedAt < now || committedAt >= until) return false;
                tx.Commit();
                return true;
            }
            foreach (var resource in selected.Resources.Distinct().Order(StringComparer.Ordinal))
                if (Write(tx, "INSERT OR IGNORE INTO held VALUES($0,$1,$2,$3)", b.Project, b.Instance, resource, actionId) != 1) return false;
            if (Write(tx, """
              INSERT OR IGNORE INTO ledger(project,instance,session,scope,epoch,request,action_id,intent_json,status)
              VALUES($0,$1,$2,$3,$4,$5,$6,$7,'Submitting')
              """, b.Project, b.Instance, b.Session, Scope(b), b.Epoch, r.Id, actionId,
                System.Text.Json.JsonSerializer.Serialize(selected)) != 1 || clock() >= r.DeadlineTick) return false;
            Write(tx, "INSERT INTO action_origin(project,action_id,binding,origin,level) VALUES($0,$1,$2,$3,$4)",
                b.Project, actionId, JsonSerializer.Serialize(b), mechanical ? "mechanical" : "ai", (int)current.Level);
            long final = clock();
            if (final < r.State.Tick || final >= r.DeadlineTick || (!mechanical && Get(tx,
                "SELECT 1 FROM active_budget WHERE project=$0 AND scope=$1 AND epoch=$2 AND expires>$3",
                b.Project, Scope(b), b.Epoch, final) == null)) return false;
            tx.Commit(); return true;
        }
    }
    public void Dispose() => db.Dispose();
}
