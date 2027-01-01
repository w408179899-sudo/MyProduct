using System.Text.Json;
using AIEngine.Core;
namespace AIEngine.Data;

public sealed partial class ExperienceStore
{
    sealed record Receipt(string Input, AdminResult Result);
    public WorkItem[] Work(string project)
    {
        using var tx = db.BeginTransaction(deferred: true);
        var rows = new List<WorkItem>();
        foreach (var sql in new[]{
            "SELECT 'dataset',dataset,'Frozen',0,manifest FROM datasets WHERE project=$p0 ORDER BY rowid DESC LIMIT 100",
            "SELECT 'job',id,status,generation,coalesce(json_extract(case when json_valid(config) then config else '{}' end,'$.id'),'') || ' ' || coalesce(checkpoint,'') FROM jobs WHERE project=$p0 ORDER BY rowid DESC LIMIT 100",
            "SELECT 'release',scope,current_bundle,revision,coalesce(previous_bundle,'') FROM releases WHERE project=$p0 LIMIT 100"})
        {
            using var cmd = Cmd(tx, sql, project);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4)));
        }
        return rows.ToArray();
    }

    public AdminResult Command(AdminRequest r)
    {
        if (r.Protocol != 1 || r.CommandId == Guid.Empty || r.Id == Guid.Empty || string.IsNullOrWhiteSpace(r.Project) ||
           string.IsNullOrWhiteSpace(r.Scope) || r.ExpectedRevision < 0 || r.Method is not ("submit" or "pause" or "resume" or "rollback"))
            throw new ArgumentException("Invalid command envelope");
        using var tx = db.BeginTransaction();
        string key = "command/" + r.CommandId.ToString("N");
        var input = JsonSerializer.Serialize(r with { Id = Guid.Empty });
        if (Scalar(tx, "SELECT manifest FROM revisions WHERE project=$p0 AND scope=$p1 AND revision=1", r.Project, key) is string prior)
        {
            var old = JsonSerializer.Deserialize<Receipt>(prior)!;
            return old.Input == input ? old.Result : new("Conflict", old.Result.Revision, "", "Command ID reused with different content");
        }
        AdminResult Apply()
        {
            if (r.Method == "submit")
            {
                if (r.ExpectedRevision != 0 || Scalar(tx, "SELECT 1 FROM datasets WHERE project=$p0 AND dataset=$p1", r.Project, r.Scope) == null)
                    return new("Conflict", 0, "", "Select a frozen dataset");
                string config = JsonSerializer.Serialize(new JobConfig(r.Project, r.Scope));
                string job = Guid.NewGuid().ToString("N");
                Execute(tx, "INSERT OR IGNORE INTO jobs(id,project,dedup,status,config) VALUES($p0,$p1,$p2,'Ready',$p2)", job, r.Project, config);
                using var find = Cmd(tx, "SELECT id,generation FROM jobs WHERE project=$p0 AND dedup=$p1 AND status NOT IN ('Verified','Rejected','Archived')", r.Project, config);
                using var reader = find.ExecuteReader();
                if (!reader.Read()) throw new InvalidOperationException("No active job");
                return new("OK", reader.GetInt64(1), reader.GetString(0), "");
            }
            bool release = r.Method == "rollback";
            if (release && string.IsNullOrWhiteSpace(r.Args)) return new("Invalid", r.ExpectedRevision, "", "Rollback reason required");
            string sql = r.Method switch
            {
                "pause" => """
                    UPDATE jobs SET generation=generation+1,owner=NULL,lease_until=NULL,status='Paused'
                    WHERE project=$p0 AND id=$p1 AND generation=$p2 AND status IN ('Ready','Running','Evaluating','Retry')
                    """,
                "resume" => """
                    UPDATE jobs SET generation=generation+1,status='Ready',attempt=0,owner=NULL,lease_until=NULL
                    WHERE project=$p0 AND id=$p1 AND generation=$p2 AND status IN ('Paused','Retry')
                    """,
                _ => """
                    UPDATE releases SET revision=revision+1,current_bundle=previous_bundle,previous_bundle=NULL
                    WHERE project=$p0 AND scope=$p1 AND revision=$p2 AND previous_bundle IS NOT NULL
                    """
            };
            using var update = Cmd(tx, sql, r.Project, r.Scope, r.ExpectedRevision);
            if (update.ExecuteNonQuery() == 1) return new("OK", r.ExpectedRevision + 1, r.Scope, "");
            var rev = Scalar(tx, release ? "SELECT revision FROM releases WHERE project=$p0 AND scope=$p1" :
                "SELECT generation FROM jobs WHERE project=$p0 AND id=$p1", r.Project, r.Scope) as long?;
            return new("Conflict", rev ?? 0, "", "Reload state before issuing a new command");
        }
        var result = Apply();
        Execute(tx, "INSERT INTO revisions VALUES($p0,$p1,1,$p2)", r.Project, key, JsonSerializer.Serialize(new Receipt(input, result)));
        tx.Commit();
        return result;
    }

    public (string Id, JobConfig Task)? NextReady(long now, string autoProject = "", string autoManifest = "")
    {
        using var tx = db.BeginTransaction(deferred: true);
        using var q = Cmd(tx, """
            SELECT id,config FROM jobs WHERE (status='Ready' OR (status IN ('Running','Evaluating','Retry') AND lease_until<=$p0))
            AND json_extract(CASE WHEN json_valid(config) THEN config ELSE '{}' END,'$.algorithm')='clone-v1'
            AND ($p1='' OR (project=$p1 AND EXISTS(
                SELECT 1 FROM datasets d WHERE d.project=jobs.project AND d.manifest=$p2 AND d.dataset LIKE 'auto-%'
                AND d.dataset=json_extract(CASE WHEN json_valid(config) THEN config ELSE '{}' END,'$.id'))))
            ORDER BY rowid LIMIT 1
            """, now, autoProject, autoManifest);
        using var r = q.ExecuteReader();
        return r.Read() ? (r.GetString(0), JsonSerializer.Deserialize<JobConfig>(r.GetString(1))!) : null;
    }
}
