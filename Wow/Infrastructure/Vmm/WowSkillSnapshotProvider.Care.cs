using System.Collections.Immutable;
using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<HuntCareSnapshot> Care = new("hunt.care",
        (source, session, _, token) => ((IWowHuntCareObservationSource)source).ObserveCare(session, token), MergeCare);
    private static readonly Channel<HuntCareSnapshot> CareVitals = new("hunt.care_vitals", null);

    private SkillObservation<HuntCareSnapshot>? CompleteCareActions(SkillObservation<HuntCareSnapshot> care,
        IWowCareActionSource source, SkillGameSession scope, CancellationToken token)
    {
        var vitals = Publish(CareVitals, Guid.Empty, care.Value);
        var current = vitals.Value;
        if (current.Life != HuntLife.Alive || current.Casting) return care;
        var required = (care.RequestedCareRules ?? source.CareRules).Where(rule => rule.Allows(current.InCombat) && current.Needs(rule))
            .Select(rule => rule.Action).Distinct().ToArray();
        if (required.Length == 0) return care;
        CareActionReadings? actions = null;
        string? issue = null;
        try { actions = source.ReadCareActions(current.GameTick, required, false, token); }
        catch (Exception ex) when (WowSkillMemory.IsReadIssue(ex)) { issue = ex.Message; }
        token.ThrowIfCancellationRequested();
        if (ObserveSession(Care.Name, "verify_actions", token) != scope ||
            vitals.Stamp.Generation != _publicationGeneration) return null;
        if (actions is null) return care with { Complete = false, Issue = issue };
        var facts = Publish(CareFacts, Guid.Empty, actions);
        var ready = EvaluateCare(current, facts, PublishCooldownCategories(facts.Value.Cooldowns));
        return care with { Value = ready, Complete = care.Complete && ready.ObservedActionCount == required.Length,
            RequiredCareActionCount = required.Length, CareActions = actions };
    }

    // A scoped read cannot populate the ordinary care cache with unrequested fields.
    private static readonly Channel<HuntCareSnapshot> ScopedCare = new("hunt.care_scoped", null);

    internal async Task<HuntCareSnapshot?> ReadCareForRulesAsync(SkillGameSession session, CareRule[] rules,
        CareRestSettings? rest, CancellationToken token)
    {
        var source = (IWowHuntCareObservationSource)reader;
        var result = await ReadPublishedAsync(ScopedCare, token, expectedSession: session, forHunt: true,
            requireFresh: true, action: new(Assemble: (_, sample) => sample,
                Observe: (_, scope, ct) => source.ObserveCareForRules(scope, rules, rest, ct)
                    with { RequestedCareRules = rules })).ConfigureAwait(false);
        return result?.Value;
    }

    private static readonly Channel<HuntCareSnapshot> CareFeedback = new("hunt.care_feedback", null);

    internal async Task<HuntCareSnapshot?> ReadCareFeedbackAsync(SkillGameSession session, CareRule? rule,
        CareRestSettings? rest, CancellationToken token)
    {
        var source = (IWowHuntCareObservationSource)reader;
        var result = await ReadPublishedAsync(CareFeedback, token, expectedSession: session, forHunt: true,
            action: new(Assemble: (round, sample) => AssembleCareFeedback(round, sample, rule, rest),
                Observe: (_, scope, ct) => source.ObserveCareFeedback(scope, rule, rest, ct), WindowMs: 200))
            .ConfigureAwait(false);
        return result?.Value;
    }

    private sealed class CareRound
    {
        internal (Guid Player, Guid? Pet, bool Combat, uint Cast, uint Channel) Context;
        internal UnitFields Player, Pet;
    }

    private struct UnitFields
    {
        private Field<CareResource> _health, _mana;
        private Field<ImmutableHashSet<uint>> _auras;

        internal CareUnit Update(CareUnit current, long version)
        {
            if (current.Health is { } health) _health = new(version, health);
            if (current.Mana is { } mana) _mana = new(version, mana);
            if (current.Auras is { } auras) _auras = new(version, auras);
            return current with
            {
                Health = _health.Present ? _health.Value : null,
                Mana = _mana.Present ? _mana.Value : null,
                Auras = _auras.Present ? _auras.Value : null
            };
        }
    }

    private static SkillObservation<HuntCareSnapshot>? AssembleCareFeedback(SnapshotRound round,
        SkillObservation<HuntCareSnapshot> sample, CareRule? rule, CareRestSettings? rest)
    {
        var frame = sample.Value;
        if (frame.Life != HuntLife.Alive) return new(frame, true);
        var state = round.State<CareRound>();
        var context = (frame.Player.Id, frame.Pet?.Id, frame.InCombat, frame.CastingSpell, frame.ChannelSpell);
        if (state.Context != context)
        {
            state.Context = context;
            state.Player = state.Pet = default;
        }
        frame = frame with
        {
            Player = state.Player.Update(frame.Player, round.Attempt),
            Pet = frame.Pet is { } pet ? state.Pet.Update(pet, round.Attempt) : null
        };
        // A missing pet is itself actionable. Never resurrect it from an earlier sample.
        var required = 0;
        List<string>? missing = null;
        void Need(bool available, string field)
        {
            required++;
            if (!available) (missing ??= []).Add(field);
        }
        Need(frame.Player.Health.HasValue, "player_health");
        if (rest is { BelowMana: > 0 } || rule?.Subject == CareSubject.PlayerMana)
            Need(frame.Player.Mana.HasValue, "player_mana");
        if (rule?.Subject == CareSubject.PlayerAura) Need(frame.Player.Auras is not null, "player_auras");
        if (frame.Pet is { } target && (rest is { BelowPetHealth: > 0 } || rule?.TargetsPet == true))
        {
            Need(target.Health.HasValue, "pet_health");
            if (rule?.Subject == CareSubject.PetMana) Need(target.Mana.HasValue, "pet_mana");
            if (rule?.Subject == CareSubject.PetAura) Need(target.Auras is not null, "pet_auras");
        }
        round.Report(required, required - (missing?.Count ?? 0), missing is null ? "" : string.Join(",", missing));
        return missing is null ? new(frame, true) : null;
    }

    internal Task<HuntCareSnapshot> ReadCareAsync(CancellationToken token, bool forHunt = false) =>
        forHunt ? ReadForHuntAsync(Care, token) : ReadAsync(Care, token);

    internal static bool HasCareVitals(HuntCareSnapshot snapshot) =>
        HasData(snapshot.Player) && (snapshot.Pet is null || HasData(snapshot.Pet));

    private static bool HasData(CareUnit unit) => unit is { Health: not null, Mana: not null, Auras: not null };

    internal Task<bool> TryCarePostureAsync(HuntCareSnapshot expected, CareRestSettings rest, bool sit, CancellationToken token) =>
        TryCareInputAsync(expected, rest.ToggleKey, default, (now, fields) => !now.Casting &&
            (!sit || !now.InCombat &&
                (fields.Player.Health && now.Player.Health?.Below(rest.BelowHealth) == true ||
                 fields.Player.Mana && now.Player.Mana?.Below(rest.BelowMana) == true ||
                 fields.Pet.Health && now.Pet?.Id == expected.Pet?.Id && now.LivePetHealth?.Below(rest.BelowPetHealth) == true)),
            token);

    internal Task<bool> TryCareActionAsync(HuntCareSnapshot expected, CareRule rule, CancellationToken token)
    {
        var key = expected.ReadyKey(rule);
        return key is null ? Task.FromResult(false) : TryCareInputAsync(expected, key, new(CareAction: rule.Action, MendPet: rule.IsMendPet),
            (now, fields) => fields.CareKey && (!rule.IsMendPet || rule.Timing == CareTiming.Always || fields.CareActivity) &&
                IsCareRecipientVerified(expected, rule, now, fields) && now.ReadyKey(rule) == key,
            token, checkPetLevel: rule.Subject == CareSubject.PetHealth);
    }

    private static bool IsCareRecipientVerified(HuntCareSnapshot expected, CareRule rule, HuntCareSnapshot now, InputFields fields)
    {
        var recipient = rule.TargetsPet ? fields.Pet : fields.Player;
        var resourceVerified = rule.UsesAura ? recipient.Auras :
            rule.Subject is CareSubject.PlayerMana or CareSubject.PetMana ? recipient.Mana : recipient.Health;
        return recipient.Health && resourceVerified && now.Recipient(rule)?.Id == expected.Recipient(rule)?.Id;
    }

    internal Task<bool> TryToggleCareBagAsync(HuntCareSnapshot expected, CareRule rule, BagItem item, bool open,
        string key, Func<string, CancellationToken, Task> press, CancellationToken token) =>
        TryToggleInventoryWindowAsync(BagUi, expected.Session, character: false, open, key,
            current => VerifyCareBagItem(expected, rule, item, current), press, token);

    internal async Task<bool> TryClickCareBagItemAsync(HuntCareSnapshot expected, CareRule rule, BagItem item,
        Rectangle bounds, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var generation = _publicationGeneration;
            if (!VerifyCareBagItem(expected, rule, item, token) ||
                Capture(BagUi, token, requireComplete: true) is not { Blocked: false } ui ||
                _publicationGeneration != generation || ui.Session != expected.Session || !ui.IsHovering(item, bounds))
                return false;
            token.ThrowIfCancellationRequested();
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    private bool VerifyPetCareLevel(HuntCareSnapshot expected, CancellationToken token)
    {
        if (petLevelLimit == 0) return true;
        var world = CaptureInputPublication(World, token, default, out var verified)?.Value;
        return world is { Life: HuntLife.Alive } && world.Session == expected.Session &&
            verified.PlayerLevel && world.PlayerLevel > petLevelLimit;
    }

    private bool VerifyCareBagItem(HuntCareSnapshot expected, CareRule rule, BagItem item, CancellationToken token)
    {
        if (item.EntryId != rule.Action.ActionId || item.Quantity == 0 || item.Name is not { Length: > 0 }) return false;
        var generation = _publicationGeneration;
        if (rule.Subject == CareSubject.PetHealth && !VerifyPetCareLevel(expected, token)) return false;
        var care = CaptureInputPublication(Care, token, new(CareAction: rule.Action), out var fields)?.Value;
        return care is not null && care.Session == expected.Session && fields.CareBagItem && care.CanUseBagItem(rule) &&
            IsCareRecipientVerified(expected, rule, care, fields) &&
            VerifyBagItem(expected.Session, item, token) &&
            generation == _publicationGeneration;
    }

    private async Task<bool> TryCareInputAsync(HuntCareSnapshot expected, string key, InputSubject subject,
        Func<HuntCareSnapshot, InputFields, bool> canDispatch, CancellationToken token, bool checkPetLevel = false)
    {
        if (keyboard is null || !KmBoxNetKeyboardInput.SupportsKey(key)) return false;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (checkPetLevel && !VerifyPetCareLevel(expected, token)) return false;
            var observed = CaptureInputPublication(Care, token, subject, out var fields)?.Value;
            if (observed is null || observed.Session != expected.Session || observed.Life != HuntLife.Alive ||
                !canDispatch(observed, fields))
            {
                if (subject is { MendPet: true, CareAction: { } heal })
                    logger.Info("hunt.care.mend_pet_input_blocked", new Dictionary<string, object?>
                    {
                        ["actionId"] = heal.ActionId, ["petId"] = expected.Pet?.Id, ["observedPetId"] = observed?.Pet?.Id,
                        ["key"] = key, ["observedKey"] = observed?.ReadyKeys.GetValueOrDefault(heal),
                        ["reason"] = observed switch
                        {
                            null => "capture_incomplete",
                            _ when observed.Session != expected.Session => "session_changed",
                            { Life: not HuntLife.Alive } => "player_not_alive",
                            _ when observed.Pet?.Id != expected.Pet?.Id => "pet_changed",
                            _ when !fields.Pet.Health || !fields.CareKey => "required_fields_unverified",
                            { ChannelSpell: not 0 } => "channeling",
                            { Casting: true } => "casting",
                            _ when observed.ReadyKeys.GetValueOrDefault(heal) is null =>
                                observed.MendPetReadiness.GetValueOrDefault(heal, SkillReadiness.NotReady).ToString(),
                            _ when observed.ReadyKeys.GetValueOrDefault(heal) != key => "binding_changed",
                            _ => "care_condition_changed"
                        },
                        ["petHealth"] = observed?.Pet?.Health?.Current, ["gameTick"] = observed?.GameTick,
                        ["combatConditionVerified"] = fields.CareActivity
                    });
                return false;
            }
            token.ThrowIfCancellationRequested();
            var result = await keyboard.PressKeyAsync(key, InputTiming.Care(), token).ConfigureAwait(false);
            if (!result.Success) logger.Warn("hunt.care.input_unacknowledged", new Dictionary<string, object?>
                { ["actionId"] = subject.CareAction?.ActionId, ["petId"] = observed.Pet?.Id, ["key"] = key });
            return true;
        }
        finally { _gate.Release(); }
    }

    private static HuntCareSnapshot MergeCare(SkillObservation<HuntCareSnapshot> observation, HuntCareSnapshot prior)
    {
        var now = observation.Value;
        if (now.Life != HuntLife.Alive || prior.Life != HuntLife.Alive) return now;
        return now with
        {
            Player = MergeUnit(now.Player, prior.Player),
            Pet = now.Pet is { } pet ? MergeUnit(pet, prior.Pet) : null,
            ReadyKeys = prior.ReadyKeys.SetItems(now.ReadyKeys),
            ReadyBagItems = prior.ReadyBagItems.SetItems(now.ReadyBagItems),
            MendPetReadiness = prior.MendPetReadiness.SetItems(now.MendPetReadiness)
        };

        static CareUnit MergeUnit(CareUnit now, CareUnit? prior) => prior?.Id == now.Id
            ? now with { Health = now.Health ?? prior.Health, Mana = now.Mana ?? prior.Mana, Auras = now.Auras ?? prior.Auras }
            : now;
    }
}
