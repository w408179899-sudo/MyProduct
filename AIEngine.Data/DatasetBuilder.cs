using AIEngine.Core;
using System.Text.Json;

namespace AIEngine.Data;

public sealed record Example(string Root, string Episode, string Source, string State, string[] Candidates,
    string Action, long CostMs, string Next, string[] Lineage,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Ancestor = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] RiskOutcome? Risk = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] EpisodeOutcome? Outcome = null);
public sealed record Discovery(string JobId, string Status, string? Dataset, string[] Missing);
public sealed record Dataset(string Id, string Project, string Manifest, Example[] Rows, FeatureSpec? Features = null);

public sealed partial class ExperienceStore
{
    public Dataset Freeze(string project, string manifestId, string id) =>
        BuildDataset(project, manifestId, id) ?? throw new InvalidDataException("Insufficient: require at least three independent roots");

    public Dataset? PendingTraining(string project, string manifestId) => BuildDataset(project, manifestId, null);

    Dataset? BuildDataset(string project, string manifestId, string? id)
    {
        using var tx = db.BeginTransaction();
        var result = BuildDataset(tx, project, manifestId, id, out _, out _);
        tx.Commit();
        return result;
    }

    // Discovery, dataset freeze and activation of the same waiting job share the write transaction.
    public Discovery? Discover(string manifestSource)
    {
        var catalog = new SchemaCatalog(manifestSource);
        var project = catalog.Project;
        var manifestId = catalog.Id;
        using var tx = db.BeginTransaction();
        var digest = Hash(Utf8.GetBytes(manifestSource));
        Execute(tx, "INSERT OR IGNORE INTO manifests VALUES($p0,$p1,$p2,$p3)", project, manifestId, manifestSource, digest);
        if (!Equals(digest, Scalar(tx, "SELECT digest FROM manifests WHERE project=$p0 AND manifest=$p1", project, manifestId)))
            throw new InvalidDataException("manifest:changed without new ID");
        var data = BuildDataset(tx, project, manifestId, null, out var wait, out var missing);
        string key = "watch/clone-v1/" + manifestId;
        string? Find(string dedup) => Scalar(tx, "SELECT id FROM jobs WHERE project=$p0 AND dedup=$p1 AND status NOT IN ('Verified','Rejected','Archived')", project, dedup) as string;
        string? waiting = Find(key);
        string job = waiting ?? Guid.NewGuid().ToString("N");
        if (data == null && wait != null)
        {
            var descriptor = JsonSerializer.Serialize(new { id = manifestId, watch = true, missing });
            if (waiting == null) Execute(tx, "INSERT INTO jobs(id,project,dedup,status,config) VALUES($p0,$p1,$p2,$p3,$p4)", job, project, key, wait, descriptor);
            else Execute(tx, "UPDATE jobs SET status=$p2,config=$p3 WHERE project=$p0 AND id=$p1", project, job, wait, descriptor);
            tx.Commit();
            return new(job, wait, null, missing);
        }
        var config = data == null ? null : JsonSerializer.Serialize(new JobConfig(project, data.Id));
        var active = config == null ? null : Find(config);
        if (waiting != null && (data == null || active != null))
            Execute(tx, "UPDATE jobs SET status='Archived' WHERE project=$p0 AND id=$p1", project, job);
        if (data == null) { tx.Commit(); return null; }
        if (active == null)
        {
            // Only supersede automatic, untouched queue entries. A claim or a user command fences this update.
            Execute(tx, """
                UPDATE jobs SET status='Archived',generation=generation+1
                WHERE project=$p0 AND status='Ready' AND owner IS NULL AND attempt=0
                AND EXISTS (SELECT 1 FROM revisions r WHERE r.project=jobs.project AND r.scope=$p1 || '/' || jobs.id
                    AND r.manifest=jobs.id AND r.revision=jobs.generation)
                """, project, key);
            if (waiting == null) Execute(tx, "INSERT INTO jobs(id,project,dedup,status,config) VALUES($p0,$p1,$p2,'Ready',$p2)", job, project, config!);
            else Execute(tx, "UPDATE jobs SET status='Ready',generation=generation+1,dedup=$p2,config=$p2 WHERE project=$p0 AND id=$p1", project, job, config!);
            Execute(tx, """
                INSERT INTO revisions(project,scope,revision,manifest)
                SELECT project,$p2 || '/' || id,generation,id FROM jobs WHERE project=$p0 AND id=$p1
                """, project, job, key);
        }
        else job = active;
        var status = (string)Scalar(tx, "SELECT status FROM jobs WHERE project=$p0 AND id=$p1", project, job)!;
        tx.Commit();
        return new(job, status, data.Id, []);
    }

