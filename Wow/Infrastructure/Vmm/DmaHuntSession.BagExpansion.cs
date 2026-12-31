using System.Diagnostics;
using Wow.Application.Input;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    private readonly HashSet<(Guid Player, uint EntryId)> _attemptedBagKinds = [];
    private (BagExpansionAttempt Attempt, WowSnapshotStamp Stamp)? _pendingBagExpansion;

    private readonly HashSet<Guid> _unconfirmedOpenItems = [];
    private readonly HashSet<(Guid Player, uint EntryId)> _lockedLootKinds = [];
    private (BagExpansionCandidate Item, WowSnapshotStamp Stamp, long SentAt)? _pendingOpenItem;

    public async Task<BagExpansionResult> TryExpandBagsAsync(HuntWorld world, CancellationToken token, bool fullBag = false)
    {
        if (_pendingBagExpansion is { } previous && previous.Attempt.Before.Session != world.Session)
            _pendingBagExpansion = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        var scan = budget.Token;
        string? openedBags = null;
        var sent = false;
        var skipped = false;
        BagItem? discard = null;
        int? automaticLevel = null;
        try
        {
            if (_pendingBagExpansion is null && _pendingOpenItem is null)
            {
                bool deferred;
                (discard, automaticLevel, deferred) = await FindDiscardAsync(world.Session, world.PlayerLevel, fullBag, scan).ConfigureAwait(false);
                if (deferred) return BagExpansionResult.Deferred;
                if (fullBag && discard is null) return BagExpansionResult.Finished;
            }
            var (bags, loot) = discard is null ? await PrepareExpansionAsync().ConfigureAwait(false) :
                (Array.Empty<BagExpansionCandidate>(), Array.Empty<BagExpansionCandidate>());
            if (skipped) return BagExpansionResult.Skipped;
            if (bags is null || loot is null) return BagExpansionResult.Deferred;
            if (discard is null && bags.Length == 0 && loot.Length == 0) return BagExpansionResult.Finished;

            await ClosePanelAsync(token).ConfigureAwait(false);
            var ui = await snapshots.TryReadBagUiAsync(world.Session, scan).ConfigureAwait(false);
            if (ui is not { Blocked: false } || ui.Session != world.Session) return BagExpansionResult.Deferred;
            await ReleaseCameraAsync().ConfigureAwait(false);
            if (ui.Bags.Length == 0)
            {
                if (ui.BagKey is not { } key || !await Toggle(open: true, key, scan).ConfigureAwait(false))
                    return BagExpansionResult.Deferred;
                openedBags = key;
                ui = await WaitForBagUiAsync(world.Session, view => view.Bags.Length != 0, scan).ConfigureAwait(false);
                if (ui is null) return BagExpansionResult.Deferred;
            }

            if (discard is not null)
            {
                // Keep this window only for the original batch. Recheck each item after its predecessor disappears.
                while (true)
                {
                    var confirmed = await DiscardAsync(world.Session, DiscardRules, discard, ui, scan,
                        world.PlayerLevel, automaticLevel).ConfigureAwait(false);
                    sent |= _discardSubmitted.Contains(discard.Id);
                    if (!confirmed || !_discardBatch.HasMore) break;

                    budget.CancelAfter(TimeSpan.FromSeconds(8));
                    var next = await FindDiscardAsync(world.Session, world.PlayerLevel, fullBag, scan,
                        continueBatch: true).ConfigureAwait(false);
                    if (next.Item is null) break;
                    ui = await snapshots.TryReadBagUiAsync(world.Session, scan).ConfigureAwait(false);
                    if (ui is not { Blocked: false, Bags.Length: > 0 } || ui.Session != world.Session) break;
                    discard = next.Item;
                    automaticLevel = next.AutomaticLevel;
                }
                return sent ? BagExpansionResult.Sent : BagExpansionResult.Deferred;
            }

            var incomplete = false;
            foreach (var candidate in bags.Concat(loot))
            {
                var isLoot = loot.Contains(candidate);
                var kind = (world.Session.Player, candidate.EntryId);
                if (isLoot && _lockedLootKinds.Contains(kind)) continue;
                if (ui.Find(candidate.Bag, candidate.Slot) is not { } slot)
                {
                    incomplete = true;
                    continue;
                }
                await MoveToInventoryControlAsync(world.Session, slot.Bounds, scan).ConfigureAwait(false);
                var hovered = await WaitForBagUiAsync(world.Session, view =>
                    view.Find(candidate.Bag, candidate.Slot) == slot && slot.Bounds.Contains(view.Cursor.Position) &&
                    view.Tooltip.Length != 0 &&
                    AutoEquipRules.CleanTooltipText(view.Tooltip[0].Left) == candidate.Name, scan).ConfigureAwait(false);
                if (hovered is null) return BagExpansionResult.Deferred;
                ui = hovered;
                if (isLoot)
                {
                    if (!BagExpansionRules.CanOpen(candidate.Name, ui.Tooltip, out var locked))
                    {
                        if (locked && _lockedLootKinds.Add(kind))
                            ReportOpen("hunt.item_open.locked_kind", candidate);
                        continue;
                    }
                    if (!await snapshots.TryOpenLootItemAsync(world.Session, candidate, slot.Bounds, async (stamp, cancellation) =>
                        {
                            _pendingOpenItem = (candidate, stamp, Stopwatch.GetTimestamp());
                            sent = true;
                            ReportOpen("hunt.item_open.sent", candidate);
                            await ClickInventoryAsync(InputMouseButton.Right, cancellation).ConfigureAwait(false);
                        }, scan).ConfigureAwait(false)) return BagExpansionResult.Deferred;
                    return BagExpansionResult.Sent;
                }
                if (BagExpansionRules.ReadCapacity(candidate.Name, ui.Tooltip) is null) continue;
                if (!await snapshots.TryInstallBagAsync(world.Session, candidate, slot.Bounds, async (attempt, submitted, cancellation) =>
                    {
                        _attemptedBagKinds.Add((world.Session.Player, attempt.Candidate.EntryId));
                        _pendingBagExpansion = (attempt, submitted);
                        sent = true;
                        Report("hunt.bag_expansion.sent", attempt);
                        await ClickInventoryAsync(InputMouseButton.Right, cancellation).ConfigureAwait(false);
                    }, scan).ConfigureAwait(false)) return BagExpansionResult.Deferred;
                return BagExpansionResult.Sent;
            }
            return incomplete ? BagExpansionResult.Deferred : BagExpansionResult.Finished;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && scan.IsCancellationRequested)
        {
            return sent ? BagExpansionResult.Sent : BagExpansionResult.Deferred;
        }
        catch (MouseMovementTimeoutException)
        {
            return sent ? BagExpansionResult.Sent : BagExpansionResult.Deferred;
        }
        finally
        {
            if (openedBags is not null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await Toggle(open: false, openedBags, cleanup.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cleanup.IsCancellationRequested) { }
            }
        }

        async Task<(BagExpansionCandidate[]?, BagExpansionCandidate[]?)> PrepareExpansionAsync()
        {
            var confirming = _pendingBagExpansion is not null || _pendingOpenItem is not null;
            var publication = await snapshots.TryReadBagExpansionPublicationAsync(world.Session, scan, confirming).ConfigureAwait(false);
            skipped = publication is null && !confirming;
            if (publication?.Value is not { CanEquip: true } inventory || inventory.Session != world.Session) return (null, null);
            if (_pendingBagExpansion is { } pending)
            {
                if (publication.Stamp.Generation == pending.Stamp.Generation)
                {
                    if (!publication.Stamp.IsAfter(pending.Stamp) || !pending.Attempt.ConfirmedBy(inventory))
                        return (null, null);
                    Report("hunt.bag_expansion.confirmed", pending.Attempt);
                }
                _pendingBagExpansion = null;
            }
            _unconfirmedOpenItems.IntersectWith(inventory.CarriedIds);
            if (_pendingOpenItem is { } opening)
            {
                if (publication.Stamp.Generation == opening.Stamp.Generation)
                {
                    if (!publication.Stamp.IsAfter(opening.Stamp)) return (null, null);
                    if (inventory.CarriedIds.Contains(opening.Item.Id))
                    {
                        if (Stopwatch.GetElapsedTime(opening.SentAt) < TimeSpan.FromSeconds(2))
                            return (null, null);
                        _unconfirmedOpenItems.Add(opening.Item.Id);
                        ReportOpen("hunt.item_open.unconfirmed", opening.Item);
                    }
                    else ReportOpen("hunt.item_open.confirmed", opening.Item);
                }
                _pendingOpenItem = null;
            }
            var bags = inventory.HasOpenSlot
                ? inventory.Candidates.Where(item => !_attemptedBagKinds.Contains((world.Session.Player, item.EntryId))).ToArray()
                : [];
            var loot = inventory.CanOpenItems
                ? inventory.OpenableItems.Where(item => !_unconfirmedOpenItems.Contains(item.Id) &&
                    !_lockedLootKinds.Contains((world.Session.Player, item.EntryId))).ToArray()
                : [];
            return (bags, loot);
        }

        async Task<bool> Toggle(bool open, string key, CancellationToken cancellation)
        {
            await _panels.WaitAsync(cancellation).ConfigureAwait(false);
            return await (discard is null
                ? snapshots.TryToggleBagExpansionWindowAsync(world.Session, open, key, PressPanelAsync, cancellation)
                : snapshots.TryToggleDiscardWindowAsync(world.Session, discard, open, key, PressPanelAsync, cancellation))
                .ConfigureAwait(false);
        }

        void ReportOpen(string name, BagExpansionCandidate item) => logger?.Info(name, new Dictionary<string, object?>
        {
            ["item"] = item.Name, ["entryId"] = item.EntryId, ["itemId"] = item.Id, ["bag"] = item.Bag, ["slot"] = item.Slot
        });

        void Report(string name, BagExpansionAttempt attempt) => logger?.Info(name, new Dictionary<string, object?>
        {
            ["item"] = attempt.Candidate.Name, ["entryId"] = attempt.Candidate.EntryId, ["bagSlotsAdded"] = attempt.Slots
        });
    }
}
