using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private readonly record struct InputSubject(uint SpellId = 0, CareAction? CareAction = null, Guid ItemId = default,
        Guid MonsterId = default, bool OpeningSkill = false, bool MendPet = false, bool AllowOptionalPanelVisibility = false,
        string? PanelAction = null);

    private readonly record struct CareFields(bool Health, bool Mana, bool Auras);

    private readonly record struct InputFields
    {
        internal bool Complete { get; init; }
        internal bool OptionalPanelUnavailable { get; init; }
        internal bool SelectKey { get; init; }
        internal bool SkillKey { get; init; }
        internal bool PlayerLevel { get; init; }
        internal bool PlayerMana { get; init; }
        internal bool CareKey { get; init; }
        internal bool CareActivity { get; init; }
        internal bool CareBagItem { get; init; }
        internal CareFields Player { get; init; }
        internal CareFields Pet { get; init; }
        internal bool RepairNeed { get; init; }
        internal bool ItemDetails { get; init; }
        internal bool ItemPrice { get; init; }
        internal bool ItemEquipment { get; init; }
        internal IReadOnlyCollection<Guid>? PlayerIds { get; init; }
        internal bool Monster { get; init; }
    }

    // Field evidence stays in the provider. Input rules only receive the publication's values.
    private InputFields VerifyInputFields<T>(SkillObservation<T> sample, InputSubject subject) where T : class
    {
        var fields = new InputFields
        {
            Complete = sample.Complete, SelectKey = sample.SelectKeyObserved
        };
        return sample.Value switch
        {
            SkillCombatFrame combat => fields with
            {
                SkillKey = !(combat.Rogue is { TargetCast: null } && reader.RogueSkills?.Priority.Any(s =>
                    s.SpellId == subject.SpellId && RoguePlanner.Identify(s) is RogueAction.Kick or RogueAction.Gouge) == true) &&
                    (subject.SpellId == MeleeStart.Spell && (combat.Attack is not null || sample.AttackMissed)
                        ? combat.MeleeStartKey is not null : subject.OpeningSkill ? combat.OpeningSkills?.ContainsKey(subject.SpellId) == true :
                        combat.Keys.ContainsKey(subject.SpellId))
            },
            HuntWorld world => fields with { PlayerLevel = world.PlayerLevel.HasValue, PlayerMana = world.PlayerMana.HasValue },
            NearbyPlayers players when !sample.Complete => fields with { PlayerIds = players.Distances.Keys.ToArray() },
            HuntMonsters roster => fields with
            {
                Monster = subject.MonsterId != Guid.Empty &&
                    roster.Units.Any(unit => unit.Id == subject.MonsterId && unit.Position is not null) &&
                    !sample.UnobservedMonsterFactions.Contains(subject.MonsterId) &&
                    !sample.UnobservedMonsterTargets.Contains(subject.MonsterId)
            },
            HuntCareSnapshot care => fields with
            {
                CareKey = subject.CareAction is { } action && care.ReadyKeys.ContainsKey(action),
                CareActivity = sample.SelectedLivingTarget.HasValue,
                CareBagItem = subject.CareAction is { } itemAction && care.ReadyBagItems.ContainsKey(itemAction),
                Player = VerifyCareFields(care.Player),
                Pet = VerifyCareFields(care.Pet)
            },
            MaintenanceSupplyFields supplies => fields with { RepairNeed = supplies.NeedsRepair.HasValue },
            BagInventory bags when bags.Items.SingleOrDefault(item => item.Id == subject.ItemId) is { } item =>
                fields with
                {
                    ItemDetails = item.Name is not null && !sample.UnobservedBagDetails.Contains(item.Id),
                    ItemPrice = !sample.UnobservedBagPrices.Contains(item.Id),
                    ItemEquipment = item.IsEquipment.HasValue
                },
            _ => fields
        };
    }

    private static CareFields VerifyCareFields(CareUnit? unit) =>
        new(unit?.Health is not null, unit?.Mana is not null, unit?.Auras is not null);
}
