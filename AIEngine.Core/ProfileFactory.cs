using System.Collections.Immutable;
using AIEngine.Core;

namespace AIEngine.Runtime;

public sealed record Profile(Guid Id, int Seed, ImmutableArray<double> Weights, string Generator = "weights-v1", string? ConfigDigest = null);
public static class ProfileFactory
{
    public static string ConfigDigest { get; } = Bundle.Digest(System.Text.Encoding.UTF8.GetBytes("weights-v1|elapsed,resource,risk|uniform+0.01|sum=1"));
    public static Profile Create(int? seed = null)
    {
        int n = seed ?? Random.Shared.Next();
        var rng = new Random(n);
        var raw = Enumerable.Range(0, 3).Select(_ => rng.NextDouble() + 0.01).ToArray();
        double total = raw.Sum();
        return new(Guid.NewGuid(), n, raw.Select(v => v / total).ToImmutableArray(), ConfigDigest: ConfigDigest);
    }
}
public record Ranked(string Id, double MainCost, ImmutableArray<double> Costs, bool Qualified);
public sealed record PolicyScale(ImmutableArray<double> Minimum, ImmutableArray<double> Maximum)
{
    static bool Metrics(ImmutableArray<double> costs) => !costs.IsDefault && costs.Length == 3 && costs.All(double.IsFinite);
    public static PolicyScale Fit(IEnumerable<Ranked> training)
    {
        var rows = training.Where(x => x.Qualified).Select(x => x.Costs).ToArray();
        if (rows.Length == 0 || !rows.All(Metrics)) throw new InvalidDataException("Missing training bounds");
        return new([.. Enumerable.Range(0, 3).Select(i => rows.Min(row => row[i]))],
                   [.. Enumerable.Range(0, 3).Select(i => rows.Max(row => row[i]))]);
    }
    public string? Choose(Profile profile, IEnumerable<Ranked> raw, double tolerance, string? baseline)
    {
        var qualified = raw.Where(x => x.Qualified && !string.IsNullOrWhiteSpace(x.Id) && double.IsFinite(x.MainCost)).ToArray();
        if (qualified.Length == 0 || qualified.Select(v => v.Id).Distinct().Count() != qualified.Length) return null;
        if (qualified.Length == 1) return qualified[0].Id;
        var fallback = qualified.Any(v => v.Id == baseline) ? baseline : null;
        if (!Metrics(Minimum) || !Metrics(Maximum) || Maximum.Where((x, i) => x < Minimum[i] || !double.IsFinite(x - Minimum[i])).Any() ||
            qualified.Any(x => !Metrics(x.Costs))) return fallback;
        double Normalize(double value, int i) => Minimum[i] == Maximum[i] ? 0 : Math.Clamp((value - Minimum[i]) / (Maximum[i] - Minimum[i]), 0, 1);
        var scaled = qualified.Select(row => row with { Costs = row.Costs.Select(Normalize).ToImmutableArray() });
        return PolicySelector.Select(profile, scaled, tolerance) ?? fallback;
    }
}

public static class PolicySelector
{
    public static string? Select(Profile p, IEnumerable<Ranked> values, double tolerance)
    {
        if (!double.IsFinite(tolerance) || tolerance < 0 || p.Weights.IsDefault || p.Weights.Length != 3 ||
           p.Weights.Any(x => !double.IsFinite(x) || x < 0) || Math.Abs(p.Weights.Sum() - 1) > 1e-9) return null;
        var candidates = values.Where(v => v.Qualified && double.IsFinite(v.MainCost) && v.Costs.Length == 3 &&
            v.Costs.All(x => x >= 0 && x <= 1)).ToArray();
        if (candidates.Length == 0) return null;
        double max = candidates.Min(x => x.MainCost) + tolerance;
        return candidates.Where(x => x.MainCost <= max).OrderBy(x => x.Costs.Zip(p.Weights, (a, b) => a * b).Sum())
            .ThenBy(x => x.Id, StringComparer.Ordinal).First().Id;
    }
}
