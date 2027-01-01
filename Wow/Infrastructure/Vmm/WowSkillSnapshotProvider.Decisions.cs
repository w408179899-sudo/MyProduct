using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record TargetReadings(Guid Id, bool Attackable, bool Claimed, bool Contest, Guid EnemyTarget,
    IReadOnlyList<HuntPetCombat> Pets)
{
    internal float? TargetAspect { get; init; }
    internal static TargetReadings Empty(bool contest) => new(Guid.Empty, false, false, contest, Guid.Empty, []);
}

internal sealed record CombatSpellReadings(uint SpellId, bool Melee, ImmutableArray<SkillBarEntry>? Slots,
    WowSpellRange? Range, bool RangeVerified, bool Opening = false, bool AlsoRanged = false, bool? HotkeyInRange = null, bool CheckShot = false,
    bool CheckOpeningRange = false)
{
    internal bool RequiresRear { get; init; }
    internal bool ChaseUtility { get; init; }
    internal bool Ranged => !Melee || AlsoRanged;

    internal HunterRange? ShotRange(float distance)
    {
        if (CheckOpeningRange) return null;
        if (!RangeVerified || HotkeyInRange is null || Range is null)
            return CheckShot ? HunterRange.Pending : null;
        if (HotkeyInRange.Value) return HunterRange.InRange;
        return distance <= HuntWorld.SkillReach ? HunterRange.TooClose : HunterRange.TooFar;
    }
}

internal sealed record MeleeStartReadings(uint Mode, ImmutableArray<SkillBarEntry> Slots);

internal sealed record CombatActionReadings(uint Tick, ImmutableArray<SkillCooldown> Cooldowns, float Distance, float Reach,
    bool Hunter, bool LimitReach, int Page, bool Special, int? BoundPage, byte[] Requirements, byte[] Resources,
    ImmutableArray<CombatSpellReadings> Spells, ushort? Difficulty = null, HawkSummonReadings? HawkSummons = null,
    int AttackLimit = HuntWorld.SkillReach, MeleeStartReadings? Attack = null);

internal sealed record SkillNamesSnapshot(ImmutableDictionary<uint, string> Names);

internal sealed record CareBindingReadings(byte Requirements, byte? Resources, string? Key, bool Verified);

internal sealed record CareActionReadings(uint Tick, ImmutableArray<SkillCooldown> Cooldowns, bool Special,
    IReadOnlyList<CareAction> Actions, ImmutableDictionary<CareAction, ImmutableArray<CareBindingReadings>> Bindings);

internal sealed record StatusBindingReadings(string Key, byte Requirements, byte? Resources);

internal sealed record StatusActionReadings(uint Tick, ImmutableArray<SkillCooldown> Cooldowns, bool InCombat, IReadOnlyList<StatusSkill> Skills,
    ImmutableDictionary<uint, string> Names, ImmutableDictionary<uint, StatusBindingReadings> Bindings)
{
    internal ImmutableArray<StatusBindingReadException> BindingIssues { get; init; } = [];
    internal Exception? NamesIssue { get; init; }
    internal ImmutableHashSet<uint> UnverifiedBindings { get; init; } = [];
}

internal sealed partial class WowSkillSnapshotProvider
{
    private sealed record DefenseTarget(Guid Id);
    private sealed record CooldownCategories(ImmutableDictionary<uint, uint> BySpell);
    private sealed record CareActivity(bool InCombat, Guid SelectedLivingTarget);
    private sealed record HawkActivity(ImmutableDictionary<Guid, uint> FirstObserved, int ActiveCount);
    // Effect 1293248 summons a hawk for 18 seconds. Its scene object can outlast the effect.
    private const int HawkDurationMs = 18_000;