    Dataset? BuildDataset(Microsoft.Data.Sqlite.SqliteTransaction tx, string project, string manifestId, string? id, out string? wait, out string[] missing)
    {
        wait = null;
        missing = [];
        var manifest = Scalar(tx, "SELECT content FROM manifests WHERE project=$p0 AND manifest=$p1", project, manifestId) as string
            ?? throw new InvalidDataException("No manifest");
        var descriptor = Wire.Parse(manifest);
        long window = descriptor.GetProperty("maxTransitionMs").GetInt64();
        string[] required = descriptor.TryGetProperty("trainingRequires", out var names) ? names.EnumerateArray().Select(x => x.GetString()!).ToArray() : [];
        var absent = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<JsonElement>();
        using (var q = Cmd(tx, """
           SELECT e.payload FROM events e WHERE project=$p0 AND json_extract(e.payload,'$.manifest')=$p1
           AND NOT EXISTS (SELECT 1 FROM events x JOIN conflicts c ON c.project=x.project AND c.eid=x.eid
             WHERE e.project=x.project AND e.instance=x.instance AND e.session=x.session AND e.episode=x.episode)
           ORDER BY instance,session,episode,stream,seq
           """, project, manifestId))
        using (var reader = q.ExecuteReader())
            while (reader.Read()) all.Add(Wire.Parse(reader.GetString(0)));
        var parents = new Dictionary<string, string>();
        foreach (var start in all.Where(e => e.S("event") == "EpisodeStart").Select(e => e.GetProperty("payload")))
        {
            if (!start.TryGetProperty("ancestor", out var ancestor)) continue;
            var key = start.S("root");
            string parent = ancestor.GetString()!;
            if (!parents.TryAdd(key, parent) && parents[key] != parent) throw new InvalidDataException("Conflicting trajectory ancestry");
        }
        string Origin(string root)
        {
            var visited = new HashSet<string>();
            while (parents.TryGetValue(root, out var parent))
            {
                if (!visited.Add(root)) throw new InvalidDataException("Cyclic trajectory ancestry");
                root = parent;
            }
            foreach (var key in visited) parents[key] = root;
            return root;
        }
        var firstSeen = all.Where(e => e.S("event") == "EpisodeStart")
            .GroupBy(e => Origin(e.GetProperty("payload").S("root")))
            .ToDictionary(g => g.Key, g => g.Min(e => e.GetProperty("utc").GetDateTimeOffset()));
        var data = new List<Example>();
        var evidenceKeys = new List<string>();
        foreach (var group in all.GroupBy(e => (e.S("instance"), e.S("session"), e.S("episode"))))
        {
            var rows = group.ToArray();
            var starts = rows.Where(e => e.S("event") == "EpisodeStart").ToArray();
            if (starts.Length != 1) continue;
            var leaf = starts[0].GetProperty("payload").S("root");
            var root = Origin(leaf);
            var replay = Correlator.Build(rows, window);
            if (replay.Transitions > 0) evidenceKeys.AddRange(rows.Select(e => e.S("eid")));
            var labels = new OutcomeLabels(descriptor, rows, replay);
            int offset = data.Count;
            var payload = rows.ToDictionary(e => e.S("eid"), e => e.GetProperty("payload"));
            foreach (var sample in replay.Samples)
            {
                var ids = sample.EventIds;
                var decision = payload[ids[1]];
                if (required.Length > 0)
                {
                    var state = payload[ids[0]].GetProperty("state");
                    var next = payload[ids[3]].GetProperty("state");
                    bool Known(JsonElement row, string field) => row.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null;
                    var unknown = required.Where(key => !Known(state, key) || !Known(next, key)).ToArray();
                    if (unknown.Length > 0) { absent.UnionWith(unknown); continue; }
                }
                var candidates = decision.GetProperty("candidates").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal).ToArray();
                data.Add(new(root, ids[1], labels.Source(ids[1]), payload[ids[0]].GetProperty("state").GetRawText(),
                    candidates, sample.Action, sample.CostMs, payload[ids[3]].GetProperty("state").GetRawText(), ids, root == leaf ? null : root, labels.Risk(ids)));
            }
            if (data.Count - offset == replay.Decisions && labels.Return() is { } outcome)
            {
                data[offset] = data[offset] with { Outcome = outcome };
            }
        }
        var groups = data.Select(x => x.Root).Distinct().OrderBy(x => firstSeen[x]).ThenBy(x => x, StringComparer.Ordinal).ToArray();
        if (groups.Length < 3)
        {
            missing = absent.Order(StringComparer.Ordinal).ToArray();
            wait = missing.Length > 0 ? "WaitingForCapability" : "WaitingForData";
            return null;
        }
        if (id == null)
        {
            // Include feedback revisions and derived labels, not just the segment cursor.
            var knowledge = CurrentKnowledge(tx, project, manifestId);
            if (!knowledge.Ready)
            {
                wait = "WaitingForCapability";
                missing = knowledge.Items.Where(x => x.Status != "Archived").SelectMany(x => x.Missing).Distinct().Order(StringComparer.Ordinal).ToArray();
                return null;
            }
            id = "auto-" + Hash(knowledge.Revision == 0
                ? JsonSerializer.SerializeToUtf8Bytes(new { project, manifestId, recipe = "clone-v1/encoding-1/time-split-1", groups, evidenceKeys, data })
                : JsonSerializer.SerializeToUtf8Bytes(new { project, manifestId, recipe = "clone-v1/encoding-1/time-split-1", groups, evidenceKeys, knowledge.Revision, data }));
            if (Scalar(tx, "SELECT 1 FROM evaluations WHERE project=$p0 AND dataset=$p1 AND scope=$p2",
                    project, id, "clone-v1/" + manifestId) != null) return null;
            if (Scalar(tx, "SELECT 1 FROM datasets WHERE project=$p0 AND dataset=$p1", project, id) != null)
                return new(id, project, manifestId, data.ToArray(), FeatureSpec.From(descriptor));
        }
        Execute(tx, "INSERT INTO datasets VALUES($p0,$p1,$p2,$p3)", project, id, manifestId, DateTimeOffset.UtcNow.ToString("O"));
        int train = Math.Clamp(groups.Length * 6 / 10, 1, groups.Length - 2);
        int valid = Math.Clamp(groups.Length * 8 / 10, train + 1, groups.Length - 1);
        for (int n = 0; n < groups.Length; n++)
            Execute(tx, "INSERT INTO splits VALUES($p0,$p1,$p2,$p3)", project, id, groups[n], n < train ? "train" : n < valid ? "validation" : "test");
        foreach (var row in data)
        {
            Execute(tx, "INSERT INTO samples VALUES($p0,$p1,$p2,$p3,'transition','confirmed',$p4)",
                project, id, row.Episode, row.Root, JsonSerializer.Serialize(row));
            var evidence = row.Lineage.AsEnumerable();
            if (row.Risk is { } risk) evidence = evidence.Append(risk.Observation);
            if (row.Outcome is { } outcome) evidence = evidence.Append(outcome.TerminalEvent).Concat(outcome.Rewards.Select(x => x.EventId));
            foreach (var eid in evidence.Distinct()) Execute(tx, "INSERT INTO lineage VALUES($p0,$p1,$p2,$p3)", project, id, row.Episode, eid);
        }
        return new(id, project, manifestId, data.ToArray(), FeatureSpec.From(descriptor));
    }

    public string ResolveProject(string dataset)
    {
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = Cmd(tx, "SELECT project FROM datasets WHERE dataset=$p0 LIMIT 2", dataset);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidDataException("Dataset not found");
        string result = r.GetString(0);
        if (r.Read()) throw new ArgumentException("Ambiguous dataset, specify --project");
        return result;
    }

    public Dataset Partition(string project, string id, string part, Action? check = null)
    {
        if (part is not ("train" or "validation" or "test")) throw new ArgumentException("Unknown partition");
        using var tx = db.BeginTransaction(deferred: true);
        var manifest = Scalar(tx, "SELECT manifest FROM datasets WHERE project=$p0 AND dataset=$p1", project, id) as string
            ?? throw new InvalidDataException("Unknown dataset");
        var features = FeatureSpec.From(Wire.Parse((string)Scalar(tx, "SELECT content FROM manifests WHERE project=$p0 AND manifest=$p1", project, manifest)!));
        using var q = Cmd(tx, """
            SELECT s.label_json FROM samples s JOIN splits p USING(project,dataset,root_id)
            WHERE s.project=$p0 AND s.dataset=$p1 AND p.part=$p2 ORDER BY s.sample
            """, project, id, part);
        using var reader = q.ExecuteReader();
        List<Example> list = [];
        while (reader.Read()) { if (list.Count % 128 == 0) check?.Invoke(); list.Add(JsonSerializer.Deserialize<Example>(reader.GetString(0))!); }
        return new(id, project, manifest, list.ToArray(), features);
    }
}
