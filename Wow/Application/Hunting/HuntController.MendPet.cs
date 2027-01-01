using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan MendPetStartWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MendPetQueueLimit = TimeSpan.FromSeconds(8);
    private const int MendPetMaximumPresses = 2;
    private readonly CareRule[] _mendPetRules = settings.Care.Rules.Where(rule => rule.IsConfigured && rule.IsMendPet).ToArray();
    private MendPetAttempt? _mendPetAttempt;
    private DateTimeOffset _nextMendPet;
    private DateTimeOffset _mendPetQueuedAt;
    private DateTimeOffset _nextMendPetInput;
    private (Guid Pet, string Reason, DateTimeOffset At) _mendPetWaitLog;

    private async Task<bool> TickMendPetAsync(HuntWorld frame, CancellationToken token)
    {
        if (!settings.AllowsPetCare(frame.PlayerLevel))
        {
            _mendPetQueuedAt = default;
            _mendPetAttempt = null;
            return false;
        }
        if (_mendPetRules.Length == 0 || game is not IHuntCareSession care ||
            _mendPetAttempt is null && _clock.GetUtcNow() < _nextMendPet) return false;
        var snapshot = await ReadCareForHuntAsync(care, frame.Session, token, _mendPetAttempt?.Rule, rules: _mendPetRules).ConfigureAwait(false);
        if (snapshot is null || snapshot.Session != frame.Session || snapshot.Life != HuntLife.Alive) return false;
        var now = _clock.GetUtcNow();
        var attempt = _mendPetAttempt;
        if (attempt is not null)
        {
            if (snapshot.Pet?.Id != attempt.Pet || snapshot.LivePetHealth is null)
            {
                LogMendPet("mend_pet_cancelled", snapshot, attempt.Rule, "pet_changed_or_missing", attempt);
                _mendPetAttempt = null;
                _mendPetQueuedAt = default;
                return false;
            }

            var afterPress = unchecked((int)(snapshot.GameTick - attempt.BeforeTick)) > 0;
            var matchingStart = afterPress && (snapshot.ChannelTiming is not { } observedTiming ||
                unchecked((int)(observedTiming.Started - attempt.BeforeTick)) >= 0);
            if (snapshot.ChannelSpell == attempt.Rule.Action.ActionId && (matchingStart || attempt.Started))
            {
                _mendPetAttempt = attempt with { Started = true, Timing = attempt.Timing ?? snapshot.ChannelTiming };
                if (!attempt.Started)
                {
                    _nextMendPet = now.AddSeconds(attempt.Rule.RepeatSeconds);
                    LogMendPet("channel_started", snapshot, attempt.Rule, attempt: _mendPetAttempt);
                }
                _mendPetAttempt = ObserveMendPetHealing(snapshot, _mendPetAttempt);
                return HoldForMendPet(now);
            }

            if (attempt.Started)
            {
                attempt = ObserveMendPetHealing(snapshot, attempt);
                var outcome = attempt.Timing is not { } timing ? "channel_ended" :
                    unchecked((int)(snapshot.GameTick - timing.Ends)) >= 0 ? "channel_completed" : "channel_interrupted";
                LogMendPet(outcome, snapshot, attempt.Rule, outcome switch
                {
                    "channel_completed" => "elapsed", "channel_interrupted" => "ended_early", _ => "end_time_unobserved"
                }, attempt);
                _mendPetAttempt = attempt = null;
                _mendPetQueuedAt = default;
            }
            else if (now < attempt.ConfirmBy)
                return HoldForMendPet(now);
            else if (!afterPress || attempt.Presses >= MendPetMaximumPresses)
            {
                LogMendPet("mend_pet_unconfirmed", snapshot, attempt.Rule,
                    afterPress ? "no_channel_after_retry" : "no_post_input_game_tick", attempt);
                DeferMendPet(now);
                return false;
            }

            snapshot = await ReadCareForHuntAsync(care, frame.Session, token, rules: _mendPetRules).ConfigureAwait(false);
            if (snapshot is null || snapshot.Session != frame.Session || snapshot.Life != HuntLife.Alive ||
                attempt is not null && snapshot.Pet?.Id != attempt.Pet) return false;
        }

        var rule = NextMendPet(snapshot, now);
        if (rule is null)
        {
            if (attempt is not null) LogMendPet("mend_pet_cancelled", snapshot, attempt.Rule, "care_condition_changed", attempt);
            _mendPetAttempt = null;
            _mendPetQueuedAt = default;
            return false;
        }

        var readiness = MendPetReadiness(snapshot, rule);
        if (readiness != SkillReadiness.Ready && !WaitForMendPetReadiness(readiness))
        {
            LogMendPetWait(snapshot, rule, readiness.ToString(), now);
            _mendPetAttempt = null;
            _mendPetQueuedAt = default;
            return false;
        }
        if (_mendPetQueuedAt == default) _mendPetQueuedAt = now;
        if (readiness != SkillReadiness.Ready || now < _nextMendPetInput)
        {
            var reason = readiness != SkillReadiness.Ready ? readiness.ToString() : "input_recheck";
            return WaitForMendPet(snapshot, rule, reason, now);
        }
        if (!await care.TryCareActionAsync(snapshot, rule, token).ConfigureAwait(false))
        {
            now = _clock.GetUtcNow();
            _nextMendPetInput = now.AddMilliseconds(250);
            return WaitForMendPet(snapshot, rule, "input_recheck", now);
        }

        now = _clock.GetUtcNow();
        _mendPetQueuedAt = default;
        _mendPetWaitLog = default;
        _mendPetAttempt = new(rule, snapshot.Pet!.Id, snapshot.LivePetHealth!.Value.Current,
            (attempt?.Presses ?? 0) + 1, snapshot.GameTick, now + MendPetStartWait);
        LogMendPet("requested", snapshot, rule, attempt is null ? "initial" : "retry_no_channel", _mendPetAttempt);
        return HoldForMendPet(now);
    }

    private CareRule? NextMendPet(HuntCareSnapshot snapshot, DateTimeOffset now) => now < _nextMendPet ? null :
        _mendPetRules.FirstOrDefault(rule => rule.Allows(snapshot.InCombat) && snapshot.Needs(rule));

    private static SkillReadiness MendPetReadiness(HuntCareSnapshot snapshot, CareRule rule) => snapshot.ChannelSpell != 0
        ? SkillReadiness.Channeling : snapshot.Casting ? SkillReadiness.Casting : snapshot.ReadyKey(rule) is not null
            ? SkillReadiness.Ready : snapshot.MendPetReadiness.GetValueOrDefault(rule.Action, SkillReadiness.NotReady);

    private static bool WaitForMendPetReadiness(SkillReadiness readiness) => readiness is SkillReadiness.Casting or
        SkillReadiness.Channeling or SkillReadiness.GlobalCooldown or SkillReadiness.Cooldown;

    private bool ShouldPauseForMendPet(HuntCareSnapshot snapshot, DateTimeOffset now)
    {
        if (_mendPetAttempt is not null) return true;
        if (NextMendPet(snapshot, now) is not { } rule) return false;
        var readiness = MendPetReadiness(snapshot, rule);
        if (readiness != SkillReadiness.Ready && !WaitForMendPetReadiness(readiness)) return false;
        LogMendPet("mend_pet_pause_movement", snapshot, rule, readiness.ToString());
        return true;
    }

    private bool HoldForMendPet(DateTimeOffset now)
    {
        SetState(HuntState.Care, "治疗宠物");
        _lastProgress = now;
        if (_engaged != Guid.Empty) _engagementProgressAt = now;
        return true;
    }

    private bool WaitForMendPet(HuntCareSnapshot snapshot, CareRule rule, string reason, DateTimeOffset now)
    {
        if (now - _mendPetQueuedAt >= MendPetQueueLimit)
        {
            LogMendPet("mend_pet_deferred", snapshot, rule, reason, _mendPetAttempt);
            DeferMendPet(now);
            return false;
        }
        LogMendPetWait(snapshot, rule, reason, now);
        return HoldForMendPet(now);
    }

    private void DeferMendPet(DateTimeOffset now)
    {
        _mendPetAttempt = null;
        _mendPetQueuedAt = default;
        _nextMendPet = now + MendPetStartWait;
    }

    private MendPetAttempt ObserveMendPetHealing(HuntCareSnapshot snapshot, MendPetAttempt attempt)
    {
        if (attempt.HealingObserved || snapshot.LivePetHealth is not { } health || health.Current <= attempt.BeforeHealth)
            return attempt;
        progressMonitor?.Confirmed();
        LogMendPet("confirmed", snapshot, attempt.Rule, "pet_health_increased", attempt);
        return attempt with { HealingObserved = true };
    }

    private void LogMendPetWait(HuntCareSnapshot snapshot, CareRule rule, string reason, DateTimeOffset now)
    {
        var pet = snapshot.Pet!.Id;
        if (_mendPetWaitLog.Pet == pet && _mendPetWaitLog.Reason == reason && now - _mendPetWaitLog.At < TimeSpan.FromSeconds(5)) return;
        _mendPetWaitLog = (pet, reason, now);
        LogMendPet("mend_pet_wait", snapshot, rule, reason, _mendPetAttempt);
    }

    private void LogMendPet(string name, HuntCareSnapshot snapshot, CareRule rule, string? reason = null, MendPetAttempt? attempt = null)
    {
        var timing = attempt?.Timing ?? snapshot.ChannelTiming;
        logger.Info($"hunt.care.{name}", new Dictionary<string, object?>
        {
            ["subject"] = rule.Subject.ToString(), ["method"] = rule.Action.Method.ToString(), ["actionId"] = rule.Action.ActionId,
            ["petId"] = attempt?.Pet ?? snapshot.Pet?.Id, ["reason"] = reason, ["pressCount"] = attempt?.Presses,
            ["petHealthBefore"] = attempt?.BeforeHealth, ["petHealth"] = snapshot.Pet?.Health?.Current,
            ["petMaxHealth"] = snapshot.Pet?.Health?.Maximum, ["belowPercent"] = rule.BelowPercent,
            ["repeatSeconds"] = rule.RepeatSeconds, ["nextAllowedAt"] = _nextMendPet == default ? null : _nextMendPet,
            ["inputGameTick"] = attempt?.BeforeTick, ["gameTick"] = snapshot.GameTick, ["inCombat"] = snapshot.InCombat,
            ["key"] = snapshot.ReadyKeys.GetValueOrDefault(rule.Action), ["castingSpellId"] = snapshot.CastingSpell,
            ["channelSpellId"] = snapshot.ChannelSpell, ["channelStartTick"] = timing?.Started, ["channelEndTick"] = timing?.Ends
        });
    }

    private sealed record MendPetAttempt(CareRule Rule, Guid Pet, long BeforeHealth, int Presses, uint BeforeTick,
        DateTimeOffset ConfirmBy, bool Started = false, CareChannelTiming? Timing = null, bool HealingObserved = false);
}
