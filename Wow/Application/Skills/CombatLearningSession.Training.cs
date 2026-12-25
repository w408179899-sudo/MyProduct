using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed partial class CombatLearningSession
{
    private void CaptureEffects(SkillCombatFrame frame)
    {
        if (frame.Effects is not {} e || e.Tick!=frame.GameTick ||
            _timeline.Effects.LastOrDefault() is {} prior &&
            unchecked((int)(e.Tick-prior.Tick))<=0) return;
        var effects=_timeline.Effects;
        // Preserve referenced samples. Late in a long fight, refresh the last
        // unreferenced slot instead of exhausting the budget while waiting.
        int last=effects.Count-1;
        if(last>=15 && !_timeline.Observations.Any(x=>x.Before.EffectsIndex==last || x.After?.EffectsIndex==last))
            effects[last]=e;
        else if(effects.Count<24) effects.Add(e);
    }

    private TrainingFrame Capture(SkillCombatFrame f)
    {
        CaptureEffects(f);
        var r=f.Rogue;
        var hp=f.PlayerHealth;
        var last=_timeline.Effects.LastOrDefault();
        int? index=last!=null && unchecked(f.GameTick-last.Tick)<=2000 ? _timeline.Effects.Count-1 : null;
        var distance=f.TargetDistance ?? f.MeleeDistance;
        return new(f.GameTick,hp?.Current,hp?.Maximum,r?.Health ?? f.EnemyHealth?.Current,
            r?.MaximumHealth ?? f.EnemyHealth?.Maximum,
            r is null ? f.ObservedPower : new CombatPower(3,r.Energy,r.Maximum),r?.Points,
            f.CastingSpell,f.ChannelSpell,f.GlobalCooldown,
            distance is >=0 && float.IsFinite(distance.Value) ? distance : null,index);
    }

    private void CaptureInput(SkillCombatFrame frame,CombatStep step)
    {
        uint[] ready=!frame.CanFight || frame.BlockedByClaim || frame.Busy ? [] : frame.Keys.Where(x=>frame.ReadyKey(x.Key)!=null).Select(x=>x.Key)
            .Concat(frame.MeleeReadiness.Where(x=>frame.IsMeleeReady(x.Key)).Select(x=>x.Key))
            .Concat(frame.OpeningSkills?.Keys.Where(id=>frame.OpeningKey(id)!=null) ?? [])
            .Where(id=>id!=0).Distinct().Order().Take(96).ToArray();
        _timeline.Observations.Add(new(_steps.Count,Capture(frame),ready,RemainingCooldown(frame,step.SpellId))
            { SubmittedSpellId=step.SpellId, RetryCount=0 });
    }

    internal void RecordRetry(SkillCombatFrame frame,uint spell,uint baselineTick,bool? acknowledged)
    {
        if (!Matches(frame) || _steps.Count==0 || _steps[^1] is not {Feedback:"pending"} step ||
            step.Tick!=baselineTick || step.SpellId!=spell ||
            _timeline.Observations.LastOrDefault() is not {} action || action.StepIndex!=_steps.Count-1) return;
        action.RetryCount++;
        if (unchecked((int)(frame.GameTick-(action.LastRetryTick??baselineTick)))<0)
            _exclusion ??= "retry_out_of_order";
        else action.LastRetryTick=frame.GameTick;
        if (acknowledged!=true)
        {
            action.UnacknowledgedRetries++;
            _exclusion ??= "input_unacknowledged";
            Log("combat.learning.excluded",new() { ["gameTick"]=frame.GameTick,["reason"]="input_unacknowledged" });
        }
    }

    private static uint? RemainingCooldown(SkillCombatFrame frame,uint spell)
    {
        uint? remaining=null;
        if (!frame.Cooldowns.IsDefault)
            foreach(var cd in frame.Cooldowns)
                if(cd.SpellId==spell && cd.ItemId==0 && SkillCooldown.IsActive(frame.GameTick,cd.Start,cd.Duration))
                    remaining=Math.Max(remaining??0,cd.Duration-unchecked(frame.GameTick-cd.Start));
        return remaining;
    }
}
