using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed record SkillClose(uint Baseline, uint Suggested, uint Selected);

internal sealed partial class CombatLearningSession
{
    private readonly Dictionary<uint,string> _skillGroups = [];
    private uint _closeTick;

    private bool PendingClose(SkillCombatFrame frame) => _classId != 4 && Matches(frame) &&
        frame.GameTick==_closeTick && _timeline.Actions.Any(x=>x.Choice.Stage=="closer" &&
            x.Changed && x.Result=="planned");

    private bool SafeClose(SkillCombatFrame frame) =>
        _classId is not (0 or 4) && ActiveModel && _profile != null && _entry != 0 &&
        Matches(frame) && _exclusion == null && _surveyed && !_crowded && !_timeline.AddedEnemy &&
        !_timeline.HighHistoricalLoss && _timeline.PetActive == false && frame.GameTick != 0 &&
        frame.CanFight && !frame.Busy && !frame.BlockedByClaim &&
        frame.PlayerLife is not (HuntLife.Dead or HuntLife.Ghost) &&
        frame.PlayerHealth is { Maximum: >0 } hp && hp.Current <= hp.Maximum && !hp.Below(75) &&
        frame.EnemyHealth is {Current: >0, Maximum: >0} enemy && enemy.Current <= enemy.Maximum;

    internal SkillClose? ProposeClose(SkillCombatFrame frame, IEnumerable<ConfiguredSkill> ready, bool melee)
    {
        if (!SafeClose(frame) || _timeline.Actions.Any(x=>x.Choice.Stage=="closer")) return null;
        // Do not jump over an unmeasured ability, utility spell or explicit opening.
        using var choices = ready.GetEnumerator();
        if (!choices.MoveNext()) return null;
        var first = choices.Current.SpellId;
        var hp = frame.EnemyHealth!.Value;
        var remaining = 100d * hp.Current / hp.Maximum;
        if (!_skillGroups.TryGetValue(first,out var a) ||
            _recentLoss.Forecast(_classId,_entry,hp.Maximum,a) is not {} low || low >= remaining) return null;
        while (choices.MoveNext())
        {
            var next = choices.Current.SpellId;
            if (!_skillGroups.TryGetValue(next,out var b) ||
                _recentLoss.Forecast(_classId,_entry,hp.Maximum,b) is not {} high) return null;
            if (high < remaining) continue;
            var chosen = Decide("closer",a,[a,b],$"c{_classId}.{_entry}.{hp.Maximum}.{(melee?1:0)}.{(int)(remaining/10)}",true);
            var selected = chosen==b ? next : first;
            if (selected!=first) _closeTick=frame.GameTick;
            Log("combat.learning.closer", new() { ["baseline"]=first, ["suggested"]=next, ["selected"]=selected,
                ["remainingPct"]=remaining, ["baselineLossPct"]=low, ["suggestedLossPct"]=high });
            return new(first,next,selected);
        }
        return null;
    }

    internal bool RecheckClose(SkillCombatFrame expected, SkillCombatFrame observed, SkillClose choice) =>
        SafeClose(observed) && observed.EnemyHealth==expected.EnemyHealth &&
        unchecked(observed.GameTick-expected.GameTick)<=500 &&
        observed.ReadyKey(choice.Baseline)==expected.ReadyKey(choice.Baseline) &&
        observed.ReadyKey(choice.Suggested)==expected.ReadyKey(choice.Suggested);

    internal void BlockClose(SkillClose choice)
    {
        if (_skillGroups.TryGetValue(choice.Selected,out var group)) Outcome("closer",group,"blocked");
    }
}
