using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<BagInventory> UsableBagItems = new("inventory.usable_items", null);
    private static readonly Channel<CarriedItemState> UsableBagSlot = new("inventory.usable_slot",
        (source, session, id, token) =>
        {
            var sample = ((IWowBagUseSource)source).ObserveUsableItems(session, 0, id, token);
            return new(new(session, id, sample.Value.Items.SingleOrDefault()), sample.Complete);
        }, Partitioned: true);

    internal async Task<BagInventory?> ReadUsableItemsAsync(SkillGameSession session, uint entry, CancellationToken token)
    {
        var source = (IWowBagUseSource)reader;
        var result = await ReadPublishedAsync(UsableBagItems, token, expectedSession: session, requireFresh: true,
            action: new(Assemble: (_, sample) => sample,
                Observe: (_, scope, ct) => source.ObserveUsableItems(scope, entry, Guid.Empty, ct))).ConfigureAwait(false);
        return result?.Value;
    }

    private bool VerifyBagItem(SkillGameSession session, BagItem item, CancellationToken token)
    {
        if (item.Id == Guid.Empty || string.IsNullOrWhiteSpace(item.Name)) return false;
        try
        {
            return Capture(UsableBagSlot, token, requireComplete: true, partition: item.Id) is { Item: { } now } current &&
                current.Session == session && now.Id == item.Id && now.EntryId == item.EntryId &&
                now.Bag == item.Bag && now.Slot == item.Slot && now.Quantity == item.Quantity && now.Name == item.Name;
        }
        finally { _published.Remove((UsableBagSlot, item.Id)); }
    }
}
