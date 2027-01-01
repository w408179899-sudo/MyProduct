using Microsoft.Data.Sqlite;
using AIEngine.Core;
using System.Text.Json;

namespace AIEngine.Data;

public sealed record Lease(string Project, string Job, string Owner, long Generation);
public sealed record RegistryState(long Revision, string Bundle, string? Previous);
public sealed partial class ExperienceStore
{
    public string Enqueue(string project, string key, string config)
    {
        using var tx = db.BeginTransaction();
        string job = Guid.NewGuid().ToString("N");
        Execute(tx, "INSERT OR IGNORE INTO jobs(id,project,dedup,status,config) VALUES($p0,$p1,$p2,'Ready',$p3)",
            job, project, key, config);
        var result = (string)Scalar(tx, "SELECT id FROM jobs WHERE project=$p0 AND dedup=$p1 AND status NOT IN ('Verified','Rejected','Archived')",
            project, key)!;
        tx.Commit();
        return result;
    }

    public Lease? Claim(string project, string job, string owner, long now, long until, int maxActive = int.MaxValue)
    {
        using var tx = db.BeginTransaction();
        using var q = Cmd(tx, """
           UPDATE jobs SET owner=$p2,generation=generation+1,attempt=attempt+1,status='Running',lease_until=$p4
           WHERE project=$p0 AND id=$p1 AND $p4>$p3 AND
           (status='Ready' OR (status IN ('Running','Evaluating','Retry') AND lease_until<=$p3))
           AND (SELECT count(*) FROM jobs WHERE status IN ('Running','Evaluating') AND lease_until>$p3)<$p5
           RETURNING generation
           """, project, job, owner, now, until, maxActive);
        if (q.ExecuteScalar() is not long generation) return null;
        tx.Commit();
        return new(project, job, owner, generation);
    }
    public bool Step(Lease lease, long now, string state, string checkpoint)
    {
        if (state is not ("Evaluating" or "Rejected" or "Paused" or "Retry")) throw new ArgumentException("Invalid state");
        using var tx = db.BeginTransaction();
        using var q = Cmd(tx, """
          UPDATE jobs SET status=$p5,checkpoint=$p6
          WHERE project=$p0 AND id=$p1 AND owner=$p2 AND generation=$p3 AND lease_until>$p4
          AND (status='Running' OR status='Evaluating' AND $p5!='Evaluating')
          """, lease.Project, lease.Job, lease.Owner, lease.Generation, now, state, checkpoint);
        if (q.ExecuteNonQuery() != 1) return false;
        tx.Commit();
        return true;
    }
    public bool Resume(string project, string job)
    {
        using var tx = db.BeginTransaction();
        using var q = Cmd(tx, "UPDATE jobs SET status='Ready',owner=NULL,lease_until=NULL WHERE project=$p0 AND id=$p1 AND status IN ('Paused','Retry')", project, job);
        if (q.ExecuteNonQuery() != 1) return false;
        tx.Commit();
        return true;
    }
    sealed record Evidence(GatePlan Plan, OutcomePair[] Pairs, GateResult Result, string Job, long Generation);
    public GateResult CompareOutcomes(Lease lease, long now, string report, string candidate, GatePlan plan, OutcomePair[] pairs)
    {
        var project = lease.Project;
        var spec = Bundle.Verify(Bundle.DirectoryFor(Path.GetDirectoryName(db.DataSource)!, project, candidate), candidate);
        if (spec.Project != project) throw new InvalidDataException("Cross-project comparison");
        var result = PairedGate.Assess(plan, pairs, now);
        using var tx = db.BeginTransaction();
        if (Scalar(tx, """
            SELECT 1 FROM jobs WHERE project=$p0 AND id=$p1 AND owner=$p2 AND generation=$p3
            AND lease_until>$p4 AND status='Evaluating' AND checkpoint=$p5 AND config=$p6
            """, project, lease.Job, lease.Owner, lease.Generation, now, candidate, JsonSerializer.Serialize(plan)) == null)
            throw new InvalidOperationException("Comparison does not match the registered job");
        if (Scalar(tx, "SELECT 1 FROM revisions WHERE project=$p0 AND scope='stale-dataset/' || $p1", project, spec.Dataset) != null)
            throw new InvalidDataException("Stale dataset");
        var scope = spec.Algorithm + "/" + spec.Manifest;
        foreach (var root in pairs.Select(p => p.Root).Distinct())
            if (Scalar(tx, "SELECT 1 FROM splits WHERE project=$p0 AND dataset=$p1 AND root_id=$p2 AND part!='test'", project, spec.Dataset, root) != null)
                throw new InvalidDataException("Evaluation group overlaps development data");
        Execute(tx, "INSERT INTO evaluations VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
            project, report, spec.Dataset, scope, candidate, spec.ParentRevision, result.Verdict,
            JsonSerializer.Serialize(new Evidence(plan, pairs, result, lease.Job, lease.Generation)));
        tx.Commit();
        return result;
    }

