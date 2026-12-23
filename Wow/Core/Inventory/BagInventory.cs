using System.Collections.Immutable;
using Wow.Core.Skills;

namespace Wow.Core.Inventory;

internal enum ItemQuality : byte
{
    Poor, Common, Uncommon, Rare, Epic, Legendary, Artifact, Heirloom, Token
}

internal sealed record BagItem(Guid Id, uint EntryId, string? Name, int Bag, string? BagName, int Slot, uint Quantity)
{
    public ItemQuality? Quality { get; init; }
    public bool? IsEquipment { get; init; }
    public bool? HasNoVendorValue { get; init; }
    public uint? VendorSellPriceCopper { get; init; }
}

internal sealed record BagInventory(BagItem[] Items);

internal sealed record MerchantWallet(SkillGameSession Session, ulong Copper);

internal sealed record QuiverArrowStack(uint EntryId, uint Quantity)
{
    internal Guid Id { get; init; }
    internal int Bag { get; init; }
    internal int Slot { get; init; }
}

internal sealed record QuiverArrowStock(long Quantity, int SlotCount = 0, int FreeSlots = 0)
{
    internal const int StackSize = 200;
    internal const uint LightShot = 2516;
    public bool ForGun { get; init; }
    internal bool Accepts(uint entry) => entry != 7005 && (entry == LightShot) == ForGun;
    public int Capacity => SlotCount * StackSize;
    public ImmutableArray<QuiverArrowStack> Stacks { get; init; } = [];

    internal long QuantityOf(uint entryId) => Stacks.Where(stack => stack.EntryId == entryId).Sum(stack => (long)stack.Quantity);

    internal int SpaceFor(uint entryId) => FreeSlots * StackSize +
        Stacks.Where(stack => stack.EntryId == entryId).Sum(stack => StackSize - (int)stack.Quantity);
}

internal enum RepairOutcome { Skipped, Repaired, Interrupted, Unconfirmed, Unavailable }
internal enum ArrowSupplyOutcome { Skipped, Full, NoOffer, Interrupted, Unconfirmed, NoFreeSlots, InsufficientFunds, StockLimitReached, Unavailable }

internal sealed record AuctionTravelResult(string Auctioneer, string? Failure = null)
{
    internal AuctionListingResult? Listing { get; init; }
}

internal sealed record AuctionListingResult(int Candidates, int Listed, long Quantity, BagItem? Pending = null, string? Failure = null)
{
    internal bool? WindowClosed { get; init; }
}

internal sealed record MerchantSaleResult(int Candidates, BagItem[] Sold, BagItem[] NoVendorValue, BagItem? Unconfirmed)
{
    internal RepairOutcome Repair { get; init; }
    internal ArrowSupplyOutcome Arrows { get; init; }
    internal QuiverArrowStock? Quiver { get; init; }
    internal int ArrowPurchases { get; init; }
    internal int? LowestArrowPriceCopper { get; init; }
    internal AuctionTravelResult? AuctionTravel { get; init; }
}
