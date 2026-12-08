using SkillScheduling;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed class SkillRotation(AccountSkillSettings settings, ISkillCombatSession session, IAppLogger logger,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(80);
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
    private bool _openingComplete;
    private int _nextOpening;
    internal bool HasPendingAction => _attempts.Active is not null;

    internal void Reset()
    {
        _engagement = null;
        _attempts.Clear();
        _retryAfter.Clear();
        _releasedThisRound.Clear();
        _meleeReleasedThisRound.Clear();
        _lastMeleeDecision = null;
    }

    public async Task RunAsync(Func<bool> authorized, CancellationToken token)
    {
        var authorizationCheck = _clock.GetTimestamp();
        while (true)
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
            await Task.Delay(PollInterval, _clock, token).ConfigureAwait(false);
        }
    }

    internal async Task TickAsync(CancellationToken token)
    {
        if (await _status.TickAsync(session as IStatusSkillSession, token).ConfigureAwait(false)) return;
        await TickAsync(await session.ReadAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);
    }

    internal async Task TickAsync(SkillCombatFrame frame, CancellationToken token, bool melee = false,
        Func<CancellationToken, Task<bool>>? beforeInput = null, IReadOnlySet<uint>? allowedSpells = null)
    {
        var engagement = (frame.Session, frame.Target);
        if (_engagement != engagement || !frame.CanFight)
        {
            Reset();
            _engagement = engagement;
            _openingComplete = !_attack.OpeningEnabled;
            _nextOpening = 0;
        }
        if (!frame.CanFight) return;
        if (_attempts.Active is { } active)
        {
            var attempt = ObserveAttempt(frame, active.Evidence);
            active.Evidence = attempt;
            if (frame.CastingSpell == attempt.SpellId || frame.ChannelSpell == attempt.SpellId)
            {
                if (melee) LogMeleeDecision(frame, SkillReadiness.WaitingForConfirmation, pendingSpellId: attempt.SpellId);
                return;
            }
            var completedCast = attempt.EndTick is not { } end || unchecked((int)(frame.GameTick - end)) >= 0;
            var confirmed = attempt.SpellCooldown || completedCast && attempt.GlobalCooldown;
            var outcome = active.Confirmation.Evaluate(confirmed, _clock.GetUtcNow());
            var rangedPriority = !attempt.Opening && !attempt.Melee;
            var maximumPresses = rangedPriority ? MaximumRangedPriorityPresses : MaximumPresses;
            var retryLimitReached = rangedPriority && attempt.Presses >= maximumPresses;
            var key = frame.ReadyKey(attempt.SpellId);
            var originalKey = attempt.Baseline.ReadyKey(attempt.SpellId);
            var yieldRanged = rangedPriority && outcome == SkillConfirmation.Pending && !retryLimitReached &&
                !frame.Busy && key != originalKey;
            if (outcome == SkillConfirmation.Pending && attempt.Melee != melee && !frame.Busy)
                _attempts.ClearActive();
            else if (outcome == SkillConfirmation.Pending && !retryLimitReached && !yieldRanged)
            {
                if (melee) LogMeleeDecision(frame, SkillReadiness.WaitingForConfirmation, pendingSpellId: attempt.SpellId);
                if (attempt.Melee == melee && attempt.EndTick is null && !attempt.GlobalCooldown &&
                    allowedSpells?.Contains(attempt.SpellId) != false &&
                    attempt.Presses < maximumPresses && _clock.GetElapsedTime(attempt.LastPressed) >= PollInterval &&
                    key is not null && key == originalKey &&
                    (beforeInput is null || await beforeInput(token).ConfigureAwait(false)))
                {
                    active.Evidence = attempt with { LastPressed = _clock.GetTimestamp(), Presses = attempt.Presses + 1 };
                    var dispatched = await session.TryCastAsync(frame, attempt.SpellId, token).ConfigureAwait(false);
                    if (rangedPriority && dispatched is null)
                        active.Evidence = active.Evidence with { Presses = attempt.Presses };
                }
                return;
            }
            else
            {
                _attempts.ClearActive();
                var fields = new Dictionary<string, object?> { ["spellId"] = attempt.SpellId };
                if (attempt.Melee || rangedPriority)
                {
                    fields["targetId"] = frame.Target;
                    fields["pressCount"] = attempt.Presses;
                }
                if (confirmed)
                {
                    if (attempt.Opening && !_attack.ReleaseAllOpening) _openingComplete = true;
                    if (!attempt.Opening) ReleasedThisRound(attempt.Melee).Add(attempt.SpellId);
                    logger.Info("skill.cast.confirmed", fields);
                }
                else
                {
                    if (!yieldRanged) _retryAfter[attempt.SpellId] = _clock.GetTimestamp();
                    if (rangedPriority)
                        fields["reason"] = yieldRanged ? (key is null ? "unavailable" : "binding_changed") :
                            retryLimitReached ? "attempt_limit" : "confirmation_timeout";
                    logger.Warn("skill.cast.unconfirmed", fields);
                }
                if (!yieldRanged) return;
            }
        }
        if (frame.BusyReason is { } busy)
        {
            if (melee) LogMeleeDecision(frame, busy);
            return;
        }

        if (!melee && !_openingComplete)
        {
            for (; _nextOpening < _attack.Opening.Count; _nextOpening++)
            {
                var skill = _attack.Opening[_nextOpening];
                if (allowedSpells?.Contains(skill.SpellId) == false) return;
                if (frame.ReadyKey(skill.SpellId) is null)
                {
                    if (allowedSpells is not null) return;
                    continue;
                }
                if (await ChooseAsync(frame, [skill], opening: true, melee: false, beforeInput, allowedSpells, token).ConfigureAwait(false) is not null)
                    _nextOpening++;
                return;
            }
            _openingComplete = true;
        }

        // Roadhog's ordinary quickbar roots yield after a confirmed release for the rest of the round.
        var priority = melee ? _attack.Melee : _attack.Priority;
        var released = ReleasedThisRound(melee);
        if (!priority.Any(skill => !released.Contains(skill.SpellId) && IsReady(frame, skill)))
            released.Clear();
        if (melee && priority.Count > 0)
        {
            var first = priority[0];
            if (released.Contains(first.SpellId)) LogMeleeDecision(frame, SkillReadiness.AlreadyReleased);
            else if (frame.ReadyKey(first.SpellId) is null)
                LogMeleeDecision(frame, frame.MeleeUnavailableReason(first.SpellId));
            else if (!IsReady(frame, first)) LogMeleeDecision(frame, SkillReadiness.RetryDelay);
        }
        await ChooseAsync(frame, priority, opening: false, melee, beforeInput, allowedSpells, token).ConfigureAwait(false);
    }

    private Task<SkillCandidate<uint>?> ChooseAsync(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> skills,
        bool opening, bool melee, Func<CancellationToken, Task<bool>>? beforeInput, IReadOnlySet<uint>? allowedSpells,
        CancellationToken token) =>
        SkillScheduler.RunAsync(skills.Select((skill, order) => new SkillCandidate<uint>(skill.SpellId, order,
            allowedSpells?.Contains(skill.SpellId) != false && IsReady(frame, skill) &&
                (opening || !ReleasedThisRound(melee).Contains(skill.SpellId)),
            async cancellation =>
            {
                if (beforeInput is not null && !await beforeInput(cancellation).ConfigureAwait(false))
                {
                    if (melee && skill.SpellId == _attack.Melee[0].SpellId)
                        LogMeleeDecision(frame, SkillReadiness.TargetOrFacingRecheck);
                    return false;
                }
                var dispatched = await session.TryCastAsync(frame, skill.SpellId, cancellation).ConfigureAwait(false);
                if (dispatched is null) return false;
                var now = _clock.GetUtcNow();
                var timestamp = _clock.GetTimestamp();
                _attempts.Start(new(new(skill.SpellId, opening, melee, dispatched, timestamp),
                    new SkillConfirmationWindow(now, ConfirmationTimeout, _clock, timestamp), now, timestamp), false);
                return true;
            })).ToArray(), token);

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
            ["pendingSpellId"] = pendingSpellId, ["distance"] = frame.MeleeDistance
        });
    }

    private HashSet<uint> ReleasedThisRound(bool melee) => melee ? _meleeReleasedThisRound : _releasedThisRound;

    private bool IsReady(SkillCombatFrame frame, ConfiguredSkill skill) =>
        frame.ReadyKey(skill.SpellId) is not null &&
        (!_retryAfter.TryGetValue(skill.SpellId, out var since) || _clock.GetElapsedTime(since) >= RetryDelay);

    private static Attempt ObserveAttempt(SkillCombatFrame frame, Attempt attempt)
    {
        var baseline = attempt.Baseline;
        var id = attempt.SpellId;
        if (frame.Session != baseline.Session || frame.Target != baseline.Target) return attempt;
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
        int Presses = 1, uint? EndTick = null, bool SpellCooldown = false, bool GlobalCooldown = false);
}
