using AIEngine.Core;
using System.Text.Json;
namespace AIEngine.Data;

public sealed partial class ExperienceStore
{
    static GateResult? PairedSummary(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var e = doc.RootElement;
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("Pairs", out _) ||
            !e.TryGetProperty("Plan", out _) || !e.TryGetProperty("Result", out var result)) return null;
        return result.Deserialize<GateResult>();
    }
    public object Reports(string project)
    {
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = Cmd(tx, "SELECT dataset,scope,verdict,evidence,report,candidate,baseline_rev FROM evaluations WHERE project=$p0 ORDER BY rowid DESC LIMIT 50", project);
        using var reader = cmd.ExecuteReader();
        var rows = new List<object>();
        while (reader.Read()) rows.Add(new
        {
            dataset = reader.GetString(0),
            scope = reader.GetString(1),
            verdict = reader.GetString(2),
            report = reader.GetString(4),
            candidate = reader.GetString(5),
            baseline = reader.GetInt64(6),
            metrics = (object?)PairedSummary(reader.GetString(3)) ?? JsonSerializer.Deserialize<JsonElement>(reader.GetString(3))
        });
        return rows;
    }
    public object Day(string project, DateOnly day, string zone = "UTC")
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
        using var tx = db.BeginTransaction(deferred: true);
        string Stamp(DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var watermark = Convert.ToInt64(Scalar(tx, "SELECT COALESCE(MAX(rowid),0) FROM events WHERE project=$p0", project));
        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var inputs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var ended = new HashSet<(string Instance, string Session, string Episode)>();
        using (var q = Cmd(tx, """
             SELECT e.kind,json_extract(e.payload,'$.utc'),e.instance,e.session,e.episode,m.digest,json_extract(m.content,'$.policy')
             FROM events e JOIN manifests m ON m.project=e.project AND m.manifest=json_extract(e.payload,'$.manifest')
             WHERE e.project=$p0 AND e.rowid<=$p1 AND substr(json_extract(e.payload,'$.utc'),1,10) BETWEEN $p2 AND $p3
             ORDER BY e.rowid
             """, project, watermark, Stamp(day.AddDays(-1)), Stamp(day.AddDays(1))))
        using (var reader = q.ExecuteReader())
            while (reader.Read())
            {
                var utc = DateTimeOffset.Parse(reader.GetString(1), System.Globalization.CultureInfo.InvariantCulture);
                if (DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, tz).DateTime) != day) continue;
                var kind = reader.GetString(0);
                counts[kind] = counts.GetValueOrDefault(kind) + 1;
                inputs[reader.GetString(5)] = reader.GetString(6);
                if (kind == "EpisodeEnd") ended.Add((reader.GetString(2), reader.GetString(3), reader.GetString(4)));
            }
        long valid = 0, invalid = 0, incomplete = 0, pending = 0, cost = 0;
        foreach (var key in ended)
        {
            try
            {
                var replay = ReplayAt(tx, project, key.Session, key.Episode, key.Instance);
                valid += replay.Transitions;
                incomplete += replay.Incomplete;
                pending += replay.PendingRewards;
                cost = checked(cost + replay.Samples.Sum(x => x.CostMs));
            }
            catch (InvalidDataException) { invalid++; }
        }
        var reports = new List<object>();
        using (var q = Cmd(tx, """
            SELECT v.report,v.verdict,m.digest,v.candidate,v.baseline_rev,v.evidence FROM evaluations v JOIN datasets d ON d.project=v.project AND d.dataset=v.dataset
            JOIN manifests m ON m.project=d.project AND m.manifest=d.manifest WHERE v.project=$p0 ORDER BY v.rowid DESC
            """, project))
        using (var reader = q.ExecuteReader())
            while (reports.Count < 50 && reader.Read())
                if (inputs.ContainsKey(reader.GetString(2))) reports.Add(new
                {
                    reportDigest = Hash(Utf8.GetBytes(reader.GetString(0))),
                    verdict = reader.GetString(1),
                    manifest = reader.GetString(2),
                    candidateDigest = Hash(Utf8.GetBytes(reader.GetString(3))),
                    baseline = reader.GetInt64(4),
                    pairedSteps = PairedSummary(reader.GetString(5))
                });
        var reviews = new List<JsonElement>();
        using (var q = Cmd(tx, """
            SELECT r.manifest,m.digest FROM revisions r
            JOIN datasets d ON d.project=r.project AND d.dataset=json_extract(CASE WHEN json_valid(r.manifest) THEN r.manifest ELSE '{}' END,'$.dataset')
            JOIN manifests m ON m.project=d.project AND m.manifest=d.manifest
            WHERE r.project=$p0 AND r.scope LIKE 'review-report/%'
            AND NOT EXISTS(SELECT 1 FROM lineage l JOIN conflicts c USING(project,eid) WHERE l.project=d.project AND l.dataset=d.dataset)
            ORDER BY r.rowid DESC
            """, project))
        using (var reader = q.ExecuteReader())
            while (reviews.Count < 20 && reader.Read())
                if (inputs.ContainsKey(reader.GetString(1))) reviews.Add(AIEngine.Core.Wire.Parse(reader.GetString(0)).GetProperty("report"));
        string Display(long? n) => n?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "未知";
        long? samples = ended.Count == invalid ? null : valid;
        long? costMs = valid == 0 ? null : cost;
        return new
        {
            project,
            day = Stamp(day),
            zone = tz.Id,
            watermark,
            counts,
            inputs,
            relatedEvaluations = reports,
            endedEpisodes = ended.Count,
            invalidEpisodes = invalid,
            validTransitions = samples,
            incomplete,
            pendingRewards = pending,
            costMs,
            gain = (double?)null,
            regression = (double?)null,
            relatedBlindReviews = reviews,
            humanEvaluation = "unverified",
            summary = $"{Stamp(day)} ({tz.Id})  结束任务 {ended.Count}，异常 {invalid}，有效转移 {Display(samples)}，累计动作耗时 {Display(costMs)} ms。未闭合 {incomplete}，待归因 {pending}。收益、退化和拟人程度待验证。"
        };
    }
}
