using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed record HearthstoneBinding(SkillGameSession Session, uint MapId, HuntRoutePoint Point, uint AreaId);

internal interface IWowHearthstoneBindingSource
{
    SkillObservation<HearthstoneBinding> ObserveHearthstoneBinding(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillSnapshotProvider
{
    internal const uint HearthstoneEntryId = 6948;
    private const double HearthstoneArrivalRadius = 200;
    private const decimal HearthstoneArrivalHeight = 100;
    private static readonly Channel<HearthstoneBinding> HearthstoneHome = new("inventory.hearthstone_binding",
        (source, session, _, token) => ((IWowHearthstoneBindingSource)source).ObserveHearthstoneBinding(session, token));

    internal Task<BagInventory?> ReadInventoryInSessionAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(Inventory, session, token);

    internal async Task<HearthstoneUseResult?> CheckHearthstoneDestinationAsync(SkillGameSession session, CancellationToken token, CityRoute? fixedCity = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return CheckHearthstoneDestination(session, token, fixedCity: fixedCity); }
        finally { _gate.Release(); }
    }

    private HearthstoneUseResult? CheckHearthstoneDestination(SkillGameSession session, CancellationToken token,
        RoutePosition? current = null, CityRoute? fixedCity = null)
    {
        if (reader is not IWowHearthstoneBindingSource) return fixedCity is not null ? HearthstoneUseResult.Unavailable : null;
        var binding = Capture(HearthstoneHome, token, requireComplete: true);
        if (binding?.Session != session) return HearthstoneUseResult.Deferred;
        if (fixedCity is not null)
            return binding.MapId == fixedCity.MapId && fixedCity.InCity(binding.Point)
                ? null : HearthstoneUseResult.Unavailable;
        if (binding.MapId != session.Map) return null;

        current ??= Capture(Position, token, requireComplete: true);
        if (_session != session || current?.MapId != binding.MapId) return HearthstoneUseResult.Deferred;
        return Math.Abs(current.Point.Z - binding.Point.Z) <= HearthstoneArrivalHeight &&
            PathRecordingBuffer.Distance(current.Point, binding.Point) <= HearthstoneArrivalRadius
            ? HearthstoneUseResult.AtBindPoint : null;
    }

    internal async Task<bool> TryOpenHearthstoneBagAsync(HuntWorld expected, BagItem item, string key,
        Func<string, CancellationToken, Task> press, CancellationToken token, bool onlineRest = false, CityRoute? fixedCity = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanUseHearthstone(expected, item, token, onlineRest, fixedCity) ||
                Capture(BagUi, token) is not { Blocked: false } ui || ui.Session != expected.Session ||
                ui.BagKey != key || ui.Find(item.Bag, item.Slot) is not null) return false;
            await press(key, token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryClickHearthstoneAsync(HuntWorld expected, BagItem item, Rectangle bounds,
        Func<CancellationToken, Task> dispatch, CancellationToken token, bool onlineRest = false, CityRoute? fixedCity = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanUseHearthstone(expected, item, token, onlineRest, fixedCity) ||
                Capture(BagUi, token) is not { Blocked: false } ui || ui.Session != expected.Session ||
                !ui.IsHovering(item, bounds)) return false;
            token.ThrowIfCancellationRequested();
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryRestKeyAsync(SkillGameSession session,
        Func<CancellationToken, Task<bool>> press, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (CaptureInputPublication(World, token, default, out _)?.Value is not
                { Life: HuntLife.Alive, OnTaxi: false, PlayerCastingOrChanneling: false } world ||
                world.Session != session || world.Target is { Defending: true, Health: > 0 } ||
                !CanRest(session, token)) return false;
            token.ThrowIfCancellationRequested();
            return await press(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private bool CanRest(SkillGameSession session, CancellationToken token) =>
        CaptureInputPublication(BagAccessFacts, token, default, out _)?.Value is
            { Life: HuntLife.Alive, InCombat: false, Casting: false } access &&
        access.Session == session && !HoldsDefense(access.Selected);

    private bool CanUseHearthstone(HuntWorld expected, BagItem item, CancellationToken token, bool onlineRest, CityRoute? fixedCity)
    {
        if (item is not { EntryId: HearthstoneEntryId, Quantity: 1 }) return false;
        if (!onlineRest)
        {
            var supplies = CaptureInputPublication(MaintenanceSupplies, token, default, out var fields)?.Value;
            if (!fields.RepairNeed || supplies is not { NeedsRepair: true } || supplies.Session != expected.Session)
                return false;
        }
        return Capture(Inventory, token)?.Items.Any(current => current.Id == item.Id &&
                current.EntryId == item.EntryId && current.Bag == item.Bag && current.Slot == item.Slot &&
                current.Quantity == item.Quantity) == true &&
            // This inventory snapshot already verifies out-of-combat, alive and idle using the live client.
            (onlineRest ? CanRest(expected.Session, token) :
                Capture(BagExpansion, token) is { CanEquip: true } inventory && inventory.Session == expected.Session) &&
            Capture(World, token) is { Life: HuntLife.Alive } world && world.Session == expected.Session &&
            PathRecordingBuffer.Distance(world.Position.Point, expected.Position.Point) <= 1.5 &&
            CheckHearthstoneDestination(world.Session, token, world.Position, fixedCity) is null;
    }
}