    private static readonly Channel<TargetReadings> TargetFacts = new("hunt.target_facts", null);
    private static readonly Channel<DefenseTarget> Defense = new("hunt.defense", null);
    private static readonly Channel<CooldownCategories> Categories = new("skill.cooldown_categories", null);
    private static readonly Channel<CombatActionReadings> CombatFacts = new("combat.action_facts", null);
    private static readonly Channel<HawkActivity> HawkActivityFacts = new("combat.hawk_activity", null);
    private static readonly Channel<CareActionReadings> CareFacts = new("hunt.care_action_facts", null);
    private static readonly Channel<CareActivity> CareActivityFacts = new("hunt.care_activity", null);
    private static readonly Channel<StatusActionReadings> StatusFacts = new("skill.status_action_facts", null);
    private static readonly Channel<SkillNamesSnapshot> SkillNames = new("skill.names", null);
    private static readonly Channel<HuntRevivalSurvey> RevivalSurvey = new("hunt.revival_survey", null);

    internal Task<HuntRevivalSurvey?> ReadRevivalSurveyAsync(SkillGameSession session, CancellationToken token) =>
        ReadHuntSampleAsync(Nearby, ct =>
        {
            var current = CaptureRevivalSurvey(ct);
            return _session == session ? current : null;
        }, token);

    private HuntRevivalSurvey? CaptureRevivalSurvey(CancellationToken token)
    {
        var before = GetPublication(RevivalSurvey);
        CapturePublication(Nearby, token);
        var current = GetPublication(RevivalSurvey);
        return current != before ? current?.Value : null;
    }

    private SkillObservation<T> ProjectReadings<T>(SkillObservation<T> observation, SkillGameSession session) where T : class
    {
        var observedNames = observation.SkillNames ?? observation.StatusActions?.Names;
        if (observedNames is { Count: > 0 })
        {
            var names = GetPublication(SkillNames)?.Value.Names ?? ImmutableDictionary<uint, string>.Empty;
            var merged = names.SetItems(observedNames);
            if (!ReferenceEquals(names, merged))
                reader.AcceptSkillNames(Publish(SkillNames, Guid.Empty, new(merged)));
        }
        if (observation is SkillObservation<HuntWorld> world && world.TargetReadings is { } target)
        {
            var (eligible, defending, blockedByClaim) = TargetEligibility(Publish(TargetFacts, Guid.Empty, target), session);
            return (SkillObservation<T>)(object)(world with
            {
                Value = world.Value with
                {
                    Target = world.Value.Target with { Eligible = eligible, Defending = defending, BlockedByClaim = blockedByClaim },
                    PlayerMana = world.Value.PlayerLevel is < HuntWorld.PetMinimumLevel ? null : world.Value.PlayerMana
                }
            });
        }
        if (observation is SkillObservation<SkillCombatFrame> combat && combat.CombatActions is { } actions &&
            combat.TargetReadings is { } selection)
        {
            var targetFacts=Publish(TargetFacts, Guid.Empty, selection);
            var (eligible, _, blockedByClaim) = TargetEligibility(targetFacts, session);
            var angle=targetFacts.Value.Id==combat.Value.Target && targetFacts.Value.TargetAspect is >=0 and <=180
                ? targetFacts.Value.TargetAspect : null;
            var facts = Publish(CombatFacts, Guid.Empty, actions);
            reader.AcceptCombatActionFacts(facts);
            var categories = PublishCooldownCategories(facts.Value.Cooldowns);
            var hawks = PublishHawkActivity(facts);
            var value = EvaluateCombat(combat.Value with { TargetAspect=angle, MeleeReach = _meleeReach, CanFight = eligible, BlockedByClaim = blockedByClaim },
                facts, categories, hawks, out var complete);
            if (value.Rogue is not null)
            {
                var book = GetPublication(StartupCatalog)?.Value;
                value = value with { Keys = value.Keys.RemoveRange(value.Keys.Keys.Where(id =>
                    book is null || !book.Learned.Any(skill => !skill.Pet && skill.SpellId == id))) };
            }
            return (SkillObservation<T>)(object)(combat with { Value = value, Complete = complete && !combat.AttackMissed && value.Rogue is not { TargetCast: null } });
        }
        if (observation is SkillObservation<HuntCareSnapshot> care)
        {
            var selectedTarget = care.SelectedLivingTarget ?? GetPublication(CareActivityFacts)?.Value.SelectedLivingTarget ?? Guid.Empty;
            var activity = Publish(CareActivityFacts, Guid.Empty, new(care.Value.InCombat, selectedTarget));
            var value = care.Value with { InCombat = activity.Value.InCombat || HoldsDefense(activity.Value.SelectedLivingTarget) };
            if (care.CareActions is { } readings)
            {
                var facts = Publish(CareFacts, Guid.Empty, readings);
                var categories = PublishCooldownCategories(facts.Value.Cooldowns);
                value = EvaluateCare(value, facts, categories);
            }
            var complete = care.Complete && value.ObservedActionCount == care.RequiredCareActionCount;
            return (SkillObservation<T>)(object)(care with { Value = value, Complete = complete });
        }
        if (observation is SkillObservation<StatusSkillFrame> status && status.StatusActions is { } statusActions)
        {
            foreach (var issue in statusActions.BindingIssues)
                LogReadIssue(Status.Name, "observe", issue.Message, issue);
            if (statusActions.NamesIssue is { } namesIssue)
                LogReadIssue(Status.Name, "status_names", namesIssue.Message, namesIssue);
            var facts = Publish(StatusFacts, Guid.Empty, statusActions with
            {
                UnverifiedBindings = statusActions.BindingIssues.Select(issue => issue.SpellId).ToImmutableHashSet(),
                BindingIssues = [],
                NamesIssue = null
            });
            var categories = PublishCooldownCategories(facts.Value.Cooldowns);
            return (SkillObservation<T>)(object)(status with { Value = EvaluateStatus(status.Value, facts, categories) });
        }
        if (observation is SkillObservation<SpiritHealerObservation> healer && healer.SpiritHealers is { } candidates)
        {
            var facts = Publish(SpiritHealerFacts, Guid.Empty, candidates);
            return (SkillObservation<T>)(object)(healer with
            {
                Value = healer.Value with { Healer = SelectSpiritHealer(facts) }
            });
        }
        return observation;
    }

