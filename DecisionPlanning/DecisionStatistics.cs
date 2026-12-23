namespace DecisionPlanning;

public sealed record Distribution(int Decisions, double Entropy, Dictionary<string, int> Counts);
public sealed record Statistics(int Decisions, int Transitions, double Entropy, double WithinPersona,
    double MutualInformation, double ConditionalEntropy, double MeanPairwiseJs,
    Dictionary<string, int> Counts, Dictionary<string, Distribution> Personas);

// The unit is one actual selection, including Continue/Resume. Never join days or personas.
public sealed class DecisionStatistics
{
    private readonly Dictionary<string, Dictionary<string, int>> _people = new();
    private readonly Dictionary<string, Dictionary<string, int>> _next = new();
    private readonly Dictionary<string, int> _total = new();

    public void AddDay(string persona, IEnumerable<string> selections)
    {
        if (!_people.TryGetValue(persona, out var counts)) _people[persona] = counts = new();
        string? previous = null;
        foreach (string id in selections)
        {
            counts[id] = counts.GetValueOrDefault(id) + 1;
            _total[id] = _total.GetValueOrDefault(id) + 1;
            if (previous is not null)
            {
                if (!_next.TryGetValue(previous, out var row)) _next[previous] = row = new();
                row[id] = row.GetValueOrDefault(id) + 1;
            }
            previous = id;
        }
    }

    public Statistics Summarize()
    {
        var people = _people.ToDictionary(p => p.Key, p => Measure(p.Value));
        var total = Measure(_total);
        var transitions = _next.Values.Select(Measure).ToArray();
        var within = Average(people.Values);
        var active = people.Values.Where(p => p.Decisions > 0).ToArray();
        double js = 0;
        int pairs = 0;
        for (int i = 0; i < active.Length; i++)
        for (int j = 0; j < i; j++)
        {
            js += JensenShannon(active[i], active[j]);
            pairs++;
        }
        return new(total.Decisions, transitions.Sum(p => p.Decisions), total.Entropy, within,
            Math.Max(0, total.Entropy - within), Average(transitions), js / Math.Max(1, pairs), total.Counts, people);
    }

    private static Distribution Measure(Dictionary<string, int> counts)
    {
        int count = counts.Values.Sum();
        return new(count, counts.Values.Sum(n => Information((double)n / count)), new(counts));
    }

    private static double Average(IEnumerable<Distribution> items) =>
        items.Sum(x => x.Entropy * x.Decisions) / Math.Max(1, items.Sum(x => x.Decisions));

    private static double Information(double p) => p > 0 ? -p * Math.Log2(p) : 0;

    private static double JensenShannon(Distribution a, Distribution b)
    {
        double mixture = a.Counts.Keys.Union(b.Counts.Keys).Sum(id =>
            Information(((double)a.Counts.GetValueOrDefault(id) / a.Decisions
                + (double)b.Counts.GetValueOrDefault(id) / b.Decisions) / 2));
        return Math.Max(0, mixture - (a.Entropy + b.Entropy) / 2);
    }
}
