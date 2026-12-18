using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private long _approachStartDispatchCount;
    private AttackSight? _lastAttackSight;

    private AttackSight AttackLine(HuntWorld frame, CancellationToken token)
    {
        var sight = frame.Target.Position is { } aim && navigation is not null
            ? navigation.CheckAttackSight(frame.Position, aim, token)
            : AttackSight.Unavailable;
        if (sight != _lastAttackSight)
        {
            if (sight != AttackSight.Clear || _lastAttackSight is not null)
                logger.Info("hunt.combat.sight", new Dictionary<string, object?>
                {
                    ["targetId"] = frame.Target.Id, ["distance"] = frame.TargetDistance,
                    ["sight"] = sight.ToString(), ["mapId"] = frame.Position.MapId
                });
            _lastAttackSight = sight;
        }
        if (sight != AttackSight.Clear) _straightShotTarget = Guid.Empty;
        return sight;
    }

    private bool WithinAttackDistance(HuntWorld frame)
    {
        if (frame.TargetDistance is not { } distance) return false;
        if (distance > HuntWorld.SkillReach)
        {
            _approachStartDispatchCount = _skills.DispatchCount;
            return false;
        }
        // Only a dispatched attack since the last approach unlocks the extra range.
        return distance <= HuntWorld.RangedStopDistance || _skills.DispatchCount != _approachStartDispatchCount;
    }

    private async Task<string?> CheckFreeSkillApproachAsync(HuntWorld frame, CancellationToken token)
    {
        if (!WithinAttackDistance(frame)) return null;
        var combat = await game.ReadAsync(token).ConfigureAwait(false);
        if (combat.Session != frame.Session || combat.Target != frame.Target.Id || !combat.CanFight || combat.Busy)
            return "combat_changed";
        var sight = AttackLine(frame, token);
        if (sight != AttackSight.Clear) return sight == AttackSight.Unavailable ? "geometry_unavailable" : null;
        if (await HunterHasNoArrowsAsync(frame, token).ConfigureAwait(false))
            return frame.TargetDistance > HunterCombatDistance.MeleeReach ? null : "melee_distance";
        if (_skills.OpeningApproachRange(combat) is > 0) return null;
        if (EnteredHunterMeleeRange(frame) || _hunterRangedSpells is { Count: 0 })
            return frame.TargetDistance > HunterCombatDistance.MeleeReach ? null : "cast_distance";
        return RangedCombatFrame(combat).ShouldApproach && !_skills.HasReadyOpening(combat) ? null : "cast_distance";
    }

    private async Task<string?> CheckRangedApproachAsync(HuntWorld frame, SkillGameSession session, CancellationToken token)
    {
        if (frame.Session != session || frame.Life != HuntLife.Alive || frame.Target.Id != _engaged ||
            frame.Target is not { Eligible: true, Health: > 0, Position: not null }) return "target_invalid";
        var combat = RangedCombatFrame(await game.ReadAsync(token).ConfigureAwait(false));
        if (combat.Session != session || combat.Target != _engaged || !combat.CanFight ||
            combat.CastingSpell != 0 || combat.ChannelSpell != 0) return "combat_changed";

        var inRange = WithinAttackDistance(frame);
        if (inRange)
        {
            var sight = AttackLine(frame, token);
            if (sight == AttackSight.Unavailable) return "geometry_unavailable";
            if (sight == AttackSight.Blocked) return null;
        }
        if (EnteredHunterMeleeRange(frame)) return "melee_distance";
        if (await HunterHasNoArrowsAsync(frame, token).ConfigureAwait(false)) return "arrows_depleted";

        var needsCloserRange = _skills.OpeningApproachRange(combat) is > 0 || !combat.HasReadySkill && combat.ApproachRange is > 0;
        return inRange && !needsCloserRange ? "cast_distance" : null;
    }
}
