using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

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
        var rng = CreateStream(seed, id, "profile", 0, 0);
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
        CreateStream(Seed, Id, purpose, day.DayNumber, sequence);

    private static Random CreateStream(int seed, string id, string purpose, int day, long sequence)
    {
        // Diffuse adjacent sequence numbers before taking the first value of a seeded Random.
        var key = FormattableString.Invariant($"{purpose}/{seed}/{day}/{sequence}/{id}");
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(key), digest);
        return new Random(BinaryPrimitives.ReadInt32LittleEndian(digest) & int.MaxValue);
    }
}
