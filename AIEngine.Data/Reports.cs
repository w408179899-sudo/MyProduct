using System.Text.Json;
using AIEngine.Core;
namespace AIEngine.Data;

public sealed partial class ExperienceStore
{
    public object Overview(string project)
    {
        using var tx = db.BeginTransaction(deferred: true);
        object Count(string table) => Scalar(tx, "SELECT count(*) FROM " + table + " WHERE project=$p0", project)!;
        var totals = new
        {
            events = Count("events"),
            invalid = Count("quarantine"),
            conflicts = Count("conflicts"),
            datasets = Count("datasets"),
            models = Count("releases"),
            jobs = Count("jobs")
        };
        using var cmd = Cmd(tx, """
            SELECT instance,session,episode,count(*),max(json_extract(payload,'$.utc'))
            FROM events WHERE project=$p0 GROUP BY instance,session,episode
            ORDER BY max(rowid) DESC LIMIT 100
            """, project);
        using var r = cmd.ExecuteReader();
        var rows = new List<object>();
        while (r.Read()) rows.Add(new
        {
            instance = r.GetString(0),
            session = r.GetString(1),
            episode = r.GetString(2),
            events = r.GetInt32(3),
            time = r.GetString(4)
        });
        return new { project, totals, rows, level = "offline", humanEvaluation = "unverified" };
    }
    public object Trace(string project, string session, string episode, string instance, string decision)
    {
        if (string.IsNullOrWhiteSpace(instance)) throw new ArgumentException("Missing instance");
        using var tx = db.BeginTransaction(deferred: true);
        List<JsonElement> rows = [];
        var replay = ReplayAt(tx, project, session, episode, instance, rows);
        static JsonElement P(JsonElement e) => e.GetProperty("payload");
        IEnumerable<JsonElement> Events(string kind) => rows.Where(e => e.S("event") == kind);
        JsonElement? Observation(string? id) => Events("Observation").Where(e => P(e).S("snapshot") == id).Cast<JsonElement?>().SingleOrDefault();
        var decisions = Events("Decision").ToArray();
        int index = decision == "" ? 0 : Array.FindIndex(decisions, e => P(e).S("decision") == decision);
        if (index < 0 || index >= decisions.Length) throw new InvalidDataException("decision:not found");
        var entry = decisions[index];
        var id = P(entry).S("decision");
        var submission = Events("ActionSubmitted").Where(e => P(e).S("decision") == id).Cast<JsonElement?>().SingleOrDefault();
        var feedback = submission is { } action ? Events("Feedback").Where(e => P(e).S("actionId") == P(action).S("actionId") && P(e).S("decision") == id).ToArray() : [];
        var sample = replay.Samples.SingleOrDefault(t => t.Decision == id);
        string? Key(int i) => i >= 0 && i < decisions.Length ? P(decisions[i]).S("decision") : null;
        var before = Observation(P(entry).S("snapshot"));
        var after = Observation(sample?.After);
        List<string> missing = [];
        if (before == null) missing.Add("observation");
        if (submission == null) missing.Add("submission");
        if (feedback.Length == 0) missing.Add("feedback");
        if (sample == null) missing.Add("validatedTransition");
        return new
        {
            id,
            position = index + 1,
            total = decisions.Length,
            previous = Key(index - 1),
            next = Key(index + 1),
            before,
            decision = entry,
            submission,
            feedback,
            after,
            sample,
            missing,
            rewards = replay.Rewards.Where(x => x.Decisions.Contains(id)).ToArray()
        };
    }

    public object RecentIssues(string project, long before = 0)
    {
        using var tx = db.BeginTransaction(deferred: true);
        using var q = Cmd(tx, "SELECT source_ref,reason,id FROM quarantine WHERE project=$p0 AND ($p1=0 OR id<$p1) ORDER BY id DESC LIMIT 101", project, before);
        using var r = q.ExecuteReader();
        List<object> rows = [];
        long last = 0;
        while (rows.Count < 100 && r.Read())
        {
            last = r.GetInt64(2);
            rows.Add(new { id = last, location = r.GetString(0), reason = r.GetString(1) });
        }
        return new { rows, next = rows.Count == 100 && r.Read() ? last : 0 };
    }
}
