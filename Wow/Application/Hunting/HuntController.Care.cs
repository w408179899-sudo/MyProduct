using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan CareConfirmWait = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RecoveryProgressWait = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan FoodAuraWait = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RecoveryLimit = TimeSpan.FromSeconds(45);
    private SupplyCounts _supplies=new(0,0,0,0);
    private readonly Dictionary<CareAction, DateTimeOffset> _nextCareAction = [];
    private readonly bool _hasCombatCare = settings.Care.Rules.Any(rule => rule.IsConfigured &&
        rule.Timing != CareTiming.AfterCombat && rule.Action.Method != CareMethod.Food);
    private readonly bool _hasResourceCare = settings.Care.Rest.IsConfigured ||
        settings.Care.Rules.Any(rule => rule.IsConfigured && !rule.IsMendPet && !rule.UsesAura);
    private readonly bool _hasOrdinaryCare = settings.Care.Rest.IsConfigured ||
        settings.Care.Rules.Any(rule => rule.IsConfigured && !rule.IsMendPet);
    private CareAttempt? _careAttempt;
    private CareRecovery? _careRecovery;
    private DateTimeOffset _nextCareRest;
    private DateTimeOffset _nextMovementCare;
    private DateTimeOffset _nextCareRead;
    private bool _playerNeedsHealth;
    private Guid? _petNeedingHealth;
    private bool _healthChecked;

    internal bool IsRecovering => _careRecovery is not null;

    private bool RequiresHealthCheck => settings.Care.Rest is { IsConfigured: true } rest &&
        (rest.BelowHealth > 0 || rest.BelowPetHealth > 0);

    private async Task<bool> WaitBeforeHuntingAsync(HuntWorld frame, CancellationToken token, bool resourcesOnly = false)
    {
        _healthChecked = false;
        if (await TickCareAsync(frame, allowRecovery: true, token, resourcesOnly).ConfigureAwait(false)) return true;
        if (!RequiresHealthCheck) return false;
        if (_healthChecked && !_playerNeedsHealth && _petNeedingHealth is null) return false;

        progressMonitor?.Waiting();
        SetState(HuntState.Care, _playerNeedsHealth ? "等待角色回血" :
            _petNeedingHealth is not null ? "等待宝宝回血" : "等待维护血量");
        return true;
    }

    // Combat interruption or retry timer cannot clear a health requirement.
    private void ObserveHuntHealth(HuntCareSnapshot snapshot)
    {
        var rest = settings.Care.Rest;
        if (!RequiresHealthCheck) return;
        var player = snapshot.Player.Health;
        var pet = snapshot.LivePetHealth;
        var previousPlayer = _playerNeedsHealth;
        var previousPet = _petNeedingHealth;
        if (player is { Maximum: > 0 } hp)
            _playerNeedsHealth = hp.Below(previousPlayer ? rest.ResumeHealth : rest.BelowHealth);
        if (snapshot.Pet?.Id != previousPet || snapshot.Pet?.Health is { Current: 0 })
            _petNeedingHealth = null;
        if (pet is { Maximum: > 0 } petHp)
            _petNeedingHealth = petHp.Below(_petNeedingHealth.HasValue ? rest.ResumePetHealth : rest.BelowPetHealth)
                ? snapshot.Pet!.Id : null;
        _healthChecked = (rest.BelowHealth == 0 || player is { Maximum: > 0 }) &&
            (rest.BelowPetHealth == 0 || snapshot.Pet is null || snapshot.Pet.Health is { Maximum: > 0 });
        if (previousPlayer != _playerNeedsHealth || previousPet != _petNeedingHealth)
            logger.Info("hunt.care.health_requirement", new Dictionary<string, object?>
            {
                ["playerHealth"] = player?.Current, ["playerMax"] = player?.Maximum,
                ["petHealth"] = pet?.Current, ["petMax"] = pet?.Maximum,
                ["playerRequired"] = _playerNeedsHealth, ["petRequired"] = _petNeedingHealth,
                ["inCombat"] = snapshot.InCombat
            });
    }

    private async Task<bool> TickCareAsync(HuntWorld frame, bool allowRecovery, CancellationToken token, bool resourcesOnly = false)
    {
        if (!resourcesOnly && _careRecovery is null)
        {
            var statusSession = game as IStatusSkillSession;
            if (statusSession is not null && settings.Skills.Enabled && settings.Skills.Status.Count > 0)
                TrackStartup("status_skills");
            if (await _statusSkills.TickAsync(statusSession, token, frame.Session).ConfigureAwait(false)) return true;
        }
        if (!_hasOrdinaryCare || resourcesOnly && !_hasResourceCare || game is not IHuntCareSession care) return false;
        var checkAt = _clock.GetUtcNow();
        bool Due(CareRule candidate) => CareRuleDue(candidate, frame, checkAt, resourcesOnly);
        if (_careRecovery is null && _careAttempt is null && !settings.Care.Rest.IsConfigured &&
            !settings.Care.Rules.Any(Due)) return false;
        CareRule[]? DueRules() => resourcesOnly || settings.Care.Rules.Any(r => r.IsConfigured && !Due(r))
            ? settings.Care.Rules.Where(Due).ToArray() : null;
        TrackStartup("care");
        var restFeedback = _careRecovery is { Food: false } waiting
            ? settings.Care.Rest with
            {
                BelowMana = waiting.ResumeMana > 0 ? settings.Care.Rest.BelowMana : 0,
                BelowPetHealth = waiting.RestingPet is not null ? settings.Care.Rest.BelowPetHealth : 0
            }
            : null;
        var waitingRules = restFeedback is not null && allowRecovery && _careAttempt is null
            ? settings.Care.Rules.Where(rule => rule.Allows(false) && Due(rule)).ToArray() : null;
        var snapshot = waitingRules is { Length: > 0 }
            ? await ReadCareForHuntAsync(care, frame.Session, token, rules: waitingRules, readRest: restFeedback)
                .ConfigureAwait(false)
            : await ReadCareForHuntAsync(care, frame.Session, token, _careAttempt?.Rule, restFeedback,
                _careAttempt is null && restFeedback is null ? DueRules() : null, settings.Care.Rest)
                .ConfigureAwait(false);
        if (snapshot is null || snapshot.Session != frame.Session || snapshot.Life != HuntLife.Alive) return false;
        if (_careAttempt is null && restFeedback is null) ObserveHuntHealth(snapshot);
        var now = _clock.GetUtcNow();
        if (_careRecovery is { } recovery)
        {
            var target = recovery.Pet ? snapshot.Pet : snapshot.Player;
            var health = target?.Health;
            var mana = target?.Mana;
            var restingPet = recovery.RestingPet;
            var petHealth = restingPet is not null && snapshot.Pet?.Id == restingPet.Id ? snapshot.LivePetHealth : null;
            var improved = (restingPet is null || recovery.ResumeHealth > 0) && health?.Current > recovery.Health?.Current ||
                (restingPet is null || recovery.ResumeMana > 0) && mana?.Current > recovery.Mana?.Current ||
                petHealth?.Current > restingPet?.Health.Current;
            if (improved || restingPet is not null && petHealth is null)
                recovery = _careRecovery = recovery with
                {
                    Health = health, Mana = mana,
                    RestingPet = restingPet is not null && petHealth is { } observed ? restingPet with { Health = observed } : null,
                    LastProgress = improved ? now : recovery.LastProgress
                };
            var needsHealth = health?.Below(recovery.ResumeHealth) == true ||
                restingPet is not null && petHealth?.Below(restingPet.ResumeHealth) == true;
            var withinTimeout = now - recovery.LastProgress < RecoveryProgressWait && now - recovery.Started < RecoveryLimit;
            var stillRecovering = recovery.AuraId != 0
                ? target?.Auras?.Contains(recovery.AuraId) == false && now - recovery.Started < FoodAuraWait
                : needsHealth && !recovery.Food || withinTimeout && (needsHealth || mana?.Below(recovery.ResumeMana) == true);
            if (allowRecovery && !snapshot.InCombat && target?.Id == recovery.Recipient && stillRecovering)
            {
                if (improved) progressMonitor?.Confirmed();
                else progressMonitor?.Waiting();
                SetState(HuntState.Care, recovery.Food ? "吃喝中" : null);
                if (!recovery.Food)
                {
                    if (_careAttempt is { } pending)
                        ObserveCareAttempt(snapshot, pending, now);
                    else if (waitingRules?.FirstOrDefault(snapshot.CanActivate) is { } ready)
                        await DispatchCareAsync(care, snapshot, ready, now, token).ConfigureAwait(false);
                }
                return true;
            }

            _careRecovery = null;
            _nextCareRest = now + RecoveryProgressWait;
            // Passive recovery has no stand-up action to finish before defending.
            return allowRecovery || recovery.Food;
        }

        if (_careAttempt is { } attempt)
        {
            ObserveCareAttempt(snapshot, attempt, now);
            if (_careAttempt is null)
            {
                // The effect check has no action bindings. A new intent needs an ordinary snapshot.
                if (!settings.Care.Rest.IsConfigured && !settings.Care.Rules.Any(Due)) return false;
                snapshot = await ReadCareForHuntAsync(care, frame.Session, token, rules: DueRules(),
                    readRest: settings.Care.Rest).ConfigureAwait(false);
                if (snapshot is null || snapshot.Session != frame.Session || snapshot.Life != HuntLife.Alive) return false;
                ObserveHuntHealth(snapshot);
            }
        }

        if (resourcesOnly && _careAttempt is { Rule.UsesAura: false }) return true;

        if (_careAttempt is null && NextCareRule(frame, snapshot, now, allowRecovery, resourcesOnly) is { } rule)
            return await DispatchCareAsync(care, snapshot, rule, now, token).ConfigureAwait(false);

        var rest = settings.Care.Rest;
        if (_careAttempt is not null || !allowRecovery || !CanStartCareRest(snapshot, now)) return false;
        var player = snapshot.Player;
        var resting = snapshot.LivePetHealth is { } petVital && petVital.Below(rest.BelowPetHealth)
            ? new PetRest(snapshot.Pet!.Id, petVital, rest.ResumePetHealth) : null;
        _careRecovery = new(player.Id, false, player.Health, player.Mana,
            player.Health?.Below(rest.BelowHealth) == true ? rest.ResumeHealth : 0,
            player.Mana?.Below(rest.BelowMana) == true ? rest.ResumeMana : 0, 0, now, now, resting);
        SetState(HuntState.Care);
        return true;
    }

    private void ObserveCareAttempt(HuntCareSnapshot snapshot, CareAttempt attempt, DateTimeOffset now)
    {
        var target = snapshot.Recipient(attempt.Rule);
        if (target?.Id != attempt.Recipient)
            _careAttempt = null;
        else if (attempt.Rule.UsesAura ? target.Auras?.Contains(attempt.Rule.AuraId) == true :
            target.Resource(attempt.Rule.Subject)?.Current > attempt.Before)
        {
            _careAttempt = null;
            progressMonitor?.Confirmed();
            if (attempt.Rule.Action.Method==CareMethod.Potion)
                _supplies=_supplies with { PotionFeedback=_supplies.PotionFeedback+1 };
            if (attempt.Rule.Action.Method==CareMethod.Food)
                _supplies=_supplies with { FoodFeedback=_supplies.FoodFeedback+1 };
            logger.Info("hunt.care.confirmed", new Dictionary<string, object?>
                { ["subject"] = attempt.Rule.Subject.ToString(), ["actionId"] = attempt.Rule.Action.ActionId });
        }
        else if (now >= attempt.Deadline)
            _careAttempt = null;
    }

    private async Task<bool> DispatchCareAsync(IHuntCareSession care, HuntCareSnapshot snapshot, CareRule rule,
        DateTimeOffset now, CancellationToken token)
    {
        var recipient = snapshot.Recipient(rule)!;
        _nextCareAction[rule.Action] = now + TimeSpan.FromSeconds(rule.RepeatSeconds);
        if (!await care.TryCareActionAsync(snapshot, rule, token).ConfigureAwait(false)) return false;
        if (rule.Action.Method==CareMethod.Potion)
            _supplies=_supplies with { Potions=_supplies.Potions+1 };
        if (rule.Action.Method==CareMethod.Food)
            _supplies=_supplies with { Food=_supplies.Food+1 };
        _careAttempt = new(rule, recipient.Id, recipient.Resource(rule.Subject)?.Current, now + CareConfirmWait);
        logger.Info("hunt.care.requested", new Dictionary<string, object?>
            { ["subject"] = rule.Subject.ToString(), ["method"] = rule.Action.Method.ToString(), ["actionId"] = rule.Action.ActionId });
        if (rule.Action.Method == CareMethod.Food)
        {
            var mana = rule.Subject is CareSubject.PlayerMana or CareSubject.PetMana;
            var goal = Math.Max(rule.BelowPercent, mana ? settings.Care.Rest.ResumeMana : settings.Care.Rest.ResumeHealth);
            _careRecovery = new(recipient.Id, rule.TargetsPet, recipient.Health, recipient.Mana,
                mana ? 0 : goal, mana ? goal : 0, rule.UsesAura ? rule.AuraId : 0, now, now, Food: true);
            _careAttempt = _careAttempt with { Deadline = now + (rule.UsesAura ? FoodAuraWait : RecoveryProgressWait) };
            SetState(HuntState.Care, "吃喝中");
        }
        _lastProgress = now;
        return true;
    }

    private bool CanStartCareRest(HuntCareSnapshot snapshot, DateTimeOffset now) =>
        now >= _nextCareRest && settings.Care.Rest.IsConfigured && snapshot.ShouldRest(settings.Care.Rest);

    private bool CareRuleDue(CareRule rule, HuntWorld frame, DateTimeOffset now, bool resourcesOnly) =>
        rule.IsConfigured && !rule.IsMendPet && now >= _nextCareAction.GetValueOrDefault(rule.Action) &&
        (rule.Subject != CareSubject.PetHealth || settings.AllowsPetCare(frame.PlayerLevel)) &&
        (!resourcesOnly || !rule.UsesAura);

    private CareRule? NextCareRule(HuntWorld frame, HuntCareSnapshot snapshot, DateTimeOffset now, bool allowRecovery, bool resourcesOnly) =>
        settings.Care.Rules.FirstOrDefault(rule => CareRuleDue(rule, frame, now, resourcesOnly) &&
            (allowRecovery || snapshot.InCombat || rule.Timing == CareTiming.Always && rule.Action.Method != CareMethod.Food) &&
            snapshot.CanActivate(rule));

    private async Task<bool> ShouldPauseMovementForCareAsync(HuntWorld frame, CancellationToken token,
        bool resourcesOnly = false, bool onlyMendPet = false)
    {
        var now = _clock.GetUtcNow();
        if (now < _nextMovementCare || game is not IHuntCareSession care) return false;
        var canCheckOrdinary = !onlyMendPet && (_careAttempt is null || resourcesOnly && now >= _careAttempt.Deadline) &&
            (resourcesOnly && settings.Care.Rest.IsConfigured && now >= _nextCareRest ||
             settings.Care.Rules.Any(rule => CareRuleDue(rule, frame, now, resourcesOnly) && (resourcesOnly || rule.Allows(true))));
        var canCheckMendPet = _mendPetRules.Length != 0 && settings.AllowsPetCare(frame.PlayerLevel) &&
             (_mendPetAttempt is not null || now >= _nextMendPet);
        if (!canCheckOrdinary && !canCheckMendPet) return false;
        _nextMovementCare = now + MovingScanInterval;
        var rules = settings.Care.Rules.Where(rule => rule.IsMendPet
            ? canCheckMendPet && rule.IsConfigured
            : canCheckOrdinary && CareRuleDue(rule, frame, now, resourcesOnly) &&
                (resourcesOnly || rule.Allows(true))).ToArray();
        var snapshot = await ReadCareForHuntAsync(care, frame.Session, token, rules: rules,
            readRest: canCheckOrdinary && resourcesOnly ? settings.Care.Rest : null).ConfigureAwait(false);
        if (snapshot is not { Life: HuntLife.Alive } || snapshot.Session != frame.Session) return false;
        if (canCheckMendPet && ShouldPauseForMendPet(snapshot, now)) return true;
        return canCheckOrdinary && (NextCareRule(frame, snapshot, now, allowRecovery: resourcesOnly, resourcesOnly) is not null ||
            resourcesOnly && CanStartCareRest(snapshot, now));
    }

    private async Task<HuntCareSnapshot?> ReadCareForHuntAsync(IHuntCareSession care, SkillGameSession session,
        CancellationToken token, CareRule? rule = null, CareRestSettings? rest = null,
        CareRule[]? rules = null, CareRestSettings? readRest = null)
    {
        if (_clock.GetUtcNow() < _nextCareRead) return null;
        try
        {
            if (rule is null && rest is null && rules is not null)
                return await care.ReadCareForRulesAsync(session, rules, readRest, token).ConfigureAwait(false);
            return rule is null && rest is null
                ? await care.ReadCareAsync(token).ConfigureAwait(false)
                : await care.ReadCareFeedbackAsync(session, rule, rest, token).ConfigureAwait(false);
        }
        catch (HuntSnapshotTimeoutException error)
        {
            _nextCareRead = _clock.GetUtcNow().AddSeconds(5);
            logger.Warn("hunt.care.snapshot_timeout", new Dictionary<string, object?>
                { ["channel"] = error.Channel });
            return null;
        }
    }

    private void ResetCare(string reason,bool keepCooldowns=false)
    {
        _playerNeedsHealth = false;
        _petNeedingHealth = null;
        _healthChecked = false;
        if (!keepCooldowns) _nextCareAction.Clear();
        _careAttempt = null;
        _careRecovery = null;
        if (_mendPetAttempt is { } heal)
            logger.Info("hunt.care.mend_pet_cancelled", new Dictionary<string, object?>
            {
                ["actionId"] = heal.Rule.Action.ActionId, ["petId"] = heal.Pet, ["pressCount"] = heal.Presses,
                ["reason"] = reason, ["channelStarted"] = heal.Started
            });
        _mendPetAttempt = null;
        _mendPetQueuedAt = _nextMendPet = _nextMendPetInput = default;
        _mendPetWaitLog = default;
        _nextCareRest = _nextMovementCare = default;
        _nextCareRead = default;
    }

    private sealed record CareAttempt(CareRule Rule, Guid Recipient, long? Before, DateTimeOffset Deadline);
    private sealed record PetRest(Guid Id, CareResource Health, int ResumeHealth);
    private sealed record CareRecovery(Guid Recipient, bool Pet, CareResource? Health, CareResource? Mana,
        int ResumeHealth, int ResumeMana, uint AuraId, DateTimeOffset Started, DateTimeOffset LastProgress, PetRest? RestingPet = null,
        bool Food = false);
}
