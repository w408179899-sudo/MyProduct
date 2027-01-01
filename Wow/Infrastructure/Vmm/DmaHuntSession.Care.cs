using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    public Task<HuntCareSnapshot?> ReadCareFeedbackAsync(SkillGameSession session, CareRule? rule,
        CareRestSettings? rest, CancellationToken token) =>
        snapshots.ReadCareFeedbackAsync(session, rule, rest, token);

    private async Task<bool> TryUseCareBagItemAsync(HuntCareSnapshot expected, CareRule rule, CancellationToken token)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        if (!expected.CanUseBagItem(rule)) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var scan = budget.Token;
        var sent = false;
        (string Key, BagItem Item)? openedBags = null;
        try
        {
            var inventory = await snapshots.ReadUsableItemsAsync(expected.Session, rule.Action.ActionId, scan).ConfigureAwait(false);
            if (inventory is null) return false;
            var items = inventory.Items.Where(item => item.EntryId == rule.Action.ActionId &&
                item.Quantity > 0 && item.Name is { Length: > 0 }).ToArray();
            if (items.Length == 0) return false;

            var ui = await snapshots.TryReadBagUiAsync(expected.Session, scan).ConfigureAwait(false);
            if (ui is not { Blocked: false }) return false;
            await ReleaseCameraAsync().ConfigureAwait(false);
            var item = items.FirstOrDefault(item => ui.Find(item) is not null) ?? items[0];
            if (ui.Find(item) is null)
            {
                await _panels.WaitAsync(scan).ConfigureAwait(false);
                if (ui.BagKey is not { } key || !await snapshots.TryToggleCareBagAsync(expected, rule, item, open: true,
                    key, PressAsync, scan).ConfigureAwait(false)) return false;
                openedBags = (key, item);
                ui = await WaitForBagUiAsync(expected.Session, view => view.Find(item) is not null, scan).ConfigureAwait(false);
            }

            if (ui?.Find(item) is not { } slot) return false;
            await MoveToInventoryControlAsync(expected.Session, slot.Bounds, scan).ConfigureAwait(false);
            var hovered = await WaitForBagUiAsync(expected.Session, view => view.IsHovering(item, slot.Bounds), scan)
                .ConfigureAwait(false);
            if (hovered is null) return false;
            await snapshots.TryClickCareBagItemAsync(expected, rule, item, slot.Bounds, async cancellation =>
            {
                sent = true;
                await ClickInventoryAsync(InputMouseButton.Right, cancellation).ConfigureAwait(false);
            }, scan).ConfigureAwait(false);
            return sent;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && scan.IsCancellationRequested)
        {
            return sent;
        }
        catch (MouseMovementTimeoutException)
        {
            return sent;
        }
        finally
        {
            if (openedBags is { } opened)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await _panels.WaitAsync(cleanup.Token).ConfigureAwait(false);
                    await snapshots.TryToggleCareBagAsync(expected, rule, opened.Item, open: false,
                        opened.Key, PressAsync, cleanup.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cleanup.IsCancellationRequested) { }
            }
        }

        async Task PressAsync(string key, CancellationToken cancellation) =>
            await PressPanelAsync(key, cancellation).ConfigureAwait(false);
    }
}
