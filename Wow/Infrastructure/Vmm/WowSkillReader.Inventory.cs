using Vmmsharp;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record MaintenanceBagSpace(int Slots, int FreeSlots);

[Flags]
internal enum SupplyParts { Bags = 1, Arrows = 2, Durability = 4, Check = Bags | Durability, All = Check | Arrows }

internal sealed record MaintenanceSupplyFields(SkillGameSession Session, MaintenanceBagSpace? BagSpace, QuiverArrowStock? Arrows,
    bool? NeedsRepair, bool? HasBrokenEquipment = null, string? EquipmentSignature = null)
{
    internal bool DurabilityObserved => NeedsRepair.HasValue && HasBrokenEquipment.HasValue;
    internal HuntMaintenanceCheck? Check { get; } = BagSpace is null || NeedsRepair is null || HasBrokenEquipment is null ? null :
        Arrows is null ? new HuntMaintenanceCheck(Session, BagSpace.Slots, BagSpace.FreeSlots, NeedsRepair.Value, HasBrokenEquipment.Value)
            { EquipmentSignature = EquipmentSignature } :
        new HuntMaintenanceSupplies(Session, BagSpace.Slots, BagSpace.FreeSlots, Arrows, NeedsRepair.Value, HasBrokenEquipment.Value)
            { EquipmentSignature = EquipmentSignature };
    internal HuntMaintenanceSupplies? Snapshot => Check as HuntMaintenanceSupplies;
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

    public SkillObservation<BagInventory> ObserveAuctionInventory(SkillGameSession session, CancellationToken token)
    {
        var items = _units.ReadAuctionInventory(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative), token);
        return new(items, items.Items.All(item => item.Name is not null));
    }

    public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token)
    {
        List<UnreadBagItem> unread = [];
        var (value, _, unobservedDetails, unobservedPrices) = _units.ReadInventory(session, _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative),
            arrowsOnly: false, token, unread);
        return new(value, unread.Count == 0 && unobservedDetails.Count == 0 && unobservedPrices.Count == 0 && value.Items.All(item => item.Name is not null &&
            (item.Quality is not (ItemQuality.Common or ItemQuality.Uncommon) || item.IsEquipment.HasValue)))
        {
            UnobservedBagDetails = unobservedDetails, UnobservedBagPrices = unobservedPrices,
            UnreadBagItems = [.. unread]
        };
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

    public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session, CancellationToken token) =>
        ObserveMaintenanceSupplies(session, SupplyParts.All, token);

    public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session, SupplyParts parts,
        CancellationToken token)
    {
        var layout = _inventoryLayout ??= WowInventoryLayout.Resolve(_memory.Relative);
        MonsterSlotReadIssue? missingRow = null;
        string? partIssue = null;
        if (parts is not (SupplyParts.All or SupplyParts.Check)) return ReadParts(null);
        try
        {
            if (parts == SupplyParts.Check)
                return new(_units.ReadMaintenanceCheck(session, DurabilityLayout(), token), true);
            var supplies = _units.ReadMaintenanceSupplies(session, DurabilityLayout(), token);
            return new(new(session, new(supplies.BagSlots, supplies.FreeBagSlots), supplies.Arrows,
                supplies.NeedsRepair, supplies.HasBrokenEquipment, supplies.EquipmentSignature), true);
        }
        catch (Exception error) when (IsSupplyReadFailure(error))
        {
            return ReadParts(error.Message);
        }

        SkillObservation<MaintenanceSupplyFields> ReadParts(string? issue)
        {
            var bags = parts.HasFlag(SupplyParts.Bags) ? TryRead(() => _units.ReadMaintenanceBagSpace(session, layout, token)) : null;
            var arrows = parts.HasFlag(SupplyParts.Arrows) ? TryRead(() => _units.ReadInventory(session, layout, arrowsOnly: true, token).Arrows) : null;
            var repair = parts.HasFlag(SupplyParts.Durability) ? TryRead(() => _units.ReadEquippedDurability(session, DurabilityLayout(), token)) : null;
            if (bags is null && arrows is null && repair is null)
            {
                if (missingRow is not null)
                    throw new MonsterSlotReadException($"物品对象表读取不完整，未能核实整备字段 {parts}。", missingRow);
                throw new IOException(issue ?? partIssue ?? $"未读到整备字段 {parts}。");
            }
            var complete = bags is not null && arrows is not null && repair is not null;
            return new(new(session, bags, arrows, repair?.BelowRepairThreshold, repair?.HasBrokenItem, repair?.Signature), complete)
                { Issue = complete ? null : issue, SlotReadIssue = missingRow };
        }

        WowInventoryLayout DurabilityLayout() => _durabilityLayout ??= layout.WithDurability(_memory.Relative);

        T? TryRead<T>(Func<T> read)
        {
            try { return read(); }
            catch (Exception error) when (IsSupplyReadFailure(error))
            {
                partIssue ??= error.Message;
                missingRow ??= (error as MonsterSlotReadException)?.Issue;
                return default;
            }
        }

        static bool IsSupplyReadFailure(Exception error) => error is IOException or InvalidDataException or VmmException;
    }

    public SkillObservation<MerchantSellUi> ObserveMerchant(SkillGameSession session, bool readSlots, CancellationToken token)
    {
        var ui = (_recoveryUi ??= new(_memory)).ReadMerchant(session, readSlots, token, out var sample);
        return new(ui, sample is null) { MerchantSlots = sample };
    }

    public SkillObservation<AuctionWindowUi> ObserveAuctionWindow(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionWindow(session), true);

    public SkillObservation<AuctionSellTabUi> ObserveAuctionSellTab(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionSellTab(session), true);

    public SkillObservation<AuctionSellState> ObserveAuctionSellState(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionSellState(session), true);

    public SkillObservation<ScanListingUi> ObserveScanListing(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadScanListing(session), true);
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
                inventoryLayout: layout, readRepair: services.HasFlag(MerchantServices.Repair),
                knifeOnly: services.HasFlag(MerchantServices.Knife), readJunk: services.HasFlag(MerchantServices.Sale)), true);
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
