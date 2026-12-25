using Wow.Core.Accounts;
using Wow.Core.Skills;

namespace Wow.Core.Inventory;

internal sealed class PoorItemBatch(Random random)
{
    private SkillGameSession? _session;
    private readonly HashSet<Guid> _remaining = [];
    internal int Threshold { get; private set; }

    internal static bool Eligible(BagItem item, BagFilterSettings rules) =>
        item is { Quality: ItemQuality.Poor, VendorSellPriceCopper: <= 50, Quantity: > 0 } &&
        !string.IsNullOrWhiteSpace(item.Name) && rules.MatchListedRule(item.Name) is null;

    internal BagItem? Next(SkillGameSession session, int? level, BagItem[] items, BagFilterSettings rules,
        IReadOnlySet<Guid> submitted)
    {
        if (_session != session)
        {
            _session = session;
            _remaining.Clear();
            Threshold = 0;
        }
        if (level is not >= 30) return null;
        var candidates = items.Where(i => !submitted.Contains(i.Id) && Eligible(i, rules)).ToArray();
        if (_remaining.Count != 0)
        {
            _remaining.IntersectWith(candidates.Select(i => i.Id));
            if (_remaining.Count == 0) Threshold = 0;
        }
        if (_remaining.Count == 0)
        {
            if (Threshold == 0) Threshold = random.Next(3, 11);
            if (candidates.Sum(i => (long)i.Quantity) < Threshold) return null;
            _remaining.UnionWith(candidates.Select(i => i.Id));
        }
        return candidates.First(i => _remaining.Contains(i.Id));
    }
}
