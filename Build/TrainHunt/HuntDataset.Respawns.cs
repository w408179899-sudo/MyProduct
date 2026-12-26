using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private static IEnumerable<(string Owner,RespawnOutcome Item)> RespawnWindows(string dataset)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=cmd.ExecuteReader();
        var tracker=new RespawnMonitor();
        var completed=new Queue<RespawnOutcome>();
        Guid run=default;
        string owner="";
        while (rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (run!=f.Run)
            {
                tracker.Reset(completed.Enqueue);
                while (completed.TryDequeue(out var remaining)) yield return (owner,remaining);
                owner=rows.GetString(0);
                run=f.Run;
            }
            tracker.Observe(f,run,completed.Enqueue);
            while (completed.TryDequeue(out var item)) yield return (owner,item);
        }
        tracker.Reset(completed.Enqueue);
        while (completed.TryDequeue(out var last)) yield return (owner,last);
    }

    internal sealed record ActionSummary(string Source,uint Map,string Action,string Stage,bool Applied,
        int Count,int Unlinked);

    internal static IEnumerable<ActionSummary> RespawnActions(string dataset,HuntLossModel? model=null,
        Func<string,HuntTrainingFrame,bool>? include=null)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT Source,s.Frame,w.Frame,a.key FROM Samples s JOIN Runs USING(Run)
            JOIN json_each(CAST(s.Frame AS TEXT),'$.RespawnActions') a
            LEFT JOIN Samples w ON w.Run=s.Run AND w.Seq=json_extract(a.value,'$.WindowSeq')
            WHERE a.key IS NOT NULL
            ORDER BY s.Run,s.Seq,a.key
            """;
        using var rows=cmd.ExecuteReader();
        var totals=new Dictionary<(string Source,uint Map,string Action,string Stage,bool Applied),(int Count,int Missing)>();
        while (rows.Read())
        {
            var source=rows.GetString(0);
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (include!=null && !include(source,f)) continue;
            var a=f.RespawnActions![rows.GetInt32(3)];
            var missing=rows.IsDBNull(2);
            if (!missing)
            {
                var start=HuntTrainingFrame.Parse((byte[])rows[2]);
                if (start.Map!=f.Map || start.Origin!=f.Origin || start.Policy!=f.Policy ||
                    start.ClassId!=f.ClassId || start.Mode!=f.Mode || start.Rules!=f.Rules ||
                    start.Respawns?.Contains(a.Forecast)!=true || a.ObservedAt<start.At ||
                    a.ObservedAt-start.At+(start.SurveyAgeMs??0)>=RespawnForecast.Horizon)
                    throw new InvalidDataException("Respawn action does not match its forecast window");
            }
            if (model!=null && (model.Revision!=f.Policy?.RespawnModel || a.Forecast.Score(f.Map,model)!=a.Forecast))
                throw new InvalidDataException("Respawn action model mismatch");
            var key=(source,f.Map,a.Action,a.Stage,a.Applied);
            var row=totals.GetValueOrDefault(key);
            totals[key]=(row.Count+1,row.Missing+(missing?1:0));
        }
        foreach (var (k,v) in totals.OrderBy(x=>x.Key))
            yield return new(k.Source,k.Map,k.Action,k.Stage,k.Applied,v.Count,v.Missing);
    }

    internal sealed record RespawnReport(string Source,uint Map,uint Entry,int FromSeconds,string Result,
        int Count,int? EarliestMs,int? LatestMs);

    internal static IEnumerable<RespawnReport> Respawns(string dataset)
    {
        var totals=new Dictionary<(string Source,uint Map,uint Entry,int From,string Result),
            (int Count,int? Min,int? Max)>();
        foreach (var (source,item) in RespawnWindows(dataset))
        {
            var point=item.Forecast;
            var key=(source,item.Start.Map,point.Entry,point.AgeMs/RespawnForecast.Horizon*15,item.Result);
            var row=totals.GetValueOrDefault(key);
            row.Count++;
            if (item.LowerMs is int lo) row.Min=Math.Min(row.Min??lo,lo);
            if (item.UpperMs is int hi) row.Max=Math.Max(row.Max??hi,hi);
            totals[key]=row;
        }
        foreach (var (key,value) in totals.OrderBy(p=>p.Key))
            yield return new(key.Source,key.Map,key.Entry,key.From,key.Result,value.Count,value.Min,value.Max);
    }
}
