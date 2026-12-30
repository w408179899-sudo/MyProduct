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
    private (SkillGameSession Session, Guid Target)? _startedAttack;

    private async Task<bool> TryStartMeleeAsync(SkillCombatFrame combat, CancellationToken token)
    {
        if (combat.Attack is { Mode: > 0 }) _startedAttack = null;
        if (!settings.HunterEnabled || combat.MeleeStartKey is null ||
            _startedAttack == (combat.Session, combat.Target)) return false;
        if (IsFreeHunt && !_engagedDefense)
        {
            var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (!TryGetCombatTarget(current, combat, out _) ||
                CheckingOpening(current) && !await ConfirmAttackAvoidanceAsync(current, combat, token).ConfigureAwait(false))
                return true;
        }
        var sent = await game.TryCastAsync(combat, MeleeStart.Spell, token, melee: true).ConfigureAwait(false);
        if (sent is null) return false;
        // The key toggles. A delayed or lost acknowledgement must not cause a second press.
        _startedAttack = (sent.Session, sent.Target);
        logger.Info("hunt.melee.start", new Dictionary<string, object?>
        {
            ["targetId"] = sent.Target, ["gameTick"] = sent.GameTick, ["distance"] = sent.Attack?.Distance
        });
        SetState(HuntState.Fight);
        return true;
    }

    private (EquippedRangedWeapon Weapon, bool OutOfArrows)? _lastLoggedAmmo;
    private (SkillGameSession Session, Guid Target, HuntMove Result, string Movement, string Reason, bool OutOfArrows)? _lastMeleeApproach;
    private long _lastMeleeApproachAt;

    private SkillCombatFrame RangedCombatFrame(SkillCombatFrame combat) => _hunterRangedSpells is { } ranged
        ? combat with { Keys = combat.Keys.RemoveRange(combat.Keys.Keys.Where(id => !ranged.Contains(id) || combat.IsMeleeReady(id))) }
        : combat;

    private bool EnteredHunterMeleeRange(SkillCombatFrame combat) =>
        combat.HunterRange == HunterRange.TooClose || _hunterRangedSpells is { Count: 0 };

    private async Task<bool> HunterHasNoArrowsAsync(HuntWorld frame, CancellationToken token)
    {
        if (_hunterRangedSpells is not { Count: > 0 } || maintenance is null) return false;
        var weapon = await maintenance.ReadRangedWeaponAsync(token).ConfigureAwait(false);
        if (weapon.Session != frame.Session) return false;
        var stock = weapon.IsGun ? null : await maintenance.ReadCombatArrowsAsync(token).ConfigureAwait(false);
        if (stock is not null && stock.Session != frame.Session) return false;
        var outOfArrows = stock is { HasArrows: false };
        if (_lastLoggedAmmo != (weapon, outOfArrows))
        {
            _lastLoggedAmmo = (weapon, outOfArrows);
            logger.Info("hunt.hunter.ammo", new Dictionary<string, object?>
            {
                ["weaponEntryId"] = weapon.EntryId, ["itemClass"] = weapon.ItemClass, ["subclass"] = weapon.Subclass,
                ["isGun"] = weapon.IsGun, ["quiver"] = stock?.Quiver.Quantity, ["backpack"] = stock?.BackpackQuantity,
                ["outOfArrows"] = outOfArrows
            });
        }
        return outOfArrows;
    }

    private async Task ContinueHunterMeleeAsync(HuntWorld frame, SkillCombatFrame combat, HuntRoutePoint position,
        double distance, bool outOfArrows, CancellationToken token)
    {
        var meleeReach = distance <= settings.MeleeReach;
        var casting = combat.CastingSpell != 0 || combat.ChannelSpell != 0;
        Task<bool>? facing = null;
        var handled = await _skills.TickAsync(combat, token, melee: true,
            beforeInput: cancellation => facing ??= ConfirmHunterFacingAsync(combat, melee: true, cancellation),
            allowPriority: meleeReach || casting, allowOpening: false).ConfigureAwait(false);
        if (handled || casting || meleeReach)
        {
            SetState(HuntState.Fight);
            return;
        }

        if (!_engagedDefense && !InsideHuntArea(frame, position)) return;
        SetState(HuntState.Approach);
        var lastObserved = frame;
        var stopDistance = settings.MeleeReach;
        if (StraightShot)
        {
            var result = await MoveStraightToLockedTargetAsync(frame, KeepApproachingAsync, token).ConfigureAwait(false);
            LogMeleeApproach(combat, lastObserved, distance, result ?? HuntMove.Interrupted, "straight", stopDistance, outOfArrows);
            return;
        }
        var straight = IsFreeHunt
            ? await MoveStraightToLockedTargetAsync(frame, KeepApproachingAsync, token, requireDirectPath: true).ConfigureAwait(false)
            : null;
        if (straight is { } directResult && directResult != HuntMove.Blocked)
        {
            LogMeleeApproach(combat, lastObserved, distance, directResult, "straight", stopDistance, outOfArrows);
            return;
        }
        if (straight == HuntMove.Blocked)
        {
            var current = await ReadLockedApproachWorldAsync(frame, token).ConfigureAwait(false);
            if (current is null)
            {
                LogMeleeApproach(combat, lastObserved, distance, HuntMove.Blocked, "straight", stopDistance, outOfArrows);
                return;
            }
            frame = current;
            lastObserved = current;
            position = current.Target.Position!.Value;
        }

        var movement = "planned";
        var moved = await MoveToPlannedPointAsync(frame, position, (decimal)stopDistance,
            KeepApproachingAsync, token, observed => lastObserved = observed, combatApproach: true).ConfigureAwait(false);
        if (straight is null && moved == HuntMove.Blocked &&
            await MoveStraightToLockedTargetAsync(frame, KeepApproachingAsync, token).ConfigureAwait(false) is { } direct)
        {
            moved = direct;
            movement = "straight";
        }
        LogMeleeApproach(combat, lastObserved, distance, moved, movement, stopDistance, outOfArrows);

        async Task<bool> KeepApproachingAsync(HuntWorld next, CancellationToken cancellation)
        {
            lastObserved = next;
            if (!TryGetCombatTarget(next, combat, out var moving) ||
                PathRecordingBuffer.Distance(position, moving) >= 1) return false;
            var remaining = PathRecordingBuffer.Distance(next.Position.Point, moving);
            if (remaining <= stopDistance) return AttackLine(next, cancellation) == AttackSight.Blocked;
            if (outOfArrows) return await HunterHasNoArrowsAsync(next, cancellation).ConfigureAwait(false);
            if (remaining > HuntWorld.SkillReach) return false;
            var updated = await game.ReadAsync(cancellation).ConfigureAwait(false);
            return updated.Session == combat.Session && updated.Target == combat.Target && updated.CanFight &&
                !updated.BlockedByClaim && EnteredHunterMeleeRange(updated);
        }
    }

    private void LogMeleeApproach(SkillCombatFrame combat, HuntWorld observed, double initialDistance, HuntMove result, string movement,
        double stopDistance, bool outOfArrows)
    {
        var sameTarget = TryGetCombatTarget(observed, combat, out var target);
        double? distance = sameTarget ? PathRecordingBuffer.Distance(observed.Position.Point, target) : null;
        var reason = !sameTarget ? "target_unavailable" :
            distance <= settings.MeleeReach ? "inside_melee_range" :
                result == HuntMove.Arrived ? "arrival_outside_melee_range" : "outside_melee_range";
        var approach = (combat.Session, combat.Target, result, movement, reason, outOfArrows);
        if (_lastMeleeApproach == approach && _clock.GetElapsedTime(_lastMeleeApproachAt) < TimeSpan.FromSeconds(5)) return;
        _lastMeleeApproach = approach;
        _lastMeleeApproachAt = _clock.GetTimestamp();
        logger.Info("hunt.melee.approach", new Dictionary<string, object?>
        {
            ["targetId"] = combat.Target, ["initialDistance"] = initialDistance, ["distance"] = distance,
            ["horizontalDistance"] = sameTarget ? RouteFollower.Distance(observed.Position.Point, target) : null,
            ["heightDifference"] = sameTarget ? Math.Abs(observed.Position.Point.Z - target.Z) : null,
            ["stopDistance"] = stopDistance, ["result"] = result.ToString(),
            ["movement"] = movement, ["reason"] = reason, ["outOfArrows"] = outOfArrows
        });
    }

    private async Task<bool> ConfirmHunterFacingAsync(SkillCombatFrame combat, bool melee, CancellationToken token)
    {
        var frame = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (!TryGetCombatTarget(frame, combat, out var aim) || !WithinAttackDistance(frame) ||
            !AllowsRange(frame, aim)) return false;

        var faced = await FaceLockedMonsterAsync(frame, aim, (next, _) => Task.FromResult(StillFacingTarget(next)), token)
            .ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived) return false;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        return StillFacingTarget(current) && await ConfirmAttackAvoidanceAsync(current, combat, token).ConfigureAwait(false);

        bool StillFacingTarget(HuntWorld next) => TryGetCombatTarget(next, combat, out var target) &&
            WithinAttackDistance(next) &&
            AllowsRange(next, target) &&
            PathRecordingBuffer.Distance(aim, target) < (melee ? .5 : 3) &&
            (!melee || BearingStillValid(next.Position.Point, aim, target));

        bool AllowsRange(HuntWorld current, HuntRoutePoint target) => !melee ||
            PathRecordingBuffer.Distance(current.Position.Point, target) <= settings.MeleeReach;
    }

    private static bool BearingStillValid(HuntRoutePoint player, HuntRoutePoint aim, HuntRoutePoint target)
    {
        var aimed = Math.Atan2((double)(aim.Y - player.Y), (double)(aim.X - player.X));
        var actual = Math.Atan2((double)(target.Y - player.Y), (double)(target.X - player.X));
        return Math.Abs(RouteFollower.ShortestYaw((actual - aimed) * 180 / Math.PI)) <= 15;
    }

    private bool TryGetCombatTarget(HuntWorld frame, SkillCombatFrame combat, out HuntRoutePoint point)
    {
        if (!YieldSelectedTarget(frame) && (_engagedDefense || !OutsideArea(frame)) && frame.Session == combat.Session && frame.Life == HuntLife.Alive && frame.Target.Id == combat.Target &&
            frame.Target is { Eligible: true, Health: > 0, Position: { } position })
        {
            point = position;
            return true;
        }
        point = default;
        return false;
    }
}
