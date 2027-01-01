using Wow.Core.Hunting;
using Wow.Core.Inventory;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private DateTimeOffset _nextAutoEquip;

    private async Task<bool> TickEquipmentAsync(HuntWorld world, CancellationToken token)
    {
        if (!settings.HunterEnabled || game is not IHuntEquipmentSession equipment || !settings.AutoEquip.Allows(world.PlayerLevel) ||
            _maintenanceTrip is not null || _huntLoot.Active is not null || _selectedAt.HasValue ||
            _careRecovery is not null || world.Life != HuntLife.Alive || world.Target.Defending ||
            world.LocalPets.Any(pet => pet.InCombat) || _clock.GetUtcNow() < _nextAutoEquip)
            return false;

        var sent = await equipment.TryUpgradeEquipmentAsync(world, settings.AutoEquip, token).ConfigureAwait(false);
        _nextAutoEquip = _clock.GetUtcNow() + TimeSpan.FromSeconds(sent ? 0.5 : 30);
        return sent;
    }
}
