using System.Collections.Immutable;
using System.Text.Json;
using AIEngine.Core;
using AIEngine.Runtime;

namespace AIEngine.Sandbox;

public sealed record GridRoute(string Path, int Cost, bool Success);
public sealed record ProfileComparison(Diversity Diversity, int[][] Counts, double MeanCost, int Successes, int Total);
public sealed record ProfileEffect(int Pairs, int ChangedChoices, double MeanSaving, double FixedFailureRate, double IndependentFailureRate, string Finding);
public sealed record GridComparison(GridRoute A, GridRoute B, int ShadowDisagreements, GridRoute C,
    GridRoute WithoutHistory, string? FirstSuccess, int Attempts, int? BestCost, string[] FrozenRoutes,
    ProfileComparison Fixed, ProfileComparison Independent, int Violations, string HumanLikeness, ProfileEffect Effect)
{
    public static GridComparison Run(int seed, string? output = null)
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
        Strategy Plan(string route, bool fallback)
        {
            var pos = grid.Width;
            var nodes = new List<StrategyStep>();
            for (int step = 0; step < route.Length; step++)
            {
                var old = pos;
                pos = grid.Legal(pos).Single(m => m.Action == route[step]).Next;
                nodes.Add(new("s" + step, "cell" + old, route[step].ToString(),
                    ImmutableDictionary<string, string>.Empty.Add("cell" + pos, pos == grid.Goal ? "exit" : "s" + (step + 1))));
            }
            if (pos != grid.Goal) throw new InvalidDataException("Incomplete path");
            return new(route, "reach", "grid-v1", "s0", "exit", "abort", 12, ["grid-legal-v1"], [grid.Id], [.. nodes],
                ImmutableSortedDictionary<string, double>.Empty.Add("steps", route.Length), fallback);
        }
        var candidates = new StrategyPack(1, "sandbox", "grid-off",
            [.. frozen.Select(path => Plan(path, false)), Plan(grid.TeacherRoute, true)]);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(candidates.Frontier());
        var digest = Bundle.Digest(bytes);
        if (output != null)
        {
            var path = Path.Combine(output, "strategies.json");
            File.WriteAllBytes(path, bytes);
            File.WriteAllText(path + ".sha256", digest);
            bytes = File.ReadAllBytes(path);
        }
        var library = StrategyPack.Load(bytes, digest, "sandbox", "grid-off");
        var available = new HashSet<string> { "grid-legal-v1" };
        GridRoute Follow(Strategy strategy)
        {
            int pos = grid.Width;
            var cursor = new StrategyCursor(strategy, grid.Id);
            string path = "";
            for (int step = 0; step < strategy.MaxSteps && !cursor.Finished; step++)
            {
                string request = "d" + step;
                var legal = grid.Legal(pos).ToDictionary(m => m.Action.ToString());
                string? action = cursor.Next(request, grid.Id, "cell" + pos, available, legal.Keys.ToHashSet());
                if (action == null) { violations++; break; }
                pos = legal[action].Next;
                path += action;
                cursor.Resolve(request, grid.Id, "cell" + pos, Result.Confirmed);
            }
            return new(path, cursor.Finished ? path.Length : 13, cursor.Finished && pos == grid.Goal);
        }
        if (Follow(library.Strategies.Single(x => x.Fallback)) != a) throw new InvalidDataException("Recovery route changed");
        var scale = PolicyScale.Fit([new("lower", 0, [0, 0, 0], true), new("upper", 0, [1, 1, 0], true)]);
        var paired = new List<(GridRoute Fixed, GridRoute Independent)>();
        var profiles = new List<Profile>();
        var baseline = new List<GridRoute>();
        ProfileComparison Test(bool random)
        {
            int[][] counts = Enumerable.Range(0, 8).Select(_ => new int[frozen.Length]).ToArray();
            var outcomes = new List<GridRoute>();
            for (int i = 0; i < counts.Length; i++)
            {
                var profile = random ? ProfileFactory.Create(seed + i) : new Profile(Guid.Empty, 0, [.5, .5, 0]);
                if (random) profiles.Add(profile);
                for (int j = 0; j < 100; j++)
                {
                    // Matched synthetic side costs. Replay the chosen path in the actual fixture.
                    double u = (j + .5) / 100;
                    var ranked = frozen.Select(path => new Ranked(path, path.Length,
                        path.First(x => x is 'U' or 'D') == 'U' ? [u, 0, 0] : [0, 1 - u, 0], true));
                    var route = scale.Choose(profile, ranked, 0, frozen[0]);
                    var outcome = Follow(library.Strategies.Single(x => x.Id == route));
                    if (random) paired.Add((baseline[outcomes.Count], outcome)); else baseline.Add(outcome);
                    outcomes.Add(outcome);
                    if (outcome.Success) counts[i][Array.IndexOf(frozen, route)]++;
                }
            }
            return new(Diversity.Evaluate(counts, 100), counts, outcomes.Average(x => x.Cost), outcomes.Count(x => x.Success), outcomes.Count);
        }
        var fixedProfile = Test(false);
        var independent = Test(true);
        int changed = paired.Count(p => p.Fixed.Path != p.Independent.Path);
        var effect = new ProfileEffect(paired.Count, changed, paired.Average(p => p.Fixed.Cost - p.Independent.Cost),
            paired.Average(p => p.Fixed.Success ? 0d : 1d), paired.Average(p => p.Independent.Success ? 0d : 1d),
            changed == 0 ? "No choice changed" : "Matched synthetic contexts on a single map");
        if (output != null) File.WriteAllText(Path.Combine(output, "profile-pairs.json"), JsonSerializer.Serialize(new
        {
            seed,
            profiles,
            scale,
            effect,
            records = paired.Select((p, i) => new { instance = i / 100, context = i % 100, p.Fixed, p.Independent })
        }));
        return new(a, b, diff, c, memoryless, solutions.FirstOrDefault(), attempts,
            solutions.Length == 0 ? null : solutions.Min(s => s.Length), frozen, fixedProfile, independent, violations, "unverified", effect);
    }
}
