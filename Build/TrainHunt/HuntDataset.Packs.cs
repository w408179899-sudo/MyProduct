using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record FormationReport(string Customer,byte ClassId,uint Map,string Model,string Result,
        string Outcome,int Cases);
    internal static IEnumerable<FormationReport> Formations(string dataset)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var command=db.CreateCommand();
        command.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=command.ExecuteReader();
        var totals=new Dictionary<FormationReport,int>();
        PackMove? trial=null;
        HuntTrainingFrame? start=null,prior=null;
        PackObservation? follow=null;
        string owner="";
        void End(string outcome)
        {
            if (trial==null || start==null) return;
            var key=new FormationReport(owner,start.ClassId,start.Map,start.Policy!.PackModel!,
                trial.Result=="moving"?"unfinished":trial.Result,outcome,0);
            totals[key]=totals.GetValueOrDefault(key)+1;
            trial=null;
            start=null;
            follow=null;
        }
        while (rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (prior!=null && prior.Run!=f.Run) End("unfinished");
            else if (prior!=null && (prior.Seq+1!=f.Seq || f.Publication<=prior.Publication ||
                f.At-prior.At is <0 or >3500 || f.Origin!=prior.Origin || f.Map!=prior.Map ||
                f.ClassId!=prior.ClassId || f.Policy!=prior.Policy || f.Mode!=prior.Mode || f.Rules!=prior.Rules))
                End("gap");
            prior=f;
            if (f.Formation is { } move)
            {
                if (trial?.Id!=move.Id) End("changed");
                owner=rows.GetString(0);
                trial=move;
                start=f;
                if (move.Result is not ("arrived" or "alreadyClose" or "moving")) End("unmeasured");
                continue;
            }
            if (trial==null || start==null || trial.Result=="moving") continue;
            if (f.Life!="Alive") End("death");
            else if (f.MaxHealth!=start.MaxHealth || f.Level!=start.Level || f.Health==null || start.Health==null)
                End("unknown");
            else if (100m*(start.Health-f.Health)>=15m*start.MaxHealth) End("loss");
            else if (f.Escaping || f.Retreat!=null) End("retreat");
            else if (f.Battle!=trial.Evidence.Battle || start.Battle!=f.Battle || start.Target!=f.Target ||
                start.ConfirmedKills!=f.ConfirmedKills || f.Chain!=null) End("changed");
            else if (follow!=null)
            {
                if (follow.Step(f) is { } sample) End(sample.Reason);
            }
            else if (f.At-start.At>2500) End("unobserved");
            else if (PackForecast.Eligible(f) && f.SurveyVersion>start.Publication)
            {
                if (f.Threats!=2 || PackForecast.Spacing(f)!="all5" || f.Target!=trial.Evidence.Primary ||
                    !f.Units!.Any(u=>u.Threat && u.Token==trial.Evidence.Other) ||
                    f.Units!.Any(u=>u.Threat && u.ThreatSide!="player"))
                    End("unconfirmed");
                else follow=new(owner,f);
            }
        }
        End("unfinished");
        return totals.Select(p=>p.Key with { Cases=p.Value });
    }

    private static IEnumerable<PackWindow> PackWindows(string dataset,bool legacyTrials=false)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var command=db.CreateCommand();
        command.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=command.ExecuteReader();
        PackObservation? pending=null;
        HuntTrainingFrame? prior=null;
        while (rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (pending!=null && prior!=null)
            {
                var gap=prior.Run!=f.Run || prior.Seq+1!=f.Seq || f.Publication<=prior.Publication ||
                    f.At-prior.At is <0 or >3500 || f.Origin!=prior.Origin || f.Map!=prior.Map ||
                    f.ClassId!=prior.ClassId || f.Policy!=prior.Policy || f.Mode!=prior.Mode || f.Rules!=prior.Rules;
                var ended=gap ? pending.Unknown("gap") : !legacyTrials && f.RouteIntervention ?
                    pending.Unknown("routeTrial") : pending.Step(f);
                if (ended!=null)
                {
                    yield return ended;
                    pending=null;
                }
            }
            if (pending==null && (legacyTrials || !f.RouteIntervention) && PackForecast.Eligible(f)) pending=new(rows.GetString(0),f);
            prior=f;
        }
        if (pending!=null) yield return pending.Unknown("unfinished");
    }

    internal sealed record PackGroup(string Customer,byte ClassId,uint Map,int Threats,string Spacing,
        string Reason,uint? FeedbackSpell,string? Model);
    internal sealed record PackReport(PackGroup Group,int Cases,long Ms,int Damaged,double TotalLoss,int Predicted);
    internal static IEnumerable<PackReport> Packs(string dataset)
    {
        var groups=new Dictionary<PackGroup,PackReport>();
        foreach (var sample in PackWindows(dataset))
        {
            var f=sample.Start;
            var key=new PackGroup(sample.Customer,f.ClassId,f.Map,f.Threats!.Value,PackForecast.Spacing(f),
                sample.Reason,sample.FeedbackSpell,f.PackRisk?.Model);
            var r=groups.GetValueOrDefault(key)??new(key,0,0,0,0,0);
            groups[key]=new(key,r.Cases+1,r.Ms+sample.Ms,r.Damaged+sample.Damaged,
                r.TotalLoss+sample.TotalLoss,r.Predicted+(f.PackRisk?.Risk!=null?1:0));
        }
        return groups.Values.OrderBy(r=>r.Group.Customer,StringComparer.Ordinal).ThenBy(r=>r.Group.ClassId)
            .ThenBy(r=>r.Group.Map).ThenBy(r=>r.Group.Threats).ThenBy(r=>r.Group.Spacing,StringComparer.Ordinal)
            .ThenBy(r=>r.Group.Reason,StringComparer.Ordinal).ThenBy(r=>r.Group.FeedbackSpell);
    }
}
