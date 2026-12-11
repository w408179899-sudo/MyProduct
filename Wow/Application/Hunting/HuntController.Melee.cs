using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly HashSet<uint>? _hunterRangedSpells = settings.UsesHunterMelee
        ? settings.Skills.HunterRangedSpellIds().ToHashSet() : null;
    private bool _hunterMeleeCombat;
    private (SkillGameSession Session, Guid Target, HuntMove Result, string Movement, string Reason)? _lastMeleeApproach;
    private long _lastMeleeApproachAt;

    private SkillCombatFrame RangedCombatFrame(SkillCombatFrame combat) => _hunterRangedSpells is { } ranged
        ? combat with { Keys = combat.Keys.RemoveRange(combat.Keys.Keys.Where(id => !ranged.Contains(id) || combat.IsMeleeReady(id))) }
        : combat;

    private bool EnteredHunterMeleeRange(HuntWorld frame) => _hunterRangedSpells is not null &&
        frame.Target.Position is { } point && PathRecordingBuffer.Distance(frame.Position.Point, point) < HunterCombatDistance.EnterMelee;

    private async Task ContinueHunterMeleeAsync(HuntWorld frame, SkillCombatFrame combat, HuntRoutePoint position,
        double distance, CancellationToken token)
    {
        if (HunterCombatDistance.AllowsInput(melee: true, distance) || combat.CastingSpell != 0 || combat.ChannelSpell != 0)
        {
            SetState(HuntState.Fight);
            Task<bool>? facing = null;
            await _skills.TickAsync(combat, token, melee: true, beforeInput: cancellation =>
                facing ??= ConfirmHunterFacingAsync(combat, melee: true, cancellation)).ConfigureAwait(false);
            return;
        }

        if (_skills.HasPendingAction)
            await _skills.TickAsync(combat with { Keys = combat.Keys.Clear() }, token, melee: true).ConfigureAwait(false);
        if (!_engagedDefense && !InsideHuntArea(frame, position)) return;
        SetState(HuntState.Approach);
        var lastObserved = frame;
        var movement = "planned";
        var moved = await MoveToPlannedPointAsync(frame, position, (decimal)HunterCombatDistance.MeleeReach,
            KeepApproachingAsync, token, observed => lastObserved = observed).ConfigureAwait(false);
        if (moved == HuntMove.Blocked &&
            await MoveStraightToLockedTargetAsync(frame, KeepApproachingAsync, token).ConfigureAwait(false) is { } direct)
        {
            moved = direct;
            movement = "straight";
        }
        LogMeleeApproach(combat, lastObserved, distance, moved, movement);

        Task<bool> KeepApproachingAsync(HuntWorld next, CancellationToken _)
        {
            lastObserved = next;
            if (!TryGetCombatTarget(next, combat, out var moving)) return Task.FromResult(false);
            var remaining = PathRecordingBuffer.Distance(next.Position.Point, moving);
            return Task.FromResult(remaining > HunterCombatDistance.MeleeReach &&
                remaining <= HunterCombatDistance.ReturnToRanged && PathRecordingBuffer.Distance(position, moving) < 1);
        }
    }

    private void LogMeleeApproach(SkillCombatFrame combat, HuntWorld observed, double initialDistance, HuntMove result, string movement)
    {
        var sameTarget = TryGetCombatTarget(observed, combat, out var target);
        double? distance = sameTarget ? PathRecordingBuffer.Distance(observed.Position.Point, target) : null;
        var reason = !sameTarget ? "target_unavailable" : distance <= HunterCombatDistance.MeleeReach ? "inside_melee_range" :
            result == HuntMove.Arrived ? "arrival_outside_melee_range" : "outside_melee_range";
        var approach = (combat.Session, combat.Target, result, movement, reason);
        if (_lastMeleeApproach == approach && _clock.GetElapsedTime(_lastMeleeApproachAt) < TimeSpan.FromSeconds(5)) return;
        _lastMeleeApproach = approach;
        _lastMeleeApproachAt = _clock.GetTimestamp();
        logger.Info("hunt.melee.approach", new Dictionary<string, object?>
        {
            ["targetId"] = combat.Target, ["initialDistance"] = initialDistance, ["distance"] = distance,
            ["horizontalDistance"] = sameTarget ? RouteFollower.Distance(observed.Position.Point, target) : null,
            ["heightDifference"] = sameTarget ? Math.Abs(observed.Position.Point.Z - target.Z) : null,
            ["stopDistance"] = HunterCombatDistance.MeleeReach, ["result"] = result.ToString(),
            ["movement"] = movement, ["reason"] = reason
        });
    }

    private async Task<bool> ConfirmHunterFacingAsync(SkillCombatFrame combat, bool melee, CancellationToken token)
    {
        var frame = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (!TryGetCombatTarget(frame, combat, out var aim) || !frame.TargetWithinSkillReach ||
            !HunterCombatDistance.AllowsInput(melee, PathRecordingBuffer.Distance(frame.Position.Point, aim))) return false;

        var faced = await game.FaceAsync(frame, aim, (next, _) => Task.FromResult(StillFacingTarget(next)), token)
            .ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived) return false;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        return StillFacingTarget(current) && await ConfirmAttackAvoidanceAsync(current, token).ConfigureAwait(false);

        bool StillFacingTarget(HuntWorld next) => TryGetCombatTarget(next, combat, out var target) &&
            next.TargetWithinSkillReach &&
            HunterCombatDistance.AllowsInput(melee, PathRecordingBuffer.Distance(next.Position.Point, target)) &&
            PathRecordingBuffer.Distance(aim, target) < (melee ? .5 : 3) &&
            (!melee || BearingStillValid(next.Position.Point, aim, target));
    }

    private static bool BearingStillValid(HuntRoutePoint player, HuntRoutePoint aim, HuntRoutePoint target)
    {
        var aimed = Math.Atan2((double)(aim.Y - player.Y), (double)(aim.X - player.X));
        var actual = Math.Atan2((double)(target.Y - player.Y), (double)(target.X - player.X));
        return Math.Abs(RouteFollower.ShortestYaw((actual - aimed) * 180 / Math.PI)) <= 15;
    }

    private static bool TryGetCombatTarget(HuntWorld frame, SkillCombatFrame combat, out HuntRoutePoint point)
    {
        if (frame.Session == combat.Session && frame.Life == HuntLife.Alive && frame.Target.Id == combat.Target &&
            frame.Target is { Eligible: true, Health: > 0, Position: { } position })
        {
            point = position;
            return true;
        }
        point = default;
        return false;
    }
}
