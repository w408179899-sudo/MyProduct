using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    // Unknown names cannot be candidates. They need not delay a verified match in another slot.
    private sealed record DiscardCandidates(BagItem[] Items);
    private static readonly Channel<DiscardCandidates> DiscardList = new("inventory.discard_candidates",
        (source, session, _, token) =>
        {
            var inventory = ((IWowInventoryObservationSource)source).ObserveAuctionInventory(session, token);
            return new(new(inventory.Value.Items.Where(i => !string.IsNullOrEmpty(i.Name)).ToArray()), true);
        });

    internal async Task<BagItem[]> ReadDiscardCandidatesAsync(SkillGameSession session, CancellationToken token) =>
        (await ReadAuctionStepAsync(DiscardList, session, token).ConfigureAwait(false))?.Items ?? [];

    private bool CanHandleBag(SkillGameSession session, CancellationToken token) =>
        Capture(BagAccessFacts, token, requireComplete: true) is
            { Life: HuntLife.Alive, InCombat: false, Casting: false } access &&
        access.Session == session && !HoldsDefense(access.Selected);

    private PublishedWowSnapshot<CarriedItemState>? LocateDiscard(SkillGameSession session, BagItem item, CancellationToken token)
    {
        var current = CapturePublication(TransactionItem, token, item.Id, requireComplete: true);
        return current?.Value.Session == session && current.Value.Item is { } now &&
            (now.Id, now.EntryId, now.Bag, now.Slot) == (item.Id, item.EntryId, item.Bag, item.Slot)
            ? current : null;
    }

    internal Task<bool> TryToggleDiscardWindowAsync(SkillGameSession session, BagItem item, bool open, string key,
        Func<string, CancellationToken, Task> press, CancellationToken token) =>
        TryToggleInventoryWindowAsync(BagUi, session, false, open, key,
            ct => CanHandleBag(session, ct) && LocateDiscard(session, item, ct) != null, press, token);

    private static readonly Channel<EquipmentUi> DiscardUi = new("inventory.discard_ui",
        (source, session, _, token) => ((IWowEquipmentObservationSource)source).ObserveDiscardUi(session, token));

    internal Task<PublishedWowSnapshot<EquipmentUi>?> ReadDiscardUiAsync(SkillGameSession session,
        WowSnapshotStamp? after, CancellationToken token) =>
        ReadPublishedAsync(DiscardUi, token, after: after, expectedSession: session);

    internal Task<PublishedWowSnapshot<CarriedItemState>?> ReadDiscardInventoryAsync(SkillGameSession session,
        WowSnapshotStamp after, CancellationToken token) =>
        ReadPublishedAsync(TransactionItem, token, after.Partition, after: after, expectedSession: session);

    internal async Task<bool> TryDiscardStepAsync(SkillGameSession session, BagFilterSettings filter, BagItem item,
        Rectangle target, WowSnapshotStamp? after,
        Func<WowSnapshotStamp, WowSnapshotStamp, CancellationToken, Task> send, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (item.Name is null || CurrentRules(filter).MatchListedRule(item.Name) != BagRuleKind.Discard ||
                !CanHandleBag(session, token)) return false;
            var generation = _publicationGeneration;
            var bags = LocateDiscard(session, item, token);
            if (bags is null) return false;
            var view = CapturePublication(DiscardUi, token, requireComplete: true);
            if (view is null || generation != _publicationGeneration || view.Value.Session != session ||
                !target.Contains(view.Value.Cursor.Position)) return false;
            var ui = view.Value;
            if (after is null)
            {
                if (ui.Blocked || !ui.IsHovering(item, target, forDiscard: true)) return false;
            }
            else if (!view.Stamp.IsAfter(after.Value) || !ui.HoldingItem) return false;
            token.ThrowIfCancellationRequested();
            await send(view.Stamp, bags.Stamp, token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryConfirmDiscardAsync(SkillGameSession session, WowSnapshotStamp after,
        Func<CancellationToken, Task> click, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var view = CapturePublication(DiscardUi, token, requireComplete: true);
            if (view is null || !view.Stamp.IsAfter(after) || view.Value.Session != session ||
                view.Value.Discard is not { CanConfirm: true } prompt ||
                !prompt.Bounds.Contains(view.Value.Cursor.Position)) return false;
            token.ThrowIfCancellationRequested();
            await click(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }
}
