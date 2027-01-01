using AIEngine.Core;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;

namespace AIEngine.Data;

public sealed record Rating(string Case, string Reviewer, bool Abstain, int? Consistency, int? Correction, int? Coherence, int? Adaptation);
public sealed record ReviewStep(Dictionary<string, JsonElement> State, string Action, Dictionary<string, JsonElement> After);
public sealed record ReviewCase(string Id, ReviewStep[] Steps);
public sealed record ReviewPacket(string Id, ReviewCase[] Cases);
public sealed record ReviewSummary(string Status, int Cases, int Rated, int Abstentions, int Missing, int Reviewers,
    double? MeanAbsoluteDisagreement, Dictionary<string, double[]> Scores);

public sealed partial class ExperienceStore
{
    static readonly JsonSerializerOptions ReviewOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true
    };
    sealed record ReviewKey(string Project, string Dataset, string Id, string Digest, Dictionary<string, string> Sources);
    public object CreateReview(string project, string dataset, string output)
    {
        var held = Partition(project, dataset, "test");
        var training = Partition(project, dataset, "train");
        var validation = Partition(project, dataset, "validation");
        var used = training.Rows.Concat(validation.Rows).Select(r => r.Ancestor ?? r.Root).ToHashSet();
        if (held.Rows.Any(r => used.Contains(r.Ancestor ?? r.Root))) throw new InvalidDataException("Overlapping review roots");
        var manifest = Wire.Parse(ManifestSource(project, held.Manifest));
        if (!manifest.TryGetProperty("review", out var review)) throw new InvalidDataException("No review authorization");
        var fields = review.GetProperty("fields").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var sessions = review.GetProperty("sessions").EnumerateArray().Select(x => x.GetString()!).ToHashSet();
        var actions = review.GetProperty("actions");
        if (fields.Length == 0 || fields.Any(name => manifest.GetProperty("features").GetProperty(name).S("type") == "string") ||
            fields.Distinct().Count() != fields.Length) throw new InvalidDataException("Expected approved numeric/boolean fields");
        Dictionary<string, JsonElement> Project(string raw)
        {
            var state = Wire.Parse(raw);
            return fields.ToDictionary(name => name, name => state.TryGetProperty(name, out var p) ? p : Wire.Parse("null"));
        }
        var sources = new Dictionary<string, string>();
        var cards = new List<ReviewCase>();
        using var tx = db.BeginTransaction(deferred: true);
        using (var prior = Cmd(tx, """
            SELECT DISTINCT e.session FROM lineage l JOIN samples s USING(project,dataset,sample)
            JOIN splits p USING(project,dataset,root_id)
            JOIN events e ON e.project=l.project AND e.eid=l.eid
            WHERE l.project=$p0 AND l.dataset=$p1 AND p.part!='test'
            """, project, dataset))
        using (var r = prior.ExecuteReader()) while (r.Read()) sessions.Remove(r.GetString(0));
        using var q = Cmd(tx, """
            SELECT e.instance,e.session,e.episode,e.eid,c.eid FROM lineage l
            JOIN samples s USING(project,dataset,sample)
            JOIN splits p USING(project,dataset,root_id)
            JOIN events e ON e.project=l.project AND e.eid=l.eid
            LEFT JOIN conflicts c ON c.project=e.project AND c.eid=e.eid
            WHERE l.project=$p0 AND l.dataset=$p1 AND p.part='test'
            """, project, dataset);
        var locations = new Dictionary<string, (string Instance, string Session, string Episode)>();
        using (var reader = q.ExecuteReader()) while (reader.Read())
        {
            if (!reader.IsDBNull(4)) throw new InvalidDataException("Conflicting evidence");
            locations[reader.GetString(3)] = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }
        foreach (var group in held.Rows.GroupBy(x => locations[x.Episode]))
        {
            var key = group.Key;
            if (!sessions.Contains(key.Session)) continue;
            var byId = group.ToDictionary(r => r.Episode);
            var sourcesInEpisode = group.Select(x => x.Source).Distinct().ToArray();
            if (sourcesInEpisode.Length != 1 || sourcesInEpisode[0] is not ("ai" or "human" or "mechanical")) continue;
            var report = ReplayAt(tx, project, key.Session, key.Episode, key.Instance);
            if (report.TerminalLabels != 1 || report.Decisions != byId.Count || report.Samples.Length != byId.Count ||
                report.Samples.Any(x => !byId.TryGetValue(x.EventIds[1], out var sample) || !x.EventIds.SequenceEqual(sample.Lineage))) continue;
            var samples = report.Samples;
            if (samples.Zip(samples.Skip(1)).Any(pair => pair.First.After != pair.Second.Before)) continue;
            var id = Guid.NewGuid().ToString("N");
            sources[id] = sourcesInEpisode[0];
            cards.Add(new(id, samples.Select(t =>
            {
                var row = byId[t.EventIds[1]];
                return new ReviewStep(Project(row.State), actions.S(row.Action), Project(row.Next));
            }).ToArray()));
        }
        if (!sources.ContainsValue("human") || !sources.ContainsValue("ai"))
            return new { status = "unverified", reason = "Need authorized human and AI episodes in test partition" };
        tx.Commit();
        var entries = cards.ToArray();
        RandomNumberGenerator.Shuffle(entries.AsSpan());
        var packet = new ReviewPacket(Guid.NewGuid().ToString("N"), entries);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(packet, ReviewOptions);
        var digest = Bundle.Digest(bytes);
        var keyFile = new ReviewKey(project, dataset, packet.Id, digest, sources);
        var path = Path.GetFullPath(output);
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Choose a new review directory");
        var staging = Directory.CreateDirectory(path + "." + packet.Id).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(staging, "reviewer")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "cases.json"), bytes);
        File.WriteAllText(Path.Combine(folder, "ratings.json"), JsonSerializer.Serialize(entries.Select(x =>
            new Rating(x.Id, "", false, null, null, null, null)), ReviewOptions));
        using var save = db.BeginTransaction();
        Execute(save, "INSERT INTO revisions VALUES($p0,$p1,1,$p2)", project, "review-key/" + packet.Id, JsonSerializer.Serialize(keyFile, ReviewOptions));
        save.Commit();
        Directory.Move(staging, path);
        return new { status = "unverified", packet.Id, count = entries.Length, digest };
    }

    public ReviewSummary ScoreReview(string project, string dataset, string directory, string ratingsFile)
    {
        static T Read<T>(string file) where T : class => Wire.Parse(File.ReadAllText(file)).Deserialize<T>(ReviewOptions)
            ?? throw new InvalidDataException("Missing review input");
        var bytes = File.ReadAllBytes(Path.Combine(directory, "reviewer", "cases.json"));
        var packet = Wire.Parse(Utf8.GetString(bytes)).Deserialize<ReviewPacket>(ReviewOptions) ?? throw new InvalidDataException("Missing cases");
        using var tx = db.BeginTransaction();
        var raw = Scalar(tx, "SELECT manifest FROM revisions WHERE project=$p0 AND scope=$p1 AND revision=1", project, "review-key/" + packet.Id) as string
            ?? throw new InvalidDataException("Unknown review packet");
        var secret = JsonSerializer.Deserialize<ReviewKey>(raw, ReviewOptions)!;
        if (secret.Project != project || secret.Dataset != dataset || secret.Digest != Bundle.Digest(bytes) ||
            Scalar(tx, "SELECT 1 FROM lineage JOIN conflicts USING(project,eid) WHERE project=$p0 AND dataset=$p1 LIMIT 1", project, dataset) != null)
            throw new InvalidDataException("Changed review evidence");
        if (packet.Id != secret.Id || !packet.Cases.Select(x => x.Id).ToHashSet().SetEquals(secret.Sources.Keys))
            throw new InvalidDataException("Review key mismatch");
        var rows = Read<Rating[]>(ratingsFile);
        static int?[] Values(Rating r) => [r.Consistency, r.Correction, r.Coherence, r.Adaptation];
        var seen = new HashSet<(string, string)>();
        foreach (var r in rows)
            if (r == null || !secret.Sources.ContainsKey(r.Case) || string.IsNullOrWhiteSpace(r.Reviewer) ||
                r.Reviewer.Length > 80 || !seen.Add((r.Case, r.Reviewer.Trim().ToUpperInvariant())) ||
                Values(r).Any(v => r.Abstain ? v != null : v is null or < 1 or > 5)) throw new InvalidDataException("Invalid or duplicate rating");
        var valid = rows.Where(r => !r.Abstain).GroupBy(r => r.Case).ToArray();
        double disagreement = 0; long pairs = 0;
        foreach (var group in valid)
        {
            var members = group.ToArray();
            for (int i = 0; i < members.Length; i++) for (int j = 0; j < i; j++)
            {
                disagreement += Values(members[i]).Zip(Values(members[j]), (a, b) => Math.Abs(a!.Value - b!.Value)).Average();
                pairs++;
            }
        }
        var scores = valid.GroupBy(g => secret.Sources[g.Key]).ToDictionary(g => g.Key, g => Enumerable.Range(0, 4)
            .Select(i => g.Average(c => c.Average(r => Values(r)[i]!.Value))).ToArray());
        bool reviewed = valid.Length == secret.Sources.Count && valid.All(g => g.Count() >= 2) && scores.ContainsKey("human") && scores.ContainsKey("ai");
        var report = new ReviewSummary(reviewed ? "reviewed" : "unverified", secret.Sources.Count, valid.Length, rows.Count(x => x.Abstain),
            secret.Sources.Count - valid.Length, rows.Select(r => r.Reviewer.Trim().ToUpperInvariant()).Distinct().Count(),
            pairs == 0 ? null : disagreement / pairs, scores);
        var digest = Bundle.Digest(JsonSerializer.SerializeToUtf8Bytes(rows.OrderBy(x => x.Case, StringComparer.Ordinal).ThenBy(x => x.Reviewer, StringComparer.Ordinal)));
        var scope = "review-report/" + secret.Id + "/" + digest;
        Execute(tx, "INSERT OR IGNORE INTO revisions VALUES($p0,$p1,1,$p2)", project, scope,
            JsonSerializer.Serialize(new { dataset, packet = packet.Id, report }, ReviewOptions));
        tx.Commit();
        return report;
    }
}
