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

    private static readonly Channel<DiscardCandidates> PricedDiscardList = new("inventory.discard_prices",
        (source, session, _, token) =>
        {
            var inventory = ((IWowInventoryObservationSource)source).ObserveBagInventory(session, token);
            return new(new(inventory.Value.Items.Where(i => !string.IsNullOrEmpty(i.Name))
                .Select(i => inventory.UnobservedBagDetails.Contains(i.Id) || inventory.UnobservedBagPrices.Contains(i.Id)
                    ? i with { VendorSellPriceCopper = null } : i).ToArray()), true);
        });

    internal async Task<BagItem[]?> ReadDiscardCandidatesAsync(SkillGameSession session, CancellationToken token,
        bool includePrices = false, bool continueBatch = false)
    {
        var channel = includePrices ? PricedDiscardList : DiscardList;
        return (await TryOptionalBagScanAsync(channel, session, token, continueBatch).ConfigureAwait(false))?.Value.Items;
    }

    // Candidate discovery can wait for another tick. Never queue behind another
    // device operation, reuse an earlier candidate list or poll a missing page.
    private async Task<PublishedWowSnapshot<T>?> TryOptionalBagScanAsync<T>(Channel<T> channel,
        SkillGameSession session, CancellationToken token, bool continueBatch = false) where T : class
    {
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false)) return null;
        try
        {
            if (continueBatch && (_session != session || !CanHandleBag(session, token))) return null;
            var before = _publicationVersion;
            var current = CapturePublication(channel, token, requireComplete: true);
            token.ThrowIfCancellationRequested();
            return _session == session && current is not null && current.Stamp.Version > before &&
                current.Stamp.Generation == _publicationGeneration ? current : null;
        }
        finally { _gate.Release(); }
    }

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
        Func<WowSnapshotStamp, WowSnapshotStamp, CancellationToken, Task> send, CancellationToken token,
        int? playerLevel, bool automatic = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (item.Name is null || !CanHandleBag(session, token)) return false;
            var generation = _publicationGeneration;
            var rules = CurrentRules(filter);
            if (!rules.CanDiscard(playerLevel)) return false;
            if (automatic)
            {
                if (!PoorItemBatch.Eligible(item, rules, playerLevel) ||
                    Capture(PricedDiscardList, token, requireComplete: true)?.Items.Any(now =>
                        (now.Id, now.EntryId, now.Bag, now.Slot, now.Name) == (item.Id, item.EntryId, item.Bag, item.Slot, item.Name) &&
                        PoorItemBatch.Eligible(now, rules, playerLevel)) != true) return false;
            }
            else if (rules.MatchListedRule(item.Name) != BagRuleKind.Discard) return false;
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

    internal async Task<bool> TryCancelQuestDiscardAsync(SkillGameSession session, WowSnapshotStamp after,
        ulong dialog, Func<CancellationToken, Task<bool>> escape, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var view = CapturePublication(DiscardUi, token, requireComplete: true);
            return view is not null && view.Stamp.IsAfter(after) && view.Value.Session == session &&
                view.Value.Discard is { Kind: "DELETE_QUEST_ITEM" } prompt && prompt.Dialog == dialog &&
                await escape(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryConfirmDiscardAsync(SkillGameSession session, WowSnapshotStamp after,
        Func<CancellationToken, Task> click, CancellationToken token, bool ordinaryOnly = false)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var view = CapturePublication(DiscardUi, token, requireComplete: true);
            if (view is null || !view.Stamp.IsAfter(after) || view.Value.Session != session ||
                view.Value.Discard is not { CanConfirm: true } prompt ||
                (ordinaryOnly && prompt.Kind != "DELETE_ITEM") || !prompt.Bounds.Contains(view.Value.Cursor.Position)) return false;
            token.ThrowIfCancellationRequested();
            await click(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }
}
