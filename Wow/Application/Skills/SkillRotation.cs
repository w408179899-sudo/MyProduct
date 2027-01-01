using SkillScheduling;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Input;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed partial class SkillRotation(AccountSkillSettings settings, ISkillCombatSession session, IAppLogger logger,
    TimeProvider? timeProvider = null, bool huntOpening = false)
{
    internal Func<TimeSpan> RetryInterval { get; init; } = InputTiming.Retry;

    internal TimeSpan NextPollDelay()
    {
        var poll = InputTiming.Poll();
        // Align with a nearby retry deadline without stretching the normal 90 ms polling limit.
        if (_attempts.Active?.Evidence is not { NoRepeat: false } attempt) return poll;
        var remaining = attempt.RepeatAfter - _clock.GetElapsedTime(attempt.LastPressed);
        return remaining > poll && remaining <= TimeSpan.FromMilliseconds(90) ? remaining : poll;
    }

    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private const int MaximumPresses = 3;
    private const int MaximumRangedPriorityPresses = 100;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly StatusSkillRotation _status = new(settings, logger, timeProvider);
    private readonly AccountSkillSettings _attack = settings.ForAttack();
    private readonly SkillAttempts<Attempt> _attempts = new();
    private readonly Dictionary<uint, long> _retryAfter = [];
    private readonly HashSet<uint> _releasedThisRound = [];
    private readonly HashSet<uint> _meleeReleasedThisRound = [];
    private (SkillGameSession Session, Guid Target)? _engagement;
    private (SkillReadiness Reason, uint? PendingSpellId)? _lastMeleeDecision;
    private long _lastMeleeDecisionAt;
    private (SkillGameSession Session, Guid Target)? _rangedDecisionScope;
    private readonly Dictionary<(uint SpellId, SkillReadiness Reason, uint? PendingSpellId), long> _lastRangedDecisions = [];
    private bool _openingComplete;
    private int _nextOpening;
    private int _earlyOpening = -1;
    internal bool HasPendingAction => _attempts.Active is not null || _roguePending is not null;
    internal CombatPreferences CombatStyle { get; set; }
    internal CombatLearningSession? Learning { get; init; }

    internal void Reset() => Reset("rotation_reset");

    private void Reset(string reason)
    {
        _export?.Reset();
        LogRangedCancellation(reason);
        _engagement = null;
        _attempts.Clear();
        _earlyOpening = -1;
        _finishingThrowSent = false;
        _roguePending = null;
        _control = null;
        _spentUtility = null;
        _rogueMisses = null;
        _lastRogueDecision = null;
        _retryAfter.Clear();
        _releasedThisRound.Clear();
        _meleeReleasedThisRound.Clear();
        _lastMeleeDecision = null;
    }

    public async Task RunAsync(Func<bool> authorized, CancellationToken token, Func<bool>? settingsPending = null)
    {
        var authorizationCheck = _clock.GetTimestamp();
        while (settingsPending?.Invoke() != true)
        {
            token.ThrowIfCancellationRequested();
            if (_clock.GetElapsedTime(authorizationCheck) >= TimeSpan.FromSeconds(1))
            {
                if (!authorized()) throw new InvalidOperationException("主界面的授权会话已结束。");
                authorizationCheck = _clock.GetTimestamp();
            }
            // A cold snapshot must remain cancellable so a worker can stop before a character enters the world.
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(1));
            try { await TickAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && wait.IsCancellationRequested) { }
            await Task.Delay(NextPollDelay(), _clock, token).ConfigureAwait(false);
        }
    }

    internal async Task TickAsync(CancellationToken token)
    {
        if (await _status.TickAsync(session as IStatusSkillSession, token).ConfigureAwait(false)) return;
        await TickAsync(await session.ReadAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);
    }

    internal async Task<bool> TickAsync(SkillCombatFrame frame, CancellationToken token, bool melee = false,
        Func<CancellationToken, Task<bool>>? beforeInput = null, IReadOnlySet<uint>? allowedSpells = null,
        Func<CancellationToken, Task<bool>>? beforeOpeningInput = null, bool allowPriority = true, bool allowOpening = true)
    {
        var engagement = (frame.Session, frame.Target);
        if (_engagement != engagement || !frame.CanFight)
        {
            var reason = !frame.CanFight ? "combat_ended" :
                _engagement?.Session != frame.Session ? "session_changed" : "target_changed";
            Reset(reason);
            _engagement = engagement;
            _openingComplete = !_attack.OpeningEnabled;
            _nextOpening = 0;
        }
        if (!frame.CanFight) return false;
        beforeOpeningInput ??= beforeInput;
        if (_attack.Rogue.Enabled && _openingComplete && _attempts.Active is null)
            return await TickRogueAsync(frame, beforeInput, allowedSpells, allowPriority, token).ConfigureAwait(false);
        if (_attempts.Active is { } active)
        {
            var attempt = ObserveAttempt(frame, active.Evidence);
            active.Evidence = attempt;
            if (frame.CastingSpell == attempt.SpellId || frame.ChannelSpell == attempt.SpellId)
            {
                if (melee) LogMeleeDecision(frame, SkillReadiness.WaitingForConfirmation, pendingSpellId: attempt.SpellId);
                else LogRangedWait(frame, frame.BusyReason ?? SkillReadiness.WaitingForConfirmation, attempt.SpellId);
                return true;
            }
            var confirmed = CastConfirmed(frame, attempt);
            var outcome = active.Confirmation.Evaluate(confirmed, _clock.GetUtcNow());
            var rangedPriority = !attempt.Opening && !attempt.Melee;
            var maximumPresses = rangedPriority ? MaximumRangedPriorityPresses : MaximumPresses;
            var retryLimitReached = rangedPriority && attempt.Presses >= maximumPresses;
            var keepsOpening = attempt.Opening && huntOpening;
            var key = ReadyKey(frame, attempt.SpellId, attempt.Opening);
            var originalKey = ReadyKey(attempt.Baseline, attempt.SpellId, attempt.Opening);
            var inputGuard = keepsOpening ? beforeOpeningInput : beforeInput;
            var openingStatus = keepsOpening ? frame.OpeningSkills?.GetValueOrDefault(attempt.SpellId) : null;
            var yieldRanged = rangedPriority && outcome == SkillConfirmation.Pending && !retryLimitReached &&
                !frame.Busy && key != originalKey;
            if (!attempt.FinishingThrow && outcome == SkillConfirmation.Pending && !frame.Busy &&
                (keepsOpening ? !allowOpening || openingStatus is { Reason: SkillReadiness.OutsideSkillRange, ApproachRange: null } :
                    attempt.Melee != melee))
            {
                LogRangedCancellation("combat_mode_changed");
                _attempts.ClearActive();
                Learning?.Feedback(frame, attempt.SpellId, "interrupted");
                ReportThrow(attempt, "aborted");
            }
            else if (outcome == SkillConfirmation.Pending && !retryLimitReached && !yieldRanged)
            {
                if (melee) LogMeleeDecision(frame, SkillReadiness.WaitingForConfirmation, pendingSpellId: attempt.SpellId);
                else LogRangedWait(frame, frame.BusyReason ?? SkillReadiness.WaitingForConfirmation, attempt.SpellId);
                if (keepsOpening && attempt is { SpellId: ThrowSpell, FinishingThrow: false, NoRepeat: true } &&
                    allowOpening && allowedSpells?.Contains(ThrowSpell) != false)
                    await RetryOpeningThrowAsync(frame, attempt, inputGuard, token).ConfigureAwait(false);
                else if (!attempt.NoRepeat && (keepsOpening || allowPriority && attempt.Melee == melee) && attempt.EndTick is null && !attempt.GlobalCooldown &&
                    allowedSpells?.Contains(attempt.SpellId) != false &&
                    attempt.Presses < maximumPresses && _clock.GetElapsedTime(attempt.LastPressed) >= attempt.RepeatAfter &&
                    key is not null && key == originalKey &&
                    (inputGuard is null || await inputGuard(token).ConfigureAwait(false)))
                {
                    // Reserve the attempt even if cancellation interrupts a key already sent.
                    active.Evidence = attempt with
                    {
                        LastPressed = _clock.GetTimestamp(), RepeatAfter = RetryInterval(), Presses = attempt.Presses + 1
                    };
                    var dispatched = await session.TryCastAsync(frame, attempt.SpellId, token, opening: keepsOpening,
                        melee: attempt.Melee).ConfigureAwait(false);
                    if (dispatched is not null)
                    {
                        active.Evidence = active.Evidence with
                        {
                            LastPressed = _clock.GetTimestamp(),
                            RepeatAfter = active.Evidence.RepeatAfter - session.LastCastInputDuration
                        };
                        Learning?.RecordRetry(dispatched,attempt.SpellId,attempt.Baseline.GameTick,session.LastCastAcknowledged);
                    }
                    if (rangedPriority && dispatched is null)
                        active.Evidence = active.Evidence with { Presses = attempt.Presses };
                }
                return keepsOpening ? openingStatus?.ApproachRange is null : allowPriority;
            }
            else
            {
                _attempts.ClearActive();
                Learning?.Feedback(frame, attempt.SpellId, confirmed ? "confirmed" : "no_effect",
                    delayedCast: attempt.EndTick.HasValue);
                ReportThrow(attempt, confirmed ? "confirmed" : "no_effect");
                var fields = new Dictionary<string, object?> { ["spellId"] = attempt.SpellId };
                if (attempt.Melee || rangedPriority || attempt.Opening && huntOpening)
                {
                    fields["targetId"] = frame.Target;
                    fields["pressCount"] = attempt.Presses;
                    if (attempt.Opening) fields[attempt.FinishingThrow ? "finishingThrow" : "opening"] = true;
                }
                if (rangedPriority) fields["gameTick"] = frame.GameTick;
                if (confirmed)
                {
                    if (attempt.Opening && !huntOpening && !_attack.ReleaseAllOpening) _openingComplete = true;
                    if (!attempt.Opening && !HunterHawkSummon.IsSpell(attempt.SpellId))
                        ReleasedThisRound(attempt.Melee).Add(attempt.SpellId);
                    if (rangedPriority)
                        fields["confirmation"] = attempt.SpellCooldown ? "spell_or_category_cooldown" : "global_cooldown";
                    logger.Info("skill.cast.confirmed", fields);
                }
                else
                {
                    if (!yieldRanged) _retryAfter[attempt.SpellId] = _clock.GetTimestamp();
                    if (rangedPriority)
                    {
                        fields["reason"] = yieldRanged ? (key is null ? "unavailable" : "binding_changed") :
                            retryLimitReached ? "attempt_limit" : "confirmation_timeout";
                        if (yieldRanged && key is null)
                            fields["readiness"] = frame.RangedUnavailableReason(attempt.SpellId).ToString();
                    }
                    logger.Warn("skill.cast.unconfirmed", fields);
                }
                if (!yieldRanged) return keepsOpening || allowPriority;
            }
        }
        if (frame.BusyReason is { } busy)
        {
            if (melee) LogMeleeDecision(frame, busy);
            else LogRangedWait(frame, busy);
            return allowPriority;
        }

        if (allowOpening && (!melee || huntOpening) && !_openingComplete)
        {
            for (; _nextOpening < _attack.Opening.Count; AdvanceOpening())
            {
                var skill = _attack.Opening[_nextOpening];
                if (allowedSpells?.Contains(skill.SpellId) == false) return true;
                if (huntOpening && frame.OpeningSkills is { } opening)
                {
                    if (!opening.TryGetValue(skill.SpellId, out var status)) return true;
                    if (status.ApproachRange is > 0) return false;
                    if (status.Reason == SkillReadiness.Cooldown)
                    {
                        if (!melee && allowPriority && EarlyShot(frame, skill.SpellId, out var remaining) is { } next &&
                            await ChooseAsync(frame, [next], opening: true, melee: false, beforeOpeningInput, allowedSpells, token)
                                .ConfigureAwait(false) is not null)
                        {
                            // Keep the cooling opener at the head until it is processed normally.
                            _earlyOpening = _nextOpening + 1;
                            logger.Info("skill.opening.advanced", new Dictionary<string, object?>
                            {
                                ["targetId"] = frame.Target, ["spellId"] = next.SpellId, ["waitingSpellId"] = skill.SpellId,
                                ["remainingMs"] = remaining, ["opener"] = CombatStyle.Opener
                            });
                        }
                        return true;
                    }
                }
                if (ReadyKey(frame, skill.SpellId, opening: true) is null)
                {
                    if (allowedSpells is not null && (!huntOpening ||
                        frame.OpeningSkills?.GetValueOrDefault(skill.SpellId).Reason is not
                            (SkillReadiness.OutsideSkillRange or SkillReadiness.PlayerOutOfCombat or SkillReadiness.SummonLimitReached))) return true;
                    logger.Info("skill.opening.skipped", new Dictionary<string,object?>
                    {
                        ["targetId"] = frame.Target, ["spellId"] = skill.SpellId,
                        ["reason"] = frame.OpeningSkills?.GetValueOrDefault(skill.SpellId).Reason.ToString() ??
                            frame.RangedUnavailableReason(skill.SpellId).ToString()
                    });
                    continue;
                }
                if (await ChooseAsync(frame, [skill], opening: true, melee: false, beforeOpeningInput, allowedSpells, token).ConfigureAwait(false) is not null)
                    AdvanceOpening();
                return true;
            }
            _openingComplete = true;
        }

        if (_attack.Rogue.Enabled)
            return await TickRogueAsync(frame, beforeInput, allowedSpells, allowPriority, token).ConfigureAwait(false);
        if (!allowPriority) return false;
        // Ordinary skills yield for the round. Hawk replenishment follows the current combat snapshot.
        var priority = melee ? _attack.Melee : _attack.Priority;
        var released = ReleasedThisRound(melee);
        if (!priority.Any(skill => !HunterHawkSummon.IsSpell(skill.SpellId) &&
            !released.Contains(skill.SpellId) && IsReady(frame, skill)))
            released.Clear();
        if (melee && priority.Count > 0)
        {
            var first = priority[0];
            if (released.Contains(first.SpellId)) LogMeleeDecision(frame, SkillReadiness.AlreadyReleased);
            else if (frame.ReadyKey(first.SpellId) is null)
                LogMeleeDecision(frame, frame.MeleeUnavailableReason(first.SpellId));
            else if (!IsReady(frame, first)) LogMeleeDecision(frame, SkillReadiness.RetryDelay);
        }
        else if (!melee) LogRangedUnavailable(frame, allowedSpells, released);
        await ChooseAsync(frame, priority, opening: false, melee, beforeInput, allowedSpells, token).ConfigureAwait(false);
        return true;
    }

    internal bool RogueMeleePhase(SkillCombatFrame frame) => _attack.Rogue.Enabled &&
        OpeningIndex(frame) >= _attack.Opening.Count && _attempts.Active is null;

    private void AdvanceOpening()
    {
        _nextOpening++;
        if (_nextOpening == _earlyOpening) _nextOpening++;
    }

    // Fill a long idle cooldown only with the adjacent instant shot already chosen
    // as the account's primary attack. Never reorder two ready skills.
    private ConfiguredSkill? EarlyShot(SkillCombatFrame frame, uint waiting, out uint remaining)
    {
        remaining = 0;
        if (!CombatStyle.Enabled || CombatStyle.Opener is <= 50 or > 100 || _attack.Rogue.Enabled ||
            _earlyOpening >= 0 || _nextOpening + 1 >= _attack.Opening.Count || _attack.Priority.Count == 0 ||
            frame.BlockedByClaim || frame.Target == Guid.Empty || frame.HunterRange != HunterRange.InRange ||
            waiting is 75 or MeleeStart.Spell || HunterHawkSummon.IsSpell(waiting) ||
            frame.ShotRanges.GetValueOrDefault(waiting, HunterRange.Pending) != HunterRange.InRange ||
            frame.RangedStatus(waiting) is not { Reason: SkillReadiness.Cooldown, BlockingCooldown: { Held: false } cd })
            return null;

        var next = _attack.Opening[_nextOpening + 1];
        var id = next.SpellId;
        if (id != _attack.Priority[0].SpellId || id is 75 or MeleeStart.Spell || HunterHawkSummon.IsSpell(id) ||
            id is not (1978 or 5116) && next.Name is not ("毒蛇钉刺" or "Serpent Sting") ||
            frame.ShotRanges.GetValueOrDefault(id, HunterRange.Pending) != HunterRange.InRange ||
            frame.RangedStatus(id) is not { Reason: SkillReadiness.Ready } ||
            frame.ReadyKey(id) is not { } key || frame.OpeningKey(id) != key)
            return null;

        remaining = Math.Max(cd.SpellId == waiting ? Left(cd.Start, cd.Duration) : 0, Left(cd.CategoryStart, cd.CategoryDuration));
        return remaining >= 2000 + 80 * (100 - CombatStyle.Opener) ? next : null;

        uint Left(uint start, uint duration) => SkillCooldown.IsActive(frame.GameTick, start, duration)
            ? duration - unchecked(frame.GameTick - start) : 0;
    }

    internal bool HasReadyOpening(SkillCombatFrame frame)
    {
        var early = _engagement == (frame.Session, frame.Target) ? _earlyOpening : -1;
        for (var i = OpeningIndex(frame); i < _attack.Opening.Count; i++)
            if (i != early && ReadyKey(frame, _attack.Opening[i].SpellId, opening: true) is not null) return true;
        return false;
    }

    internal float? OpeningApproachRange(SkillCombatFrame frame)
    {
        if (frame.OpeningSkills is not { } opening) return null;
        if (_engagement == (frame.Session, frame.Target) && _attempts.Active?.Evidence is { Opening: true } attempt)
            return opening.GetValueOrDefault(attempt.SpellId).ApproachRange;
        var next = OpeningIndex(frame);
        return next < _attack.Opening.Count
            ? opening.GetValueOrDefault(_attack.Opening[next].SpellId).ApproachRange : null;
    }

    private int OpeningIndex(SkillCombatFrame frame)
    {
        if (!_attack.OpeningEnabled) return _attack.Opening.Count;
        if (_engagement != (frame.Session, frame.Target)) return 0;
        return _openingComplete ? _attack.Opening.Count : _nextOpening;
    }

    private string? ReadyKey(SkillCombatFrame frame, uint spellId, bool opening) =>
        opening && huntOpening ? frame.OpeningKey(spellId) : frame.ReadyKey(spellId);

    private Task<SkillCandidate<uint>?> ChooseAsync(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> skills,
        bool opening, bool melee, Func<CancellationToken, Task<bool>>? beforeInput, IReadOnlySet<uint>? allowedSpells,
        CancellationToken token)
    {
        bool Eligible(ConfiguredSkill skill) => allowedSpells?.Contains(skill.SpellId) != false &&
            IsReady(frame, skill, opening) && (opening || !ReleasedThisRound(melee).Contains(skill.SpellId));
        var close = !opening && skills.Count>1 && CombatStyle.Enabled && CombatStyle.Finisher>0 &&
            _attack.SelectionMode!=SkillSelectionMode.Manual
            ? Learning?.ProposeClose(frame,skills.Where(Eligible),melee) : null;
        return SkillScheduler.RunAsync(skills.Select((skill, order) => new SkillCandidate<uint>(skill.SpellId,
            close?.Selected==skill.SpellId ? -1 : order, Eligible(skill),
            async cancellation =>
            {
                if (beforeInput is not null && !await beforeInput(cancellation).ConfigureAwait(false))
                {
                    if (close?.Selected==skill.SpellId) Learning?.BlockClose(close);
                    if (melee && skill.SpellId == _attack.Melee[0].SpellId)
                        LogMeleeDecision(frame, SkillReadiness.TargetOrFacingRecheck);
                    else if (!opening && !melee)
                        LogRangedDecision(frame, skill.SpellId, SkillReadiness.TargetOrFacingRecheck);
                    return false;
                }
                var rogueThrow = opening && skill.SpellId == ThrowSpell && _attack.Rogue.Enabled;
                var proposal = close?.Selected==skill.SpellId ? close : null;
                var changed = proposal != null && proposal.Selected!=proposal.Baseline;
                var dispatched = await session.TryCastAsync(frame, skill.SpellId, cancellation, opening: huntOpening && opening,
                    melee: melee, confirmCast: huntOpening && rogueThrow ? ConfirmOpeningThrow :
                        changed ? observed=>Learning!.RecheckClose(frame,observed,proposal!) : null).ConfigureAwait(false);
                if (dispatched is null)
                {
                    if (proposal!=null) Learning?.BlockClose(proposal);
                    return false;
                }
                Learning?.CheckReceipt(dispatched, session.LastCastAcknowledged);
                Learning?.OtherStep(dispatched, skill.SpellId, opening ? "opening" : melee ? "melee" : "priority",proposal);
                var now = _clock.GetUtcNow();
                var timestamp = _clock.GetTimestamp();
                _attempts.Start(new(new(skill.SpellId, opening, melee, dispatched, timestamp,
                    NoRepeat: rogueThrow || changed, RepeatAfter: RetryInterval() - session.LastCastInputDuration),
                    new SkillConfirmationWindow(now, ConfirmationTimeout, _clock, timestamp), now, timestamp), false);
                if (rogueThrow)
                    Learning?.ThrowFeedback(false, "pending");
                if (!opening && !melee)
                    logger.Info("skill.ranged.attempt_started", new Dictionary<string, object?>
                    {
                        ["targetId"] = dispatched.Target, ["spellId"] = skill.SpellId,
                        ["key"] = dispatched.ReadyKey(skill.SpellId), ["gameTick"] = dispatched.GameTick
                    });
                return true;
            })).ToArray(), token);
    }

    private void LogMeleeDecision(SkillCombatFrame frame, SkillReadiness reason, uint? pendingSpellId = null)
    {
        if (_attack.Melee.Count == 0) return;
        var decision = (reason, pendingSpellId);
        if (_lastMeleeDecision == decision && _clock.GetElapsedTime(_lastMeleeDecisionAt) < TimeSpan.FromSeconds(5)) return;
        _lastMeleeDecision = decision;
        _lastMeleeDecisionAt = _clock.GetTimestamp();
        logger.Info("skill.melee.decision", new Dictionary<string, object?>
        {
            ["targetId"] = frame.Target, ["spellId"] = _attack.Melee[0].SpellId, ["reason"] = reason.ToString(),
            ["pendingSpellId"] = pendingSpellId, ["distance"] = frame.MeleeDistance, ["hunterRange"] = frame.HunterRange?.ToString()
        });
    }

    internal void LogRangedUnavailable(SkillCombatFrame frame, IReadOnlySet<uint>? allowedSpells = null,
        IReadOnlySet<uint>? released = null)
    {
        if (frame.BusyReason is { } busy)
        {
            LogRangedWait(frame, busy);
            return;
        }
        foreach (var skill in _attack.Priority)
        {
            var id = skill.SpellId;
            if (allowedSpells?.Contains(id) == false)
                LogRangedDecision(frame, id, SkillReadiness.OutsideAllowedSkills);
            else if (released?.Contains(id) == true) LogRangedDecision(frame, id, SkillReadiness.AlreadyReleased);
            else if (frame.ReadyKey(id) is null) LogRangedDecision(frame, id, frame.RangedUnavailableReason(id));
            else if (released is not null && !IsReady(frame, skill)) LogRangedDecision(frame, id, SkillReadiness.RetryDelay);
        }
    }

    private void LogRangedWait(SkillCombatFrame frame, SkillReadiness reason, uint? pendingSpellId = null)
    {
        if (_attack.Priority.Count != 0)
            LogRangedDecision(frame, pendingSpellId ?? _attack.Priority[0].SpellId, reason, pendingSpellId);
    }

    private void LogRangedDecision(SkillCombatFrame frame, uint spellId, SkillReadiness reason, uint? pendingSpellId = null)
    {
        var scope = (frame.Session, frame.Target);
        if (_rangedDecisionScope != scope)
        {
            _lastRangedDecisions.Clear();
            _rangedDecisionScope = scope;
        }
        var decision = (spellId, reason, pendingSpellId);
        var now = _clock.GetTimestamp();
        if (_lastRangedDecisions.TryGetValue(decision, out var last) &&
            _clock.GetElapsedTime(last, now) < TimeSpan.FromSeconds(5)) return;
        _lastRangedDecisions[decision] = now;
        var status = frame.RangedStatus(spellId);
        var fields = new Dictionary<string, object?>
        {
            ["targetId"] = frame.Target, ["spellId"] = spellId, ["reason"] = reason.ToString(),
            ["pendingSpellId"] = pendingSpellId, ["key"] = frame.Keys.GetValueOrDefault(spellId),
            ["gameTick"] = frame.GameTick, ["distance"] = status?.Distance,
            ["globalCooldown"] = frame.GlobalCooldown, ["castingSpellId"] = frame.CastingSpell,
            ["channelSpellId"] = frame.ChannelSpell
        };
        if (frame.ShotRanges.TryGetValue(spellId, out var shot)) fields["shotRange"] = shot.ToString();
        if (reason == SkillReadiness.Cooldown && status?.BlockingCooldown is { } cooldown)
            fields["blockingCooldown"] = cooldown;
        if (status?.Action is { } action)
        {
            fields["actionSlot"] = action.Slot;
            fields["actionRequirements"] = action.Requirements;
            fields["actionResources"] = action.Resources;
        }
        logger.Info("skill.ranged.decision", fields);
    }

    private void LogRangedCancellation(string reason)
    {
        if (_attempts.Active?.Evidence is not { Opening: false, Melee: false } attempt) return;
        logger.Info("skill.ranged.attempt_cancelled", new Dictionary<string, object?>
        {
            ["targetId"] = attempt.Baseline.Target, ["spellId"] = attempt.SpellId,
            ["pressCount"] = attempt.Presses, ["reason"] = reason
        });
    }

    private HashSet<uint> ReleasedThisRound(bool melee) => melee ? _meleeReleasedThisRound : _releasedThisRound;

    private bool IsReady(SkillCombatFrame frame, ConfiguredSkill skill, bool opening = false) =>
        ReadyKey(frame, skill.SpellId, opening) is not null &&
        (!_retryAfter.TryGetValue(skill.SpellId, out var since) || _clock.GetElapsedTime(since) >= RetryDelay);

    private static bool CastConfirmed(SkillCombatFrame frame, Attempt attempt)
    {
        var completedCast = attempt.EndTick is not { } end || unchecked((int)(frame.GameTick - end)) >= 0;
        return frame.CastingSpell != attempt.SpellId && frame.ChannelSpell != attempt.SpellId &&
            (attempt.SpellId != ThrowSpell || unchecked((int)(frame.GameTick - attempt.Baseline.GameTick)) > 0) &&
            (attempt.SpellCooldown || completedCast && attempt.GlobalCooldown);
    }

    private static Attempt ObserveAttempt(SkillCombatFrame frame, Attempt attempt)
    {
        var baseline = attempt.Baseline;
        var id = attempt.SpellId;
        if (frame.Session != baseline.Session || frame.Target != baseline.Target) return attempt;
        // A same-tick cooldown cannot be carried into a later frame as evidence for this throw.
        if (id == ThrowSpell && unchecked((int)(frame.GameTick - baseline.GameTick)) <= 0) return attempt;
        if (id == ThrowSpell && (frame.Busy || frame.Rogue?.Health != baseline.Rogue?.Health ||
            frame.OpeningSkills?.GetValueOrDefault(id).Reason == SkillReadiness.Cooldown))
            attempt = attempt with { ThrowActivity = true };
        if (frame.CastingSpell == id && IsAfter(frame.CastStart) && unchecked((int)(frame.CastEnd - frame.CastStart)) > 0)
            attempt = attempt with { EndTick = frame.CastEnd };
        if (frame.ChannelSpell == id && IsAfter(frame.ChannelStart) && unchecked((int)(frame.ChannelEnd - frame.ChannelStart)) > 0)
            attempt = attempt with { EndTick = frame.ChannelEnd };
        foreach (var cd in frame.Cooldowns)
        {
            if (cd.SpellId != id || cd.ItemId != 0) continue;
            if (IsNew(cd.Start, cd.Duration, previous => (previous.Start, previous.Duration)) ||
                IsNew(cd.CategoryStart, cd.CategoryDuration, previous => (previous.CategoryStart, previous.CategoryDuration)))
                attempt = attempt with { SpellCooldown = true };
            if (IsNew(cd.GlobalStart, cd.GlobalDuration, previous => (previous.GlobalStart, previous.GlobalDuration)))
                attempt = attempt with { GlobalCooldown = true };
        }
        return attempt;

        bool IsAfter(uint tick) => unchecked((int)(tick - baseline.GameTick)) >= 0;
        bool IsNew(uint start, uint duration, Func<SkillCooldown, (uint, uint)> fields) =>
            duration != 0 && IsAfter(start) &&
            !baseline.Cooldowns.Any(cd => cd.SpellId == id && cd.ItemId == 0 && fields(cd) == (start, duration));
    }

    private sealed record Attempt(uint SpellId, bool Opening, bool Melee, SkillCombatFrame Baseline, long LastPressed,
        int Presses = 1, uint? EndTick = null, bool SpellCooldown = false, bool GlobalCooldown = false,
        bool FinishingThrow = false, bool NoRepeat = false, bool ThrowActivity = false, TimeSpan RepeatAfter = default);
}
