using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed partial class SkillRotation
{
    private readonly AIIntegration.CombatExport? _export = AIIntegration.CombatExport.Open();

    private sealed record RogueAttempt(SkillCombatFrame Baseline, RogueDecision Decision, long Sent,
        int Presses = 1, TimeSpan? RepeatAfter = null, uint LastPressTick = 0);

    private readonly HashSet<uint> _strikes = settings.ForAttack().Priority
        .Where(skill => RoguePlanner.Identify(skill) == RogueAction.Build).Select(skill => skill.SpellId).ToHashSet();
    internal bool HasSinisterStrike => _attack.Enabled && _attack.Rogue.Enabled && _strikes.Count != 0;

    internal async Task WalkingStrikeAsync(SkillCombatFrame frame, Func<CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        if (!HasSinisterStrike || HasPendingAction || !_strikes.Any(id => frame.ReadyKey(id) != null)) return;
        // Only let the normal opening cursor skip a throw already inside its minimum range.
        IReadOnlySet<uint> allowed = _strikes;
        var opening = OpeningIndex(frame);
        if (opening < _attack.Opening.Count)
        {
            if (_attack.Opening[opening].SpellId != ThrowSpell ||
                frame.OpeningSkills?.GetValueOrDefault(ThrowSpell) is not
                    { Reason: SkillReadiness.OutsideSkillRange, ApproachRange: null } ||
                frame.OpeningKey(ThrowSpell) != null) return;
            allowed = new HashSet<uint>(_strikes) { ThrowSpell };
        }
        await TickAsync(frame, token, beforeInput: confirm, allowedSpells: allowed).ConfigureAwait(false);
        if (_roguePending is { Decision.Action: RogueAction.Build } strike && (_rogueMisses?.Count ?? 0) + 1 < MaximumPresses)
            _roguePending = strike with { RepeatAfter = RetryInterval(), LastPressTick = strike.Baseline.GameTick };
    }
    private sealed class RogueMisses(int points)
    {
        public int Points { get; } = points;
        public int Count;
        public uint Tick;
        public HashSet<(uint Spell, string? Key)> Bindings { get; } = [];
    }
    private RogueAttempt? _roguePending;
    private (uint Tick, long Health, uint Spell)? _control;
    private System.Collections.Immutable.ImmutableHashSet<uint>? _spentUtility;

    internal bool HoldingControl(SkillCombatFrame frame)
    {
        if (_control is not { } hold || _engagement != (frame.Session, frame.Target)) return false;
        var elapsed = unchecked((int)(frame.GameTick - hold.Tick));
        if (elapsed <= 0) return true;
        if (elapsed >= 4000) return false;
        if (frame.Rogue is not { } state) return true;
        if (state.Health < hold.Health || state.TargetCast is > 0) return false;
        return frame.Effects is not { Target: { } auras } effects ||
            unchecked((int)(effects.Tick - hold.Tick)) <= 0 || auras.Any(a => a.SpellId == hold.Spell);
    }

    internal bool ReadyToStartAttack(SkillCombatFrame frame) => _attack.Rogue.Enabled &&
        frame.MeleeStartKey is not null && _attack.Priority.Any(s => s.SpellId == MeleeStart.Spell);

    private RogueDecision? _lastRogueDecision;
    private long _lastRogueLog;
    private RogueMisses? _rogueMisses;
    private uint? _unchangedSince;
    private bool _observedGlobalCooldown;

    private async Task<bool> RepeatWalkingStrikeAsync(RogueAttempt strike, SkillCombatFrame frame,
        Func<CancellationToken, Task<bool>> confirm, CancellationToken token)
    {
        var spell = strike.Decision.SpellId;
        var baseline = strike.Baseline;
        bool StillReady(SkillCombatFrame next) =>
            next.Session == baseline.Session && next.Target == baseline.Target &&
            unchecked((int)(next.GameTick - strike.LastPressTick)) > 0 &&
            _clock.GetElapsedTime(strike.Sent).TotalMilliseconds <= 600 &&
            next.TargetDistance is >= 0 && next.TargetDistance <= next.MeleeReach &&
            !next.BlockedByClaim && !next.CombatPageBlocked && next.Rogue is { Stealthed: false } state &&
            state.Points == baseline.Rogue!.Points && state.Energy >= baseline.Rogue.Energy &&
            next.ReadyKey(spell) is { } key && key == baseline.ReadyKey(spell);

        if (!StillReady(frame) || RoguePlanner.Choose(frame, _attack.Priority, _attack.Rogue, CombatStyle).SpellId != spell ||
            !await confirm(token).ConfigureAwait(false)) return false;
        var repeat = await session.TryCastAsync(frame, spell, token, style: CombatStyle, confirmCast: StillReady).ConfigureAwait(false);
        if (repeat is null) return false;
        // Keep one feedback baseline and one learning event for the entire burst.
        var presses = strike.Presses + 1;
        _roguePending = strike with
        {
            Presses = presses, LastPressTick = repeat.GameTick,
            RepeatAfter = presses + (_rogueMisses?.Count ?? 0) < MaximumPresses
                ? _clock.GetElapsedTime(strike.Sent) + RetryInterval() : null
        };
        LogRogue(repeat, strike.Decision with { Reason = "repeated" }, strike.Sent);
        return true;
    }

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
                RogueAction.Gouge => current.Points > old.Points ||
                    frame.Effects?.Target?.Any(a => a.SpellId == pending.Decision.SpellId) == true,
                RogueAction.Attack => frame.Attack is { Mode: > 0 },
                RogueAction.Expose => current.Points < old.Points,
                RogueAction.Build or RogueAction.Backstab => current.Points > old.Points,
                RogueAction.Finish => current.Points < old.Points,
                RogueAction.Slice => current.SliceActive && current.Points < old.Points,
                _ => frame.RangedUnavailableReason(pending.Decision.SpellId) == SkillReadiness.Cooldown ||
                     frame.GlobalCooldown && (current.Energy != old.Energy || current.Points != old.Points)
            });
            if (!changed)
            {
                // Utility casts may have no combo-point change and can go on long cooldown.
                if (newer && pending.Decision.Action is (RogueAction.Gouge or RogueAction.Attack or
                    RogueAction.Kick or RogueAction.Escape or RogueAction.Evade or RogueAction.Sprint or
                    RogueAction.Expose or RogueAction.Unknown or RogueAction.Backstab) &&
                    unchecked((int)(frame.GameTick - previous.GameTick)) >= 1800)
                {
                    _export?.Finish("no_effect", frame, pending.Presses);
                    Learning?.Feedback(frame, pending.Decision.SpellId, "no_effect");
                    LogRogue(frame, pending.Decision with { Reason = "no_effect" }, pending.Sent);
                    _spentUtility = (_spentUtility ?? []).Add(pending.Decision.SpellId);
                    _roguePending = null;
                    return true;
                }
                if (newer && frame.GlobalCooldown) _observedGlobalCooldown = true;
                if (pending.RepeatAfter is { } due && allowPriority && beforeInput != null && newer &&
                    !_observedGlobalCooldown && allowed?.Contains(pending.Decision.SpellId) != false &&
                    _clock.GetElapsedTime(pending.Sent) >= due &&
                    await RepeatWalkingStrikeAsync(pending, frame, beforeInput, token).ConfigureAwait(false)) return true;
                // Only finish a failed attempt after sustained, advancing game time with
                // unchanged points and a usable binding. A missed strike may spend
                // some energy and start a GCD without awarding any points.
                if (newer && current is not null && current.Points == old.Points &&
                    (current.Energy >= old.Energy || _observedGlobalCooldown) &&
                    frame.ReadyKey(pending.Decision.SpellId) is not null)
                {
                    _unchangedSince ??= frame.GameTick;
                    if (unchecked((int)(frame.GameTick - _unchangedSince.Value)) >= 1800)
                    {
                        // Always settle the attempt, including the last allowed miss. Otherwise
                        // a later kill could turn a known failure into a pending kill receipt.
                        _export?.Finish("no_effect", frame, pending.Presses);
                        Learning?.Feedback(frame, pending.Decision.SpellId, "no_effect");
                        var misses = _rogueMisses ??= new(current.Points);
                        misses.Tick = frame.GameTick;
                        misses.Count = Math.Min(MaximumPresses, misses.Count + pending.Presses);
                        misses.Bindings.Add((pending.Decision.SpellId, previous.ReadyKey(pending.Decision.SpellId)));
                        _roguePending = null;
                        _unchangedSince = null;
                        _observedGlobalCooldown = false;
                        LogRogue(frame, pending.Decision with { Reason = "no_effect" }, pending.Sent);
                        return true;
                    }
                }
                else if (newer) _unchangedSince = null;
                LogRogue(frame, pending.Decision with { Reason = "waiting_for_feedback" });
                return true;
            }
            if (pending.Decision.Action == RogueAction.Gouge)
                _control = (previous.GameTick, current!.Health, pending.Decision.SpellId);
            if (pending.Decision.Action is RogueAction.Unknown or RogueAction.Expose)
                _spentUtility = (_spentUtility ?? []).Add(pending.Decision.SpellId);
            _rogueMisses = null;
            _export?.Finish("confirmed", frame, pending.Presses);
            Learning?.Feedback(frame, pending.Decision.SpellId, "confirmed");
            LogRogue(frame, pending.Decision with { Reason = "confirmed" }, pending.Sent);
            _roguePending = null;
            // Yield once so the next decision runs through normal facing and distance checks.
            return true;
        }
        if (HoldingControl(frame)) return true;
        _control = null;
        if (!allowPriority) return false;
        if (_rogueMisses is { } failed)
        {
            if (unchecked((int)(frame.GameTick - failed.Tick)) <= 0 || frame.Rogue is not { } state) return true;
            if (state.Points != failed.Points)
            {
                // Late feedback is new state, not proof that a settled attempt succeeded.
                _rogueMisses = null;
                return true;
            }
        }
        var mayAdvise = allowed is null && _rogueMisses is null;
        var preferences = CombatStyle with { SpentUtility = _spentUtility };
        if (Learning is { } learning) preferences = learning.GuardUtility(frame, preferences);
        var style = mayAdvise ? Learning?.Propose(frame, _attack, preferences) ?? preferences : preferences;
        var decision = RoguePlanner.Choose(frame, _attack.Priority, _attack.Rogue, style);
        if (_rogueMisses is { Count: >= MaximumPresses } limit &&
            limit.Bindings.Contains((decision.SpellId, frame.ReadyKey(decision.SpellId))))
        {
            // Yield to the hunt controller. A new binding or a different configured
            // action (for example a lethal finisher) can still run on this target.
            LogRogue(frame, decision with { Reason = "no_effect_limit" });
            return false;
        }
        if (mayAdvise && Learning?.ShortWait(frame, style, decision) == true) return true;
        LogRogue(frame, decision);
        if (decision.SpellId == 0) return !frame.ShouldApproach;
        if (allowed is not null && !allowed.Contains(decision.SpellId)) return false;
        if (beforeInput is not null && !await beforeInput(token).ConfigureAwait(false))
        {
            Learning?.RogueStep(frame, _attack, preferences, decision, submitted: false);
            return false;
        }
        var baseline = await session.TryCastAsync(frame, decision.SpellId, token, style: style).ConfigureAwait(false);
        if (baseline is null)
        {
            Learning?.RogueStep(frame, _attack, preferences, decision, submitted: false);
            LogRogue(frame, decision with { Reason = "input_blocked" });
            return false;
        }
        // The verified cast may now be a normal execute, or have energy in reserve.
        // Attribute feedback to the published input baseline without another read.
        if (style.Enabled && !ReferenceEquals(frame, baseline))
        {
            var dispatched = RoguePlanner.Choose(baseline, _attack.Priority, _attack.Rogue, style);
            if (dispatched.SpellId == decision.SpellId) decision = dispatched;
        }
        _unchangedSince = null;
        _observedGlobalCooldown = false;
        _roguePending = new(baseline, decision, _clock.GetTimestamp());
        _export?.Submitted(baseline, _attack, CombatStyle with { SpentUtility = _spentUtility, Advice = null },
            decision, style, allowed, session.LastCastAcknowledged);
        Learning?.CheckReceipt(baseline, session.LastCastAcknowledged);
        Learning?.RogueStep(baseline, _attack, preferences, decision, submitted: true);
        LogRogue(baseline, decision with { Reason = "submitted" });
        return true;
    }

    private void LogRogue(SkillCombatFrame frame, RogueDecision decision, long? sent = null)
    {
        if (_lastRogueDecision == decision && _clock.GetElapsedTime(_lastRogueLog) < TimeSpan.FromSeconds(3)) return;
        _lastRogueDecision = decision;
        _lastRogueLog = _clock.GetTimestamp();
        var fields = new Dictionary<string,object?>
        {
            ["targetId"] = frame.Target, ["gameTick"] = frame.GameTick, ["health"] = frame.Rogue?.Health,
            ["maxHealth"] = frame.Rogue?.MaximumHealth,
            ["energy"] = frame.Rogue?.Energy, ["maxEnergy"] = frame.Rogue?.Maximum, ["failures"] = _rogueMisses?.Count ?? 0,
            ["distance"] = frame.RangedStatus(decision.SpellId)?.Distance, ["gcd"] = frame.GlobalCooldown, ["points"] = frame.Rogue?.Points,
            ["spellId"] = decision.SpellId, ["reason"] = decision.Reason, ["skipped"] = decision.Skipped,
            ["elapsedMs"] = sent.HasValue ? _clock.GetElapsedTime(sent.Value).TotalMilliseconds : null
        };
        if (frame.TargetAspect is { } angle) fields["targetAspect"]=angle;
        if (decision.Preference is { } preference) fields["preference"] = preference;
        logger.Info("skill.rogue.decision", fields);
    }
}
