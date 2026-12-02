using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillReader
{
    private WowInventoryLayout? _inventoryLayout;
    private WowInventoryLayout? _durabilityLayout;

    public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token)
    {
        var (value, _, unobserved) = _units.ReadInventory(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative),
            arrowsOnly: false, token);
        return new(value, unobserved.Count == 0 && value.Items.All(item => item.Name is not null))
            { UnobservedBagDetails = unobserved };
    }

    public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadInventory(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative),
            arrowsOnly: true, token).Arrows, true);

    public SkillObservation<HuntMaintenanceSupplies> ObserveMaintenanceSupplies(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadMaintenanceSupplies(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative), token), true);

    public SkillObservation<MerchantSellUi> ObserveMerchant(SkillGameSession session, bool readSlots, CancellationToken token) =>
        new((_recoveryUi ??= new(_memory)).ReadMerchant(session, readSlots, token), true);

    public SkillObservation<MerchantSellUi> ObserveMerchantServices(SkillGameSession session, CancellationToken token) =>
        new((_recoveryUi ??= new(_memory)).ReadMerchant(session, readSlots: false, token,
            _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative)), true);

    public SkillObservation<MerchantInteraction> ObserveMerchantInteraction(SkillGameSession session, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        var soft = (_loot ??= WowLootLayout.Resolve(_memory.Relative)).SoftInteract;
        return new(_units.ReadMerchantInteraction(session, hunt, soft, _bindings, token), true);
    }

    public SkillObservation<RepairInventory> ObserveRepairInventory(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadRepairInventory(session, _durabilityLayout ??=
            (_inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative)).WithDurability(_memory.Relative), token), true);
}