    private (bool Eligible, bool Defending, bool BlockedByClaim) TargetEligibility(PublishedWowSnapshot<TargetReadings> target,
        SkillGameSession session)
    {
        var facts = target.Value;
        var defending = facts.Attackable && (HoldsDefense(facts.Id) ||
            HuntPetCombat.TargetsLocalSide(facts.EnemyTarget, session.Player, facts.Pets));
        var blockedByClaim = facts.Attackable && facts.Claimed && !facts.Contest && !defending &&
            HuntPetCombat.Priority(facts.Pets, facts.Id, Guid.Empty) == 0;
        var nextDefense = defending ? facts.Id : Guid.Empty;
        if ((GetPublication(Defense)?.Value.Id ?? Guid.Empty) != nextDefense)
            Publish(Defense, Guid.Empty, new(nextDefense));
        return (facts.Attackable && !blockedByClaim, defending, blockedByClaim);
    }

    private bool HoldsDefense(Guid target) => target != Guid.Empty && GetPublication(Defense)?.Value.Id == target;

    private PublishedWowSnapshot<CooldownCategories> PublishCooldownCategories(ImmutableArray<SkillCooldown> cooldowns)
    {
        var prior = GetPublication(Categories);
        var categories = prior?.Value.BySpell ?? ImmutableDictionary<uint, uint>.Empty;
        var updated = categories.SetItems(cooldowns.Where(row => row.SpellId != 0 && row.Category != 0 && row.ItemId == 0)
            .Select(row => KeyValuePair.Create(row.SpellId, row.Category)));
        return prior is not null && ReferenceEquals(categories, updated) ? prior :
            Publish(Categories, Guid.Empty, new(updated));
    }

