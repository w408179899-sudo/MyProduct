using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private bool PausePursuit()
    {
        FinishPull("interrupted");
        learning?.InvalidateGap();
        return true;
    }

    private bool ConsiderPursuitThrow(HuntWorld frame, SkillCombatFrame combat, bool clear) =>
        learning is not null && settings.Skills.Rogue.Enabled && !settings.HunterEnabled &&
        frame.Target.Position is { } target &&
        learning.ObserveThrowOpportunity(frame, combat, _skills.CombatStyle,
            clear && navigation is not null && InsideHuntArea(frame, target),
            _skills.CanPursueWithThrow(combat), game.LastWorldVersion);

    private async Task TryPursuitThrowAsync(HuntWorld frame, SkillCombatFrame combat, HuntRoutePoint position,
        CancellationToken token)
    {
        if (learning is null || !learning.TakePursuitThrow(combat, out var gapTick)) return;
        SetState(HuntState.Fight);
        var faced = await FaceLockedMonsterAsync(frame, position, (current, _) =>
            Task.FromResult(StillValid(current)), token).ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced == HuntMove.Arrived)
        {
            var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
            if (StillValid(current) && AttackLine(current, token) == AttackSight.Clear &&
                await game.ReadMonstersInSessionAsync(current.Session, token).ConfigureAwait(false) is { } nearby &&
                learning.ConfirmThrowSafety(combat, current, nearby) &&
                MonsterObstacles(current, nearby.Units) is { } obstacles &&
                !obstacles.CoversDanger(current.Target.Position!.Value) &&
                OpeningStillSafe(current, nearby.Units, obstacles) &&
                await _skills.TryFinishingThrowAsync(combat, token, gapTick).ConfigureAwait(false)) return;
        }
        learning?.ThrowFeedback(true, "blocked");

        bool StillValid(HuntWorld current) =>
            TryGetCombatTarget(current, combat, out var aim) && !current.Target.BlockedByClaim &&
            current.Target.Health == combat.Rogue?.Health && !current.PlayerCastingOrChanneling &&
            current.PlayerHealth is { Maximum: > 0 } hp && !hp.Below(75) &&
            current.TargetDistance > settings.MeleeReach &&
            current.TargetDistance >= frame.TargetDistance - .75 && WithinAttackDistance(current) &&
            InsideHuntArea(current, aim) && RouteFollower.Distance(aim, position) < 3;
    }
}
