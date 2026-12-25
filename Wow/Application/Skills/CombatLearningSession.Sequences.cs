using System.Diagnostics;
using System.Globalization;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed partial class CombatLearningSession
{
    private static readonly Lazy<CombatSequenceModel> Seed = new(CombatSequenceModel.LoadSeed);
    private CombatSequenceModel? _sequenceSeed;
    private CombatSequenceTrace? _sequencePending;
    private SkillCombatFrame? _sequenceExpected;
    // Care, loot or a gear change can precede the deferred commit of a kill.
    private static string SequenceKit(BattleTimeline t) =>
        t.Equipment is null ? t.Loadout : t.Loadout+"-"+t.Equipment;

    // Alternate when an earlier stage would otherwise assign every encounter.
    // This decision uses prior encounters only, never the outcome of this fight.
    private bool ReserveSequence(string scope)
    {
        if (_progress.YieldSequenceTurn || _equipment is null ||
            _progress.Sequences is not {} model) return false;
        var kit=_loadout+"-"+_equipment;
        uint builder=0, finisher=0;
        foreach (var skill in _catalog)
        {
            if(!skill.Enabled) continue;
            if(skill.Id is 1752 or 1757) builder=skill.Id;
            if(skill.Id is 2098 or 6760) finisher=skill.Id;
        }
        if(builder==0 || finisher==0 || !_policy.ReadyToExplore(scope,builder.ToString(CultureInfo.InvariantCulture),
            finisher.ToString(CultureInfo.InvariantCulture))) return false;
        Span<int> counts=stackalloc int[2];
        counts.Clear();
        int follows=0;
        foreach(var c in model.Cells)
        {
            if(!model.MatchesKit(c.Kit,kit) || c.Spell!=finisher || c.Count==c.TimingCount || c.Stars is not (3 or 4)) continue;
            int index=c.Stars-3;
            counts[index]+=c.Count-c.TimingCount;
            if(c.Prefix is [..,var last] && last==builder) follows|=1<<index;
            if((follows & 1<<index)!=0 && counts[index]>=3) return true;
        }
        return false;
    }

    private void StartSequences()
    {
        try
        {
            _sequenceSeed=Seed.Value;
            _progress.Sequences ??= new();
            Log("combat.learning.sequences",new() { ["model"]=CombatSequenceModel.Name,
                ["initial"]=_sequenceSeed.Samples, ["personal"]=_progress.Sequences.Samples,
                ["patterns"]=_progress.Sequences.Patterns });
        }
        catch(Exception error)
        {
            _sequenceSeed=null;
            Log("combat.learning.sequence_unavailable",new() { ["reason"]=error.GetType().Name });
        }
    }

    private bool TrySequence(SkillCombatFrame frame,AccountSkillSettings skills,CombatPreferences style,
        out CombatPreferences result)
    {
        result=style;
        if(_progress.Sequences is not {} learner || _sequenceSeed is null || _profile is null ||
            !skills.Enabled || !SafeToExperiment(frame) || frame.Rogue is not {} state || frame.GameTick==0 ||
            _timeline.Sequences.Count>=24 || _steps.Count==0 || _waitAt.HasValue) return false;
        var legal=RoguePlanner.SequenceCandidates(frame,skills.Priority,skills.Rogue,style);
        if(legal.Length<2) return false;
        var last=_steps[^1];
        if(last.Feedback!="confirmed" || last.Acknowledged==false ||
            last.MaxHealth!=state.MaximumHealth || last.Health<state.Health ||
            unchecked(frame.GameTick-last.Tick) is 0 or >8000 || Offset-last.OffsetMs is <=0 or >8000)
            return false;
        var prefix=CombatSequenceModel.Prefix(_steps,_steps.Count);
        if(prefix.Length==0) return false;
        var started=Stopwatch.GetTimestamp();
        var estimates=learner.Rank(SequenceKit(_timeline),prefix,state.Health,state.MaximumHealth,state.Energy,state.Points,legal,_sequenceSeed);
        uint baseline=legal[0];
        var original=estimates.Single(x=>x.SpellId==baseline);
        var other=estimates.First(x=>x.SpellId!=baseline);
        // Separate observational estimates from randomized evidence. An unseen
        // continuation may earn a trial but cannot be presented as a faster action.
        bool comparable=original.Samples>=3 && other.Samples>=3;
        bool better=comparable && other.ExpectedMs+100 < original.ExpectedMs;
        bool expensive=comparable && other.ExpectedMs>original.ExpectedMs*1.2+250;
        bool veto=RoguePlanner.CanCompare(frame,skills.Priority,skills.Rogue) && baseline==1757 &&
            _model?.Predict(new(state.Health,state.MaximumHealth,state.Energy,state.Points,1757,6760))
                is {Trusted:true, SpellId:1757};
        var context=SequenceContext(state,prefix);
        var discovery=_timeline.Equipment is not null && legal.Length==2 &&
            skills.Rogue.FinisherCost<=skills.Rogue.BuilderCost
            ? learner.Discover(SequenceKit(_timeline),prefix,state.Health,state.MaximumHealth,
                state.Energy,state.Points,baseline,other.SpellId) : null;
        var before=_timeline.Actions.Count;
        var time=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var selected=baseline;
        if(time<=10)
        {
            var chosen=Decide("sequence",Number(baseline),[Number(baseline),Number(other.SpellId)],context,true,
                allowChange: !expensive && !veto, rankingStarted: started,
                discover: discovery?.Eligible==true && original.ExpectedMs>=1200);
            if(chosen==Number(other.SpellId)) selected=other.SpellId;
        }
        var d=_timeline.Actions.Count>before ? _timeline.Actions[before] : null;
        var reason=d?.Choice.Reason??"observe";
        if(d?.Result=="expired" || time>10) reason="inference_timeout";
        uint suggested=better ? other.SpellId : baseline;
        if(d?.Choice is { Reason:"stable" or "holdout" } active && active.Suggested==Number(other.SpellId))
            suggested=other.SpellId;
        var trace = new CombatSequenceTrace { Prefix=prefix, Baseline=baseline,Suggested=suggested,Selected=selected,
            AtMs=d?.AtMs??Offset, ActionIndex=d is null ? null : before, Estimates=estimates,Reason=reason,
            Discovery=discovery };
        _timeline.Sequences.Add(trace);
        _sequencePending=trace;
        _sequenceExpected=frame;
        Log("combat.learning.sequence",new() { ["battleId"]=_battleId, ["prefix"]=prefix,
            ["baseline"]=baseline,["suggested"]=suggested,["selected"]=selected,["reason"]=trace.Reason,
            ["alternatives"]=estimates.Length,["rankMs"]=time,["veto"]=veto,["slower"]=expensive,
            ["localBuilders"]=discovery?.LocalBuilders,["localFinishers"]=discovery?.LocalFinishers,
            ["followups"]=discovery?.Followups,["guided"]=d?.Choice.Guided,
            ["credits"]=d?.Choice.SharedCredits,["eligible"]=discovery?.Eligible,
            ["depth"]=estimates[0].MatchedDepth,["samples"]=estimates[0].Samples,
            ["local"]=estimates[0].LocalSamples,["next"]=estimates[0].Continuation });
        if(selected!=baseline)
            result=style with { Advice=new(frame.Session,frame.Target,state,selected) { Sequence=true,Tick=frame.GameTick } };
        return true;
        static string Number(uint value) => value.ToString(CultureInfo.InvariantCulture);
    }

    private void RecordSequence(int index, CombatStep step, SkillCombatFrame issued,
        AccountSkillSettings settings, CombatPreferences style)
    {
        if(_sequencePending is not {} trace) return;
        var expected=_sequenceExpected;
        _sequenceExpected=null;
        _sequencePending=null;
        if(index>=_steps.Count)
        {
            SetSequenceResult(trace,"aborted");
            return;
        }
        trace.StepIndex=index;
        trace.Actual=step.SpellId;
        if(trace.Actual==trace.Selected && (expected is null ||
            !RoguePlanner.SameSequenceOpportunity(expected,issued,settings,style,
                trace.Estimates.First(x=>x.SpellId!=trace.Baseline).SpellId)))
        {
            trace.StateChanged=true;
            Log("combat.learning.sequence_state_changed",new() { ["battleId"]=_battleId,
                ["expectedEnergy"]=expected?.Rogue?.Energy,["energy"]=step.Energy,
                ["expectedHealth"]=expected?.Rogue?.Health,["health"]=step.Health });
        }
        SetSequenceResult(trace,step.SpellId==0 ? "blocked" : step.SpellId!=trace.Selected ? "aborted" : "pending");
    }

    private void ResolveSequence(int index,string outcome)
    {
        if(_timeline.Sequences.LastOrDefault() is {Result:"pending"} trace && trace.StepIndex==index)
            SetSequenceResult(trace,outcome);
    }

    private void SetSequenceResult(CombatSequenceTrace trace,string result)
    {
        trace.Result=result;
        if(trace.ActionIndex is not {} id) return;
        var action=_timeline.Actions[id];
        if(action.Result=="expired") return;
        action.Result=trace.StateChanged ? "aborted" : result;
        action.ResolvedMs=Offset;
    }

    private void FinishSequences(CombatRecord record,BattleTimeline t)
    {
        if(_progress.Sequences is not {} learner || _sequenceSeed is null || record.ClassId!=4) return;
        if(_sequencePending is {} pending) SetSequenceResult(pending,"aborted");
        foreach(var trace in t.Sequences)
        {
            if(!t.Clean || trace.StateChanged || trace.StepIndex is not {} i ||
                i>=record.Steps.Length || trace.Actual!=record.Steps[i].SpellId) continue;
            trace.TimingOnly=trace.Result=="kill_pending" &&
                CombatSequenceModel.TimingOnly(record.Steps,i,record.DurationMs);
            if(trace.Result!="confirmed" && !trace.TimingOnly) continue;
            trace.ObservedMs=Math.Clamp(record.DurationMs-record.Steps[i].OffsetMs,1,CombatSequenceModel.Horizon);
        }
        int added=t.Clean ? learner.Learn(SequenceKit(t),record.Steps,record.DurationMs) : 0;
        Log("combat.learning.sequence_result",new() { ["battleId"]=record.BattleId,["added"]=added,
            ["samples"]=learner.Samples,["timingOnly"]=learner.TimingSamples,
            ["patterns"]=learner.Patterns,["opportunities"]=t.Sequences.Count,
            ["stateChanged"]=t.Sequences.Count(x=>x.StateChanged),
            ["changed"]=t.Sequences.Count(x=>x.Actual!=0 && x.Actual!=x.Baseline),
            ["confirmed"]=t.Sequences.Count(x=>x.Result=="confirmed") });
    }

    // All members must be within the estimator's two-bucket health radius.
    internal static string SequenceContext(RogueState state, uint[] prefix) =>
        $"n3.p{state.Points}.h{(state.Health-1)/30}.m{state.MaximumHealth/100}.e{state.Energy/40}.s{string.Join('-',prefix)}";
}
