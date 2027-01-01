using System.Collections.Immutable;
using AIEngine.Core;

namespace AIEngine.Runtime;

public sealed record Profile(Guid Id, int Seed, ImmutableArray<double> Weights);
public static class ProfileFactory
{
    public static Profile Create(int? seed = null)
    {
        int n = seed ?? Random.Shared.Next();
        var rng = new Random(n);
        var raw = Enumerable.Range(0, 3).Select(_ => rng.NextDouble() + 0.01).ToArray();
        double total = raw.Sum();
        return new(Guid.NewGuid(), n, raw.Select(v => v / total).ToImmutableArray());
    }
}
public record Ranked(string Id, double MainCost, ImmutableArray<double> Costs, bool Qualified);
public static class PolicySelector
{
    public static string? Select(Profile p, IEnumerable<Ranked> values, double tolerance)
    {
        if (!double.IsFinite(tolerance) || tolerance < 0 || p.Weights.Length != 3 ||
           p.Weights.Any(x => !double.IsFinite(x) || x < 0) || Math.Abs(p.Weights.Sum() - 1) > 1e-9) return null;
        var candidates = values.Where(v => v.Qualified && double.IsFinite(v.MainCost) && v.Costs.Length == 3 &&
            v.Costs.All(x => x >= 0 && x <= 1)).ToArray();
        if (candidates.Length == 0) return null;
        double max = candidates.Min(x => x.MainCost) + tolerance;
        return candidates.Where(x => x.MainCost <= max).OrderBy(x => x.Costs.Zip(p.Weights, (a, b) => a * b).Sum())
            .ThenBy(x => x.Id, StringComparer.Ordinal).First().Id;
    }
}
