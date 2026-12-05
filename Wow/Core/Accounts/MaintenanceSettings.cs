using Wow.Core.Inventory;
using Wow.Core.Paths;

namespace Wow.Core.Accounts;

internal sealed record MaintenanceSettings
{
    internal const int MaximumArrowRestockThreshold = 128_000;
    public CleanupNpcBinding? CleanupNpc { get; init; }
    public CleanupNpcBinding? RepairNpc { get; init; }
    public CleanupNpcBinding? ArrowNpc { get; init; }
    public int ArrowRestockThreshold { get; init; } = QuiverArrowStock.StackSize;
    public BagFilterSettings BagFilter { get; init; } = new();

    internal MaintenanceSettings Normalize() => this with
    {
        CleanupNpc = CleanupNpc is { IsValid: true, SellsGoods: true, Position: not null } ? CleanupNpc : null,
        RepairNpc = RepairNpc is { IsValid: true, CanRepair: true, Position: not null } ? RepairNpc : null,
        ArrowNpc = ArrowNpc is { IsValid: true, SellsGoods: true, Position: not null } ? ArrowNpc : null,
        ArrowRestockThreshold = Math.Clamp(ArrowRestockThreshold, 0, MaximumArrowRestockThreshold),
        BagFilter = (BagFilter ?? new()).Normalize()
    };
}

internal sealed record BagFilterSettings
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    public bool SellWhiteEquipment { get; init; }
    public IReadOnlyList<string> Keep { get; init; } = [];
    public IReadOnlyList<string> Sell { get; init; } = [];
    public IReadOnlyList<string> Discard { get; init; } = [];

    internal BagFilterSettings Normalize()
    {
        var sell = NonemptyNames(Sell).Distinct(Names).ToArray();
        var discard = NonemptyNames(Discard).Distinct(Names).ToArray();
        var keep = NonemptyNames(Keep).Concat(sell.Intersect(discard, Names)).Distinct(Names).ToArray();
        return this with { Keep = keep, Sell = sell.Except(keep, Names).ToArray(), Discard = discard.Except(keep, Names).ToArray() };
    }

    internal bool CanSell(BagItem item) => item.HasNoVendorValue != true && MatchesSaleRule(item);

    internal bool MatchesSaleRule(BagItem item) => item.Name is { } name &&
        !MatchesKeyword(name, Keep) && !MatchesKeyword(name, Discard) &&
        (item.Quality == ItemQuality.Poor || SellWhiteEquipment && item is { Quality: ItemQuality.Common, IsEquipment: true } ||
            MatchesKeyword(name, Sell));

    private static bool MatchesKeyword(string name, IEnumerable<string>? keywords) =>
        NonemptyNames(keywords).Any(keyword => name.Contains(keyword, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> NonemptyNames(IEnumerable<string>? names) =>
        (names ?? []).Select(name => name?.Trim()).OfType<string>().Where(name => name.Length > 0);
}
