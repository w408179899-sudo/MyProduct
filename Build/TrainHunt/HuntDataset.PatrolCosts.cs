using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    // One early sighting can match at most one decision. A decision may contain more than
    // one patrol, so its cycle totals are shared and must not be counted once per token.
    internal sealed record PatrolCost(FieldKey Field,Guid Run,int Seq,long At,int? PassSeq,int? Pass,
        int Token,uint Entry,bool Elite,bool HighLevel,double EntrySeconds,double? Risk,string Action,
        int SelectedToken,int Options,TargetOption? Candidate,TargetOption Selected,double SelectedExtraYards,
        double StartHealthPercent)
    {
        public PatrolFollow Follow {get;}=new();
        public ClearanceChoice? Clearance {get;init;}
        public bool? FirstThreatWhileAnother {get;private set;}
        public int PatrolsInChoice {get;internal set;}
        public string End {get;internal set;}="unfinished";
        public long? CycleMs {get;internal set;}
        public int? Kills {get;internal set;}
        public int DeathsSeen {get;internal set;}
        public long MovingMs {get;private set;}
        public long MovingBeforeKillMs {get;private set;}
        public long? FirstThreatMs {get;private set;}
        public string? ThreatSide {get;private set;}
        public long? KillMs {get;private set;}
        public int OtherKillsBefore {get;private set;}
        public int OtherKillsAfter {get;private set;}
        public long? RemainingCycleMs=>CycleMs-KillMs;
        public bool OtherThreatSeen {get;private set;}
        public bool Escaped {get;private set;}
        public bool CompleteSurveys {get;private set;}=true;
        public bool? SoloKillObserved {get;private set;}
        public long? RecoveryMs {get;internal set;}
        public long? CombatMs {get;internal set;}
        public long? LootMs {get;internal set;}
        public double? NetDropsPercent {get;internal set;}
        public double? HealthCoverage {get;internal set;}
        private bool dead,otherBeforeKill;
        private long survey,time;

        internal void Start(HuntTrainingFrame f)
        {
            Escaped=f.Escaping;
            if (!PatrolInput.Complete(f)) {CompleteSurveys=false;return;}
            survey=f.SurveyVersion!.Value;
            time=f.At-f.SurveyAgeMs!.Value;
            Observe(f);
        }

        private void Observe(HuntTrainingFrame f)
        {
            var units=f.Units!;
            if (units.Any(u=>u.Token!=Token && (u.Threat || u.PetAttacking)))
            {
                OtherThreatSeen=true;
                if (KillMs==null) otherBeforeKill=true;
            }
            var patrol=units.FirstOrDefault(u=>u.Token==Token);
            if (patrol!=null && patrol.Entry!=Entry) CompleteSurveys=false;
            if (KillMs==null && patrol is {Threat:true} && patrol.Entry==Entry && FirstThreatMs==null)
            {
                FirstThreatMs=f.At-At;
                FirstThreatWhileAnother=units.Any(u=>u.Token!=Token && u.Threat);
                ThreatSide=patrol.ThreatSide??"unknown";
            }
        }

        internal void Step(HuntTrainingFrame previous,HuntTrainingFrame current,bool gained)
        {
            var elapsed=current.At-At;
            if (previous.Moving)
            {
                MovingMs+=current.At-previous.At;
                if (KillMs==null) MovingBeforeKillMs+=current.At-previous.At;
            }
            if (current.Life!="Alive") dead=true;
            if (current.Choice==null && current.Engaged!=0 && current.Engaged!=Token && current.Combat==true)
            {
                OtherThreatSeen=true;
                if (KillMs==null) otherBeforeKill=true;
            }
            bool killed=gained && current.LastKill==Token;
            // A new selection only closes counters. Its targets belong to the next cycle.
            if (current.Choice==null)
            {
                Escaped|=current.Escaping;
                if (!PatrolInput.Complete(current)) CompleteSurveys=false;
                else if (current.SurveyVersion!=survey)
                {
                    var stamp=current.At-current.SurveyAgeMs!.Value;
                    if (current.SurveyVersion<survey || stamp-time is <=0 or >5000) CompleteSurveys=false;
                    time=stamp;
                    survey=current.SurveyVersion!.Value;
                    Observe(current);
                }
            }
            if (current.At-time>5000) CompleteSurveys=false;
            if (!gained) return;
            if (killed && KillMs==null)
            {
                KillMs=elapsed;
                SoloKillObserved=dead || otherBeforeKill || OtherKillsBefore>0?false:
                    CompleteSurveys && FirstThreatMs!=null?true:null;
            }
            else if (!killed)
            {
                if (KillMs==null) OtherKillsBefore++; else OtherKillsAfter++;
            }
        }
    }

    // Fixed observation horizon continues across selections. It never uses a later kill
    // to fill an interval that straddles the cutoff.
    internal sealed class PatrolFollow
    {
        internal const int Horizon=30000;
        public string End {get;private set;}="unfinished";
        public long ObservedMs {get;private set;}
        public int? Kills=>End=="complete"?kills:null;
        public long? PatrolKillMs {get;private set;}
        public int ConfirmedAfterPatrol {get;private set;}
        public bool DeathSeen {get;private set;}
        public bool EscapeSeen {get;private set;}
        public long? SameTokenThreatAfterNextChoiceMs {get;private set;}
        public long? LaterSelectedMs {get;private set;}
        public long? OtherSameEntryThreatAfterKillMs {get;private set;}
        public int FreshSurveys {get;private set;}
        private int kills;
        private long? nextAt;
        private long survey;
        internal bool Step(PatrolCost row,HuntTrainingFrame previous,HuntTrainingFrame f,bool boundary)
        {
            if (row.Run!=f.Run) return true;
            var gained=f.ConfirmedKills>previous.ConfirmedKills;
            if (boundary || gained && f.LastKill<=0)
            {
                End="gap";
                return true;
            }
            var elapsed=f.At-row.At;
            if (elapsed>Horizon)
            {
                End=gained || (previous.Life=="Alive")!=(f.Life=="Alive")?"deadline":"complete";
                if (End=="complete") ObservedMs=Horizon;
                return true;
            }
            ObservedMs=elapsed;
            DeathSeen|=f.Life is "Dead" or "Ghost";
            EscapeSeen|=f.Escaping;
            if (gained)
            {
                kills++;
                if (f.LastKill==row.Token) PatrolKillMs??=elapsed;
                else if (PatrolKillMs!=null) ConfirmedAfterPatrol++;
            }
            if (f.Choice?.Token==row.Token || f.Intended==row.Token && nextAt!=null)
                LaterSelectedMs??=elapsed;
            if (PatrolInput.Complete(f) && f.SurveyVersion>survey && f.At-f.SurveyAgeMs>row.At)
            {
                FreshSurveys++;
                survey=f.SurveyVersion!.Value;
                foreach (var u in f.Units!)
                {
                    if (!u.Threat || u.Entry!=row.Entry) continue;
                    if (f.At-f.SurveyAgeMs>nextAt && u.Token==row.Token && PatrolKillMs==null &&
                        LaterSelectedMs==null && !PatrolInput.DirectedAt(f,u))
                        SameTokenThreatAfterNextChoiceMs??=elapsed;
                    if (u.Token!=row.Token && PatrolKillMs is {} kill && elapsed-f.SurveyAgeMs>kill)
                        OtherSameEntryThreatAfterKillMs??=elapsed;
                }
            }
            if (f.Choice!=null) nextAt??=f.At;
            if (elapsed<Horizon) return false;
            End="complete";
            return true;
        }
    }

    internal sealed record PatrolScene(FieldKey Field,uint Entry,bool? Repeated,bool Elite,bool HighLevel,
        bool LowHealth,int ArrivalBand,int WalkBand,bool NearOthers,bool RiskAlong,bool Direct,int Options);

    internal sealed class PatrolArm
    {
        private readonly HashSet<Guid> runs=[];
        public int Runs=>runs.Count;
        public int Decisions {get;private set;}
        public int FollowComplete {get;private set;}
        public int FollowOverlaps {get;private set;}
        public int FollowUnknown=>Decisions-FollowComplete-FollowOverlaps;
        public long FollowKills {get;private set;}
        public int FollowDeaths {get;private set;}
        public int FollowLaterSelected {get;private set;}
        public int FollowSameTokenThreat {get;private set;}
        public int FollowOtherSameEntryThreat {get;private set;}
        public double? MeanKills30s=>FollowComplete==0 || FollowUnknown!=0?null:FollowKills/(double)FollowComplete;
        public int Complete {get;private set;}
        public int Interrupted=>Decisions-Complete;
        public int DeathsSeen {get;private set;}
        public int InterruptedDeaths {get;private set;}
        public int ThreatObserved {get;private set;}
        public int ConcurrentThreat {get;private set;}
        public int IncompleteSurveys {get;private set;}
        public int PatrolKills {get;private set;}
        public int SoloObserved {get;private set;}
        public int SoloUnknown {get;private set;}
        public int Escapes {get;private set;}
        public long ElapsedMs {get;private set;}
        public long MovingMs {get;private set;}
        public long RecoveryMs {get;private set;}
        public long Kills {get;private set;}
        public long OtherKillsAfter {get;private set;}
        public long RemainingMs {get;private set;}
        public double? KillsPerHour=>ElapsedMs==0?null:Kills*3600000d/ElapsedMs;
        public double? MovingMsPerDecision=>Complete==0?null:MovingMs/(double)Complete;
        public double? RecoveryMsPerDecision=>Complete==0?null:RecoveryMs/(double)Complete;
        internal void Add(PatrolCost row,bool overlap)
        {
            Decisions++;
            if (overlap) FollowOverlaps++;
            else
            {
                if (row.Follow.DeathSeen) FollowDeaths++;
                if (row.Follow.LaterSelectedMs!=null) FollowLaterSelected++;
                if (row.Follow.SameTokenThreatAfterNextChoiceMs!=null) FollowSameTokenThreat++;
                if (row.Follow.OtherSameEntryThreatAfterKillMs!=null) FollowOtherSameEntryThreat++;
                if (row.Follow.Kills is {} kills) {FollowComplete++;FollowKills+=kills;}
            }
            DeathsSeen+=row.DeathsSeen;
            if (row.CycleMs is not {} ms) {InterruptedDeaths+=row.DeathsSeen;return;}
            runs.Add(row.Run);
            Complete++;
            if (row.FirstThreatMs!=null) ThreatObserved++;
            if (row.FirstThreatWhileAnother==true) ConcurrentThreat++;
            if (!row.CompleteSurveys) IncompleteSurveys++;
            if (row.Escaped) Escapes++;
            if (row.KillMs!=null)
            {
                PatrolKills++;
                if (row.SoloKillObserved==true) SoloObserved++;
                if (row.SoloKillObserved==null) SoloUnknown++;
                RemainingMs+=row.RemainingCycleMs!.Value;
                OtherKillsAfter+=row.OtherKillsAfter;
            }
            Kills+=row.Kills!.Value;
            ElapsedMs+=ms;
            MovingMs+=row.MovingMs;
            RecoveryMs+=row.RecoveryMs!.Value;
        }
    }

    internal sealed record PatrolComparison(PatrolScene Scene,PatrolArm Selected,PatrolArm Other)
    {
        public double? MeanKills30sChange=>Selected.MeanKills30s-Other.MeanKills30s;
        public bool HasBoth=>Selected.Complete>0 && Other.Complete>0;
        public bool Interrupted=>Selected.Interrupted+Other.Interrupted>0;
        public double? KillsPerHourChange=>Interrupted?null:Selected.KillsPerHour-Other.KillsPerHour;
        public double? MovingMsChange=>Interrupted?null:Selected.MovingMsPerDecision-Other.MovingMsPerDecision;
        public double? RecoveryMsChange=>Interrupted?null:Selected.RecoveryMsPerDecision-Other.RecoveryMsPerDecision;
    }

    internal sealed record PatrolReport(int Choices,int Multiple,int Uncertain,int Only,int MissingOrigin,
        Dictionary<string,int> Filtered,PatrolComparison[] Comparisons)
    {
        public int MatchedScenes=>Comparisons.Count(c=>c.HasBoth);
        public int ComparableChoices=>Comparisons.Sum(c=>c.Selected.Decisions+c.Other.Decisions);
    }

    internal static PatrolReport PatrolImpact(string dataset,bool frozen=false)
    {
        var pairs=new Dictionary<PatrolScene,PatrolComparison>();
        var filtered=new Dictionary<string,int>();
        int choices=0,multiple=0,uncertain=0,only=0,missing=0;
        (Guid,int)? previous=null;
        Guid run=Guid.Empty;
        long last=0;
        foreach(var row in PatrolCosts(dataset,frozen))
        {
            var key=(row.Run,row.Seq);
            if (previous==key) continue;
            previous=key;
            choices++;
            if (row.PatrolsInChoice!=1) {multiple++;continue;}
            if (row.Action.StartsWith("filtered-",StringComparison.Ordinal))
            {
                filtered[row.Action]=filtered.GetValueOrDefault(row.Action)+1;
                continue;
            }
            if (row.Action=="uncertain") {uncertain++;continue;}
            if (row.Action=="only") {only++;continue;}
            if (row.Field.Origin==null) {missing++;continue;}
            var option=row.Candidate!;
            var scene=new PatrolScene(row.Field,row.Entry,row.Pass==null?null:row.Pass>1,row.Elite,row.HighLevel,
                row.StartHealthPercent<60,row.EntrySeconds switch {<=2=>0,<=4=>1,_=>2},
                option.Walk switch {<10=>0,<20=>1,_=>2},option.Nearby>0,
                option.Dangerous>0 || option.Along>0,option.Direct,row.Options);
            if (!pairs.TryGetValue(scene,out var pair)) pairs.Add(scene,pair=new(scene,new(),new()));
            bool overlap=row.Run==run && row.At-last<PatrolFollow.Horizon;
            if (!overlap) {run=row.Run;last=row.At;}
            (row.Action=="selected"?pair.Selected:pair.Other).Add(row,overlap);
        }
        return new(choices,multiple,uncertain,only,missing,filtered,pairs.Values.ToArray());
    }

    internal static IEnumerable<PatrolCost> PatrolCosts(string dataset,bool frozen=false)
    {
        var choices=new Dictionary<(Guid,int),List<PatrolCost>>();
        var following=new List<PatrolCost>();
        void Advance(HuntTrainingFrame prior,HuntTrainingFrame current,bool boundary)
        {
            for (int i=following.Count-1;i>=0;i--)
                if (following[i].Follow.Step(following[i],prior,current,boundary)) following.RemoveAt(i);
        }
        void Match(PatrolPass pass,HuntTrainingFrame f,HuntUnit unit)
        {
            var pick=f.Choice!;
            var trace=pick.Approach!;
            int index=Array.IndexOf(trace.Tokens,pass.Token);
            var candidate=index<0?null:pick.Options[index];
            var selected=pick.Options[pick.Selected];
            var action=index<0?"filtered-"+trace.Filtered!.Single(x=>x.Token==pass.Token).Reason:
                unit.Threat || unit.Tapped || unit.PetAttacking || f.Escaping || f.Combat!=false || f.Threats!=0 ||
                f.Intended!=pick.Token || f.Policy?.HuntMode!="Free" || f.At-pick.Started>1500?"uncertain":
                index!=pick.Selected?"other":pick.Options.Length==1?"only":"selected";
            var cost=new PatrolCost(pass.Field,f.Run,f.Seq,f.At,pass.Seq,pass.Pass,pass.Token,pass.Entry,
                pass.Elite,pass.HighLevel,pass.EntrySeconds,
                pass.Start.PatrolScores?.SingleOrDefault(p=>p.Token==pass.Token)?.Risk,
                action,pick.Token,pick.Options.Length,candidate,selected,trace.Extra(selected),100d*pick.Health/pick.Maximum);
            OpenChoice(f,cost);
        }
        void Capture(FieldKey field,HuntTrainingFrame f)
        {
            var pick=f.Choice!;
            var motion=pick.Clearance!;
            var index=motion.Incoming;
            var trace=pick.Approach!;
            var target=motion.Motions[index];
            var selected=pick.Options[pick.Selected];
            // Classification is fixed by the ranking survey. Later combat on the recording
            // frame must not remove fast contacts from either side.
            OpenChoice(f,new(field,f.Run,f.Seq,f.At,null,null,trace.Tokens[index],target.Entry,
                false,false,target.Enters(motion.Radius)!.Value,null,pick.Selected==index?"selected":"other",
                pick.Token,pick.Options.Length,pick.Options[index],selected,trace.Extra(selected),
                100d*pick.Health/pick.Maximum){Clearance=motion});
        }
        void OpenChoice(HuntTrainingFrame f,PatrolCost cost)
        {
            cost.Start(f);
            following.Add(cost);
            var key=(f.Run,f.Seq);
            if (!choices.TryGetValue(key,out var items)) choices.Add(key,items=[]);
            items.Add(cost);
        }
        foreach(var _ in Patrols(dataset,decision:Match,advance:Advance,capture:frozen?Capture:null)) { }
        if (choices.Count==0) yield break;
        foreach (var cycle in DecisionCycles(dataset,choices))
        {
            if (!choices.Remove((cycle.Start.Run,cycle.Start.Seq),out var items)) continue;
            foreach (var cost in items)
            {
                cost.PatrolsInChoice=items.Count;
                cost.End=cycle.Reason;
                cost.DeathsSeen=cycle.Deaths;
                if (cycle.Milliseconds>0)
                {
                    cost.CycleMs=cycle.Milliseconds;
                    cost.Kills=cycle.Kills;
                    cost.RecoveryMs=cycle.Costs.Recovery;
                    cost.CombatMs=cycle.Costs.Combat;
                    cost.LootMs=cycle.Costs.Loot;
                    cost.HealthCoverage=cycle.Costs.HealthMs/(double)cycle.Milliseconds;
                    if (cycle.Costs.HealthMs==cycle.Milliseconds) cost.NetDropsPercent=cycle.Costs.Drops;
                }
                yield return cost;
            }
        }
        if (choices.Count>0) throw new InvalidDataException("Patrol decision missing during cycle replay");
    }
}
