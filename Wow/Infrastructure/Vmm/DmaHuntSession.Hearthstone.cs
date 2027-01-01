using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Application.Input;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    public Task<HearthstoneUseResult> TryUseHearthstoneAsync(HuntWorld expected, CancellationToken token) =>
        UseHearthstoneAsync(expected, token, onlineRest: false);

    internal Task<HearthstoneUseResult> RestHearthstoneAsync(HuntWorld expected, CancellationToken token) =>
        UseHearthstoneAsync(expected, token, onlineRest: true);

    public Task<HearthstoneUseResult> TryCityHearthstoneAsync(HuntWorld expected, CityRoute city, CancellationToken token) =>
        UseHearthstoneAsync(expected, token, onlineRest: false);

    internal Task<bool> RestKeyAsync(SkillGameSession session, string key, CancellationToken token,
        Func<bool>? stillResting = null)
    {
        if (key is not ("Space" or "A" or "D")) throw new ArgumentOutOfRangeException(nameof(key));
        return snapshots.TryRestKeyAsync(session, async ct =>
            (stillResting?.Invoke() ?? true) && (await input.PressKeyAsync(key, key == "Space" ? JumpHold : InputTiming.Step(), ct).ConfigureAwait(false)).Success, token);
    }

    private async Task<HearthstoneUseResult> UseHearthstoneAsync(HuntWorld expected, CancellationToken token, bool onlineRest)
    {
        HearthstoneUseResult Pending(string reason)
        {
            logger?.Info("hearthstone.pending", new Dictionary<string, object?> { ["reason"] = reason });
            return HearthstoneUseResult.Deferred;
        }
        if (expected.Life != HuntLife.Alive) return Pending("not_alive");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var scan = budget.Token;
        var sent = false;
        try
        {
            if (await snapshots.CheckHearthstoneAsync(expected.Session, onlineRest, scan).ConfigureAwait(false) is { } decision)
                return decision;
            await ClosePanelAsync(scan).ConfigureAwait(false);
            var inventory = await snapshots.ReadUsableItemsAsync(expected.Session, WowSkillSnapshotProvider.HearthstoneEntryId, scan).ConfigureAwait(false);
            if (inventory is null) return Pending("inventory");
            var item = inventory.Items.FirstOrDefault(item => item.EntryId == WowSkillSnapshotProvider.HearthstoneEntryId &&
                item.Quantity == 1);
            if (item is null) return Pending("item_missing");
            if (item.Name is null) return Pending("item_name");

            var ui = await snapshots.TryReadBagUiAsync(expected.Session, scan).ConfigureAwait(false);
            if (ui is not { Blocked: false } || ui.Session != expected.Session) return Pending("bag_ui");
            await ReleaseCameraAsync().ConfigureAwait(false);
            if (ui.Find(item.Bag, item.Slot) is null)
            {
                if (ui.BagKey is not { } key) return Pending("bag_key");
                await _panels.WaitAsync(scan).ConfigureAwait(false);
                if (!await snapshots.TryOpenHearthstoneBagAsync(expected, item, key, async (command, current) =>
                    {
                        await PressPanelAsync(command, current).ConfigureAwait(false);
                    }, scan).ConfigureAwait(false)) return Pending("open_bag");
                ui = await WaitForBagUiAsync(expected.Session, view => view.Find(item.Bag, item.Slot) is not null, scan)
                    .ConfigureAwait(false);
            }

            if (ui?.Find(item.Bag, item.Slot) is not { } slot) return Pending("slot");
            await MoveToInventoryControlAsync(expected.Session, slot.Bounds, scan).ConfigureAwait(false);
            var hovered = await WaitForBagUiAsync(expected.Session, view =>
                view.IsHovering(item, slot.Bounds), scan)
                .ConfigureAwait(false);
            if (hovered is null) return Pending("hover");
            await snapshots.TryClickHearthstoneAsync(expected, item, slot.Bounds, async cancellation =>
            {
                // A physical click may reach the client even if the device fails to acknowledge it.
                sent = true;
                await ClickInventoryAsync(InputMouseButton.Right, cancellation).ConfigureAwait(false);
            }, scan).ConfigureAwait(false);
            return sent ? HearthstoneUseResult.Sent : Pending("click_recheck");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && scan.IsCancellationRequested)
        {
            return sent ? HearthstoneUseResult.Sent : Pending("timeout");
        }
        catch (MouseMovementTimeoutException)
        {
            return sent ? HearthstoneUseResult.Sent : Pending("mouse_timeout");
        }
    }
}
