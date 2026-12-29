namespace Wow.Core.Accounts;

// Keep the version-1 layout. Each profile carries a copy that older clients can read.
internal static class SharedBagRules
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static BagFilterSettings Rules(AccountProfile account) =>
        account.Automation?.Maintenance?.BagFilter ?? new();

    internal static AccountAutomationSettings WithLists(this AccountAutomationSettings settings, BagFilterSettings lists)
    {
        var maintenance = settings.Maintenance ?? new();
        var local = maintenance.BagFilter ?? new();
        return settings with { Maintenance = maintenance with { BagFilter = lists with
        {
            SellWhiteEquipment = local.SellWhiteEquipment,
            DiscardMinLevel = local.DiscardMinLevel,
            DiscardMinLevelEnabled = local.DiscardMinLevelEnabled,
            AllAuction = local.AllAuction,
            PoorPercent = local.PoorPercent,
            CommonPercent = local.CommonPercent,
            UncommonPercent = local.UncommonPercent,
            AutoDiscardPoor = local.AutoDiscardPoor,
            SellGreenEquipment = local.SellGreenEquipment
        } } };
    }

    internal static IReadOnlyList<AccountProfile> Project(IReadOnlyList<AccountProfile> profiles)
    {
        if (profiles.Count < 2) return profiles;
        var first = Rules(profiles[0]);
        if (profiles.Skip(1).All(p => SameLists(first, Rules(p)))) return profiles;
        var shared = Union(profiles.Select(Rules));
        return profiles.Select(p => p with { Automation = (p.Automation ?? new()).WithLists(shared) }).ToArray();
    }

    internal static bool SameLists(BagFilterSettings a, BagFilterSettings b) =>
        a.Keep is not null && b.Keep is not null && a.Keep.SequenceEqual(b.Keep) &&
        a.Sell is not null && b.Sell is not null && a.Sell.SequenceEqual(b.Sell) &&
        a.Discard is not null && b.Discard is not null && a.Discard.SequenceEqual(b.Discard) &&
        (a.Auction ?? []).SequenceEqual(b.Auction ?? []) &&
        (a.AuctionPriceModes?.Count ?? 0) == (b.AuctionPriceModes?.Count ?? 0) &&
        (a.AuctionPriceModes is null || a.AuctionPriceModes.All(pair =>
            b.AuctionPriceModes?.TryGetValue(pair.Key, out var mode) == true && mode == pair.Value));

    internal static BagFilterSettings Union(IEnumerable<BagFilterSettings> filters)
    {
        var rules = filters.Select(f => f.Normalize()).ToArray();
        var prices = new Dictionary<string, AuctionPriceMode>(Names);
        foreach (var rule in rules)
        foreach (var name in rule.Auction ?? [])
        {
            var mode = rule.AuctionPriceModes![name];
            prices[name] = prices.TryGetValue(name, out var prior) && prior != mode ? AuctionPriceMode.Manual : mode;
        }
        return new BagFilterSettings
        {
            Keep = rules.SelectMany(r => r.Keep).ToArray(),
            Sell = rules.SelectMany(r => r.Sell).ToArray(),
            Discard = rules.SelectMany(r => r.Discard).ToArray(),
            Auction = rules.SelectMany(r => r.Auction ?? []).ToArray(),
            AuctionPriceModes = prices
        }.Normalize();
    }

    // Replay only edits made in this window on top of the latest saved lists.
    internal static BagFilterSettings Rebase(BagFilterSettings baseline, BagFilterSettings draft, BagFilterSettings latest)
    {
        if (SameLists(baseline, latest)) return draft;
        var before = Entries(baseline.Normalize());
        var after = Entries(draft.Normalize());
        var changed = before.Keys.Concat(after.Keys).Where(name =>
            before.GetValueOrDefault(name) != after.GetValueOrDefault(name)).ToHashSet(Names);
        return Assign(latest, draft, changed);
    }

    private static Dictionary<string, (BagRuleKind? Kind, AuctionPriceMode? Price)> Entries(BagFilterSettings filter)
    {
        var result = new Dictionary<string, (BagRuleKind?, AuctionPriceMode?)>(Names);
        foreach (var name in filter.Keep) result[name] = (BagRuleKind.Keep, null);
        foreach (var name in filter.Sell) result[name] = (BagRuleKind.Sell, null);
        foreach (var name in filter.Discard) result[name] = (BagRuleKind.Discard, null);
        foreach (var name in filter.Auction ?? []) result[name] = (BagRuleKind.Auction, filter.AuctionPriceModes![name]);
        return result;
    }

    internal static BagFilterSettings Assign(BagFilterSettings saved, BagFilterSettings draft, IReadOnlySet<string> names)
    {
        string[] Merge(IReadOnlyList<string>? current, IReadOnlyList<string>? edited) =>
            [.. (current ?? []).Where(name => !names.Contains(name)), .. (edited ?? []).Where(names.Contains)];
        var prices = saved.AuctionPriceModes?.ToDictionary(pair => pair.Key, pair => pair.Value, Names) ?? new(Names);
        foreach (var name in names)
        {
            prices.Remove(name);
            if (draft.AuctionPriceModes?.TryGetValue(name, out var mode) == true) prices[name] = mode;
        }
        return (saved with
        {
            Keep = Merge(saved.Keep, draft.Keep), Sell = Merge(saved.Sell, draft.Sell),
            Discard = Merge(saved.Discard, draft.Discard), Auction = Merge(saved.Auction, draft.Auction),
            AuctionPriceModes = prices
        }).Normalize();
    }
}
