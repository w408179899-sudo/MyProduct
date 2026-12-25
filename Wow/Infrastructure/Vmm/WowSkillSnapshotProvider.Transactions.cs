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
internal sealed record SaleConfirmation(BagItem Item, SaleOutcome Outcome, BagItem[]? Junk = null);

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<CarriedItemState> TransactionItem = new("inventory.transaction_item",
        (source, session, id, token) => ((IWowTransactionObservationSource)source).ObserveCarriedItem(session, id, token), Partitioned: true);
    private static readonly Channel<RepairInventory> RepairResult = new("inventory.repair_result", null, Partitioned: true);
    private const int TradeConfirmationIntervalMs = 80;
    private const int TradeProgressIntervalMs = 3_000;
    private const int TradeNoChangeMs = 5_000;
    private const int RepairNoChangeMs = 15_000;
    // Deferred reconciliation normally polls every three seconds.
    private const int RepairMaxSampleGapMs = 5_000;
    internal event Action? TradeConfirmed;
    private PendingSale? _pendingSale;
    private PendingRepair? _pendingRepair;
    private PendingAuction? _pendingAuction;

    // Give one submitted merchant action the initial confirmation window used by Roadhog.
    // A later hunt tick reconciles the original intent. It must never issue another click.
    private static readonly TimeSpan MerchantConfirmationTimeout = TimeSpan.FromSeconds(8);

    private async Task<T?> ConfirmMerchantAsync<T>(object pending, string operation, bool wait,
        Func<CancellationToken, Task<T?>> confirm, CancellationToken token) where T : class
    {
        if (!wait || !InHuntStep) return await confirm(token).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(MerchantConfirmationTimeout);
        try { return await confirm(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            logger.Warn(operation + ".confirmation_deferred", new Dictionary<string, object?>
                { ["timeoutMs"] = MerchantConfirmationTimeout.TotalMilliseconds });
            return null;
        }
        finally
        {
            // Safety checks can also interrupt confirmation. Do not wait for a stuck capture
            // or mark a replacement transaction as deferred after a session change.
            if (ReferenceEquals(CurrentTrade, pending)) Volatile.Write(ref _deferredTrade, pending);
        }
    }

    internal async Task<SaleConfirmation?> ConfirmPendingSaleAsync(CancellationToken token,
        Func<CancellationToken, Task>? checkTrading = null, bool wait = true)
    {
        if (Volatile.Read(ref _pendingSale) is not { } pending) return null;
        var skipped = new SaleConfirmation(pending.Item, SaleOutcome.Skipped, pending.Junk);
        return await ConfirmMerchantAsync(pending, pending.Trace.Operation, wait,
            ct => ConfirmTradeAsync(pending.Trace, () => _pendingSale == pending, () => Observe(ct),
                () => _pendingSale = null, ct, checkTrading, wait), token).ConfigureAwait(false)
            ?? new(pending.Item, SaleOutcome.Unconfirmed, pending.Junk);

        TradeSample<SaleConfirmation> Observe(CancellationToken cancellation)
        {
            if (pending.Junk is { } junk)
            {
                var bags = ReadTradeResult(Inventory, pending.Trace.Stamp, cancellation);
                if (bags is null) return new(Missing: "junk_inventory");
                var remaining = bags.Value.Items.ToDictionary(i => i.Id);
                if (junk.All(i => !remaining.ContainsKey(i.Id)))
                    return new(new(pending.Item, SaleOutcome.Confirmed, junk), Version: bags.Stamp.Version, Quantity: 0);
                return new(Version: bags.Stamp.Version,
                    UnchangedResult: junk.All(i => remaining.GetValueOrDefault(i.Id) == i) ? skipped : null);
            }
            var current = ReadTradeResult(TransactionItem, pending.Trace.Stamp, cancellation);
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
        var result = await ConfirmMerchantAsync(pending, pending.Trace.Operation, wait,
            ct => ConfirmTradeAsync(pending.Trace, () => _pendingRepair == pending, () => Observe(ct),
                () => _pendingRepair = null, ct, checkTrading, wait,
                unchangedMs: TradeStore is null ? TradeNoChangeMs : RepairNoChangeMs), token).ConfigureAwait(false);
        return result is { Repaired: true };

        TradeSample<RepairConfirmation> Observe(CancellationToken cancellation)
        {
            var current = ReadTradeResult(RepairResult, pending.Trace.Stamp, cancellation);
            if (current is null) return new(Missing: "item_durability");
            ItemDurability? unresolved = null;
            uint? observedDurability = null;
            var unresolvedCount = 0;
            var unchanged = pending.Damaged.Length > 0 && current.Value.Items.Length == pending.Damaged.Length;
            foreach (var before in pending.Damaged)
            {
                var after = current.Value.Items.FirstOrDefault(item => item.Id == before.Id);
                unchanged &= after == before;
                if (after is not null && after.Current == before.Maximum && after.Maximum == before.Maximum) continue;
                unresolvedCount++;
                if (unresolved is not null) continue;
                unresolved = before;
                observedDurability = after?.Current;
            }
            return new(unresolved is null ? new RepairConfirmation(true) : null, Version: current.Stamp.Version,
                ItemId: unresolved?.Id, Durability: observedDurability, Maximum: unresolved?.Maximum,
                UnresolvedCount: unresolvedCount, UnchangedResult: unchanged ? new RepairConfirmation(false) : null,
                WaitingFor: unchanged ? "repair_durability_unchanged" : "repair_durability_changed_or_missing");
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
        bool wait = true, int unchangedMs = TradeNoChangeMs) where T : class
    {
        var nextSafetyCheck = Environment.TickCount64 + 1_000;
        TradeSample<T> sample = default;
        ReadTrace? read = null;
        var stage = "poll";
        try
        {
            while (true)
            {
                stage = "poll";
                read = new ReadTrace(trace.Stamp.Channel, trace.Stamp.Partition, trace.Stamp);
                var poll = await ReadOnceAsync(trace.Channel, trace.Stamp.Partition, Poll, token, confirmation: read)
                    .ConfigureAwait(false);
                if (poll.Done || !wait) return poll.Result;

                (bool Done, T? Result) Poll()
                {
                    if (!isPending()) return (true, null);
                    var started = Environment.TickCount64;
                    var current = observe();
                    token.ThrowIfCancellationRequested();
                    sample = current;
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
                    if (Interlocked.Exchange(ref trace.Interrupted, 0) != 0) trace.UnchangedSince = null;
                    // Only a complete match against the original submission can retire an unchanged trade.
                    // Never count a pause between visits, or a replay of the same repair publication.
                    if (sample.Missing is not null || sample.UnchangedResult is null)
                        trace.UnchangedSince = null;
                    else
                    {
                        if (ReferenceEquals(trace.Channel, RepairResult) &&
                            (now - trace.LastSampleAt > RepairMaxSampleGapMs || sample.Version <= trace.LastVersion))
                            trace.UnchangedSince = null;
                        trace.LastSampleAt = now;
                        trace.LastVersion = sample.Version;
                        trace.UnchangedSince ??= now;
                        if (now - trace.UnchangedSince >= unchangedMs)
                            return Finish("skipped_unchanged", sample.UnchangedResult, confirmed: false);
                    }
                    if (now >= trace.NextReportAt)
                    {
                        logger.Warn(trace.Operation + ".confirmation_waiting", Details("pending"));
                        trace.NextReportAt = now + TradeProgressIntervalMs;
                    }
                    return (false, null);

                    (bool, T?) Finish(string outcome, T? result = null, bool confirmed = true)
                    {
                        if (result is not null) TradeStore?.Clear(TradeKey(trace.Player));
                        if (isPending()) clear();
                        if (result is not null && confirmed) TradeConfirmed?.Invoke();
                        if (trace.Stamp.Partition != Guid.Empty) _published.Remove((trace.Channel, trace.Stamp.Partition));
                        logger.Info(trace.Operation + ".confirmation_finished", Details(outcome));
                        return (true, result);
                    }

                }
                if (checkTrading is not null && Environment.TickCount64 >= nextSafetyCheck)
                {
                    stage = "safety_check";
                    await checkTrading(token).ConfigureAwait(false);
                    nextSafetyCheck = Environment.TickCount64 + 1_000;
                }
                stage = "retry_delay";
                await Task.Delay(TradeConfirmationIntervalMs, token).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or MerchantTradingPausedException or HuntSnapshotTimeoutException)
        {
            Interlocked.Exchange(ref trace.Interrupted, 1);
            logger.Warn(trace.Operation + ".confirmation_wait_paused", Details(error switch
            {
                MerchantTradingPausedException => "trading_paused",
                HuntSnapshotTimeoutException => "safety_read_timeout",
                _ => "wait_cancelled"
            }));
            throw;
        }

        Dictionary<string, object?> Details(string outcome)
        {
            var fields = trace.Fields(outcome);
            fields["readId"] = read?.Id;
            fields["confirmationStage"] = stage;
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

    private sealed class TradeTrace(string operation, SkillGameSession session, INamedChannel channel, WowSnapshotStamp stamp,
        BagItem? item = null, uint? quantity = null, uint? merchant = null, int? damaged = null, long? totalCopper = null)
    {
        private readonly long _started = Environment.TickCount64;
        internal Guid Player => session.Player;
        internal string Operation { get; } = operation;
        internal INamedChannel Channel { get; } = channel;
        internal WowSnapshotStamp Stamp { get; } = stamp;
        internal long NextReportAt { get; set; } = Environment.TickCount64 + TradeProgressIntervalMs;
        internal long? UnchangedSince { get; set; }
        // A caller can time out outside the capture gate. Reset the next poll under the gate.
        internal int Interrupted;
        internal long LastSampleAt { get; set; }
        internal long? LastVersion { get; set; }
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

    private sealed record PendingSale(TradeTrace Trace, BagItem Item, BagItem[]? Junk = null);
    private sealed record RepairConfirmation(bool Repaired);
    private sealed record PendingRepair(TradeTrace Trace, ItemDurability[] Damaged, IReadOnlySet<Guid> Ids);
    private sealed record PendingAuction(TradeTrace Trace, AuctionWindowUi Opened, BagItem Item, uint Quantity)
    {
        internal long? DraftClearedVersion { get; set; }
    }
}