    private PublishedWowSnapshot<HawkActivity>? PublishHawkActivity(PublishedWowSnapshot<CombatActionReadings> evidence)
    {
        var facts = evidence.Value;
        if (facts.HawkSummons is not { InCombat: true, LivingIds: { } ids }) return null;

        var previous = GetPublication(HawkActivityFacts);
        var firstObserved = previous?.Value.FirstObserved ?? ImmutableDictionary<Guid, uint>.Empty;
        if (ids.Length != firstObserved.Count || ids.Any(id => !firstObserved.ContainsKey(id)))
        {
            var prior = firstObserved;
            firstObserved = ids.ToImmutableDictionary(id => id, id => prior.GetValueOrDefault(id, facts.Tick));
        }
        var activeCount = firstObserved.Values.Count(tick => unchecked((int)(facts.Tick - tick)) < HawkDurationMs);
        if (previous is not null && previous.Value.FirstObserved == firstObserved && previous.Value.ActiveCount == activeCount)
            return previous;

        var activity = Publish(HawkActivityFacts, Guid.Empty, new(firstObserved, activeCount));
        if (activeCount < ids.Length)
            logger.Info("skill.hawk.expired_scene_objects", new Dictionary<string, object?>
            {
                ["gameTick"] = facts.Tick, ["activeCount"] = activeCount, ["expiredCount"] = ids.Length - activeCount
            });
        return activity;
    }

