using System.Text.Json;
namespace AIEngine.Data;

public sealed partial class ExperienceStore
{
    public object Reports(string project)
    {
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = Cmd(tx, "SELECT dataset,scope,verdict,evidence FROM evaluations WHERE project=$p0 ORDER BY rowid DESC LIMIT 50", project);
        using var reader = cmd.ExecuteReader();
        var rows = new List<object>();
        while (reader.Read()) rows.Add(new
        {
            dataset = reader.GetString(0),
            scope = reader.GetString(1),
            verdict = reader.GetString(2),
            metrics = JsonSerializer.Deserialize<JsonElement>(reader.GetString(3))
        });
        return rows;
    }
    public object Day(string project, DateOnly day)
    {
        using var tx = db.BeginTransaction(deferred: true);
        var stamp = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        using var q = Cmd(tx, """
            SELECT kind,COUNT(*),COUNT(DISTINCT session),MAX(rowid) FROM events
            WHERE project=$p0 AND substr(json_extract(payload,'$.utc'),1,10)=$p1 GROUP BY kind
            """, project, stamp);
        using var reader = q.ExecuteReader();
        var counts = new Dictionary<string, long>();
        long watermark = 0;
        while (reader.Read())
        {
            counts.Add(reader.GetString(0), reader.GetInt64(1));
            watermark = Math.Max(watermark, reader.GetInt64(3));
        }
        return new
        {
            project,
            day = stamp,
            zone = "UTC",
            watermark,
            counts,
            notes = "Event totals only; no evidence of causal gains",
            humanEvaluation = "unverified"
        };
    }
}
