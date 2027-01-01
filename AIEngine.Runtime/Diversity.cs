namespace AIEngine.Runtime;

public sealed record Diversity(double? Within, double? Between, int Eligible, int Pairs)
{
    public static Diversity Evaluate(int[][] counts, int minSamples)
    {
        if (minSamples < 1 || counts.Any(row => row.Length != counts[0].Length || row.Any(x => x < 0)))
            throw new ArgumentException("Use one shared, nonnegative strategy dictionary");
        if (counts.Length == 0 || counts[0].Length < 2) return new(null, null, 0, 0);
        var rows = counts.Where(r => r.Sum() >= minSamples).Select(r => r.Select(x => (double)x / r.Sum()).ToArray()).ToArray();
        if (rows.Length == 0) return new(null, null, 0, 0);
        static double H(IEnumerable<double> p) => -p.Where(x => x > 0).Sum(x => x * Math.Log2(x));
        var js = new List<double>();
        for (int i = 0; i < rows.Length; i++)
            for (int j = 0; j < i; j++)
                js.Add(H(rows[i].Zip(rows[j], (a, b) => (a + b) / 2)) - (H(rows[i]) + H(rows[j])) / 2);
        return new(rows.Average(r => H(r)) / Math.Log2(rows[0].Length), js.Count > 0 ? js.Average() : null, rows.Length, js.Count);
    }
}
