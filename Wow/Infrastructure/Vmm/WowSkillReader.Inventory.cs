using Vmmsharp;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record MaintenanceBagSpace(int Slots, int FreeSlots);

internal sealed record MaintenanceSupplyFields(SkillGameSession Session, MaintenanceBagSpace? BagSpace, QuiverArrowStock? Arrows,
    bool? NeedsRepair, bool? HasBrokenEquipment = null)
{
    internal HuntMaintenanceSupplies? Snapshot { get; } = BagSpace is null || Arrows is null || NeedsRepair is null ? null :
        new(Session, BagSpace.Slots, BagSpace.FreeSlots, Arrows, NeedsRepair.Value, HasBrokenEquipment == true);
}

internal sealed partial class WowSkillReader : IWowTransactionObservationSource
{
    private uint? _walletCopperOffset;

    public SkillObservation<MerchantWallet> ObserveWallet(SkillGameSession session, CancellationToken token)
    {
        var offset = _walletCopperOffset ??= WowInventoryLayout.ResolveWalletCopperOffset(
            (rva, size) => ReadUncached(session.Module + rva, size));
        return new(_units.ReadWallet(session, offset, ReadUncached, token), true);
    }

    public SkillObservation<EquippedRangedWeapon> ObserveRangedWeapon(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadRangedWeapon(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative), token), true);

    public SkillObservation<CarriedArrowStock> ObserveCarriedArrows(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadCarriedArrows(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative), token), true);

    private WowInventoryLayout? _inventoryLayout;
    private WowInventoryLayout? _durabilityLayout;

    public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token)
    {
        var (value, _, unobservedDetails, unobservedPrices) = _units.ReadInventory(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative),
            arrowsOnly: false, token);
        return new(value, unobservedDetails.Count == 0 && unobservedPrices.Count == 0 && value.Items.All(item => item.Name is not null &&
            (item.Quality is not (ItemQuality.Common or ItemQuality.Uncommon) || item.IsEquipment.HasValue)))
            { UnobservedBagDetails = unobservedDetails, UnobservedBagPrices = unobservedPrices };
    }

    public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadInventory(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative),
            arrowsOnly: true, token).Arrows, true);

    public SkillObservation<CarriedItemState> ObserveCarriedItem(SkillGameSession session, Guid id, CancellationToken token) =>
        new(_units.ReadCarriedItemState(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative), id, token), true);

    public SkillObservation<RepairInventory> ObserveRepairResult(SkillGameSession session, IReadOnlySet<Guid> damaged,
        CancellationToken token) => new(_units.ReadRepairResult(session,
            _durabilityLayout ??= (_inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative)).WithDurability(_memory.Relative),
            damaged, token), true);

    public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session, CancellationToken token)
    {
        var layout = _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative);
        try
        {
            var supplies = _units.ReadMaintenanceSupplies(session, DurabilityLayout(), token);
            return new(new(session, new(supplies.BagSlots, supplies.FreeBagSlots), supplies.Arrows,
                supplies.NeedsRepair, supplies.HasBrokenEquipment), true);
        }
        catch (Exception error) when (IsSupplyReadFailure(error))
        {
            // Keep the shared scan on the normal path and revalidate the independent fields if it fails.
            var bags = TryRead(() => _units.ReadMaintenanceBagSpace(session, layout, token));
            var arrows = TryRead(() => _units.ReadInventory(session, layout, arrowsOnly: true, token).Arrows);
            var repair = TryRead(() => _units.ReadEquippedDurability(session, DurabilityLayout(), token));
            if (bags is null && arrows is null && repair is null) throw;
            var complete = bags is not null && arrows is not null && repair is not null;
            return new(new(session, bags, arrows, repair?.BelowRepairThreshold, repair?.HasBrokenItem), complete)
                { Issue = complete ? null : error.Message };
        }

        WowInventoryLayout DurabilityLayout() => _durabilityLayout ??= layout.WithDurability(_memory.Relative);

        static T? TryRead<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception error) when (IsSupplyReadFailure(error)) { return default; }
        }

        static bool IsSupplyReadFailure(Exception error) => error is IOException or InvalidDataException or VmmException;
    }

    public SkillObservation<MerchantSellUi> ObserveMerchant(SkillGameSession session, bool readSlots, CancellationToken token) =>
        new((_recoveryUi ??= new(_memory)).ReadMerchant(session, readSlots, token), true);

    public SkillObservation<AuctionWindowUi> ObserveAuctionWindow(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionWindow(session), true);

    public SkillObservation<AuctionSellTabUi> ObserveAuctionSellTab(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionSellTab(session), true);

    public SkillObservation<AuctionSellState> ObserveAuctionSellState(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionSellState(session), true);

    public SkillObservation<AuctionDraftUi> ObserveAuctionDraft(SkillGameSession session, bool withPrice) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionDraft(session, withPrice), true);

    public SkillObservation<AuctionCloseUi> ObserveAuctionClose(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionClose(session), true);

    public SkillObservation<AuctionBagUi> ObserveAuctionBag(SkillGameSession session, AuctionBagLocation location, CancellationToken token) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionBag(session, location, token), true);

    public SkillObservation<MerchantSellUi> ObserveMerchantServices(SkillGameSession session, MerchantServices services, CancellationToken token)
    {
        var readArrows = services.HasFlag(MerchantServices.Arrows);
        var step = "inventory_layout";
        try
        {
            var layout = readArrows ? _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative) : null;
            step = "merchant_window";
            return new((_recoveryUi ??= new(_memory)).ReadMerchant(session, readSlots: false, token,
                inventoryLayout: layout, readRepair: services.HasFlag(MerchantServices.Repair)), true);
        }
        catch (Exception error) when (readArrows && error is not MerchantShopReadException && WowSkillMemory.IsReadIssue(error))
        {
            throw new MerchantShopReadException(step, null, null, null, error);
        }
    }

    public SkillObservation<MerchantInteraction> ObserveMerchantInteraction(SkillGameSession session, CancellationToken token,
        bool readFriendlyKey)
    {
        var hunt = HuntLayout(session);
        var soft = (_loot ??= WowLootLayout.Resolve(_memory.Relative)).SoftInteract;
        return _units.ReadMerchantInteraction(session, hunt, soft, _bindings, token, readFriendlyKey);
    }

    public SkillObservation<RepairInventory> ObserveRepairInventory(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadRepairInventory(session, _durabilityLayout ??=
            (_inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative)).WithDurability(_memory.Relative), token), true);
}
