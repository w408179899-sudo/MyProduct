using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal static class AuctionDeparture
{
    internal static async Task<bool> CanVisitAsync(IAuctionInventorySession inventory, SkillGameSession session,
        BagFilterSettings filter, IAppLogger logger, CancellationToken token) =>
        await CheckAsync(inventory, session, filter, logger, token).ConfigureAwait(false) == true;

    // A missing inventory sample cannot establish that the bag has no candidates.
    internal static async Task<bool?> CheckAsync(IAuctionInventorySession inventory, SkillGameSession session,
        BagFilterSettings filter, IAppLogger logger, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var initial = inventory.CurrentAuctionRules(filter);
            if (!initial.HasAuctionRules)
                return Skip("no_auction_rules");
            var bag = await (initial.AllAuction ? inventory.ReadQualityListingAsync(session, token) :
                inventory.ReadListingInventoryAsync(session, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (bag is null) return Skip("inventory_unavailable");
            var rules = inventory.CurrentAuctionRules(filter);
            var count = bag.Items.Count(rules.CanAuctionAtLowestPrice);
            if (count == 0) return Skip("no_listable_items");
            logger.Info("maintenance.auction.departure", new Dictionary<string, object?>
                { ["processId"] = session.ProcessId, ["candidates"] = count });
            return true;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is TimeoutException or IOException or InvalidOperationException or InvalidDataException)
        {
            return Skip("inventory_unavailable", error);
        }

        bool? Skip(string reason, Exception? error = null)
        {
            var fields = new Dictionary<string, object?>
                { ["processId"] = session.ProcessId, ["reason"] = reason, ["detail"] = error?.Message };
            if (error is null) logger.Info("maintenance.auction.skipped", fields);
            else logger.Warn("maintenance.auction.skipped", fields);
            return reason == "inventory_unavailable" ? null : false;
        }
    }
}