    private static SkillCombatFrame EvaluateCombat(SkillCombatFrame frame, PublishedWowSnapshot<CombatActionReadings> evidence,
        PublishedWowSnapshot<CooldownCategories> categories, PublishedWowSnapshot<HawkActivity>? hawkActivity, out bool complete)
    {
        var facts = evidence.Value;
        var keys = ImmutableDictionary.CreateBuilder<uint, string?>();
        var melee = ImmutableDictionary.CreateBuilder<uint, SkillReadiness>();
        var ranged = ImmutableDictionary.CreateBuilder<uint, RangedSkillStatus>();
        var opening = ImmutableDictionary.CreateBuilder<uint, OpeningSkillStatus>();
        var shots = ImmutableDictionary.CreateBuilder<uint, HunterRange>();
        MeleeStart? attack = null;
        var approach = 0f;
        var pageChanged = facts.BoundPage is { } page && page != facts.Page;
        complete = true;
        if (frame.CanFight)
        {
            var pageBlock = facts.Special ? SkillReadiness.SpecialActionBar :
                pageChanged || frame.Rogue is { Stealthed: true } ? SkillReadiness.ActionBarPageChanged : (SkillReadiness?)null;
            if (pageBlock is null && facts.Distance <= MeleeStart.Reach && facts.Attack is { } start)
            {
                // Attack is a toggle. Use the session binding independently of skill availability.
                foreach (var slot in start.Slots)
                {
                    if (slot.Keys.IsDefaultOrEmpty) continue;
                    attack = new(start.Mode, facts.Distance, slot.Keys[0]);
                    break;
                }
            }
            foreach (var spell in facts.Spells)
            {
                var id = spell.SpellId;
                if (id==53 || spell.RequiresRear)
                {
                    var reasonRear=frame.TargetAspect is null ? SkillReadiness.TargetFacingUnknown :
                        frame.TargetAspect<100 ? SkillReadiness.NotBehind :
                        !(facts.Distance>0 && facts.Distance<=frame.MeleeReach) ? SkillReadiness.OutsideMeleeReach :
                        SkillReadiness.Ready;
                    if(reasonRear!=SkillReadiness.Ready)
                    {
                        keys[id]=null;
                        Record(spell,reasonRear);
                        if(spell.Opening) opening[id]=new(null,reasonRear);
                        continue;
                    }
                }
                var shot = pageBlock is null ? spell.ShotRange(facts.Distance) : null;
                if (shot.HasValue) shots[id] = shot.Value;
                if (!spell.ChaseUtility && facts.LimitReach && facts.Distance > facts.AttackLimit)
                {
                    if (spell.Ranged) ranged[id] = new(SkillReadiness.OutsideSkillRange, facts.Distance);
                    // An outer-limit rejection must not look like a point-blank red throw key.
                    if (spell.Opening) opening[id] = new(null, SkillReadiness.OutsideSkillRange,
                        spell.CheckOpeningRange && id == 2764 ? facts.AttackLimit : null);
                    continue;
                }
                if (pageBlock is { } blocked)
                {
                    Record(spell, blocked);
                    if (spell.Opening) opening[id] = new(null, blocked);
                    continue;
                }
                var rangedAllowed = spell.Ranged;
                var meleeAllowed = spell.Melee && facts.Distance <= frame.MeleeReach;
                if (spell.Melee && !meleeAllowed)
                    melee[id] = SkillReadiness.OutsideMeleeReach;
                var priorityAllowed = rangedAllowed || meleeAllowed;
                if (!priorityAllowed)
                {
                    keys[id] = null;
                    if (!spell.Opening) continue;
                }
                if (HunterHawkSummon.IsSpell(id) && spell.Range is not null)
                {
                    if (facts.HawkSummons is not { } hawks || hawks.InCombat && hawkActivity is null)
                    {
                        complete = false;
                        continue;
                    }
                    if (!hawks.InCombat || hawkActivity?.Value.ActiveCount >= 2)
                    {
                        var hawk = hawks.InCombat ? SkillReadiness.SummonLimitReached : SkillReadiness.PlayerOutOfCombat;
                        keys[id] = null;
                        if (rangedAllowed) ranged[id] = new(hawk, facts.Distance);
                        if (meleeAllowed) melee[id] = hawk;
                        if (spell.Opening) opening[id] = new(null, hawk);
                        continue;
                    }
                }
                // 71346 lists the Arcane Shot ranks in category 1173 before any rank has fired.
                var category = categories.Value.BySpell.GetValueOrDefault(id, id is 3044 or >= 14281 and <= 14287 ? 1173u : 0u);
                var cooldown = facts.Cooldowns.FirstOrDefault(row => row.Blocks(facts.Tick, id, category));
                if (cooldown != default && priorityAllowed)
                {
                    keys[id] = null;
                    if (rangedAllowed) ranged[id] = new(SkillReadiness.Cooldown, facts.Distance, cooldown);
                    if (meleeAllowed) melee[id] = SkillReadiness.Cooldown;
                    if (!spell.Opening) continue;
                }
                var (key, readiness, action) = WowCombatBindings.Resolve(spell.Slots, facts.Requirements, facts.Resources);
                if (key is not null && !spell.RangeVerified)
                {
                    if (spell.Opening || cooldown == default) complete = false;
                    if (meleeAllowed && cooldown == default) melee[id] = SkillReadiness.ReadIncomplete;
                    continue;
                }
                var range = spell.Range;
                if (spell.CheckOpeningRange && spell.HotkeyInRange is null)
                {
                    complete = false;
                    continue;
                }
                var withinRange = shot.HasValue ? shot == HunterRange.InRange : range?.Contains(facts.Distance, facts.Reach) == true;
                var approachRange = shot switch
                {
                    HunterRange.TooFar => Math.Min(range!.Value.Maximum, facts.Distance - .5f),
                    null => range?.ApproachRange(facts.Distance, facts.Reach),
                    _ => null
                };
                if (spell.CheckOpeningRange)
                {
                    withinRange = spell.HotkeyInRange == true;
                    // Red within the outer range skips this opening. Never back away to use it.
                    approachRange = !withinRange && range is { } outer && facts.Distance > outer.Maximum
                        ? Math.Min(outer.Maximum, facts.Distance - .5f) : null;
                }
                var reason = shot == HunterRange.Pending ? SkillReadiness.ReadIncomplete :
                    key is null ? readiness : range is null ? SkillReadiness.RangeUnavailable :
                    withinRange ? SkillReadiness.Ready : SkillReadiness.OutsideSkillRange;
                if (spell.Opening)
                {
                    var openingReason = reason == SkillReadiness.Ready && cooldown != default
                        ? SkillReadiness.Cooldown : reason;
                    opening[id] = new(openingReason == SkillReadiness.Ready ? key : null, openingReason,
                        key is not null ? approachRange : null);
                }
                if (!priorityAllowed || cooldown != default) continue;
                if (rangedAllowed)
                {
                    approach = Math.Max(approach, approachRange ?? 0);
                    ranged[id] = new(reason, facts.Distance, Action: action)
                    {
                        TargetedRange = range is { } limits && ((limits.Flags & 1) != 0 || limits.Maximum > 0)
                    };
                }
                if (meleeAllowed) melee[id] = reason;
                keys[id] = withinRange ? key : null;
            }
        }
        return frame with
        {
            CombatPageBlocked = facts.Special || pageChanged,
            Attack = attack,
            GlobalCooldown = HasGlobalCooldown(facts.Tick, facts.Cooldowns),
            Keys = keys.ToImmutable(), MeleeReadiness = melee.ToImmutable(), RangedReadiness = ranged.ToImmutable(),
            OpeningSkills = opening.ToImmutable(),
            ShotRanges = shots.ToImmutable(),
            HunterRange = shots.Count == 0 ? null : shots.Values.Contains(HunterRange.InRange) ? HunterRange.InRange :
                shots.Values.Contains(HunterRange.TooFar) ? HunterRange.TooFar :
                shots.Values.Contains(HunterRange.Pending) ? HunterRange.Pending : HunterRange.TooClose,
            MeleeDistance = (facts.Hunter || attack is not null) && frame.CanFight ? facts.Distance : null,
            TargetDistance = frame.CanFight ? facts.Distance : null,
            ApproachRange = approach > 0 ? approach : null
        };

        void Record(CombatSpellReadings spell, SkillReadiness readiness)
        {
            if (spell.Ranged) ranged[spell.SpellId] = new(readiness, facts.Distance);
            if (spell.Melee)
                melee[spell.SpellId] = readiness;
        }
    }

