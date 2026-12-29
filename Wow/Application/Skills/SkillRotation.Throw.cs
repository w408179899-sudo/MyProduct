using SkillScheduling;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed partial class SkillRotation
{
    private const uint ThrowSpell = 2764;
    internal IReadOnlySet<uint>? WalkingSpells { get; } = settings.Opening.Concat(settings.Priority)
        .Any(skill => skill.SpellId == ThrowSpell)
        ? settings.Opening.Concat(settings.Priority).Select(skill => skill.SpellId).Where(id => id != ThrowSpell).ToHashSet()
        : null;
    private static readonly TimeSpan ThrowObservation = TimeSpan.FromSeconds(3);
    internal int OpeningThrowLimit { get; init; } = 30;
    internal Action? OpeningThrowLeftRange { get; set; }
    internal bool OpeningThrowPending => _attempts.Active?.Evidence is
        { SpellId: ThrowSpell, Opening: true, FinishingThrow: false, NoRepeat: true };

    // The combat publication may be newer than the last world position. Once outside
    // the limit the controller must reacquire the inner distance, even after a veto.
    internal bool CheckOpeningThrowLimit(SkillCombatFrame frame)
    {
        if (!_attack.Rogue.Enabled || frame.TargetDistance is not { } distance || distance <= OpeningThrowLimit)
            return true;
        var index = OpeningIndex(frame);
        if (!OpeningThrowPending && (index >= _attack.Opening.Count || _attack.Opening[index].SpellId != ThrowSpell))
            return true;
        OpeningThrowLeftRange?.Invoke();
        return false;
    }

    // A cast or cooldown may have ended before movement hands control back to TickAsync.
    internal void ObserveOpeningThrow(SkillCombatFrame frame)
    {
        if (!OpeningThrowPending || _attempts.Active is not { } active ||
            frame.Session != active.Evidence.Baseline.Session || frame.Target != active.Evidence.Baseline.Target) return;
        active.Evidence = ObserveAttempt(frame, active.Evidence);
        // A kill can close the timeline before the next rotation tick. Settle the
        // pending training step now, without starting another action inside movement.
        if (Learning is not null && CastConfirmed(frame, active.Evidence))
        {
            Learning.Feedback(frame, ThrowSpell, "confirmed");
            ReportThrow(active.Evidence, "confirmed");
        }
    }

    // World publications during turning can catch a cast or damage between two combat ticks.
    // This only vetoes a retry. Skill confirmation still needs the usual cooldown evidence.
    internal void ObserveOpeningThrow(HuntWorld world)
    {
        if (!OpeningThrowPending || _attempts.Active is not { } active) return;
        var attempt = active.Evidence;
        if (attempt.Presses != 1 || attempt.ThrowActivity || world.Session != attempt.Baseline.Session ||
            world.Target.Id != attempt.Baseline.Target) return;
        if (world.PlayerCastingOrChanneling || world.Target.Health != attempt.Baseline.Rogue?.Health)
            active.Evidence = attempt with { ThrowActivity = true };
    }

    private bool ConfirmOpeningThrow(SkillCombatFrame current) =>
        CheckOpeningThrowLimit(current) && !current.BlockedByClaim && current.PlayerLife is null or HuntLife.Alive;

    private bool AllowsThrowRetry(SkillCombatFrame current, Attempt attempt)
    {
        var first = attempt.Baseline;
        var elapsed = _clock.GetElapsedTime(attempt.LastPressed);
        var gameMs = unchecked((int)(current.GameTick - first.GameTick));
        return attempt.Presses == 1 && !attempt.ThrowActivity && !attempt.EndTick.HasValue &&
            !attempt.GlobalCooldown && !attempt.SpellCooldown && !current.BlockedByClaim &&
            current.Session == first.Session && current.Target == first.Target &&
            first.Rogue is { Health: > 0 } target && current.Rogue?.Health == target.Health &&
            current.Rogue.MaximumHealth == target.MaximumHealth &&
            elapsed >= ThrowObservation && elapsed < ConfirmationTimeout &&
            gameMs >= ThrowObservation.TotalMilliseconds && gameMs < ConfirmationTimeout.TotalMilliseconds &&
            current.TargetDistance is > 0 and var distance && distance <= OpeningThrowLimit &&
            current.OpeningSkills?.GetValueOrDefault(ThrowSpell) is { Reason: SkillReadiness.Ready } &&
            current.OpeningKey(ThrowSpell) is { } key && key == first.OpeningKey(ThrowSpell);
    }

    // The first press may be made while walking. Never use ordinary rapid key repeats for throws.
    private async Task RetryOpeningThrowAsync(SkillCombatFrame frame, Attempt attempt,
        Func<CancellationToken, Task<bool>>? guard, CancellationToken token)
    {
        var first = attempt.Baseline;
        if (!AllowsThrowRetry(frame, attempt) || _attempts.Active is not { } active ||
            guard is not null && !await guard(token).ConfigureAwait(false) ||
            _attempts.Active != active || !AllowsThrowRetry(frame, active.Evidence)) return;

        SkillCombatFrame? checkedFrame = null;
        var retry = await session.TryCastAsync(frame, ThrowSpell, token, opening: true, confirmCast: current =>
        {
            if (_attempts.Active != active || unchecked((int)(current.GameTick - frame.GameTick)) < 0) return false;
            checkedFrame = current;
            return ConfirmOpeningThrow(current) && AllowsThrowRetry(current, ObserveAttempt(current, active.Evidence));
        }).ConfigureAwait(false);
        if (retry is null)
        {
            if (checkedFrame is not null && _attempts.Active == active) ObserveOpeningThrow(checkedFrame);
            return;
        }
        var now = _clock.GetUtcNow();
        var timestamp = _clock.GetTimestamp();
        _attempts.Start(new(attempt with { Baseline = retry, LastPressed = timestamp, Presses = 2 },
            new SkillConfirmationWindow(now, ThrowObservation, _clock, timestamp), now, timestamp), false);
        Learning?.RecordRetry(retry, ThrowSpell, first.GameTick, session.LastCastAcknowledged);
        logger.Info("skill.opening.throw_retry", new Dictionary<string, object?>
        {
            ["targetId"] = retry.Target, ["spellId"] = ThrowSpell, ["distance"] = retry.TargetDistance,
            ["gameTick"] = retry.GameTick, ["elapsedMs"] = unchecked(retry.GameTick - first.GameTick),
            ["pressCount"] = 2, ["acknowledged"] = session.LastCastAcknowledged
        });
    }

    private bool _finishingThrowSent;
    internal bool FinishingThrowPending => _attempts.Active?.Evidence.FinishingThrow == true;

    private bool ThrowReady(SkillCombatFrame frame) =>
        !HoldingControl(frame) && huntOpening && _attack.Rogue.Enabled && _attack.OpeningEnabled &&
        _attack.Opening is [{ SpellId: ThrowSpell } throwSkill] &&
        frame.CanFight && !frame.BlockedByClaim && frame.Target != Guid.Empty &&
        frame.Rogue is { Health: > 0, MaximumHealth: > 0 } && !frame.Busy && !HasPendingAction &&
        frame.OpeningSkills?.GetValueOrDefault(ThrowSpell) is { Reason: SkillReadiness.Ready, Key: not null } &&
        IsReady(frame, throwSkill, opening: true);

    internal bool TryDirectApproach(HuntWorld world, SkillCombatFrame frame, bool walking = false)
    {
        if (Learning is null || !ThrowReady(frame) || OpeningIndex(frame) != 0 ||
            !Learning.CompareOpening(world, frame, CombatStyle, walking)) return false;
        // Consume this specific opener on this target only. Do not reorder multi-skill opening queues.
        if (_engagement != (frame.Session, frame.Target))
        {
            Reset("target_changed");
            _engagement = (frame.Session, frame.Target);
        }
        _nextOpening = 1;
        _openingComplete = true;
        return true;
    }

    internal bool CanChainThrow(SkillCombatFrame frame) => ThrowReady(frame) &&
        frame.TargetDistance is > 8 and <= 35 && frame.TargetDistance<=OpeningThrowLimit;

    internal bool CanPursueWithThrow(SkillCombatFrame frame) =>
        !_finishingThrowSent && _engagement == (frame.Session, frame.Target) && RogueMeleePhase(frame) &&
        frame.TargetDistance is { } distance && float.IsFinite(distance) && distance > frame.MeleeReach &&
        ThrowReady(frame);

    internal bool CanFinishWithThrow(SkillCombatFrame frame) =>
        CanPursueWithThrow(frame) && frame.Rogue is { } target && target.Health <= target.MaximumHealth / 3;

    internal async Task<bool> TryFinishingThrowAsync(SkillCombatFrame frame, CancellationToken token, uint? gapTick = null)
    {
        if (gapTick is { } started)
        {
            if (started == 0 || unchecked(frame.GameTick - started) > 1200 ||
                Learning is not { CanExplore: true } || !Learning.SafeToExperiment(frame) ||
                !CanPursueWithThrow(frame)) return false;
        }
        else if (!CanFinishWithThrow(frame)) return false;
        if (!CombatStyle.Enabled || CombatStyle.Opener <= 0 ||
            frame.PlayerHealth is not { Maximum: > 0 } hp || hp.Below(75)) return false;
        // Use the same configured binding, spell resources, range colour and cooldown preflight as
        // the opener, without replaying it or resetting the normal combat sequence.
        var style = CombatStyle with { Advice = new(frame.Session, frame.Target, frame.Rogue!, ThrowSpell)
            { GapThrow = gapTick.HasValue, Tick = gapTick ?? frame.GameTick } };
        var dispatched = await session.TryCastAsync(frame, ThrowSpell, token, opening: true, style: style).ConfigureAwait(false);
        if (dispatched is null) return false;
        _finishingThrowSent = true;
        var now = _clock.GetUtcNow();
        var timestamp = _clock.GetTimestamp();
        _attempts.Start(new(new(ThrowSpell, true, false, dispatched, timestamp, FinishingThrow: true, NoRepeat: true),
            new SkillConfirmationWindow(now, ConfirmationTimeout, _clock, timestamp), now, timestamp), false);
        Learning?.CheckReceipt(dispatched, session.LastCastAcknowledged);
        Learning?.OtherStep(dispatched, ThrowSpell, gapTick.HasValue ? "combination_throw" : "finishing_throw");
        Learning?.ThrowFeedback(true, "pending");
        return true;
    }

    private void ReportThrow(Attempt attempt, string result)
    {
        if (_attack.Rogue.Enabled && attempt is { SpellId: ThrowSpell, Opening: true })
            Learning?.ThrowFeedback(attempt.FinishingThrow, result);
    }
}
