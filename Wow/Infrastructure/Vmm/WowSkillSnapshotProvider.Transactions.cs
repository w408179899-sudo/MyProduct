using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record CarriedItemState(SkillGameSession Session, Guid Id, BagItem? Item);

internal interface IWowTransactionObservationSource
{
    SkillObservation<CarriedItemState> ObserveCarriedItem(SkillGameSession session, Guid id, CancellationToken token);
    SkillObservation<RepairInventory> ObserveRepairResult(SkillGameSession session, IReadOnlySet<Guid> damaged, CancellationToken token);
}

internal enum SaleOutcome { Unconfirmed, Confirmed, Skipped }
internal sealed record SaleConfirmation(BagItem Item, SaleOutcome Outcome);

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<CarriedItemState> TransactionItem = new("inventory.transaction_item",
        (source, session, id, token) => ((IWowTransactionObservationSource)source).ObserveCarriedItem(session, id, token), Partitioned: true);
    private static readonly Channel<RepairInventory> RepairResult = new("inventory.repair_result", null, Partitioned: true);
    private const int TradeConfirmationIntervalMs = 80;
    private const int TradeProgressIntervalMs = 3_000;
    private const int TradeNoChangeMs = 5_000;
    internal event Action? TradeConfirmed;
    private PendingSale? _pendingSale;
    private PendingRepair? _pendingRepair;
    private PendingAuction? _pendingAuction;

    internal async Task<SaleConfirmation?> ConfirmPendingSaleAsync(CancellationToken token,
        Func<CancellationToken, Task>? checkTrading = null, bool wait = true)
    {
        if (Volatile.Read(ref _pendingSale) is not { } pending) return null;
        var skipped = new SaleConfirmation(pending.Item, SaleOutcome.Skipped);
        return await ConfirmTradeAsync(pending.Trace, () => _pendingSale == pending, Observe,
            () => _pendingSale = null, token, checkTrading, wait, finishOnNoChange: false).ConfigureAwait(false)
            ?? new(pending.Item, SaleOutcome.Unconfirmed);

        TradeSample<SaleConfirmation> Observe()
        {
            var current = ReadTradeResult(TransactionItem, pending.Trace.Stamp, token);
            if (current is null) return new(Missing: "item_inventory");
            if (current.Value.Item is not { } item)
                return new(new(pending.Item, SaleOutcome.Confirmed), Version: current.Stamp.Version, Quantity: 0);
            var original = pending.Item;
            var unchanged = item.Id == original.Id && item.EntryId == original.EntryId && item.Bag == original.Bag &&
                item.Slot == original.Slot && item.Quantity == original.Quantity;
            return new(Version: current.Stamp.Version, Quantity: item.Quantity,
                UnchangedResult: unchanged ? skipped : null);
        }
    }

    internal async Task<bool?> ConfirmPendingRepairAsync(CancellationToken token,
        Func<CancellationToken, Task>? checkTrading = null, bool wait = true)
    {
        if (Volatile.Read(ref _pendingRepair) is not { } pending) return null;
        return await ConfirmTradeAsync(pending.Trace, () => _pendingRepair == pending, Observe,
            () => _pendingRepair = null, token, checkTrading, wait).ConfigureAwait(false) is not null;

        TradeSample<RepairInventory> Observe()
        {
            var current = ReadTradeResult(RepairResult, pending.Trace.Stamp, token);
            if (current is null) return new(Missing: "item_durability");
            ItemDurability? unresolved = null;
            uint? observedDurability = null;
            var unresolvedCount = 0;
            foreach (var before in pending.Damaged)
            {
                var after = current.Value.Items.FirstOrDefault(item => item.Id == before.Id);
                if (after is not null && after.Current == before.Maximum && after.Maximum == before.Maximum) continue;
                unresolvedCount++;
                if (unresolved is not null) continue;
                unresolved = before;
                observedDurability = after?.Current;
            }
            return new(unresolved is null ? current.Value : null, Version: current.Stamp.Version, ItemId: unresolved?.Id,
                Durability: observedDurability, Maximum: unresolved?.Maximum, UnresolvedCount: unresolvedCount);
        }
    }

    private PublishedWowSnapshot<T>? ReadTradeResult<T>(Channel<T> channel, WowSnapshotStamp stamp, CancellationToken token)
        where T : class
    {
        var current = CapturePublication(channel, token, stamp.Partition, requireComplete: true);
        return current is not null && current.Stamp.IsAfter(stamp) ? current : null;
    }

    private async Task DispatchTradeAsync(TradeTrace trace, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        JournalTrade(trace);
        try { await dispatch(token).ConfigureAwait(false); }
        catch
        {
            logger.Warn(trace.Operation + ".dispatch_unverified", trace.Fields());
            throw;
        }
        logger.Info(trace.Operation + ".submitted", trace.Fields());
    }

    private async Task<T?> ConfirmTradeAsync<T>(TradeTrace trace, Func<bool> isPending, Func<TradeSample<T>> observe,
        Action clear, CancellationToken token, Func<CancellationToken, Task>? checkTrading = null,
        bool wait = true, bool finishOnNoChange = true) where T : class
    {
        var nextSafetyCheck = Environment.TickCount64 + 1_000;
        TradeSample<T> sample = default;
        try
        {
            while (true)
            {
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (!isPending()) return null;
                    var started = Environment.TickCount64;
                    sample = observe();
                    var now = Environment.TickCount64;
                    trace.CaptureMs += now - started;
                    trace.Attempts++;
                    if (sample.Missing is not null) trace.Missed++;
                    if (_publicationGeneration != trace.Stamp.Generation) return Finish("session_changed");
                    if (sample.Result is not null) return Finish("confirmed", sample.Result);
                    if (sample.RetireAfterManualStart)
                    {
                        // The original stock is gone. Release the journal without reporting a successful listing.
                        TradeStore?.Clear(TradeKey(trace.Player));
                        return Finish("manual_restart_inventory_deducted");
                    }
                    if (sample.Missing is not null || (!finishOnNoChange && sample.UnchangedResult is null)) trace.UnchangedSince = null;
                    else
                    {
                        var observed = (sample.Quantity, sample.ItemId, sample.Durability, sample.UnresolvedCount);
                        if (observed != trace.LastObserved) trace.UnchangedSince = now;
                        else trace.UnchangedSince ??= now;
                        trace.LastObserved = observed;
                    }
                    if (now - trace.UnchangedSince >= TradeNoChangeMs)
                    {
                        if (sample.UnchangedResult is { } skipped)
                            return Finish("skipped_unchanged", skipped, confirmed: false);
                        if (finishOnNoChange && TradeStore is null) return Finish("no_confirmed_change");
                    }
                    if (now >= trace.NextReportAt)
                    {
                        logger.Warn(trace.Operation + ".confirmation_waiting", Details("pending"));
                        trace.NextReportAt = now + TradeProgressIntervalMs;
                    }
                    if (!wait) return null;

                    T? Finish(string outcome, T? result = null, bool confirmed = true)
                    {
                        if (result is not null) TradeStore?.Clear(TradeKey(trace.Player));
                        if (isPending()) clear();
                        if (result is not null && confirmed) TradeConfirmed?.Invoke();
                        _published.Remove((trace.Channel, trace.Stamp.Partition));
                        logger.Info(trace.Operation + ".confirmation_finished", Details(outcome));
                        return result;
                    }

                }
                finally { _gate.Release(); }

                if (checkTrading is not null && Environment.TickCount64 >= nextSafetyCheck)
                {
                    await checkTrading(token).ConfigureAwait(false);
                    nextSafetyCheck = Environment.TickCount64 + 1_000;
                }
                await Task.Delay(TradeConfirmationIntervalMs, token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or MerchantTradingPausedException)
        {
            logger.Warn(trace.Operation + ".confirmation_wait_paused",
                Details(error is MerchantTradingPausedException ? "trading_paused" : "wait_cancelled"));
            throw;
        }

        Dictionary<string, object?> Details(string outcome)
        {
            var fields = trace.Fields(outcome);
            fields["snapshotVersion"] = sample.Version;
            fields["observedItemQuantity"] = sample.Quantity;
            fields["unresolvedItemId"] = sample.ItemId;
            fields["observedDurability"] = sample.Durability;
            fields["expectedDurability"] = sample.Maximum;
            fields["unresolvedItems"] = sample.UnresolvedCount;
            fields["waitingFor"] = sample.Result is null && !sample.RetireAfterManualStart ? sample.Missing ?? sample.WaitingFor : null;
            fields["draftClearedVersion"] = sample.DraftClearedVersion;
            return fields;
        }
    }

    private sealed class TradeTrace(string operation, SkillGameSession session, object channel, WowSnapshotStamp stamp,
        BagItem? item = null, uint? quantity = null, uint? merchant = null, int? damaged = null, long? totalCopper = null)
    {
        private readonly long _started = Environment.TickCount64;
        internal Guid Player => session.Player;
        internal string Operation { get; } = operation;
        internal object Channel { get; } = channel;
        internal WowSnapshotStamp Stamp { get; } = stamp;
        internal long NextReportAt { get; set; } = Environment.TickCount64 + TradeProgressIntervalMs;
        internal long? UnchangedSince { get; set; }
        internal (uint? Quantity, Guid? Item, uint? Durability, int? Unresolved) LastObserved { get; set; }
        internal int Attempts { get; set; }
        internal int Missed { get; set; }
        internal long CaptureMs { get; set; }

        internal Dictionary<string, object?> Fields(string? outcome = null) => new()
        {
            ["processId"] = session.ProcessId, ["mapId"] = session.Map, ["channel"] = Stamp.Channel,
            ["sessionGeneration"] = Stamp.Generation, ["submittedVersion"] = Stamp.Version, ["partitionId"] = Stamp.Partition,
            ["merchantEntryId"] = merchant,
            ["itemId"] = item?.Id, ["entryId"] = item?.EntryId, ["item"] = item?.Name, ["bag"] = item?.Bag, ["slot"] = item?.Slot,
            ["beforeItemQuantity"] = item?.Quantity, ["quantity"] = quantity, ["damagedItems"] = damaged, ["totalCopper"] = totalCopper,
            ["expectedItemQuantity"] = item is not null && quantity is { } submitted ? item.Quantity - submitted : null,
            ["unitCopper"] = totalCopper is not null && quantity is > 0 ? totalCopper / quantity : null,
            ["elapsedMs"] = Environment.TickCount64 - _started, ["captures"] = Attempts, ["missedCaptures"] = Missed,
            ["captureMs"] = CaptureMs, ["outcome"] = outcome
        };
    }

    private readonly record struct TradeSample<T>(T? Result = null, string? Missing = null, long? Version = null,
        uint? Quantity = null, Guid? ItemId = null, uint? Durability = null, uint? Maximum = null, long? DraftClearedVersion = null,
        string? WaitingFor = null, int? UnresolvedCount = null, T? UnchangedResult = null, bool RetireAfterManualStart = false)
        where T : class;

    private sealed record PendingSale(TradeTrace Trace, BagItem Item);
    private sealed record PendingRepair(TradeTrace Trace, ItemDurability[] Damaged, IReadOnlySet<Guid> Ids);
    private sealed record PendingAuction(TradeTrace Trace, AuctionWindowUi Opened, BagItem Item, uint Quantity)
    {
        internal long? DraftClearedVersion { get; set; }
    }
}
