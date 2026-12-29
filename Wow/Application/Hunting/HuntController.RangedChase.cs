using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan FacingScanInterval = TimeSpan.FromMilliseconds(160);

    private Task<HuntMove> FaceMonsterAsync(HuntWorld frame, HuntRoutePoint target,
        Func<HuntWorld, CancellationToken, Task<bool>> keepFacing, CancellationToken token,
        Func<HuntRoutePoint>? currentAim = null) =>
        game.FaceAsync(frame, target, keepFacing, token, combatYawTolerance: (double)settings.CombatYawTolerance,
            currentAim: currentAim);

    private Task<HuntMove> FaceLockedMonsterAsync(HuntWorld frame, HuntRoutePoint target,
        Func<HuntWorld, CancellationToken, Task<bool>> keepFacing, CancellationToken token)
    {
        var aim = target;
        return FaceMonsterAsync(frame, target, UpdateAsync, token, () => aim);

        async Task<bool> UpdateAsync(HuntWorld next, CancellationToken cancellation)
        {
            if (next.Session != frame.Session || next.Life != HuntLife.Alive || next.Target.Id != frame.Target.Id ||
                next.Target is not { Eligible: true, Health: > 0, BlockedByClaim: false, Position: { } latest } ||
                !await keepFacing(next, cancellation).ConfigureAwait(false)) return false;
            aim = latest;
            return true;
        }
    }

    private bool _reachedRangedStopDistance;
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
        if (frame.Target.Id != _engaged || frame.TargetDistance is not { } distance) return false;
        _skills.ObserveOpeningThrow(frame);
        // Keep the buffer through stopping and facing, even before the first cast.
        if (distance <= settings.AttackDistance) _reachedRangedStopDistance = true;
        else if (distance > settings.AttackLimit) _reachedRangedStopDistance = false;
        return _reachedRangedStopDistance;
    }

    private async Task<string?> CheckFreeSkillApproachAsync(HuntWorld frame, CancellationToken token)
    {
        if (!WithinAttackDistance(frame)) return null;
        var combat = await game.ReadAsync(token).ConfigureAwait(false);
        _skills.ObserveOpeningThrow(combat);
        if (combat.Session != frame.Session || combat.Target != frame.Target.Id || !combat.CanFight ||
            combat.CastingSpell != 0 || combat.ChannelSpell != 0)
            return "combat_changed";
        if (!_skills.CheckOpeningThrowLimit(combat)) return null;
        if (_skills.RogueMeleePhase(combat))
            return await CheckRogueReachAsync(frame, combat, token).ConfigureAwait(false);
        if (combat.Busy) return "combat_changed";
        var sight = AttackLine(frame, token);
        if (sight != AttackSight.Clear) return sight == AttackSight.Unavailable ? "geometry_unavailable" : null;
        if (await HunterHasNoArrowsAsync(frame, token).ConfigureAwait(false))
            return frame.TargetDistance > settings.MeleeReach ? null : "melee_distance";
        if (combat.HunterRange == HunterRange.TooFar) return null;
        if (combat.HunterRange == HunterRange.Pending) return "range_pending";
        if (EnteredHunterMeleeRange(combat))
            return frame.TargetDistance > settings.MeleeReach ? null : "cast_distance";
        if (_skills.OpeningApproachRange(combat) is > 0) return null;
        if (_skills.OpeningThrowPending) return "cast_distance";
        var ranged = RangedCombatFrame(combat);
        if (ranged.ShouldApproach && !_skills.HasReadyOpening(combat)) return null;
        await TryCastWhileWalkingAsync(frame, ranged, token).ConfigureAwait(false);
        return "cast_distance";
    }

    private async Task<string?> CheckRangedApproachAsync(HuntWorld frame, SkillGameSession session, CancellationToken token)
    {
        if (!_engagedDefense && OutsideArea(frame)) return BreakGap("outside_hunt_area");
        if (frame.Session != session || frame.Life != HuntLife.Alive || frame.Target.Id != _engaged ||
            frame.Target is not { Eligible: true, Health: > 0, Position: not null }) return BreakGap("target_invalid");
        var combat = RangedCombatFrame(await game.ReadAsync(token).ConfigureAwait(false));
        _skills.ObserveOpeningThrow(combat);
        if (combat.Session != session || combat.Target != _engaged || !combat.CanFight ||
            combat.CastingSpell != 0 || combat.ChannelSpell != 0) return BreakGap("combat_changed");

        var inRange = WithinAttackDistance(frame) && _skills.CheckOpeningThrowLimit(combat);
        if (inRange)
        {
            var sight = AttackLine(frame, token);
            if (sight == AttackSight.Unavailable) return BreakGap("geometry_unavailable");
            if (sight == AttackSight.Blocked) return BreakGap(null);
        }
        // Stop moving before attempting a throw. The normal controller rechecks the next frame.
        if (ConsiderPursuitThrow(frame, combat, inRange)) return "rogue_finishing_throw";
        if (_skills.RogueMeleePhase(combat))
            return await CheckRogueReachAsync(frame, combat, token).ConfigureAwait(false);
        if (EnteredHunterMeleeRange(combat)) return "melee_distance";
        if (await HunterHasNoArrowsAsync(frame, token).ConfigureAwait(false)) return "arrows_depleted";

        if (combat.HunterRange == HunterRange.TooFar) return null;
        if (inRange && combat.HunterRange == HunterRange.Pending) return "range_pending";
        if (!inRange || _skills.OpeningApproachRange(combat) is > 0) return null;
        // The opening cursor advanced on dispatch. A melee action's shorter range must
        // not take over until the pending throw gets its next confirmation check.
        if (_skills.OpeningThrowPending) return "cast_distance";
        if (!combat.HasReadySkill && !_skills.HasReadyOpening(combat) && combat.ApproachRange is > 0) return null;
        await TryCastWhileWalkingAsync(frame, combat, token).ConfigureAwait(false);
        return "cast_distance";

        string? BreakGap(string? reason)
        {
            learning?.InvalidateGap();
            return reason;
        }
    }

    private async Task<string?> CheckRogueReachAsync(HuntWorld frame, SkillCombatFrame combat, CancellationToken token)
    {
        if (frame.TargetDistance > settings.MeleeReach) return null;
        await TryWalkingStrikeAsync(frame, combat, token).ConfigureAwait(false);
        return "rogue_melee_distance";
    }

    private async Task TryWalkingStrikeAsync(HuntWorld frame, SkillCombatFrame combat, CancellationToken token)
    {
        if (!_skills.HasSinisterStrike || frame.Target.Id != _engaged || frame.TargetDistance is not >= 0 ||
            frame.TargetDistance > settings.MeleeReach || combat.TargetDistance is not >= 0 ||
            combat.TargetDistance > settings.MeleeReach || combat.Rogue is null || !combat.CanFight) return;
        await TryCastWhileWalkingAsync(frame, combat, token, strikeOnly: true).ConfigureAwait(false);
    }

    private async Task TryCastWhileWalkingAsync(HuntWorld walking, SkillCombatFrame combat, CancellationToken token, bool strikeOnly = false)
    {
        // Only the walking callback carries the published camera heading. Never start a nested turn here.
        if (combat.Rogue is { Stealthed: true } || combat.CombatPageBlocked) return;
        if (walking.ForwardYaw is null || walking.Target.BlockedByClaim || combat.Busy || combat.BlockedByClaim || _skills.HasPendingAction ||
            !TryGetCombatTarget(walking, combat, out var aim) || !FacingFreeCandidate(walking, aim, (double)settings.CombatYawTolerance) ||
            !combat.HasReadySkill && !_skills.HasReadyOpening(combat)) return;

        if (strikeOnly)
        {
            await _skills.WalkingStrikeAsync(combat, ConfirmAsync, token).ConfigureAwait(false);
            return;
        }
        if (navigation is not null && _skills.TryDirectApproach(walking, combat, walking: true)) return;
        await _skills.TickAsync(combat, token, beforeInput: ConfirmAsync,
            beforeOpeningInput: ConfirmAsync, allowedSpells: _skills.WalkingSpells).ConfigureAwait(false);

        async Task<bool> ConfirmAsync(CancellationToken cancellation)
        {
            var current = await game.ReadWorldAsync(cancellation).ConfigureAwait(false);
            return !current.Target.BlockedByClaim && TryGetCombatTarget(current, combat, out var target) &&
                WithinAttackDistance(current) && (!strikeOnly || current.TargetDistance <= settings.MeleeReach) &&
                // The input provider rechecks the current target and camera after the skill cadence delay.
                (current.ForwardYaw is null || FacingFreeCandidate(current, target, (double)settings.CombatYawTolerance)) &&
                await ConfirmAttackAvoidanceAsync(current, combat, cancellation).ConfigureAwait(false);
        }
    }
}
