using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private readonly record struct InputSubject(uint SpellId = 0, CareAction? CareAction = null, Guid ItemId = default);

    private readonly record struct CareFields(bool Health, bool Mana, bool Auras);

    private readonly record struct InputFields
    {
        internal bool Complete { get; init; }
        internal bool SelectKey { get; init; }
        internal bool InteractKey { get; init; }
        internal bool SkillKey { get; init; }
        internal bool PlayerLevel { get; init; }
        internal bool PlayerMana { get; init; }
        internal bool CareKey { get; init; }
        internal CareFields Player { get; init; }
        internal CareFields Pet { get; init; }
        internal bool EquipmentDamage { get; init; }
        internal bool ItemDetails { get; init; }
        internal bool ItemEquipment { get; init; }
    }

    // Field evidence stays in the provider. Input rules only receive the publication's values.
    private static InputFields VerifyInputFields<T>(SkillObservation<T> sample, InputSubject subject) where T : class
    {
        var fields = new InputFields
        {
            Complete = sample.Complete, SelectKey = sample.SelectKeyObserved, InteractKey = sample.InteractKeyObserved
        };
        return sample.Value switch
        {
            SkillCombatFrame combat => fields with { SkillKey = combat.Keys.ContainsKey(subject.SpellId) },
            HuntWorld world => fields with { PlayerLevel = world.PlayerLevel.HasValue, PlayerMana = world.PlayerMana.HasValue },
            HuntCareSnapshot care => fields with
            {
                CareKey = subject.CareAction is { } action && care.ReadyKeys.ContainsKey(action),
                Player = VerifyCareFields(care.Player),
                Pet = VerifyCareFields(care.Pet)
            },
            MaintenanceSupplyFields supplies => fields with { EquipmentDamage = supplies.HasBrokenEquipment.HasValue },
            BagInventory bags when bags.Items.SingleOrDefault(item => item.Id == subject.ItemId) is { } item =>
                fields with
                {
                    ItemDetails = item.Name is not null && !sample.UnobservedBagDetails.Contains(item.Id),
                    ItemEquipment = item.IsEquipment.HasValue
                },
            _ => fields
        };
    }

    private static CareFields VerifyCareFields(CareUnit? unit) =>
        new(unit?.Health is not null, unit?.Mana is not null, unit?.Auras is not null);
}
