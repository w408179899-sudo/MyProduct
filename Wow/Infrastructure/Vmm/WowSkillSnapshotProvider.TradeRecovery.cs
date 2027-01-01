using System.Drawing;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    internal IWorkflowStore? TradeStore { get; init; }
    private sealed record TradeIntent(Guid Player, BagItem? Sale = null, ItemDurability[]? Repair = null,
        BagItem? Auction = null, uint Quantity = 0, Rectangle Bounds = default,
        MerchantArrowOffer? Offer = null, QuiverArrowStock? Before = null, uint Merchant = 0, BagItem[]? Junk = null);

    private static string TradeKey(Guid player) => $"trade-{player:N}";

    // Write ahead of the click. Rebuild the confirmation boundary from the new provider,
    // never import an old generation, version, pointer or cursor as a current observation.
    private void JournalTrade(TradeTrace trace)
    {
        if (TradeStore is null) return;
        var player = trace.Player;
        var intent = trace switch
        {
            _ when _pendingSale?.Trace == trace => new TradeIntent(player, Sale: _pendingSale.Item, Junk: _pendingSale.Junk),
            _ when _pendingRepair?.Trace == trace => new TradeIntent(player, Repair: _pendingRepair.Damaged),
            _ when _pendingAuction?.Trace == trace => new TradeIntent(player, Auction: _pendingAuction.Item,
                Quantity: _pendingAuction.Quantity, Bounds: _pendingAuction.Opened.Window),
            _ => throw new InvalidOperationException("交易尚未登记。")
        };
        TradeStore.Save(TradeKey(player), intent);
    }

    // The same worker can lose the module and acquire it again between two ticks.
    // Re-arm the confirmation before any input is allowed in the replacement session.
    private void RestorePendingTrade(SkillGameSession expected, TradeIntent intent)
    {
        if (intent.Player != expected.Player) throw new InvalidDataException("交易记录与当前角色不符。");
        if (intent.Auction is { } auction)
            _pendingAuction = new(new("maintenance.auction", expected, TransactionItem,
                PublicationBoundary(TransactionItem, auction.Id), auction, intent.Quantity),
                new(expected, new(default, default), intent.Bounds, false), auction, intent.Quantity);
        else if (intent.Junk is { Length: > 0 } junk)
            _pendingSale = new(new("maintenance.sale", expected, Inventory,
                PublicationBoundary(Inventory), junk[0]), junk[0], junk);
        else if (intent.Sale is { } sale)
            _pendingSale = new(new("maintenance.sale", expected, TransactionItem,
                PublicationBoundary(TransactionItem, sale.Id), sale), sale);
        else if (intent.Repair is { Length: > 0 } damaged)
            _pendingRepair = new(new("maintenance.repair", expected, RepairResult,
                PublicationBoundary(RepairResult, Guid.NewGuid())), damaged, damaged.Select(x => x.Id).ToHashSet());
        else if (intent.Offer is { } offer && intent.Before is { } before)
            _pendingArrowPurchase = new(expected, intent.Merchant, offer, before,
                PublicationBoundary(QuiverArrows), Environment.TickCount64);
        else throw new InvalidDataException("无法识别待核对的交易。");
        logger.Info("maintenance.trade.restored");
    }

    internal async Task<SkillGameSession?> PublishedTradeSessionAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return HasPendingTrade() && GetPublication(Character) is { } current &&
                current.Stamp.Generation == _publicationGeneration ? current.Value.Session : null;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> ReconcileTradeAsync(SkillGameSession expected, CancellationToken token, bool wait = true)
    {
        if (TradeStore is null && !HasPendingTrade()) return true;
        if (wait) return await ReconcileCoreAsync(expected, token, wait).ConfigureAwait(false);
        // Bound both the initial device wait and the single observation, including on worker startup.
        var trace = Volatile.Read(ref _pendingSale)?.Trace ?? Volatile.Read(ref _pendingRepair)?.Trace;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HuntReadTimeout);
        try { return await ReconcileCoreAsync(expected, deadline.Token, wait).ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            if (trace is not null) Interlocked.Exchange(ref trace.Interrupted, 1);
            logger.Warn("maintenance.trade.recheck_timeout", new Dictionary<string, object?>
                { ["processId"] = expected.ProcessId, ["timeoutMs"] = HuntReadTimeout.TotalMilliseconds });
            return false;
        }
    }

    private async Task<bool> ReconcileCoreAsync(SkillGameSession expected, CancellationToken token, bool wait)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!HasPendingTrade())
            {
                var intent = TradeStore?.Read<TradeIntent>(TradeKey(expected.Player));
                if (intent is null) return true;
                if (_session != expected || intent.Player != expected.Player) return false;
                RestorePendingTrade(expected, intent);
            }
            else if (_session != expected) return false;
            if (!wait) Volatile.Write(ref _deferredTrade, CurrentTrade);
        }
        finally { _gate.Release(); }

        if (_pendingAuction is not null)
        {
            await ConfirmPendingAuctionAsync(expected, token, wait: false).ConfigureAwait(false);
            return !HasPendingTrade() && TradeStore?.Read<TradeIntent>(TradeKey(expected.Player)) is null;
        }
        if (_pendingSale is not null)
            return await ConfirmPendingSaleAsync(token, wait: wait).ConfigureAwait(false) is
                { Outcome: SaleOutcome.Confirmed or SaleOutcome.Skipped };
        if (_pendingRepair is not null)
        {
            await ConfirmPendingRepairAsync(token, wait: wait).ConfigureAwait(false);
            // Reconciliation can finish without a successful repair. Let maintenance recheck actual durability.
            return !HasPendingTrade() && TradeStore?.Read<TradeIntent>(TradeKey(expected.Player)) is null;
        }
        return await ConfirmPendingArrowPurchaseAsync(token, wait: wait).ConfigureAwait(false) is { Stock: not null };
    }
}
