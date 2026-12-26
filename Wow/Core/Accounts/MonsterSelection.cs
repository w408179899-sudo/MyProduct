namespace Wow.Core.Accounts;

internal sealed record NearbyMonster(Guid Id, uint EntryId, string Name, HuntRoutePoint? Position = null, bool Tapped = false,
    int? Level = null, bool Aggressive = false, Guid Target = default)
{
    public MonsterRank? Rank { get; init; }
    internal long? Health { get; init; }
    internal long? MaxHealth { get; init; }
    internal bool IsElite => Rank is MonsterRank.Elite or MonsterRank.RareElite or MonsterRank.WorldBoss;
}

internal enum MonsterRank : byte { Normal, Elite, RareElite, WorldBoss, Rare, Trivial, Minus }

internal interface ISharedMonsterFilters
{
    IReadOnlyList<string> Load();
    IReadOnlyList<string> Save(IReadOnlyList<string> expected, IReadOnlyList<string> names);
}

// Shared and portable lists use *text* for contains rules. Plain entries remain exact names.
internal sealed class MonsterExclusions
{
    private readonly HashSet<string> _exact = new(MonsterSelection.Names);
    private readonly List<string> _keywords = [];

    internal MonsterExclusions(IEnumerable<string> rules)
    {
        foreach (var rule in rules)
            if (rule.Length > 2 && rule[0] == '*' && rule[^1] == '*' && !string.IsNullOrWhiteSpace(rule[1..^1]))
                _keywords.Add(rule[1..^1]);
            else _exact.Add(rule);
    }

    internal int Count => _exact.Count + _keywords.Count;

    internal bool Contains(string name)
    {
        if (_exact.Contains(name)) return true;
        foreach (var keyword in _keywords)
            if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

internal static class MonsterSelection
{
    internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static string[] NormalizeNames(IEnumerable<string>? names) =>
        (names ?? []).Select(name => name?.Trim()).OfType<string>()
            .Where(name => name.Length != 0).Distinct(Names).ToArray();

    internal static IEnumerable<string> OrderEligible(IEnumerable<string> candidates, IEnumerable<string> excluded,
        IReadOnlyList<string> priorities) => OrderEligible(candidates, new MonsterExclusions(excluded), priorities);

    internal static IEnumerable<string> OrderEligible(IEnumerable<string> candidates, MonsterExclusions excluded,
        IReadOnlyList<string> priorities)
    {
        var names = NormalizeNames(candidates);
        var eligibility = names.ToHashSet(Names);
        eligibility.RemoveWhere(excluded.Contains);

        foreach (var name in priorities)
            if (eligibility.Remove(name)) yield return name;

        foreach (var name in names)
            if (eligibility.Remove(name)) yield return name;
    }
}
