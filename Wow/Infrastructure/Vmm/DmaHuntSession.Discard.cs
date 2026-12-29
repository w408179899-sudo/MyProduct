using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    internal BagFilterSettings DiscardRules { get; init; } = new();
    private readonly HashSet<Guid> _discardSubmitted = [];

    private readonly PoorItemBatch _discardBatch = new();

    private async Task<(BagItem? Item, int? AutomaticLevel, bool Deferred)> FindDiscardAsync(SkillGameSession session,
        int? level, bool fullBag, CancellationToken token, bool continueBatch = false)
    {
        var rules = snapshots.CurrentRules(DiscardRules);
        if (!rules.CanDiscard(level)) return default;
        var autoPoor = rules.CanAutoDiscardPoor(level);
        if (rules.Discard.Count == 0 && !autoPoor) return default;
        var current = await snapshots.ReadDiscardCandidatesAsync(session, token, autoPoor, continueBatch).ConfigureAwait(false);
        if (current is null) return (null, null, fullBag);
        var item = _discardBatch.Next(session, level, current, rules, _discardSubmitted, fullBag, continueBatch);
        var listed = item?.Name is { } name && rules.MatchListedRule(name) == BagRuleKind.Discard;
        return (item, listed ? null : level, false);
    }

    private async Task<bool> DiscardAsync(SkillGameSession session, BagFilterSettings filter, BagItem item,
        EquipmentUi ui, CancellationToken token, int? playerLevel, int? automaticLevel)
    {
        if (_discardSubmitted.Contains(item.Id) || ui.Blocked || ui.CharacterShown ||
            ui.FindDiscardSlot(item) is not { } slot) return false;
        var screen = ui.Cursor.Bounds;
        var outside = new Rectangle(screen.Left + screen.Width / 3 - 6, screen.Top + screen.Height / 2 - 6, 12, 12);
        if (ui.Bags.Any(b => Rectangle.Inflate(b.Bounds, 40, 40).IntersectsWith(outside))) return false;
        await MoveToInventoryControlAsync(session, slot.Bounds, token).ConfigureAwait(false);
        WowSnapshotStamp? hover = null;
        for (var attempt = 0; ; attempt++)
        {
            var view = await snapshots.ReadDiscardUiAsync(session, hover, token).ConfigureAwait(false);
            if (view is null || view.Value.Blocked) return false;
            if (view.Value.IsHovering(item, slot.Bounds, forDiscard: true)) break;
            if (attempt >= 4) return false;
            hover = view.Stamp;
            await Task.Delay(65, token).ConfigureAwait(false);
        }

        WowSnapshotStamp boundary = default, inventoryBeforeClick = default;
        var down = false;
        try
        {
            if (!await snapshots.TryDiscardStepAsync(session, filter, item, slot.Bounds, null,
                async (stamp, inventory, ct) =>
                {
                    boundary = stamp;
                    inventoryBeforeClick = inventory;
                    down = (await input.MouseDownAsync(InputMouseButton.Left, ct).ConfigureAwait(false)).Success;
                }, token, playerLevel, automaticLevel.HasValue).ConfigureAwait(false) || !down) return false;
            await Task.Delay(InputTiming.DiscardDragLead(), token).ConfigureAwait(false);
            await MoveToInventoryControlAsync(session, outside, token).ConfigureAwait(false);
        }
        finally
        {
            if (boundary != default)
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (!(await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                {
                    down = false;
                    await ReleaseAsync(release.Token).ConfigureAwait(false);
                }
            }
        }
        if (!down) return false;
        var clickedOutside = false;
        PublishedWowSnapshot<EquipmentUi>? state = null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await Task.Delay(attempt == 0 ? 150 : 80, token).ConfigureAwait(false);
            state = await snapshots.ReadDiscardUiAsync(session, boundary, token).ConfigureAwait(false);
            if (state is null || !state.Stamp.IsAfter(boundary)) return false;
            if (state.Value.Discard is { } visible)
            {
                if (visible.CanConfirm) break;
                boundary = state.Stamp;
                continue;
            }
            boundary = state.Stamp;
            if (!state.Value.HoldingItem || clickedOutside) continue;
            if (!await snapshots.TryDiscardStepAsync(session, filter, item, outside, state.Stamp,
                async (stamp, inventory, ct) =>
                {
                    boundary = stamp;
                    inventoryBeforeClick = inventory;
                    clickedOutside = true;
                    await ClickInventoryAsync(InputMouseButton.Left, ct).ConfigureAwait(false);
                }, token, playerLevel, automaticLevel.HasValue).ConfigureAwait(false)) return false;
        }
        if (state?.Value.Discard is not { } prompt || !prompt.CanConfirm)
        {
            var view = state?.Value;
            logger?.Info("hunt.discard.prompt_unverified", new Dictionary<string, object?>
            {
                ["item"] = item.Name, ["itemId"] = item.Id, ["bag"] = item.Bag, ["slot"] = item.Slot,
                ["quantity"] = item.Quantity, ["blocked"] = view?.Blocked, ["holdingItem"] = view?.HoldingItem,
                ["clickedOutside"] = clickedOutside, ["promptKind"] = view?.Discard?.Kind,
                ["buttonLabel"] = view?.Discard?.Label
            });
            return false;
        }
        if (automaticLevel.HasValue && prompt.Kind == "DELETE_QUEST_ITEM")
        {
            if (await snapshots.TryCancelQuestDiscardAsync(session, state.Stamp, prompt.Dialog,
                async ct => (await input.PressKeyAsync("Escape", Tap, ct).ConfigureAwait(false)).Success,
                token).ConfigureAwait(false))
            {
                _discardSubmitted.Add(item.Id);
                Log("hunt.discard.quest_skipped");
            }
            return false;
        }
        var target = prompt.Bounds;
        await MoveToInventoryControlAsync(session, target, token).ConfigureAwait(false);
        if (!await snapshots.TryConfirmDiscardAsync(session, state.Stamp, async ct =>
            {
                _discardSubmitted.Add(item.Id);
                Log("hunt.discard.sent");
                await ClickInventoryAsync(InputMouseButton.Left, ct).ConfigureAwait(false);
            }, token, ordinaryOnly: automaticLevel.HasValue).ConfigureAwait(false)) return false;
        var sent = inventoryBeforeClick;
        for (var attempt = 0; attempt < 12; attempt++)
        {
            await Task.Delay(100, token).ConfigureAwait(false);
            var next = await snapshots.ReadDiscardInventoryAsync(session, sent, token).ConfigureAwait(false);
            if (next is null || !next.Stamp.IsAfter(sent)) break;
            if (next.Value.Id == item.Id && next.Value.Item is null)
            {
                Log("hunt.discard.confirmed");
                return true;
            }
            sent = next.Stamp;
        }
        Log("hunt.discard.unconfirmed");
        return false;

        void Log(string name) => logger?.Info(name, new Dictionary<string, object?>
        {
            ["item"] = item.Name, ["itemId"] = item.Id, ["bag"] = item.Bag, ["slot"] = item.Slot, ["quantity"] = item.Quantity,
            ["automaticLevel"] = automaticLevel, ["unitCopper"] = item.VendorSellPriceCopper,
            ["threshold"] = _discardBatch.Threshold
        });
    }
}