    public void AddEvaluation(string project, string scope, string report, string dataset, string candidate,
        long revision, string verdict, string evidence)
    {
        if (verdict == "pass") throw new ArgumentException("Use a paired outcome comparison");
        using var tx = db.BeginTransaction();
        Execute(tx, "INSERT INTO evaluations VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
            project, report, dataset, scope, candidate, revision, verdict, evidence);
        tx.Commit();
    }
    public bool RejectCandidate(Lease lease, long now, string scope, string report, string dataset, string digest,
        string bundle, long revision, string verdict, string evidence)
    {
        if (verdict is not ("insufficient" or "fail")) throw new ArgumentException("Expected negative verdict");
        using var tx = db.BeginTransaction();
        using var close = Cmd(tx, """
            UPDATE jobs SET status='Rejected',owner=NULL,lease_until=NULL,checkpoint=$p6
            WHERE project=$p0 AND id=$p1 AND owner=$p2 AND generation=$p3 AND lease_until>$p4
            AND status='Evaluating' AND checkpoint=$p5
            AND COALESCE((SELECT revision FROM releases WHERE project=$p0 AND scope=$p7),0)=$p8
            """, lease.Project, lease.Job, lease.Owner, lease.Generation, now, digest, bundle, scope, revision);
        if (close.ExecuteNonQuery() != 1) return false;
        Execute(tx, "INSERT INTO evaluations VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7)",
            lease.Project, report, dataset, scope, bundle, revision, verdict, evidence);
        tx.Commit();
        return true;
    }

    public string ManifestSource(string project, string manifest)
    {
        using var tx = db.BeginTransaction(deferred: true);
        return Scalar(tx, "SELECT content FROM manifests WHERE project=$p0 AND manifest=$p1", project, manifest) as string
            ?? throw new InvalidDataException("Missing manifest");
    }

