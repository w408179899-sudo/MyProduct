using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    // Bound the target evidence to the nomination's own continuous cycle. The next choice
    // can close the previous kill, but its combat state belongs to the new choice.
    internal sealed class TargetProgress(HuntTrainingFrame first)
    {
        private readonly int _token=first.Choice!.Token;
        private long _lastSurvey=first.Choice!.Cycle?.Survey ?? first.Choice.Clearance!.Survey;
        internal long? ContactMs,KillMs;
        internal int OtherKills;
        internal bool OtherFirst,OriginalKilled;
        private bool _dead;
        internal void Step(HuntTrainingFrame frame,bool gained)
        {
            var elapsed=frame.At-first.At;
            if (gained)
            {
                if (frame.LastKill==_token)
                {
                    ContactMs??=elapsed;
                    KillMs??=elapsed;
                }
                else
                {
                    OtherKills++;
                    if (KillMs==null) OtherFirst=true;
                    if ((first.Choice!.Cycle?.Applied==true || first.Choice.Clearance?.Draw?.Applied==true) && frame.LastKill==first.Choice.Approach!.Tokens[0])
                        OriginalKilled=true;
                }
            }
            if (frame.Life!="Alive") _dead=true;
            if (_dead || ContactMs!=null || frame.Choice!=null) return;
            bool fresh=frame.SurveyVersion>_lastSurvey && frame.SurveyAgeMs is >=0 and <=1500 &&
                frame.At-frame.SurveyAgeMs>=first.At && KnownThreats(frame) && frame.Visible==frame.Units!.Length;
            if (fresh) _lastSurvey=frame.SurveyVersion!.Value;
            if (frame.Engaged==_token && frame.Target==_token && frame.Combat==true ||
                fresh && frame.Units!.Any(u=>u.Token==_token && (u.Threat || u.PetAttacking)) ||
                frame.Skills?.Any(s=>s.Token==_token && s.Feedback=="confirmed" && s.Acknowledged==true)==true)
                ContactMs=elapsed;
        }
    }

    internal sealed class TargetResults
    {
        public int Contacted {get;private set;}
        public int Killed {get;private set;}
        public int Completed {get;private set;}
        public int CompletedKills {get;private set;}
        public int OtherKills {get;private set;}
        public int OtherFirst {get;private set;}
        public int OriginalKilledAfterSwitch {get;private set;}
        public int NoContactAtClose {get;private set;}
        public int ContactOnlyAtClose {get;private set;}
        public int Unresolved {get;private set;}
        private long _contactMs,_killMs;
        public double? MeanObservedContactMs=>Contacted==0?null:(double)_contactMs/Contacted;
        public double? MeanObservedKillMs=>Killed==0?null:(double)_killMs/Killed;
        public double? CompletedKillRate=>Completed==0?null:(double)CompletedKills/Completed;

        internal void Add(TargetProgress? progress,bool complete)
        {
            if (progress==null) { Unresolved++; return; }
            if (progress.ContactMs is long contact) { Contacted++; _contactMs+=contact; }
            if (progress.KillMs is long kill) { Killed++; _killMs+=kill; }
            OtherKills+=progress.OtherKills;
            if (progress.OtherFirst) OtherFirst++;
            if (progress.OriginalKilled) OriginalKilledAfterSwitch++;
            if (!complete)
            {
                if (progress.KillMs==null) Unresolved++;
                return;
            }
            Completed++;
            if (progress.KillMs!=null) CompletedKills++;
            else if (progress.ContactMs!=null) ContactOnlyAtClose++;
            else NoContactAtClose++;
        }
    }

    internal sealed record CycleDelta(double KillsPerHour,double DeathsPerHour,double SelectedKillRate,
        double AdverseRate,double RecoveryFraction,double? PotionsPerHour)
    {
        public bool Regression=>KillsPerHour<0 || DeathsPerHour>0 || SelectedKillRate<0 || AdverseRate>0;
    }
    internal sealed record CustomerEffect(string Source,int Groups,int Unmatched,int Incomplete,
        int ControlStarts,int SwitchedStarts,int MatchedWeight,CycleDelta? Change);
    internal sealed record CycleEffects(string Revision,CustomerEffect[] Customers,CycleDelta? ByCustomer,
        CycleDelta? ByMatchedVolume,int MatchedCustomers,int RegressedGroups)
    {
        public bool NeedsReview=>MatchedCustomers<2 || RegressedGroups!=0 ||
            Customers.Any(c=>c.Unmatched>0 || c.Incomplete>0) ||
            ByCustomer is not {KillsPerHour:>0,Regression:false} ||
            ByMatchedVolume is not {KillsPerHour:>0,Regression:false};
    }

    private static CycleDelta Difference(TrialCycles trial)
    {
        var a=trial.Control;
        var b=trial.Switched;
        static double Recovery(CycleArm arm)=>(double)arm.Complete.RecoveryMs/arm.Complete.Ms;
        static double? Potions(CycleArm arm)=>arm.Complete.SupplyCycles==arm.Starts?arm.Complete.PotionRequestsPerHour:null;
        return new(trial.KillsPerHourChange!.Value,trial.DeathsPerHourChange!.Value,trial.SelectedKillRateChange!.Value,
            (double)b.Adverse/b.Starts-(double)a.Adverse/a.Starts,Recovery(b)-Recovery(a),Potions(b)-Potions(a));
    }

    private static CycleDelta? Weighted((int N,CycleDelta Value)[] rows)
    {
        if (rows.Length==0) return null;
        var total=rows.Sum(x=>(long)x.N);
        double Mean(Func<CycleDelta,double> field)=>rows.Sum(x=>x.N*field(x.Value))/total;
        return new(Mean(x=>x.KillsPerHour),Mean(x=>x.DeathsPerHour),Mean(x=>x.SelectedKillRate),
            Mean(x=>x.AdverseRate),Mean(x=>x.RecoveryFraction),
            rows.All(x=>x.Value.PotionsPerHour!=null)?Mean(x=>x.PotionsPerHour!.Value):null);
    }

    // Compare only within the same character, settings, map and pair of candidate buckets.
    // A large one-sided cohort must not outweigh a small group with actual controls.
    internal static CycleEffects CycleImpact(string dataset,HuntLossModel model)
    {
        CheckPartitions(dataset);
        var trials=model.Model==ClearanceChoice.Family?ClearanceTrials(dataset,model):CycleTrials(dataset,model);
        return CompareTrials(model.Revision!,trials);
    }

    private static CycleEffects CompareTrials(string revision,IEnumerable<TrialCycles> trials)
    {
        var customers=new List<CustomerEffect>();
        int regressed=0;
        foreach (var group in trials.GroupBy(x=>x.Context.Source).OrderBy(x=>x.Key,StringComparer.Ordinal))
        {
            var pairs=group.Where(x=>!x.Incomplete)
                .Select(x=>(N:Math.Min(x.Control.Starts,x.Switched.Starts),Value:Difference(x))).ToArray();
            regressed+=pairs.Count(x=>x.Value.Regression);
            var unmatched=group.Count(x=>x.Control.Starts==0 || x.Switched.Starts==0);
            customers.Add(new(group.Key,group.Count(),unmatched,group.Count()-pairs.Length-unmatched,
                group.Sum(x=>x.Control.Starts),group.Sum(x=>x.Switched.Starts),pairs.Sum(x=>x.N),Weighted(pairs)));
        }
        if (customers.Select(c=>c.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=customers.Count)
            throw new InvalidDataException("Ambiguous customer aliases");
        var matched=customers.Where(c=>c.Change!=null).ToArray();
        return new(revision,customers.ToArray(),Weighted(matched.Select(c=>(1,c.Change!)).ToArray()),
            Weighted(matched.Select(c=>(c.MatchedWeight,c.Change!)).ToArray()),matched.Length,regressed);
    }
}
