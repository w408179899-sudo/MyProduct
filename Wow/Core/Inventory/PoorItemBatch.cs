using Wow.Core.Accounts;
using Wow.Core.Skills;

namespace Wow.Core.Inventory;

internal sealed class PoorItemBatch(Random? random = null)
{
    private SkillGameSession? _session;
    private readonly HashSet<Guid> _remaining = [];
    internal int Threshold { get; private set; }
    internal bool HasMore => _remaining.Count > 1;

    internal static bool Eligible(BagItem item, BagFilterSettings rules, int? level) =>
        rules.CanAutoDiscardPoor(level) && item is { Quality: ItemQuality.Poor, Quantity: > 0 } &&
        item.VendorSellPriceCopper <= level &&
        !string.IsNullOrWhiteSpace(item.Name) && rules.MatchListedRule(item.Name) is null;

    internal BagItem? Next(SkillGameSession session, int? level, BagItem[] items, BagFilterSettings rules,
        IReadOnlySet<Guid> submitted, bool fullBag = false, bool continueBatch = false)
    {
        if (_session != session)
        {
            _session = session;
            _remaining.Clear();
            Threshold = 0;
        }
        if (!rules.CanDiscard(level)) return null;
        bool Listed(BagItem i) => i.Name is { } name && rules.MatchListedRule(name) == BagRuleKind.Discard;
        var candidates = items.Where(i => !submitted.Contains(i.Id) && i.Quantity > 0 &&
            (Listed(i) || Eligible(i, rules, level))).ToArray();
        if (_remaining.Count != 0)
        {
            _remaining.IntersectWith(candidates.Select(i => i.Id));
            if (_remaining.Count == 0) Threshold = 0;
        }
        if (_remaining.Count == 0)
        {
            if (continueBatch || candidates.Length == 0) return null;
            if (Threshold == 0)
                Threshold = random?.Next(3, 11) ?? System.Security.Cryptography.RandomNumberGenerator.GetInt32(3, 11);
            if (!fullBag && candidates.Sum(i => (long)i.Quantity) < Threshold) return null;
            _remaining.UnionWith(candidates.Select(i => i.Id));
        }
        return candidates.FirstOrDefault(i => _remaining.Contains(i.Id) && Listed(i)) ??
            candidates.First(i => _remaining.Contains(i.Id));
    }
}
