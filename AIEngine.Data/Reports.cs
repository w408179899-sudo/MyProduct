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
    public object RecentIssues(string project)
    {
        using var tx = db.BeginTransaction(deferred: true);
        using var q = Cmd(tx, "SELECT source_ref,reason FROM quarantine WHERE project=$p0 ORDER BY id DESC LIMIT 100", project);
        using var r = q.ExecuteReader();
        List<object> rows = [];
        while (r.Read()) rows.Add(new { location = r.GetString(0), reason = r.GetString(1) });
        return rows;
    }
}
