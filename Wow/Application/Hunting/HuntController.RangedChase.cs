using Wow.Application.Paths;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly HashSet<uint> _movingCastSpells = settings.Skills.Opening.Where(_ => settings.Skills.OpeningEnabled)
        .Concat(settings.Skills.Priority.Take(1)).Select(skill => skill.SpellId).ToHashSet();

    private async Task<string?> CheckRangedApproachAsync(HuntWorld frame, SkillGameSession session, CancellationToken token)
    {
        if (frame.Session != session || frame.Life != HuntLife.Alive || frame.Target.Id != _engaged ||
            frame.Target is not { Eligible: true, Health: > 0, Position: not null }) return "target_invalid";
        if (EnteredHunterMeleeRange(frame)) return "melee_distance";

        var combat = RangedCombatFrame(await game.ReadAsync(token).ConfigureAwait(false));
        if (combat.Session != session || combat.Target != _engaged || !combat.CanFight ||
            combat.CastingSpell != 0 || combat.ChannelSpell != 0) return "combat_changed";

        var needsCloserRange = !combat.HasReadySkill && combat.ApproachRange is > 0;
        if (frame.TargetDistance is <= HuntWorld.RangedStopDistance && !needsCloserRange) return "cast_distance";

        var yaw = frame.ForwardYaw;
        var canTryWhileMoving = yaw.HasValue && frame.TargetWithinSkillReach &&
            _movingCastSpells.Any(spellId => combat.ReadyKey(spellId) is not null);
        if (_skills.HasPendingAction || canTryWhileMoving)
            await _skills.TickAsync(combat, token, beforeInput: cancellation => yaw is { } angle && canTryWhileMoving
                ? ConfirmMovingCastAsync(combat, angle, cancellation) : Task.FromResult(false),
                allowedSpells: _movingCastSpells).ConfigureAwait(false);
        else if (frame.TargetWithinSkillReach)
            _skills.LogRangedUnavailable(combat, _movingCastSpells);
        return null;
    }

    private async Task<bool> ConfirmMovingCastAsync(SkillCombatFrame combat, double yaw, CancellationToken token)
    {
        var frame = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (!TryGetCombatTarget(frame, combat, out var target) || !frame.TargetWithinSkillReach) return false;
        var player = frame.Position.Point;
        var bearing = Math.Atan2((double)(target.Y - player.Y), (double)(target.X - player.X)) * 180 / Math.PI;
        return Math.Abs(RouteFollower.ShortestYaw(bearing - yaw)) <= RouteFollower.PreLockYawTolerance &&
            await ConfirmAttackAvoidanceAsync(frame, token).ConfigureAwait(false);
    }
}
