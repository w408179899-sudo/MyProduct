using AIEngine.Runtime;

namespace AIEngine.Sandbox;

public sealed record GridRoute(string Path, int Cost, bool Success);
public sealed record ProfileComparison(Diversity Diversity, int[][] Counts, double MeanCost, int Successes, int Total);
public sealed record GridComparison(GridRoute A, GridRoute B, int ShadowDisagreements, GridRoute C,
    GridRoute WithoutHistory, string? FirstSuccess, int Attempts, int? BestCost, string[] FrozenRoutes,
    ProfileComparison Fixed, ProfileComparison Independent, int Violations, string HumanLikeness)
{
    public static GridComparison Run(int seed)
    {
        var grid = new Grid(5, 2);
        int violations = 0;
        GridRoute Play(Func<int, int, char, char?> choose)
        {
            var pos = grid.Width;
            string path = "";
            while (pos != grid.Goal && path.Length < 12)
            {
                var action = choose(pos, path.Length, path.LastOrDefault());
                if (action == null) break;
                var legal = grid.Legal(pos).ToArray();
                if (!legal.Any(t => t.Action == action)) { violations++; break; }
                pos = legal.Single(t => t.Action == action).Next;
                path += action;
            }
            return new(path, pos == grid.Goal ? path.Length : 13, pos == grid.Goal);
        }

        Dictionary<(int, int, char), char> history = new();
        Dictionary<int, char> simple = new();
        var a = Play((pos, n, last) =>
        {
            var teacher = grid.TeacherRoute[n];
            history[(pos, n, last)] = teacher;
            simple.TryAdd(pos, teacher);
            return teacher;
        });
        int diff = 0;
        var b = Play((_, n, _) =>
        {
            var actual = grid.TeacherRoute[n];
            if (actual != 'W') diff++;
            return actual;
        });
        var c = Play((pos, n, last) => history.TryGetValue((pos, n, last), out var action) ? action : null);
        var memoryless = Play((pos, _, _) => simple.TryGetValue(pos, out var action) ? action : null);
        var solutions = ExperimentRunner.Search(grid, out int attempts);
        var frozen = solutions.GroupBy(route => route.First(x => x is 'U' or 'D'))
            .Select(g => g.First()).Order(StringComparer.Ordinal).ToArray();
        ProfileComparison Test(bool random)
        {
            int[][] counts = Enumerable.Range(0, 8).Select(_ => new int[frozen.Length]).ToArray();
            var outcomes = new List<GridRoute>();
            for (int i = 0; i < counts.Length; i++)
            {
                var profile = random ? ProfileFactory.Create(seed + i) : new Profile(Guid.Empty, 0, [.5, .5, 0]);
                for (int j = 0; j < 100; j++)
                {
                    // Matched synthetic side costs. Replay the chosen path in the actual fixture.
                    double u = (j + .5) / 100;
                    var ranked = frozen.Select(path => new Ranked(path, path.Length,
                        path.First(x => x is 'U' or 'D') == 'U' ? [u, 0, 0] : [0, 1 - u, 0], true));
                    var route = PolicySelector.Select(profile, ranked, 0);
                    var outcome = Play((_, n, _) => route != null && n < route.Length ? route[n] : null);
                    outcomes.Add(outcome);
                    if (outcome.Success) counts[i][Array.IndexOf(frozen, route)]++;
                }
            }
            return new(Diversity.Evaluate(counts, 100), counts, outcomes.Average(x => x.Cost), outcomes.Count(x => x.Success), outcomes.Count);
        }
        return new(a, b, diff, c, memoryless, solutions.FirstOrDefault(), attempts,
            solutions.Length == 0 ? null : solutions.Min(s => s.Length), frozen, Test(false), Test(true), violations, "unverified");
    }
}
