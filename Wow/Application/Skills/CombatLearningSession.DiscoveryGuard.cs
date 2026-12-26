using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed partial class CombatLearningSession
{
    internal bool PendingSequenceChange(SkillCombatFrame combat) =>
        ReferenceEquals(_sequenceExpected, combat) && _sequencePending is { Selected: > 0 } trace &&
        trace.Selected != trace.Baseline || PendingClose(combat);

    internal bool ConfirmSequenceSafety(SkillCombatFrame combat, HuntWorld current, HuntMonsters? survey) =>
        ConfirmInterventionSafety(combat, current, survey, "combat.learning.sequence_blocked");

    internal bool ConfirmThrowSafety(SkillCombatFrame combat, HuntWorld current, HuntMonsters survey) =>
        ConfirmInterventionSafety(combat, current, survey, "combat.learning.throw_blocked");

    private bool ConfirmInterventionSafety(SkillCombatFrame combat, HuntWorld current, HuntMonsters? survey, string blockedEvent)
    {
        if (survey is null || survey.Session != current.Session) return Block("survey_unavailable");

        // An attacker that arrived after the proposal also invalidates training on this fight.
        Survey(current, survey.Units);
        if (_timeline.AddedEnemy) return Block("additional_attacker");
        if (survey.Contacts.Any(c => c.Id != combat.Target && c.Target is { } id &&
            HuntPetCombat.TargetsLocalSide(id, current.Session.Player, current.LocalPets)))
        {
            _exclusion ??= "unresolved_contact";
            return Block("unresolved_contact");
        }
        if (_crowded) return Block("nearby_danger");
        var target = survey.Units.FirstOrDefault(unit => unit.Id == combat.Target);
        if (target is not { Tapped: false, IsElite: false } || current.Target.BlockedByClaim)
            return Block("target_unsafe");
        if (current.PlayerCastingOrChanneling || current.PlayerHealth is not { Maximum: > 0 } hp ||
            hp.Current > hp.Maximum || hp.Below(75) ||
            !(PendingClose(combat) ? SafeClose(combat) && !current.HasActivePet : SafeToExperiment(combat)))
            return Block("player_unsafe");
        return true;

        bool Block(string reason)
        {
            Log(blockedEvent, new() { ["battleId"] = _battleId, ["reason"] = reason });
            return false;
        }
    }
}
