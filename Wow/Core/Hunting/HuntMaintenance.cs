using Wow.Core.Accounts;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal sealed record HuntMaintenanceSupplies(SkillGameSession Session, int BagSlots, int FreeBagSlots, QuiverArrowStock Arrows,
    bool NeedsRepair = false)
{
    internal bool BagsFull => BagSlots > 0 && FreeBagSlots == 0;
    internal bool CanRefillArrows => Arrows.FreeSlots > 0;

    internal bool NeedsArrows(int threshold) =>
        CanRefillArrows && Arrows.Quantity <= threshold;
}

[Flags]
internal enum MerchantServices { Sale = 1, Arrows = 2, Repair = 4 }

internal sealed class MerchantTradingPausedException() : Exception("角色状态变化，整备已在下一笔交易前暂停。");

internal interface IHuntMaintenanceSession
{
    Task<HuntMaintenanceSupplies> ReadSuppliesAsync(CancellationToken token, bool requireCurrent = false);
    Task<bool> TryOpenMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token);
    Task<MerchantSaleResult> ServiceMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, MaintenanceSettings settings,
        MerchantServices services, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token);
    Task<bool> TryCloseMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token, bool allowInput = true);
}