    private static HuntCareSnapshot EvaluateCare(HuntCareSnapshot snapshot, PublishedWowSnapshot<CareActionReadings> evidence,
        PublishedWowSnapshot<CooldownCategories> categories)
    {
        var facts = evidence.Value;
        var gcd = HasGlobalCooldown(facts.Tick, facts.Cooldowns);
        var keys = ImmutableDictionary.CreateBuilder<CareAction, string?>();
        var bagItems = ImmutableDictionary.CreateBuilder<CareAction, bool>();
        var mendPet = ImmutableDictionary.CreateBuilder<CareAction, SkillReadiness>();
        var healthSkills = ImmutableDictionary.CreateBuilder<CareAction, SkillReadiness>();
        foreach (var action in facts.Actions)
        {
            var skill = action.Method == CareMethod.Skill;
            var cooldown = action.ActionId != 0 && facts.Cooldowns.Any(row => skill
                    ? row.Blocks(facts.Tick, action.ActionId, categories.Value.BySpell.GetValueOrDefault(action.ActionId))
                    : row.ItemId == action.ActionId && (row.Held || SkillCooldown.IsActive(facts.Tick, row.Start, row.Duration) ||
                        SkillCooldown.IsActive(facts.Tick, row.CategoryStart, row.CategoryDuration)));
            SkillReadiness? blocker = facts.Special ? SkillReadiness.SpecialActionBar : skill && gcd ? SkillReadiness.GlobalCooldown :
                cooldown ? SkillReadiness.Cooldown : null;
            // Retain the independent cooldown even when a shorter global lock overlaps it.
            // A manually assigned key is not a verified spell slot.
            var inspect = skill && action.ActionId != 0 && action.Key.Length == 0;
            if (inspect && blocker is { } blocked)
                healthSkills[action] = cooldown ? SkillReadiness.Cooldown : blocked;
            if (action.UsesBagItem) bagItems.Add(action, blocker is null);
            else if (blocker is { } reason)
            {
                keys.Add(action, null);
                if (action.IsMendPetSkill) mendPet.Add(action, reason);
            }
            else if (facts.Bindings.TryGetValue(action, out var slots))
            {
                var key = slots.FirstOrDefault(slot => slot.Requirements != 0 && slot.Resources == 0 && slot.Key is not null);
                if (key is null && slots.Any(slot => !slot.Verified)) continue;
                keys.Add(action, key?.Key);
                if (inspect) healthSkills[action] = key == null ? SkillReadiness.NotReady : SkillReadiness.Ready;
                if (action.IsMendPetSkill)
                    mendPet.Add(action, key is not null ? SkillReadiness.Ready : slots.IsEmpty ? SkillReadiness.ActionMissing :
                        slots.Any(slot => slot.Resources is > 0) ? SkillReadiness.InsufficientResources :
                        slots.All(slot => slot.Requirements == 0) ? SkillReadiness.ActionRequirements : SkillReadiness.NoBinding);
            }
        }
        return snapshot with { ReadyKeys = keys.ToImmutable(), ReadyBagItems = bagItems.ToImmutable(),
            MendPetReadiness = mendPet.ToImmutable(), HealthSkillReadiness=healthSkills.ToImmutable() };
    }

