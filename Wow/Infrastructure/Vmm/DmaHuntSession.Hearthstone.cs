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
        UseHearthstoneAsync(expected, token, onlineRest: true, fixedCity: city);

    internal Task<bool> RestKeyAsync(SkillGameSession session, string key, CancellationToken token,
        Func<bool>? stillResting = null)
    {
        if (key is not ("Space" or "A" or "D")) throw new ArgumentOutOfRangeException(nameof(key));
        return snapshots.TryRestKeyAsync(session, async ct =>
            (stillResting?.Invoke() ?? true) && (await input.PressKeyAsync(key, Tap, ct).ConfigureAwait(false)).Success, token);
    }

    private async Task<HearthstoneUseResult> UseHearthstoneAsync(HuntWorld expected, CancellationToken token, bool onlineRest, CityRoute? fixedCity = null)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        if (expected.Life != HuntLife.Alive) return HearthstoneUseResult.Deferred;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var scan = budget.Token;
        var sent = false;
        try
        {
            if (await snapshots.CheckHearthstoneDestinationAsync(expected.Session, scan, fixedCity).ConfigureAwait(false) is { } decision)
                return decision;
            var inventory = await snapshots.ReadInventoryInSessionAsync(expected.Session, scan).ConfigureAwait(false);
            if (inventory is null) return HearthstoneUseResult.Deferred;
            var item = inventory.Items.FirstOrDefault(item => item.EntryId == WowSkillSnapshotProvider.HearthstoneEntryId &&
                item.Quantity == 1);
            if (item is null) return HearthstoneUseResult.Unavailable;
            if (item.Name is null) return HearthstoneUseResult.Deferred;

            var ui = await snapshots.TryReadBagUiAsync(expected.Session, scan).ConfigureAwait(false);
            if (ui is not { Blocked: false } || ui.Session != expected.Session) return HearthstoneUseResult.Deferred;
            await ReleaseCameraAsync().ConfigureAwait(false);
            if (ui.Find(item.Bag, item.Slot) is null)
            {
                if (ui.BagKey is not { } key) return HearthstoneUseResult.Unavailable;
                if (!await snapshots.TryOpenHearthstoneBagAsync(expected, item, key, async (command, current) =>
                    {
                        await input.PressKeyAsync(command, Tap, current).ConfigureAwait(false);
                    }, scan, onlineRest, fixedCity).ConfigureAwait(false)) return HearthstoneUseResult.Deferred;
                ui = await WaitForBagUiAsync(expected.Session, view => view.Find(item.Bag, item.Slot) is not null, scan)
                    .ConfigureAwait(false);
            }

            if (ui?.Find(item.Bag, item.Slot) is not { } slot) return HearthstoneUseResult.Deferred;
            await MoveToInventoryControlAsync(expected.Session, slot.Bounds, scan).ConfigureAwait(false);
            var hovered = await WaitForBagUiAsync(expected.Session, view =>
                view.IsHovering(item, slot.Bounds), scan)
                .ConfigureAwait(false);
            if (hovered is null) return HearthstoneUseResult.Deferred;
            await snapshots.TryClickHearthstoneAsync(expected, item, slot.Bounds, async cancellation =>
            {
                // A physical click may reach the client even if the device fails to acknowledge it.
                sent = true;
                await ClickInventoryAsync(InputMouseButton.Right, cancellation).ConfigureAwait(false);
            }, scan, onlineRest, fixedCity).ConfigureAwait(false);
            return sent ? HearthstoneUseResult.Sent : HearthstoneUseResult.Deferred;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && scan.IsCancellationRequested)
        {
            return sent ? HearthstoneUseResult.Sent : HearthstoneUseResult.Deferred;
        }
        catch (MouseMovementTimeoutException)
        {
            return HearthstoneUseResult.Deferred;
        }
    }
}
