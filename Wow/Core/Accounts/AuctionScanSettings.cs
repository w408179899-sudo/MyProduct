namespace Wow.Core.Accounts;

internal sealed record AuctionScanSettings(string Item = "魔纹布", long MaxCopper = 0, string Category = "杂货", string Subcategory = "布料",
    int TimeoutSeconds = 15, int Quantity = 1, bool RetryUncharged = false, int ItemId = 0)
{
    internal AuctionScanSettings Normalize() => this with
    {
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 5, 60),
        Quantity = Math.Clamp(Quantity, 1, 999),
        ItemId = Math.Max(0, ItemId),
        Item = Item?.Trim() ?? "",
        MaxCopper = Math.Clamp(MaxCopper, 0, 9999999999),
        Category = Category?.Trim() ?? "",
        Subcategory = Subcategory?.Trim() ?? ""
    };

    internal bool Allows(string name, long copper, int quantity) =>
        !string.IsNullOrWhiteSpace(Item) && name == Item && quantity == 1 && copper > 0 && copper <= MaxCopper;
}
