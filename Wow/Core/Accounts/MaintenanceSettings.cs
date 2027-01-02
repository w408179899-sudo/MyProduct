using System.Text.Json.Serialization;
using Wow.Core.Inventory;
using Wow.Core.Paths;

namespace Wow.Core.Accounts;

internal sealed record MaintenanceSettings
{
    internal const int MaximumArrowRestockThreshold = 128_000;
    internal const int DefaultTaxiDistanceThreshold = 800;
    public bool Enabled { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? SchemeId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FixedCity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StopAfterBagHearthstone { get; init; }
    public bool UseCityHearthstone { get; init; }
    internal const int MaxCityBuffMinutes = 9999;
    public bool CityBuffEnabled { get; init; }
    public int CityBuffMinutes { get; init; } = 60;
    internal CityRoute? City => CityRoute.Find(FixedCity, CleanupNpc?.EntryId, AuctionNpc);
    public CleanupNpcBinding? CleanupNpc { get; init; }
    public CleanupNpcBinding? RepairNpc { get; init; }
    public CleanupNpcBinding? ArrowNpc { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CleanupNpcBinding? AuctionNpc { get; init; }
    public int ArrowRestockThreshold { get; init; } = QuiverArrowStock.StackSize;
    public int TaxiDistanceThreshold { get; init; } = DefaultTaxiDistanceThreshold;
    public BagFilterSettings BagFilter { get; init; } = new();

    internal MaintenanceSettings Normalize() => MaintenanceNpcSettings.From(this).Normalize().ApplyTo(this with
    {
        CityBuffMinutes = Math.Clamp(CityBuffMinutes, 1, MaxCityBuffMinutes),
        SchemeId = SchemeId == Guid.Empty ? null : SchemeId,
        TaxiDistanceThreshold = TaxiDistanceThreshold > 0 ? TaxiDistanceThreshold : DefaultTaxiDistanceThreshold,
        BagFilter = (BagFilter ?? new()).Normalize()
    });
}

[JsonConverter(typeof(JsonStringEnumConverter<AuctionPriceMode>))]
internal enum AuctionPriceMode { LowestAuction = 1, Manual, SearchThenEnter }

internal enum BagRuleKind { Keep, Sell, Discard, Auction }

internal sealed record BagFilterSettings
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    public bool AllAuction { get; init; }
    public int PoorPercent { get; init; } = 99;
    public int CommonPercent { get; init; } = 99;
    public int UncommonPercent { get; init; } = 99;
    internal bool HasAuctionRules => AllAuction || Auction is { Count: > 0 };
    public bool SellWhiteEquipment { get; init; }
    public bool SellGreenEquipment { get; init; }
    internal const int MaximumDiscardLevel = 255;
    public bool DiscardMinLevelEnabled { get; init; } = true;
    public bool AutoDiscardPoor { get; init; } = true;
    public int DiscardMinLevel { get; init; } = 4;
    internal bool CanDiscard(int? level) => level is > 0 && (!DiscardMinLevelEnabled || level >= DiscardMinLevel);
    internal bool CanAutoDiscardPoor(int? level) => AutoDiscardPoor && level >= 4 && CanDiscard(level);
    public IReadOnlyList<string> Keep { get; init; } = [];
    public IReadOnlyList<string> Sell { get; init; } = [];
    public IReadOnlyList<string> Discard { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Auction { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, AuctionPriceMode>? AuctionPriceModes { get; init; }

    internal BagFilterSettings Normalize()
    {
        var sell = NonemptyNames(Sell).Distinct(Names).ToArray();
        var discard = NonemptyNames(Discard).Distinct(Names).ToArray();
        var keep = NonemptyNames(Keep).Concat(sell.Intersect(discard, Names)).Distinct(Names).ToArray();
        var auction = NonemptyNames(Auction).Except(keep, Names).Except(discard, Names).ToArray();
        return this with
        {
            PoorPercent = Math.Clamp(PoorPercent, 80, 100),
            CommonPercent = Math.Clamp(CommonPercent, 80, 100),
            UncommonPercent = Math.Clamp(UncommonPercent, 80, 100),
            DiscardMinLevel = Math.Clamp(DiscardMinLevel, 1, MaximumDiscardLevel),
            Keep = keep,
            Sell = sell.Except(keep, Names).Except(auction, Names).ToArray(),
            Discard = discard.Except(keep, Names).ToArray(),
            Auction = auction.Length > 0 ? auction : null,
            AuctionPriceModes = NormalizeAuctionPriceModes(auction)
        };
    }

    private IReadOnlyDictionary<string, AuctionPriceMode>? NormalizeAuctionPriceModes(string[] auction)
    {
        if (auction.Length == 0) return null;
        var modes = new Dictionary<string, AuctionPriceMode>(Names);
        if (AuctionPriceModes is { } configured)
        {
            foreach (var (itemName, mode) in configured)
            {
                if (Enum.IsDefined(mode)) modes.TryAdd(itemName.Trim(), mode);
            }
        }
        return auction.ToDictionary(itemName => itemName,
            itemName => modes.GetValueOrDefault(itemName, AuctionPriceMode.LowestAuction), Names);
    }

    internal bool CanSell(BagItem item) => item.HasNoVendorValue != true && MatchesSaleRule(item);

    internal bool MatchesSaleRule(BagItem item) => !AllAuction && item.Name is { } name &&
        MatchSaleExclusion(name) is null &&
        (item.Quality == ItemQuality.Poor || SellWhiteEquipment && item is { Quality: ItemQuality.Common, IsEquipment: true } ||
            SellGreenEquipment && item is { Quality: ItemQuality.Uncommon, IsEquipment: true } ||
            MatchesName(name, Sell));

    internal int? DiscountPercent(BagItem item) =>
        AllAuction && !string.IsNullOrWhiteSpace(item.Name) && MatchSaleExclusion(item.Name) is null
            ? item.Quality switch
            {
                ItemQuality.Poor => PoorPercent,
                ItemQuality.Common => CommonPercent,
                ItemQuality.Uncommon => UncommonPercent,
                _ => null
            } : null;

    internal bool CanAuctionAtLowestPrice(BagItem item) => DiscountPercent(item) is not null || item.Name is { } name &&
        MatchSaleExclusion(name) == BagRuleKind.Auction && (AuctionPriceModes is null || !AuctionPriceModes.Any(mode =>
            mode.Value != AuctionPriceMode.LowestAuction && Names.Equals(name, mode.Key.Trim())));

    internal BagRuleKind? MatchListedRule(string name) => MatchSaleExclusion(name) ??
        (MatchesName(name, Sell) ? BagRuleKind.Sell : null);

    private BagRuleKind? MatchSaleExclusion(string name)
    {
        if (MatchesName(name, Keep)) return BagRuleKind.Keep;
        if (MatchesName(name, Discard)) return BagRuleKind.Discard;
        if (MatchesName(name, Auction)) return BagRuleKind.Auction;
        return null;
    }

    private static bool MatchesName(string name, IEnumerable<string>? itemNames) =>
        NonemptyNames(itemNames).Contains(name, Names);

    private static IEnumerable<string> NonemptyNames(IEnumerable<string>? names) =>
        (names ?? []).Select(name => name?.Trim()).OfType<string>().Where(name => name.Length > 0);
}
