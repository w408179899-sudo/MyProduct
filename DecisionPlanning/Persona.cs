using System.Collections.Immutable;

namespace DecisionPlanning;

public sealed record Persona(string Id, int Seed, ImmutableDictionary<string, int> Interests)
{
    public string? Label { get; init; }
    public int? Age { get; init; }
    public string? Gender { get; init; }
    public int Patience { get; init; } = 50;
    public int Curiosity { get; init; } = 50;
    public int RepetitionTolerance { get; init; } = 50;
    public int PlanAdherence { get; init; } = 50;
    public int MinDailyMinutes { get; init; } = 120;
    public int MaxDailyMinutes { get; init; } = 240;
    public ImmutableDictionary<string, int> Overrides { get; init; } = ImmutableDictionary<string, int>.Empty;

    public static Persona Generate(string id, int seed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var rng = new Random(Mix(seed, id));
        string[] interests = ["combat", "exploration", "economy", "production", "leisure", "collection", "social", "growth"];
        int minutes = rng.Next(90, 181);
        return new(id, seed, interests.ToImmutableDictionary(name => name, _ => rng.Next(101)))
        {
            Patience = rng.Next(101), Curiosity = rng.Next(101), RepetitionTolerance = rng.Next(101),
            PlanAdherence = rng.Next(101), MinDailyMinutes = minutes, MaxDailyMinutes = minutes + rng.Next(60, 121)
        };
    }

    public double Affinity(ActivitySpec activity)
    {
        if (Overrides.TryGetValue(activity.Id, out int interest)) return interest;
        return activity.Interests.Sum(p => (double)p.Value * Interests.GetValueOrDefault(p.Key, 50))
            / activity.Interests.Values.Sum(w => (double)w);
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Age is < 0 or > 130 || MinDailyMinutes < 1
            || MaxDailyMinutes < MinDailyMinutes || MaxDailyMinutes > 1440
            || new[] { Patience, Curiosity, RepetitionTolerance, PlanAdherence }.Any(x => x is < 0 or > 100)
            || Interests is null || Overrides is null
            || Interests.Concat(Overrides).Any(x => string.IsNullOrWhiteSpace(x.Key) || x.Value is < 0 or > 100))
            throw new ArgumentException("Invalid persona settings.");
    }

    // Process-independent streams. Polling a waiting decision cannot advance a draw.
    internal Random Stream(DateOnly day, string purpose, long sequence = 0) =>
        new(Mix(unchecked((Mix(Seed, Id) * 397 + day.DayNumber) * 397 + sequence.GetHashCode()), purpose));

    private static int Mix(int seed, string value)
    {
        foreach (char ch in value) seed = unchecked(seed * 31 + ch);
        return seed;
    }
}
