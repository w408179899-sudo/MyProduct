using System.Drawing;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    internal const uint HearthstoneEntryId = 6948;

    internal Task<BagInventory?> TryReadHearthstoneInventoryAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(Inventory, session, token);

    internal async Task<bool> TryOpenHearthstoneBagAsync(HuntWorld expected, BagItem item, string key,
        Func<string, CancellationToken, Task> press, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanUseHearthstone(expected, item, token) ||
                Capture(GearUi, token) is not { Blocked: false } ui || ui.Session != expected.Session ||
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
                Capture(GearUi, token) is not { Blocked: false } ui || ui.Session != expected.Session ||
                ui.Find(item.Bag, item.Slot)?.Bounds != bounds || !bounds.Contains(ui.Cursor.Position) ||
                ui.Tooltip.Length == 0 ||
                AutoEquipRules.CleanTooltipText(ui.Tooltip[0].Left) != item.Name) return false;
            token.ThrowIfCancellationRequested();
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    private bool CanUseHearthstone(HuntWorld expected, BagItem item, CancellationToken token)
    {
        if (item is not { EntryId: HearthstoneEntryId, Quantity: 1 }) return false;
        var supplies = CaptureInputPublication(MaintenanceSupplies, token, default, out var fields)?.Value;
        if (!fields.EquipmentDamage || supplies is not { HasBrokenEquipment: true } || supplies.Session != expected.Session)
            return false;
        return Capture(Inventory, token)?.Items.Any(current => current.Id == item.Id &&
                current.EntryId == item.EntryId && current.Bag == item.Bag && current.Slot == item.Slot &&
                current.Quantity == item.Quantity) == true &&
            // This inventory snapshot already verifies out-of-combat, alive and idle using the live client.
            Capture(BagExpansion, token) is { CanEquip: true } inventory && inventory.Session == expected.Session &&
            Capture(World, token) is { Life: HuntLife.Alive } world && world.Session == expected.Session &&
            PathRecordingBuffer.Distance(world.Position.Point, expected.Position.Point) <= 1.5;
    }
}
