using Wow.Core.Hunting;
using Wow.Core.Skills;

// Count actual admitted training actions separately from the live planner's narrower comparison window.
internal sealed class BaselineOpportunities
{
    private readonly HashSet<Guid> _seen=[];
    private readonly SortedDictionary<string,int> _reasons=new(StringComparer.Ordinal);
    private int _steps,_close,_choice,_window,_build,_finish,_timing;
    private readonly RogueLearningModel _eligible=new(), _relative=new();

    private static bool Bucket(int points,long health,long maximum,int energy)=>
        energy <= 200 && RogueLearningModel.InWindow(health,maximum,points,energy);

    internal void Observe(Guid id,CombatStep[] steps,Battle battle,long duration)
    {
        if (!_seen.Add(id)) return;
        foreach (var step in steps)
        {
            _steps++;
            string reason;
            if (step.Builder==0 || step.Finisher==0 || step.Builder==step.Finisher ||
                step.SpellId!=step.Builder && step.SpellId!=step.Finisher)
                reason="otherActionOrRanks";
            else if (step.Points is not (2 or 3)) reason="otherPoints";
            else if (step.MaxHealth <= 0) reason="otherMaximum";
            else if (step.Health <= 0 || step.Health > step.MaxHealth/3) reason="otherHealth";
            else if (!Bucket(step.Points,step.Health,step.MaxHealth,step.Energy)) reason="otherEnergy";
            else
            {
                _close++;
                if (step.Candidates is null || step.Candidates.Count(id=>id!=6603)!=2 || !step.Candidates.Contains(step.Builder) || !step.Candidates.Contains(step.Finisher))
                    reason="notExactPair";
                else
                {
                    _choice++;
                    reason=step.Health<=step.MaxHealth/5?"insideHealthWindow":"aboveTwentyPercent";
                }
            }
            _reasons[reason]=_reasons.GetValueOrDefault(reason)+1;
        }
        foreach (var action in battle.Actions)
        {
            var s=action.State;
            if (!Bucket(s.Points,s.Health,s.MaximumHealth,s.Energy)) continue;
            _relative.Observe(s,action.Spell,action.Ms);
            if (s.Health>s.MaximumHealth/5) continue;
            _window++;
            if (action.Spell==s.Builder) _build++; else _finish++;
            if (steps[^1].Feedback=="kill_pending" && steps[^1].Tick==action.Tick &&
                steps[^1].SpellId==action.Spell && duration-steps[^1].OffsetMs==action.Ms &&
                CombatSequenceModel.TimingOnly(steps,steps.Length-1,duration)) _timing++;
            _eligible.Observe(s,action.Spell,action.Ms);
        }
    }

    internal object Summary(Battle[] rows)
    {
        var trained=new RogueLearningModel();
        int close=0;
        foreach (var action in rows.SelectMany(x=>x.Actions))
        {
            var s=action.State;
            trained.Observe(s,action.Spell,action.Ms);
            if (Bucket(s.Points,s.Health,s.MaximumHealth,s.Energy)) close++;
        }
        if (close>_choice || _window>close || _window>_reasons.GetValueOrDefault("insideHealthWindow"))
            throw new InvalidDataException("Comparison window and training counts disagree");
        return new {AdmittedBattles=_seen.Count,TrainingBattles=rows.Length,Steps=_steps,StepGroups=_reasons,
            BucketSteps=_close,ExactPair=_choice,FilteredPairSteps=_choice-close,TrainedPairSteps=close,
            WithinThird=close,WithinTwentyPercent=_window,Builders=_build,Finishers=_finish,TimingOnly=_timing,
            TrainingCoverage=BaselineAudit.Coverage(trained),RelativeCoverage=BaselineAudit.Coverage(_relative),
            WindowCoverage=BaselineAudit.Coverage(_eligible)};
    }
}
