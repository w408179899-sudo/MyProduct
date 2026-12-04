using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Core.Inventory;

internal interface IHuntEquipmentSession
{
    Task<bool> TryUpgradeEquipmentAsync(HuntWorld world, AutoEquipSettings settings, CancellationToken token);
}
