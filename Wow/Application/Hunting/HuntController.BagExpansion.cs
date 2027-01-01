using Wow.Core.Hunting;
using Wow.Core.Inventory;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan BagExpansionRetryWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BagExpansionRetryInterval = TimeSpan.FromMilliseconds(250);
    private bool _bagExpansionPending;
    private DateTimeOffset? _bagExpansionLootDeadline;
    private DateTimeOffset? _bagExpansionDeadline;
    private DateTimeOffset _nextBagExpansionCheck;

    private void ResetBagExpansion()
    {
        _bagExpansionPending = false;
        _bagExpansionDeadline = null;
        _nextBagExpansionCheck = default;
    }

    private bool ShouldFinishCorpseBeforeBagExpansion()
    {
        if (bagExpansion is null || _huntLoot.Active is not { } attempt || TravelLoot is not null) return false;
        if (attempt.Phase is LootPhase.CheckSkin or LootPhase.WaitSkin)
            return _bagExpansionPending && _maintenanceTrip is null;
        if (attempt.Phase != LootPhase.WaitLoot) return false;
        var now = _clock.GetUtcNow();
        _bagExpansionLootDeadline ??= now + BagExpansionRetryWindow;
        return now < _bagExpansionLootDeadline;
    }

    private async Task<bool> TickBagExpansionAsync(HuntWorld world, CancellationToken token)
    {
        if (!_bagExpansionPending || bagExpansion is null || _maintenanceTrip is not null ||
            _huntLoot.Active is not null ||
            _selectedAt.HasValue || _careRecovery is not null || world.Life != HuntLife.Alive ||
            world.Target.Defending || world.LocalPets.Any(pet => pet.InCombat))
            return false;

        var started = _clock.GetUtcNow();
        if (started < _nextBagExpansionCheck) return true;
        var result = await bagExpansion.TryExpandBagsAsync(world, token).ConfigureAwait(false);
        if (result == BagExpansionResult.Sent)
        {
            _bagExpansionDeadline = null;
            return true;
        }
        if (result == BagExpansionResult.Deferred)
        {
            var now = _clock.GetUtcNow();
            _bagExpansionDeadline ??= started + BagExpansionRetryWindow;
            if (now < _bagExpansionDeadline)
            {
                _nextBagExpansionCheck = now + BagExpansionRetryInterval;
                return true;
            }
        }
        ResetBagExpansion();
        return false;
    }
}
