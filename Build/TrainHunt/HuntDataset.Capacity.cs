using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private static IEnumerable<(string Owner,CapacityCase Case)> CapacityCases(string dataset,bool legacyTrials=false)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var command=db.CreateCommand();
        command.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=command.ExecuteReader();
        var tracker=new HuntCapacity(legacyTrials);
        var owner="";
        while (rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (tracker.Observe(f) is { } settled) yield return (owner,settled);
            owner=rows.GetString(0);
        }
        if (tracker.Finish() is { } unfinished) yield return (owner,unfinished);
    }

    private static IEnumerable<(string Owner,CapacityCase Case)> FinishCases(string dataset,bool legacyTrials=false) =>
        CapacityCases(dataset,legacyTrials).Where(x=>x.Case.Kind==0 && FinishForecast.Eligible(x.Case.Before));

    internal sealed record FinishGroup(string Customer,byte ClassId,uint Map,string Remaining,
        string? Model,string Assessment,string Outcome,string Evidence);
    internal sealed record FinishReport(FinishGroup Group,int Cases,long OverlapMs,int Confirmed,long KillDelayMs);
    internal static IEnumerable<FinishReport> FinishSummary(string dataset)
    {
        var counts=new Dictionary<FinishGroup,FinishReport>();
        foreach (var (owner,c) in FinishCases(dataset))
        {
            var f=c.Before;
            var group=new FinishGroup(owner,f.ClassId,f.Map,FinishForecast.Band(f),f.Finish?.Model,
                f.Finish?.Assessment(f)??"unscored",
                c.FinishFailure switch { true=>"failed",false=>"finished",_=>"unknown" },c.Reason);
            var prior=counts.GetValueOrDefault(group)??new(group,0,0,0,0);
            var delay=c.Consistent ? c.KillDelayMs : null;
            counts[group]=new(group,prior.Cases+1,prior.OverlapMs+c.OverlapMs,
                prior.Confirmed+(delay.HasValue?1:0),prior.KillDelayMs+(delay??0));
        }
        return counts.Values.OrderBy(r=>r.Group.Customer,StringComparer.Ordinal).ThenBy(r=>r.Group.ClassId)
            .ThenBy(r=>r.Group.Map).ThenBy(r=>r.Group.Remaining,StringComparer.Ordinal);
    }

    internal sealed record CapacityGroup(string Customer,byte ClassId,uint Map,int Existing,string Added,
        string Support,string Assessment,string Reason,bool? Failure);
    internal sealed record CapacityReport(CapacityGroup Group,int Cases,long ObservedOverlapMs,int Predicted);
    internal static IEnumerable<CapacityReport> CapacitySummary(string dataset)
    {
        var counts=new Dictionary<CapacityGroup,(int Count,long Ms,int Predictions)>();
        foreach (var (owner,c) in CapacityCases(dataset))
        {
            var start=c.Before;
            var group=new CapacityGroup(owner,start.ClassId,start.Map,start.Threats!.Value,HuntCapacity.KindName(c.Kind),
                HuntLossModel.SupportKey(start.Pressure!.Resources),
                c.Kind==0 ? start.Capacity?.OrdinaryAssessment(start)??"unscored" : "excluded",c.Reason,c.Failure);
            var values=counts.GetValueOrDefault(group);
            values.Count++;
            values.Ms+=c.OverlapMs;
            if (start.Capacity?.Options[c.Kind].Risk!=null) values.Predictions++;
            counts[group]=values;
        }
        return counts.Select(p=>new CapacityReport(p.Key,p.Value.Count,p.Value.Ms,p.Value.Predictions))
            .OrderBy(p=>p.Group.Customer,StringComparer.Ordinal).ThenBy(p=>p.Group.ClassId)
            .ThenBy(p=>p.Group.Map).ThenBy(p=>p.Group.Existing).ThenBy(p=>p.Group.Added,StringComparer.Ordinal)
            .ThenBy(p=>p.Group.Support,StringComparer.Ordinal).ThenBy(p=>p.Group.Assessment,StringComparer.Ordinal)
            .ThenBy(p=>p.Group.Reason,StringComparer.Ordinal);
    }
}
