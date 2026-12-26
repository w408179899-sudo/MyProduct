using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private sealed record WaitOutcome(string Owner,HuntTrainingFrame Frame,string Result,int DurationMs)
    {
        internal bool? Failure => Result switch
        {
            "arrived"=>false,
            "stopped" or "timeout" or "added" or "damaged" or "blocked"=>true,
            _=>null
        };
    }

    private static IEnumerable<WaitOutcome> WaitOutcomes(string dataset,bool shifts=false)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=cmd.ExecuteReader();
        HuntTrainingFrame? start=null,previous=null;
        var seen=new HashSet<Guid>();
        string owner="";
        while (rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            var id=shifts ? f.Shift?.Id : f.Pull?.Id;
            var result=shifts ? f.Shift?.Result : f.Pull?.Result;
            if (start!=null && (previous==null || previous.Run!=f.Run || previous.Seq+1!=f.Seq ||
                previous.At>f.At || f.At-start.At>6000 || previous.Publication>=f.Publication ||
                f.Map!=start.Map || f.Policy!=start.Policy || id!=null && id!=(shifts ? start.Shift!.Id : start.Pull!.Id)))
            {
                yield return new(owner,start,"incomplete",0);
                start=null;
            }
            previous=f;
            if (id==null || result==null) continue;
            if (start==null)
            {
                if (result is "waiting" or "moving" or "veto")
                {
                    if (!seen.Add(id.Value)) throw new InvalidDataException("Repeated pull start");
                    owner=rows.GetString(0);
                    if (result=="veto") yield return new(owner,f,"veto",0);
                    else start=f;
                }
                else if (seen.Add(id.Value)) yield return new(rows.GetString(0),f,"missingStart",0);
                continue;
            }
            bool matches=shifts
                ? f.Shift! with { Result="moving",DurationMs=0 } == start.Shift
                : f.Pull! with { Result="waiting",Distance=f.Pull.StartDistance,DurationMs=0 } == start.Pull;
            if (result is "waiting" or "moving" or "veto" || !matches)
                throw new InvalidDataException("Conflicting pull start or outcome");
            yield return new(owner,start,result,shifts ? f.Shift!.DurationMs : f.Pull!.DurationMs);
            start=null;
        }
        if (start!=null) yield return new(owner,start,"incomplete",0);
    }

    internal sealed record WaitSummary(string Customer,uint Entry,string Result,int Count,long DurationMs);
    internal static IEnumerable<WaitSummary> Waits(string dataset,bool shifts=false)
    {
        var counts=new Dictionary<(string Owner,uint Entry,string Result),(int N,long Ms)>();
        foreach (var observation in WaitOutcomes(dataset,shifts))
        {
            var key=(observation.Owner,shifts ? observation.Frame.Shift!.Entry : observation.Frame.Pull!.Entry,observation.Result);
            var old=counts.GetValueOrDefault(key);
            counts[key]=(old.N+1,old.Ms+observation.DurationMs);
        }
        return counts.Select(x=>new WaitSummary(x.Key.Owner,x.Key.Entry,x.Key.Result,x.Value.N,x.Value.Ms))
            .OrderBy(x=>x.Customer,StringComparer.Ordinal).ThenBy(x=>x.Entry).ThenBy(x=>x.Result,StringComparer.Ordinal);
    }

    internal sealed record PullKey(string Customer,byte ClassId,uint Map,uint? Spell,string? Purpose,string Timing);
    internal sealed record PullReport(PullKey Key,int Choices,int Added,int Clean,int Unknown);
    internal static IEnumerable<PullReport> Pulls(string dataset)
    {
        var counts=new Dictionary<PullKey,(int N,int Added,int Clean)>();
        foreach (var w in AddWindows(dataset))
        {
            var key=new PullKey(w.Owner,w.Frame.ClassId,w.Frame.Map,w.FirstSkill?.Spell,w.FirstSkill?.Purpose,w.Timing);
            var row=counts.GetValueOrDefault(key);
            row.N++;
            if (w.Timing=="afterFeedback")
            {
                if (w.Added==true) row.Added++;
                if (w.Added==false) row.Clean++;
            }
            counts[key]=row;
        }
        return counts.Select(pair=>new PullReport(pair.Key,pair.Value.N,pair.Value.Added,pair.Value.Clean,
            pair.Value.N-pair.Value.Added-pair.Value.Clean)).OrderBy(r=>r.Key.Customer,StringComparer.Ordinal)
            .ThenBy(r=>r.Key.ClassId).ThenBy(r=>r.Key.Map).ThenBy(r=>r.Key.Spell)
            .ThenBy(r=>r.Key.Purpose,StringComparer.Ordinal).ThenBy(r=>r.Key.Timing,StringComparer.Ordinal);
    }

    internal sealed record SkillKey(string Customer,byte ClassId,uint Map,uint Spell,string Purpose,bool? Proactive,
        string? SkillMode, string? SelectionSource);
    internal sealed class SkillStats(SkillKey key)
    {
        public SkillKey Key => key;
        public int Attempts { get; private set; }
        public int Confirmed { get; private set; }
        public int NoEffect { get; private set; }
        public int Interrupted { get; private set; }
        public int Unknown => Attempts-Confirmed-NoEffect-Interrupted;
        public int MissingReceipt { get; private set; }
        public int Retried { get; private set; }
        public int Interventions { get; private set; }
        public int Mixed { get; private set; }
        public int CleanConfirmed { get; private set; }
        public int TargetObserved { get; private set; }
        public int PlayerObserved { get; private set; }
        public int DistanceObserved { get; private set; }
        private double _target, _player, _distance;
        public double? MeanTargetNetLossPercent => TargetObserved==0 ? null : _target/TargetObserved;
        public double? MeanPlayerNetLossPercent => PlayerObserved==0 ? null : _player/PlayerObserved;
        public double? MeanDistance => DistanceObserved==0 ? null : _distance/DistanceObserved;

        internal void Observe(HuntSkill step)
        {
            Attempts++;
            if (step.Intervened) Interventions++;
            if (step.Mixed) Mixed++;
            if (step.Retries>0) Retried++;
            bool receipt=step.Acknowledged==true && step.UnacknowledgedRetries==0;
            if (!receipt) MissingReceipt++;
            if (step.Feedback=="confirmed") Confirmed++;
            else if (step.Feedback=="no_effect") NoEffect++;
            else if (step.Feedback=="interrupted") Interrupted++;
            if (!receipt || step.Feedback!="confirmed" || step.Mixed || step.Retries>0) return;
            CleanConfirmed++;
            if (step.TargetLossPercent is double target) { TargetObserved++; _target+=target; }
            if (step.PlayerLossPercent is double player) { PlayerObserved++; _player+=player; }
            if (step.Distance is double distance) { DistanceObserved++; _distance+=distance; }
        }
    }

    internal static IEnumerable<SkillStats> Skills(string dataset)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT Source,Frame FROM Samples JOIN Runs USING(Run)
            WHERE json_type(CAST(Frame AS TEXT),'$.Skills')='array'
            ORDER BY Samples.Run,Seq
            """;
        using var rows=cmd.ExecuteReader();
        var groups=new Dictionary<SkillKey,SkillStats>();
        var seen=new HashSet<(Guid Battle,int Step)>();
        while (rows.Read())
        {
            var frame=HuntTrainingFrame.Parse((byte[])rows[1]);
            foreach (var step in frame.Skills!)
            {
                if (!seen.Add((step.Battle,step.Step))) throw new InvalidDataException("Duplicate battle step across observations");
                var key=new SkillKey(rows.GetString(0),frame.ClassId,frame.Map,step.Spell,step.Purpose,step.Proactive,
                    step.SkillMode,step.SelectionSource);
                if (!groups.TryGetValue(key,out var group)) groups[key]=group=new(key);
                group.Observe(step);
            }
        }
        return groups.Values.OrderBy(x=>x.Key.Customer,StringComparer.Ordinal).ThenBy(x=>x.Key.ClassId)
            .ThenBy(x=>x.Key.Map).ThenBy(x=>x.Key.Spell).ThenBy(x=>x.Key.Purpose,StringComparer.Ordinal)
            .ThenBy(x=>x.Key.Proactive).ThenBy(x=>x.Key.SkillMode,StringComparer.Ordinal)
            .ThenBy(x=>x.Key.SelectionSource,StringComparer.Ordinal);
    }
}
