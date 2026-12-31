using Wow.Core.Paths;

namespace Wow.Core.Accounts;

internal sealed record AuctionFavorite(string Item, int ItemId, string Category, string Subcategory, long MaxCopper, int Quantity)
{
    internal bool SameItem(AuctionFavorite other) => ItemId > 0 && other.ItemId > 0
        ? ItemId == other.ItemId
        : Item == other.Item && Category == other.Category && Subcategory == other.Subcategory;

    public override string ToString() => $"{Item} × {Quantity}  ·  {AuctionMaterial.Money(MaxCopper)}";
}

internal sealed record AuctionMailboxBinding(uint MapId, uint EntryId, HuntRoutePoint Position);

internal sealed record AuctionScanSettings(string Item = "魔纹布", long MaxCopper = 1, string Category = "杂货", string Subcategory = "布料",
    int TimeoutSeconds = 2, int Quantity = 1, bool RetryUncharged = false, int ItemId = 0)
{
    internal const int MaxQuantity = 20000;
    internal const int MinPeriodMs = 10, MaxPeriodMs = 200, DefaultPeriodMs = 23;
    public int PurchaseIntervalMs { get; init; } = DefaultPeriodMs;
    public bool OneKeyPurchase { get; init; }
    public string PurchaseKey { get; init; } = "";
    public bool HourlyService { get; init; } = true;
    public long ReserveCopper { get; init; } = 2000;
    public AuctionMailboxBinding? Mailbox { get; init; }
    public CleanupNpcBinding? AuctionNpc { get; init; }

    internal AuctionScanSettings Normalize() => this with
    {
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 1, 60),
        PurchaseIntervalMs = Math.Clamp(PurchaseIntervalMs, MinPeriodMs, MaxPeriodMs),
        Quantity = Math.Clamp(Quantity, 1, MaxQuantity),
        ItemId = Math.Max(0, ItemId),
        Item = Item?.Trim() ?? "",
        MaxCopper = Math.Clamp(MaxCopper, 0, 9999999999),
        ReserveCopper = Math.Clamp(ReserveCopper, 0, 9999999999),
        Category = Category?.Trim() ?? "",
        Subcategory = Subcategory?.Trim() ?? ""
    };

    internal bool BelowReserve(ulong balance) => balance < (ulong)ReserveCopper;

    internal bool Allows(string name, long copper, int quantity) =>
        !string.IsNullOrWhiteSpace(Item) && name == Item && quantity == 1 && copper > 0 && copper <= MaxCopper;
}