    private static StatusSkillFrame EvaluateStatus(StatusSkillFrame frame, PublishedWowSnapshot<StatusActionReadings> evidence,
        PublishedWowSnapshot<CooldownCategories> categories)
    {
        var facts = evidence.Value;
        var gcd = HasGlobalCooldown(facts.Tick, facts.Cooldowns);
        var result = ImmutableDictionary.CreateBuilder<uint, StatusSkillAction>();
        foreach (var skill in facts.Skills)
        {
            var id = skill.SpellId;
            if (!facts.Bindings.TryGetValue(id, out var binding))
            {
                var name = facts.Names.GetValueOrDefault(id) ?? skill.Name;
                if (facts.UnverifiedBindings.Contains(id) ||
                    facts.Bindings.Keys.Any(candidate => !facts.Names.ContainsKey(candidate)) ||
                    facts.UnverifiedBindings.Any(candidate => !facts.Names.TryGetValue(candidate, out var candidateName) ||
                        candidateName == name)) continue;
                var alternatives = facts.Bindings.Keys.Where(candidate => facts.Names.GetValueOrDefault(candidate) == name);
                if (skill.MatchBound(alternatives, facts.Names) is not { } match ||
                    !facts.Bindings.TryGetValue(match, out binding)) continue;
                id = match;
            }
            var ready = skill.Allows(facts.InCombat) && !gcd && binding.Requirements != 0 && binding.Resources == 0 &&
                !facts.Cooldowns.Any(row => row.Blocks(facts.Tick, id, categories.Value.BySpell.GetValueOrDefault(id)));
            result.Add(skill.SpellId, new(id, skill.AuraFor(id), binding.Key, ready));
        }
        return frame with { Bindings = result.ToImmutable() };
    }

    private static bool HasGlobalCooldown(uint tick, ImmutableArray<SkillCooldown> cooldowns) => cooldowns.Any(row =>
        row.GlobalCategory != 0 && SkillCooldown.IsActive(tick, row.GlobalStart, row.GlobalDuration));
}
