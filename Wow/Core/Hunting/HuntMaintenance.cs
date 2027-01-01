using Wow.Core.Accounts;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal interface IAuctionMailboxSession
{
    internal const decimal AreaReach = 38m;
    Task VisitMailboxAsync(HuntWorld expected, CleanupNpcBinding auctioneer, IHuntNavigation navigation,
        Func<CancellationToken, Task<bool>> keepGoing, CancellationToken token, uint? fixedEntry = null);
}

internal record HuntMaintenanceCheck(SkillGameSession Session, int BagSlots, int FreeBagSlots,
    bool NeedsRepair, bool HasBrokenEquipment)
{
    internal bool BagsFull => BagSlots > 0 && FreeBagSlots == 0;
    internal string? EquipmentSignature { get; init; }
}

internal sealed record HuntMaintenanceSupplies(SkillGameSession Session, int BagSlots, int FreeBagSlots, QuiverArrowStock Arrows,
    bool NeedsRepair = false, bool HasBrokenEquipment = false)
    : HuntMaintenanceCheck(Session, BagSlots, FreeBagSlots, NeedsRepair, HasBrokenEquipment)
{
    internal bool CanRefillArrows => Arrows.FreeSlots > 0;
}

internal sealed record EquippedRangedWeapon(SkillGameSession Session, uint EntryId, uint ItemClass, uint Subclass)
{
    internal bool IsGun => (ItemClass, Subclass) == (2u, 3u);
}

// Presence alone must never be consumed as a count by purchase planning.
internal sealed record CombatAmmoState(EquippedRangedWeapon Weapon, bool? HasArrows)
{
    internal SkillGameSession Session => Weapon.Session;
}

internal sealed record CarriedArrowStock(SkillGameSession Session, QuiverArrowStock Quiver, long BackpackQuantity)
{
    internal const int StarterLimit = 3 * QuiverArrowStock.StackSize;
    internal static bool HasStarterLimit(int? playerLevel) => playerLevel is >= 3 and <= 6;
    internal bool HasArrows => Quiver.Quantity > 0 || BackpackQuantity > 0;
    internal bool CanBuyStarterBundle => Quiver.Quantity + BackpackQuantity <= StarterLimit - QuiverArrowStock.StackSize;
}

[Flags]
internal enum MerchantServices { Sale = 1, Arrows = 2, Repair = 4, Knife = 8, TrainSkinning = 16 }
internal enum HearthstoneUseResult { Unavailable, Deferred, Sent, AtBindPoint, OnCooldown }

internal sealed class MerchantTradingPausedException() : Exception("角色状态变化，整备已在下一笔交易前暂停。");

internal interface IAuctionInventorySession
{
    Task<BagInventory?> ReadListingInventoryAsync(SkillGameSession session, CancellationToken token);
    Task<BagInventory?> ReadQualityListingAsync(SkillGameSession session, CancellationToken token) =>
        ReadListingInventoryAsync(session, token);
    BagFilterSettings CurrentAuctionRules(BagFilterSettings filter) => filter;
}

internal interface IHuntMaintenanceSession : IAuctionInventorySession
{
    bool HasPendingTrade => false;
    Task<bool> ReconcileTradeOnceAsync(HuntWorld expected, CancellationToken token) => Task.FromResult(true);
    Task<bool?> TryHasFreeSlotAsync(SkillGameSession session, CancellationToken token);
    Task<bool> NeedsEquipmentRepairAsync(HuntWorld expected, CancellationToken token);
    string? LastEquipmentSignature => null;
    Task<HuntMaintenanceSupplies> ReadSuppliesAsync(CancellationToken token);
    Task<HuntMaintenanceCheck> ReadMaintenanceCheckAsync(CancellationToken token);
    Task<QuiverArrowStock?> ReadRefillQuiverAsync(SkillGameSession expected, CancellationToken token);
    Task<HearthstoneUseResult> TryUseHearthstoneAsync(HuntWorld expected, CancellationToken token);
    Task<HearthstoneUseResult> TryCityHearthstoneAsync(HuntWorld expected, CityRoute city, CancellationToken token) =>
        TryUseHearthstoneAsync(expected, token);
    Task<CarriedArrowStock> ReadCarriedArrowsAsync(CancellationToken token);
    Task<EquippedRangedWeapon> ReadRangedWeaponAsync(CancellationToken token);
    Task<CombatAmmoState> ReadCombatAmmoAsync(CancellationToken token);
    Task<bool> TryOpenMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token);
    Task<MerchantSaleResult> ServiceMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, MaintenanceSettings settings,
        MerchantServices services, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token);
    Task<bool> TryCloseMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token, bool allowInput = true);
    Task<AuctionListingResult> ServiceAuctionAsync(HuntWorld expected, CleanupNpcBinding npc, BagFilterSettings filter,
        Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token);
    bool HasRegisteredAuction(HuntWorld expected) => false;
    Task<bool> TryConfirmPendingAuctionAsync(HuntWorld expected, CancellationToken token);
    Task<bool> TryCloseAuctionAsync(HuntWorld expected, bool allowInput, CancellationToken token);
}
