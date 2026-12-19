using System.Collections.Immutable;
using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed record HearthstoneBinding(SkillGameSession Session, uint MapId, HuntRoutePoint Point, uint AreaId);

internal sealed record HearthstoneCooldown(SkillGameSession Session, uint Tick, ImmutableArray<SkillCooldown> Rows)
{
    private const uint HearthstoneSpellId = 8690;

    internal bool Active => Rows.Any(row =>
        (row.ItemId == WowSkillSnapshotProvider.HearthstoneEntryId || row.SpellId == HearthstoneSpellId) &&
        (row.Held || SkillCooldown.IsActive(Tick, row.Start, row.Duration) ||
            SkillCooldown.IsActive(Tick, row.CategoryStart, row.CategoryDuration)));
}

internal interface IWowHearthstoneCooldownSource
{
    SkillObservation<HearthstoneCooldown> ObserveHearthstoneCooldown(SkillGameSession session, CancellationToken token);
}

internal interface IWowHearthstoneBindingSource
{
    SkillObservation<HearthstoneBinding> ObserveHearthstoneBinding(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillSnapshotProvider
{
    internal const uint HearthstoneEntryId = 6948;
    private static readonly Channel<HearthstoneCooldown> HearthstoneCd = new("inventory.hearthstone_cooldown",
        (source, session, _, token) => ((IWowHearthstoneCooldownSource)source).ObserveHearthstoneCooldown(session, token));
    private const double HearthstoneArrivalRadius = 200;
    private const decimal HearthstoneArrivalHeight = 100;
    private static readonly Channel<HearthstoneBinding> HearthstoneHome = new("inventory.hearthstone_binding",
        (source, session, _, token) => ((IWowHearthstoneBindingSource)source).ObserveHearthstoneBinding(session, token));

    internal Task<BagInventory?> ReadInventoryInSessionAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(Inventory, session, token);

    internal async Task<HearthstoneUseResult?> CheckHearthstoneAsync(SkillGameSession session, bool rest, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (rest && reader is IWowHearthstoneBindingSource &&
                Capture(HearthstoneHome, token, requireComplete: true) is { } binding &&
                binding.Session == session && binding.MapId == session.Map &&
                Capture(Position, token, requireComplete: true) is { } current && _session == session &&
                current.MapId == binding.MapId && Math.Abs(current.Point.Z - binding.Point.Z) <= HearthstoneArrivalHeight &&
                PathRecordingBuffer.Distance(current.Point, binding.Point) <= HearthstoneArrivalRadius)
                return HearthstoneUseResult.AtBindPoint;
            return CheckCooldown(session, token);
        }
        finally { _gate.Release(); }
    }

    private HearthstoneUseResult? CheckCooldown(SkillGameSession session, CancellationToken token)
    {
        if (Capture(HearthstoneCd, token, requireComplete: true) is not { } cd || cd.Session != session)
        {
            logger.Info("hearthstone.cooldown_unknown");
            return HearthstoneUseResult.Deferred;
        }
        if (!cd.Active) return null;
        logger.Info("hearthstone.on_cooldown");
        return HearthstoneUseResult.OnCooldown;
    }

    internal async Task<bool> TryOpenHearthstoneBagAsync(HuntWorld expected, BagItem item, string key,
        Func<string, CancellationToken, Task> press, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanUseHearthstone(expected, item, token) ||
                Capture(BagUi, token) is not { Blocked: false } ui || ui.Session != expected.Session ||
                ui.BagKey != key || ui.Find(item.Bag, item.Slot) is not null) return false;
            await press(key, token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryClickHearthstoneAsync(HuntWorld expected, BagItem item, Rectangle bounds,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanUseHearthstone(expected, item, token) ||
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

    private bool CanUseHearthstone(HuntWorld expected, BagItem item, CancellationToken token)
    {
        if (item.EntryId != HearthstoneEntryId || Capture(Inventory, token)?.Items.Any(current =>
                current.Id == item.Id && current.EntryId == item.EntryId && current.Bag == item.Bag &&
                current.Slot == item.Slot && current.Quantity == item.Quantity) != true)
        {
            logger.Info("hearthstone.item_changed");
            return false;
        }
        var access = Capture(BagAccessFacts, token, requireComplete: true);
        if (access?.Session != expected.Session || access.Life != HuntLife.Alive || access.InCombat)
        {
            logger.Info("hearthstone.access_pending", new Dictionary<string, object?>
            {
                ["sameSession"] = access?.Session == expected.Session,
                ["life"] = access?.Life.ToString(), ["inCombat"] = access?.InCombat
            });
            return false;
        }
        return CheckCooldown(expected.Session, token) is null;
    }
}