    public RegistryState ReadRelease(string project, string scope)
    {
        using var tx = db.BeginTransaction(deferred: true);
        using var q = Cmd(tx, "SELECT revision,current_bundle,previous_bundle FROM releases WHERE project=$p0 AND scope=$p1", project, scope);
        using var reader = q.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)) : new(0, "mechanical", null);
    }
    public bool Publish(Lease lease, long now, string report, string scope, string dataset, string candidate, long revision)
    {
        using var tx = db.BeginTransaction();
        var raw = Scalar(tx, """
            SELECT evidence FROM evaluations WHERE project=$p0 AND report=$p1 AND scope=$p2 AND dataset=$p3
            AND candidate=$p4 AND baseline_rev=$p5 AND verdict='pass'
            AND NOT EXISTS(SELECT 1 FROM revisions WHERE project=$p0 AND scope='stale-dataset/' || $p3)
            AND NOT EXISTS(SELECT 1 FROM lineage l JOIN conflicts c USING(project,eid) WHERE l.project=$p0 AND l.dataset=$p3)
            """, lease.Project, report, scope, dataset, candidate, revision) as string;
        if (raw == null) return false;
        var proof = JsonSerializer.Deserialize<Evidence>(raw);
        if (proof == null || proof.Job != lease.Job || proof.Generation != lease.Generation ||
           PairedGate.Assess(proof.Plan, proof.Pairs, now).Verdict != "pass") return false;
        var spec = Bundle.Verify(Bundle.DirectoryFor(Path.GetDirectoryName(db.DataSource)!, lease.Project, candidate), candidate);
        var parent = Scalar(tx, "SELECT current_bundle FROM releases WHERE project=$p0 AND scope=$p1", lease.Project, scope) as string ?? "mechanical";
        var knowledge = CurrentKnowledge(tx, lease.Project, spec.Manifest);
        if (!knowledge.Ready || spec.KnowledgeRevision != knowledge.Revision) return false;
        if (spec.ParentRevision != revision || spec.ParentBundle != parent || spec.Dataset != dataset ||
           spec.Project != lease.Project || spec.Algorithm + "/" + spec.Manifest != scope) return false;
        using var job = Cmd(tx, """
            UPDATE jobs SET status='Verified',owner=NULL,lease_until=NULL WHERE project=$p0 AND id=$p1 AND owner=$p2
            AND generation=$p3 AND lease_until>$p4 AND status='Evaluating' AND checkpoint=$p5
            """, lease.Project, lease.Job, lease.Owner, lease.Generation, now, candidate);
        if (job.ExecuteNonQuery() != 1) return false;
        Execute(tx, "INSERT OR IGNORE INTO releases VALUES($p0,$p1,0,'mechanical',NULL)", lease.Project, scope);
        using var update = Cmd(tx, """
            UPDATE releases SET revision=revision+1, previous_bundle=current_bundle,current_bundle=$p3
            WHERE project=$p0 AND scope=$p1 AND revision=$p2
            """, lease.Project, scope, revision, candidate);
        if (update.ExecuteNonQuery() != 1) return false;
        tx.Commit();
        return true;
    }
    public bool Rollback(string project, string scope, long revision)
    {
        using var tx = db.BeginTransaction();
        using var update = Cmd(tx, """
          UPDATE releases SET revision=revision+1,current_bundle=previous_bundle,previous_bundle=NULL
          WHERE project=$p0 AND scope=$p1 AND revision=$p2 AND previous_bundle IS NOT NULL
          """, project, scope, revision);
        if (update.ExecuteNonQuery() != 1) return false;
        tx.Commit();
        return true;
    }
    public string Backup(string root)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".db");
        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        dest.Open(); db.BackupDatabase(dest);
        Check(dest);
        return path;
    }
    static void Check(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check";
        if (!Equals(cmd.ExecuteScalar(), "ok")) throw new InvalidDataException("Bad backup");
        cmd.CommandText = "PRAGMA foreign_key_check";
        if (cmd.ExecuteScalar() != null) throw new InvalidDataException("Broken reference");
        cmd.CommandText = "PRAGMA user_version";
        if (!Equals(cmd.ExecuteScalar(), 3L)) throw new InvalidDataException("Wrong schema");
    }
    public static void RestoreIsolated(string backup, string freshRoot)
    {
        var path = Path.Combine(freshRoot, "experience.db");
        if (Directory.Exists(freshRoot) || File.Exists(freshRoot)) throw new IOException("Restore requires a new directory");
        using var src = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backup,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        src.Open(); Check(src);
        Directory.CreateDirectory(freshRoot);
        using (File.Open(path, FileMode.CreateNew)) { }
        using var dest = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        dest.Open(); src.BackupDatabase(dest); Check(dest);
        using var reset = dest.CreateCommand();
        reset.CommandText = "UPDATE jobs SET owner=NULL,generation=generation+1,status='Paused',lease_until=NULL WHERE status IN ('Running','Evaluating');";
        reset.ExecuteNonQuery();
    }
}
