using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed partial class SkillRotation
{
    private sealed record RogueAttempt(SkillCombatFrame Baseline, RogueDecision Decision, long Sent);
    private RogueAttempt? _roguePending;
    private RogueDecision? _lastRogueDecision;
    private long _lastRogueLog;
    private int _rogueFailures;
    private uint? _unchangedSince;
    private bool _observedGlobalCooldown;

    private async Task<bool> TickRogueAsync(SkillCombatFrame frame, Func<CancellationToken, Task<bool>>? beforeInput,
        IReadOnlySet<uint>? allowed, bool allowPriority, CancellationToken token)
    {
        if (_roguePending is { } pending)
        {
            var previous = pending.Baseline;
            var old = previous.Rogue!;
            var current = frame.Rogue;
            var newer = unchecked((int)(frame.GameTick - previous.GameTick)) > 0;
            var changed = newer && current is not null && (pending.Decision.Action switch
            {
                RogueAction.Build => current.Points > old.Points,
                RogueAction.Finish => current.Points < old.Points,
                RogueAction.Slice => current.SliceActive && current.Points < old.Points,
                _ => frame.RangedUnavailableReason(pending.Decision.SpellId) == SkillReadiness.Cooldown ||
                     frame.GlobalCooldown && (current.Energy != old.Energy || current.Points != old.Points)
            });
            if (!changed)
            {
                if (newer && frame.GlobalCooldown) _observedGlobalCooldown = true;
                // Only finish a failed attempt after sustained, advancing game time with
                // unchanged points and a usable binding. A missed strike may spend
                // some energy and start a GCD without awarding any points.
                if (newer && current is not null && current.Points == old.Points &&
                    (current.Energy >= old.Energy || _observedGlobalCooldown) &&
                    frame.ReadyKey(pending.Decision.SpellId) is not null)
                {
                    _unchangedSince ??= frame.GameTick;
                    if (_rogueFailures < 2 && unchecked((int)(frame.GameTick - _unchangedSince.Value)) >= 1800)
                    {
                        _rogueFailures++;
                        _roguePending = null;
                        LogRogue(frame, pending.Decision with { Reason = "no_effect" }, pending.Sent);
                        return true;
                    }
                }
                else if (newer) _unchangedSince = null;
                LogRogue(frame, pending.Decision with { Reason = "waiting_for_feedback" });
                return true;
            }
            _rogueFailures = 0;
            LogRogue(frame, pending.Decision with { Reason = "confirmed" }, pending.Sent);
            _roguePending = null;
            // Yield once so the next decision runs through normal facing and distance checks.
            return true;
        }
        if (!allowPriority) return false;
        var decision = RoguePlanner.Choose(frame, _attack.Priority, _attack.Rogue);
        LogRogue(frame, decision);
        if (decision.SpellId == 0) return !frame.ShouldApproach;
        if (allowed is not null && !allowed.Contains(decision.SpellId)) return false;
        if (beforeInput is not null && !await beforeInput(token).ConfigureAwait(false)) return false;
        var baseline = await session.TryCastAsync(frame, decision.SpellId, token).ConfigureAwait(false);
        if (baseline is null)
        {
            LogRogue(frame, decision with { Reason = "input_blocked" });
            return false;
        }
        _unchangedSince = null;
        _observedGlobalCooldown = false;
        _roguePending = new(baseline, decision, _clock.GetTimestamp());
        LogRogue(baseline, decision with { Reason = "submitted" });
        return true;
    }

    private void LogRogue(SkillCombatFrame frame, RogueDecision decision, long? sent = null)
    {
        if (_lastRogueDecision == decision && _clock.GetElapsedTime(_lastRogueLog) < TimeSpan.FromSeconds(3)) return;
        _lastRogueDecision = decision;
        _lastRogueLog = _clock.GetTimestamp();
        logger.Info("skill.rogue.decision", new Dictionary<string,object?>
        {
            ["targetId"] = frame.Target, ["gameTick"] = frame.GameTick, ["health"] = frame.Rogue?.Health,
            ["energy"] = frame.Rogue?.Energy, ["maxEnergy"] = frame.Rogue?.Maximum, ["failures"] = _rogueFailures,
            ["distance"] = frame.RangedStatus(decision.SpellId)?.Distance, ["gcd"] = frame.GlobalCooldown, ["points"] = frame.Rogue?.Points,
            ["spellId"] = decision.SpellId, ["reason"] = decision.Reason, ["skipped"] = decision.Skipped,
            ["elapsedMs"] = sent.HasValue ? _clock.GetElapsedTime(sent.Value).TotalMilliseconds : null
        });
    }
}
