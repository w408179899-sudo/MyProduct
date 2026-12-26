using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private sealed record DecisionCycle(string Source,HuntTrainingFrame Start,bool? Loss,string Reason,
        long Milliseconds,int Kills,int Deaths,CycleCosts Costs);

    private static IEnumerable<DecisionCycle> DecisionCycles(string dataset,
        Dictionary<(Guid Run,int Seq),List<PatrolCost>>? patrols=null,bool legacyTrials=false)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=cmd.ExecuteReader();
        HuntTrainingFrame? start=null,previous=null;
        string owner="";
        int deaths=0;
        var decisions=new HashSet<Guid>();
        CycleCosts costs=new();
        DecisionCycle Interrupted(string why)=>new(owner,start!,deaths>0?true:null,why,0,0,deaths,costs);
        while (rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (f.Choice?.Clearance?.Draw is {} draw && !decisions.Add(draw.Id))
                throw new InvalidDataException("Repeated clearance decision");
            if (f.Choice?.Cycle is { } choice && !decisions.Add(choice.Id))
                throw new InvalidDataException("Repeated cycle decision");
            var source=rows.GetString(0);
            bool validPick=f.Choice is { } pick && f.Life=="Alive" && f.At-pick.Started is >=0 and <=6000 &&
                pick.Kills==f.ConfirmedKills;
            if (!legacyTrials && f.RouteIntervention && start!=null)
            {
                yield return Interrupted("routeTrial");
                start=null;
            }
            if (start!=null && previous!=null)
            {
                var delta=f.At-previous.At;
                var gained=(long)f.ConfirmedKills-previous.ConfirmedKills;
                if (previous.Run!=f.Run || previous.Seq+1!=f.Seq || previous.Publication>=f.Publication ||
                    delta is <0 or >6000 || FieldIdentity(source,f)!=FieldIdentity(owner,start) ||
                    gained is <0 or >1 || gained==1 && f.LastKill<=0)
                {
                    yield return Interrupted(previous.Run==f.Run?"gap":"unfinished");
                    start=null;
                }
                else
                {
                    if (previous.Life=="Alive" && f.Life!="Alive") deaths++;
                    costs.Target?.Step(f,gained==1);
                    if (patrols!=null && patrols.TryGetValue((start.Run,start.Seq),out var cases))
                        foreach (var patrol in cases) patrol.Step(previous,f,gained==1);
                    costs.Step(previous,f,delta);
                    if (f.Choice!=null)
                    {
                        var duration=f.At-start.At;
                        var kills=f.ConfirmedKills-start.ConfirmedKills;
                        if (!validPick || duration<=0 || f.Choice.Started<=start.Choice!.Started)
                            yield return Interrupted("boundary");
                        else
                        {
                            var reason=deaths>0?"death":kills==0?"empty":
                                duration>(long)CycleForecast.BudgetMs*kills?"slow":"productive";
                            yield return new(owner,start,reason!="productive",reason,duration,kills,deaths,costs);
                        }
                        start=null;
                    }
                }
            }
            if (f.Choice!=null)
            {
                owner=source;
                deaths=0;
                costs=new();
                if (validPick && (f.Choice.Cycle is {Trial:true} || f.Choice.Clearance?.Draw is {Trial:true})) costs.Target=new(f);
                start=f;
                if (!validPick || !legacyTrials && f.RouteIntervention)
                {
                    yield return Interrupted(validPick?"routeTrial":"invalidStart");
                    start=null;
                }
            }
            previous=f;
        }
        if (start!=null) yield return Interrupted("unfinished");
    }

    internal sealed class CycleArm
    {
        public int Starts {get;private set;}
        public int Unknown {get;private set;}
        public int Adverse {get;private set;}
        public int InterruptedDeaths {get;private set;}
        public TargetResults Target {get;}=new();
        public CycleStats Complete {get;}=new();
        internal void Observe(bool? loss,long ms,int kills,int deaths,CycleCosts costs)
        {
            Starts++;
            Target.Add(costs.Target,ms>0);
            if (!loss.HasValue) Unknown++;
            if (loss==true) Adverse++;
            if (ms>0) Complete.Add(ms,kills,deaths,costs.Recovery,costs);
            else if (deaths>0) InterruptedDeaths++;
        }
    }

    internal sealed record TrialCycles(FieldKey Context,string Original,string Alternative,CycleArm Control,CycleArm Switched)
    {
        public double? SelectedKillRateChange=>Switched.Target.CompletedKillRate-Control.Target.CompletedKillRate;
        public double? KillsPerHourChange=>Switched.Complete.KillsPerHour-Control.Complete.KillsPerHour;
        public double? DeathsPerHourChange=>Switched.Complete.DeathsPerHour-Control.Complete.DeathsPerHour;
        public bool Incomplete=>Control.Starts!=Control.Complete.Completed || Switched.Starts!=Switched.Complete.Completed ||
            Control.Starts==0 || Switched.Starts==0;
    }

    internal static IEnumerable<TrialCycles> ClearanceTrials(string dataset,HuntLossModel model,Func<string,HuntTrainingFrame,bool>? include=null)
    {
        if (model.Model!=ClearanceChoice.Family || model.Revision==null)
            throw new InvalidDataException("Expected clearance model");
        var groups=new Dictionary<(FieldKey,string,string),TrialCycles>();
        foreach (var row in DecisionCycles(dataset))
        {
            var frame=row.Start;
            var pick=frame.Choice!;
            if (pick.Clearance is not {Draw:{Trial:true} draw} motion || frame.Policy?.ClearanceModel!=model.Revision) continue;
            if (include!=null && !include(row.Source,frame)) continue;
            if (frame.Origin==null || !motion.Score(frame.ClassId,pick,model).SequenceEqual(motion.Scores!))
                throw new InvalidDataException("Invalid clearance trial evidence");
            var field=FieldIdentity(row.Source,frame);
            var original=motion.Key(frame.ClassId,pick,0);
            var alternative=motion.Key(frame.ClassId,pick,motion.Incoming);
            var id=(field,original,alternative);
            if (!groups.TryGetValue(id,out var pair))
                groups[id]=pair=new(field,original,alternative,new(),new());
            (draw.Applied?pair.Switched:pair.Control).Observe(row.Loss,row.Milliseconds,row.Kills,row.Deaths,row.Costs);
        }
        if (groups.Count==0 && include==null) throw new InvalidDataException("No clearance trials for this model");
        return groups.Values;
    }

    internal sealed record ClearanceReport(string Client,string ArchiveSha256,bool CompleteHistory,
        int MissingOrigin,int OtherClient,int BeforeRelease,int OtherRevision,int Reused,int UnknownClass,
        TrialCycles[] Groups,CycleEffects Independent)
    {
        public bool NeedsReview=>Independent.NeedsReview || MissingOrigin>0 || UnknownClass>0 ||
            Groups.Any(g=>g.Incomplete || g.Control.Starts<20 || g.Switched.Starts<20 ||
                g.Control.Complete.Deaths+g.Switched.Complete.Deaths>0);
    }

    internal static ClearanceReport ClearanceEvidence(string receipt,string trainingRoot,string after)
    {
        var (release,models)=VerifyRelease(receipt,trainingRoot);
        if (!models.TryGetValue("Clearance",out var entry) || entry.Model.Model!=ClearanceChoice.Family)
            throw new InvalidDataException("Expected released clearance model");
        var (complete,reused)=ReviewSources(entry,after);
        var trial=entry.Trial;
        int missing=0,other=0,before=0,revision=0,repeat=0,unknown=0;
        foreach (var (_,f) in PartitionRows(after))
            if (f.Choice?.Clearance?.Draw is {Trial:true} && f.Policy?.ClearanceModel!=trial.Version) revision++;
        bool Include(string source,HuntTrainingFrame f)
        {
            if (f.Origin==null) {missing++;return false;}
            if (f.Origin.Client!=release.Client) {other++;return false;}
            if (f.Choice!.Started<release.CreatedUtc.ToUnixTimeMilliseconds()) {before++;return false;}
            if (!complete || reused.Contains(source)) repeat++;
            if (!trial.TrainingClasses.Contains(f.ClassId) || !trial.TestedClasses.Contains(f.ClassId)) unknown++;
            return true;
        }
        var groups=ClearanceTrials(after,entry.Model,Include).ToArray();
        var independent=groups.Where(g=>complete && !reused.Contains(g.Context.Source) &&
            trial.TrainingClasses.Contains(g.Context.ClassId) && trial.TestedClasses.Contains(g.Context.ClassId));
        return new(release.Client,release.ArchiveSha256,complete,missing,other,before,revision,repeat,unknown,
            groups,CompareTrials(trial.Version,independent));
    }

    internal static IEnumerable<TrialCycles> CycleTrials(string dataset,HuntLossModel model)
    {
        if (model.Model!=CycleForecast.Family || model.Revision==null) throw new InvalidDataException("Expected cycle model");
        var groups=new Dictionary<(FieldKey,string,string),TrialCycles>();
        foreach (var row in DecisionCycles(dataset))
        {
            var frame=row.Start;
            if (frame.Choice?.Cycle is not {Trial:true} trial || frame.Policy?.CycleModel!=model.Revision) continue;
            if (frame.Origin==null) throw new InvalidDataException("Missing trial identity");
            if (!CycleForecast.Score(frame,model).SequenceEqual(frame.CycleScores!))
                throw new InvalidDataException("Cycle trial prediction mismatch");
            var field=FieldIdentity(row.Source,frame);
            var original=CycleForecast.Key(frame,frame.Choice.Options[0]);
            var alternative=CycleForecast.Key(frame,frame.Choice.Options[trial.Suggested]);
            var id=(field,original,alternative);
            if (!groups.TryGetValue(id,out var pair))
                groups[id]=pair=new(field,original,alternative,new(),new());
            (trial.Applied?pair.Switched:pair.Control).Observe(row.Loss,row.Milliseconds,row.Kills,row.Deaths,row.Costs);
        }
        if (groups.Count==0) throw new InvalidDataException("No cycle trials for this model");
        return groups.Values;
    }

    internal sealed record CycleReview(string Customer,string Key,int Starts,int Unknown,int InterruptedDeaths,
        int Empty,int Slow,int Productive,CycleStats Complete)
    {
        public int RouteTrialUnknown {get;init;}
    }
    internal static IEnumerable<CycleReview> CycleReport(string dataset)
    {
        var groups=new Dictionary<(string,string),CycleReview>();
        foreach (var row in DecisionCycles(dataset))
        {
            var key=Key(row.Start,CycleForecast.Family);
            var id=(row.Source,key);
            if (!groups.TryGetValue(id,out var g)) g=new(row.Source,key,0,0,0,0,0,0,new());
            if (row.Milliseconds>0) g.Complete.Add(row.Milliseconds,row.Kills,row.Deaths,row.Costs.Recovery,row.Costs);
            groups[id]=g with {Starts=g.Starts+1,Unknown=g.Unknown+(row.Loss==null?1:0),
                RouteTrialUnknown=g.RouteTrialUnknown+(row.Reason=="routeTrial"?1:0),
                InterruptedDeaths=g.InterruptedDeaths+(row.Milliseconds==0 && row.Deaths>0?1:0),
                Empty=g.Empty+(row.Reason=="empty"?1:0),Slow=g.Slow+(row.Reason=="slow"?1:0),
                Productive=g.Productive+(row.Reason=="productive"?1:0)};
        }
        return groups.Values.OrderBy(r=>r.Customer,StringComparer.Ordinal).ThenBy(r=>r.Key,StringComparer.Ordinal);
    }
}
