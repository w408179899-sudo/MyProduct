using System.Text.Json;
using Microsoft.Data.Sqlite;
using AIEngine.Core;
namespace AIEngine.Data;

public sealed partial class ExperienceStore
{
    KnowledgeState CurrentKnowledge(SqliteTransaction tx, string project, string manifest)
    {
        string? raw = Scalar(tx, "SELECT manifest FROM revisions WHERE project=$p0 AND scope=$p1 ORDER BY revision DESC LIMIT 1", project, "knowledge/" + manifest) as string;
        return raw == null ? new(project, manifest, 0, []) : JsonSerializer.Deserialize<KnowledgeState>(raw)!;
    }
    public KnowledgeState Knowledge(string project, string manifest)
    {
        using var tx = db.BeginTransaction(deferred: true);
        return CurrentKnowledge(tx, project, manifest);
    }

    public KnowledgeDiff InspectKnowledge(string project, string manifest, string root, string index, string? expected = null)
    {
        using var tx = db.BeginTransaction(deferred: expected == null);
        var diff = Inspect(tx, project, manifest, root, index, expected);
        tx.Commit();
        return diff;
    }
    KnowledgeDiff Inspect(SqliteTransaction tx, string project, string manifest, string root, string index, string? expected)
    {
        var prior = CurrentKnowledge(tx, project, manifest);
        string raw = Scalar(tx, "SELECT content FROM manifests WHERE project=$p0 AND manifest=$p1", project, manifest) as string
            ?? throw new InvalidDataException("Import the project manifest first");
        var models = new List<string>();
        using (var cmd = Cmd(tx, """
            SELECT candidate FROM evaluations WHERE project=$p0 AND scope=$p1
            UNION SELECT current_bundle FROM releases WHERE project=$p0 AND scope=$p1 AND current_bundle!='mechanical'
            ORDER BY 1
            """, project, prior.Scope))
        using (var r = cmd.ExecuteReader()) while (r.Read()) models.Add(r.GetString(0));
        var diff = KnowledgeReader.Preview(root, index, new SchemaCatalog(raw), prior, models.ToArray());
        if (expected != null)
        {
            if (expected != diff.Digest) throw new InvalidOperationException("Preview changed, review again");
            if (diff.Candidate.Revision != prior.Revision) CommitKnowledge(tx, diff.Candidate);
        }
        return diff;
    }
    void CommitKnowledge(SqliteTransaction tx, KnowledgeState state)
    {
        Execute(tx, "INSERT INTO revisions VALUES($p0,$p1,$p2,$p3)", state.Project, "knowledge/" + state.Manifest, state.Revision, JsonSerializer.Serialize(state));
        // Invalidate both pointers. An older model cannot be restored by a stale rollback request.
        Execute(tx, """
          UPDATE releases SET revision=revision+1,current_bundle='mechanical',previous_bundle=NULL
          WHERE project=$p0 AND scope=$p1 AND (current_bundle!='mechanical' OR previous_bundle IS NOT NULL)
          """, state.Project, state.Scope);
        Execute(tx, """
          UPDATE jobs SET status=$p2,generation=generation+1,owner=NULL,lease_until=NULL
          WHERE project=$p0 AND status IN ('Ready','WaitingForCapability','Running','Evaluating','Retry')
          AND dedup NOT LIKE 'watch/clone-v1/%'
          AND json_extract(CASE WHEN json_valid(config) THEN config ELSE '{}' END,'$.id')
              IN (SELECT dataset FROM datasets WHERE project=$p0 AND manifest=$p1)
          """, state.Project, state.Manifest, state.Ready ? "Ready" : "WaitingForCapability");
    }
    public KnowledgeState ReviewKnowledge(string project, string manifest, string id, long expected, string operation, string evidence)
    {
        using var tx = db.BeginTransaction();
        var result = Review(tx, project, manifest, id, expected, operation, evidence);
        tx.Commit();
        return result;
    }
    KnowledgeState Review(SqliteTransaction tx, string project, string manifest, string id, long expected, string operation, string evidence)
    {
        var state = CurrentKnowledge(tx, project, manifest);
        if (state.Revision != expected) throw new InvalidOperationException("Stale knowledge revision");
        var items = state.Items.ToDictionary(x => x.Rule.Id);
        var current = items.GetValueOrDefault(id) ?? throw new InvalidDataException("Unknown knowledge");
        if (current.Status == "Archived" || string.IsNullOrWhiteSpace(evidence) ||
            evidence.Length > 160 && !(operation == "dispute" && evidence.StartsWith("event:", StringComparison.Ordinal) && evidence.Length <= Wire.MaxBytes))
            throw new InvalidDataException("Expected active item and evidence ID");
        bool usable = current.SourceDigest != null && current.Missing.Length == 0 && current.Rule.DependsOn.All(x => items[x].Status == "Verified");
        long revision = checked(expected + 1);
        var next = operation switch
        {
            "test" when usable && current.Status is "Proposed" or "Stale" or "Disputed" =>
                current with { Status = "Testing", EvidenceIds = [evidence] },
            "verify" when usable && current.Status == "Testing" && !current.EvidenceIds.Contains(evidence) && !current.Counterexamples.Contains(evidence) =>
                current with { Status = "Verified", EvidenceIds = [.. current.EvidenceIds, evidence], LastVerified = revision },
            "dispute" => current with { Status = "Disputed", Counterexamples = [.. current.Counterexamples, evidence] },
            _ => throw new InvalidOperationException("Required source, fields, evidence or verified dependencies missing")
        };
        items[id] = next with { Revision = revision };
        if (operation == "dispute")
        {
            var changed = new HashSet<string> { id };
            while (true)
            {
                var dependents = items.Values.Where(i => i.Status != "Archived" && !changed.Contains(i.Rule.Id) && i.Rule.DependsOn.Any(changed.Contains)).ToArray();
                if (dependents.Length == 0) break;
                foreach (var dep in dependents)
                {
                    changed.Add(dep.Rule.Id);
                    items[dep.Rule.Id] = dep with { Revision = revision, Status = "Stale", LastVerified = null, EvidenceIds = [] };
                }
            }
        }
        var result = state with { Revision = revision, Items = items.Values.ToArray() };
        CommitKnowledge(tx, result);
        return result;
    }
    public AdminResult KnowledgeCommand(AdminRequest r, string manifest, string root, string index)
    {
        if (r.Protocol != 1 || r.CommandId == Guid.Empty || r.Id == Guid.Empty || r.Scope != manifest ||
           r.Method is not ("knowledge-apply" or "knowledge-test" or "knowledge-verify" or "knowledge-dispute"))
            throw new ArgumentException("Invalid knowledge command");
        using var tx = db.BeginTransaction();
        string key = "command/" + r.CommandId.ToString("N");
        var input = JsonSerializer.Serialize(r with { Id = Guid.Empty });
        if (Scalar(tx, "SELECT manifest FROM revisions WHERE project=$p0 AND scope=$p1 AND revision=1", r.Project, key) is string raw)
        {
            var prior = JsonSerializer.Deserialize<Receipt>(raw)!;
            return prior.Input == input ? prior.Result : new("Conflict", prior.Result.Revision, "", "Command ID reused");
        }
        var current = CurrentKnowledge(tx, r.Project, manifest);
        AdminResult reply;
        if (current.Revision != r.ExpectedRevision)
            reply = new("Conflict", current.Revision, "", "Reload knowledge");
        else
        {
            var diff = Inspect(tx, r.Project, manifest, root, index, null);
            if (diff.Digest != r.Digest || r.Method != "knowledge-apply" && diff.Affected.Length != 0)
                reply = new("Conflict", current.Revision, "", "Review the latest index first");
            else if (r.Method == "knowledge-apply")
            {
                if (diff.Candidate.Revision != current.Revision) CommitKnowledge(tx, diff.Candidate);
                reply = new("OK", diff.Candidate.Revision, manifest, "");
            }
            else
            {
                var state = Review(tx, r.Project, manifest, r.Dataset, current.Revision, r.Method["knowledge-".Length..], r.Args);
                reply = new("OK", state.Revision, manifest, "");
            }
        }
        Execute(tx, "INSERT INTO revisions VALUES($p0,$p1,1,$p2)", r.Project, key, JsonSerializer.Serialize(new Receipt(input, reply)));
        tx.Commit();
        return reply;
    }
    public bool DeferForKnowledge(Lease lease, long now)
    {
        using var tx = db.BeginTransaction();
        using var q = Cmd(tx, """
          UPDATE jobs SET status='WaitingForCapability',owner=NULL,lease_until=NULL
          WHERE project=$p0 AND id=$p1 AND owner=$p2 AND generation=$p3 AND status='Running' AND lease_until>$p4
          """, lease.Project, lease.Job, lease.Owner, lease.Generation, now);
        if (q.ExecuteNonQuery() != 1) return false;
        tx.Commit();
        return true;
    }
}
