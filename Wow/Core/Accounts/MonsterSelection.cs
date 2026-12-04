namespace Wow.Core.Accounts;

internal sealed record NearbyMonster(Guid Id, uint EntryId, string Name, HuntRoutePoint? Position = null, bool Tapped = false,
    int? Level = null, bool Aggressive = false, Guid Target = default)
{
    public MonsterRank? Rank { get; init; }
    internal bool IsElite => Rank is MonsterRank.Elite or MonsterRank.RareElite or MonsterRank.WorldBoss;
}

internal enum MonsterRank : byte { Normal, Elite, RareElite, WorldBoss, Rare, Trivial, Minus }

internal interface ISharedMonsterFilters
{
    IReadOnlyList<string> Load();
    IReadOnlyList<string> Save(IReadOnlyList<string> expected, IReadOnlyList<string> names);
}

internal static class MonsterSelection
{
    internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static string[] NormalizeNames(IEnumerable<string>? names) =>
        (names ?? []).Select(name => name?.Trim()).OfType<string>()
            .Where(name => name.Length != 0).Distinct(Names).ToArray();

    internal static IEnumerable<string> OrderEligible(IEnumerable<string> candidates, IEnumerable<string> excluded,
        IReadOnlyList<string> priorities, IReadOnlyList<string> allowed)
    {
        var names = NormalizeNames(candidates);
        var eligibility = names.ToHashSet(Names);
        eligibility.ExceptWith(excluded);
        if (allowed.Count != 0) eligibility.IntersectWith(allowed);

        foreach (var name in priorities)
            if (eligibility.Remove(name)) yield return name;

        foreach (var name in names)
            if (eligibility.Remove(name)) yield return name;
    }
}
