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

// Reader leases protect old native models until all outstanding calls have returned.
public sealed class ModelHandle<T> : IDisposable where T : class, IDisposable
{
    sealed class Entry(T value) { public T Model = value; public int Readers; public bool Retired; }
    readonly object sync = new();
    Entry? active;
    bool closed;
    public void Swap(T next)
    {
        T? release;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (ReferenceEquals(active?.Model, next)) return;
            release = Retire(); active = new(next);
        }
        release?.Dispose();
    }
    T? Retire()
    {
        if (active == null) return null;
        var old = active; active = null; old.Retired = true;
        return old.Readers == 0 ? old.Model : null;
    }
    public async ValueTask<R> WithAsync<R>(Func<T, ValueTask<R>> use)
    {
        Entry slot;
        lock (sync) { slot = active ?? throw new InvalidOperationException("No model"); slot.Readers++; }
        try { return await use(slot.Model).ConfigureAwait(false); }
        finally
        {
            bool release;
            lock (sync) { release = --slot.Readers == 0 && slot.Retired; }
            if (release) slot.Model.Dispose();
        }
    }
    public void Dispose()
    {
        T? release;
        lock (sync) { closed = true; release = Retire(); }
        release?.Dispose();
    }
}
