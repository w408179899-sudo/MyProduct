using System.Text.Json;

namespace AIEngine.Sandbox;

// Sandbox only. Maps are identified by obstacle coordinates, never exposed to the learner.
public sealed record Grid(int Width, int Barrier, int Extra = -1)
{
    public int Goal => 2 * Width - 1;
    public string Id => $"{Width}-{Barrier}-{Extra}";
    public IEnumerable<(char Action, int Next)> Legal(int pos)
    {
        int x = pos % Width, y = pos / Width;
        foreach (var (a, dx, dy) in new[] { ('U', 0, -1), ('D', 0, 1), ('L', -1, 0), ('R', 1, 0), ('W', 0, 0) })
        {
            int nx = x + dx, ny = y + dy, n = ny * Width + nx;
            if (nx >= 0 && nx < Width && ny >= 0 && ny < 3 && n != Width + Barrier && n != Extra)
                yield return (a, n);
        }
    }
    public string State(int pos, int step) => $"{Width - 1 - pos % Width},{1 - pos / Width},{12 - step},{string.Concat(Legal(pos).Select(x => x.Action))}";
    public string TeacherRoute => "RLU" + new string('R', Width - 1) + "D";

    // Rebuild a simple mechanical plan from the current cell, never a stale step index.
    public char Recover(int pos)
    {
        int x = pos % Width, y = pos / Width;
        if (x == Width - 1) return y == 0 ? 'D' : 'U';
        if (y == 0) return 'R';
        if (y == 1) return 'U';
        if (x != Barrier) return 'U';
        return Legal(pos).Any(m => m.Action == 'R') ? 'R' : 'L';
    }
}
public sealed record Trial(string Map, string Group, string Path, int Cost, int Fallbacks, bool Reached);
public sealed record Experiment(int Seed, int Episodes, int States, Trial[] Trials, double MeanSaving,
    double[] Interval, string Verdict, string Note, GridComparison GroupReports, AIEngine.Core.GateResult Gate);

public static class ExperimentRunner
{
    public static string[] Search(Grid map) => Search(map, out _);
    public static string[] Search(Grid map, out int attempts)
    {
        attempts = 0;
        var pending = new Queue<(int Pos, string Path)>();
        pending.Enqueue((map.Width, ""));
        var best = new Dictionary<int, int> { { map.Width, 0 } };
        var solutions = new List<string>();
        while (attempts < 10000 && pending.TryDequeue(out var item) && solutions.Count < 32)
        {
            attempts++;
            if (item.Pos == map.Goal) { solutions.Add(item.Path); continue; }
            if (item.Path.Length >= 12) continue;
            foreach (var (action, next) in map.Legal(item.Pos))
            {
                int cost = item.Path.Length + 1;
                if (best.GetValueOrDefault(next, int.MaxValue) < cost) continue;
                best[next] = cost;
                pending.Enqueue((next, item.Path + action));
            }
        }
        return solutions.ToArray();
    }

    public static Experiment Run(int seed, string output)
    {
        Directory.CreateDirectory(output);
        var plan = new AIEngine.Core.GatePlan(10, 12, 0, 0, .8, seed + 1, long.MaxValue);
        File.WriteAllText(Path.Combine(output, "plan.json"), JsonSerializer.Serialize(plan));
        var rng = new Random(seed);
        var train = new[]{new Grid(5,2),new Grid(5,3),new Grid(6,2),new Grid(6,3),new Grid(6,4),
            new Grid(8,2),new Grid(8,4),new Grid(8,6),new Grid(9,2),new Grid(9,4),new Grid(9,6)};
        // Unseen barrier locations plus an out-of-distribution width to expose abstentions.
        var held = new[] { new Grid(8, 3), new Grid(8, 5), new Grid(9, 3), new Grid(9, 5), new Grid(9, 7), new Grid(7, 2) };
        var test = held.SelectMany(m => new[] { m, m with { Extra = m.Width * 2 + 1 }, m with { Extra = m.Width * 2 + 3 } }).ToArray();
        var q = new Dictionary<string, Dictionary<char, double>>();
        var teacher = new Dictionary<string, char>();
        var log = new List<object>();
        foreach (var map in train)
        {
            int pos = map.Width, step = 0;
            foreach (char c in map.TeacherRoute)
            {
                teacher[map.State(pos, step++)] = c;
                pos = map.Legal(pos).Single(a => a.Action == c).Next;
            }
        }
        const int rounds = 500;
        for (int episode = 0; episode < rounds; episode++)
            foreach (var map in train)
            {
                int pos = map.Width;
                for (int step = 0; step < 12; step++)
                {
                    var state = map.State(pos, step);
                    var actions = map.Legal(pos).ToArray();
                    if (!q.TryGetValue(state, out var scores)) q[state] = scores = actions.ToDictionary(a => a.Action, _ => 0d);
                    double max = scores.Values.Max();
                    var top = actions.Where(a => scores[a.Action] == max).ToArray();
                    var choice = rng.NextDouble() < .15 ? actions[rng.Next(actions.Length)] : top[rng.Next(top.Length)];
                    double probability = .15 / actions.Length + (scores[choice.Action] == max ? .85 / top.Length : 0);
                    bool reached = choice.Next == map.Goal, end = reached || step == 11;
                    double reward = end && !reached ? -2 : -1;
                    var after = map.State(choice.Next, step + 1);
                    double future = !end && q.TryGetValue(after, out var next) ? next.Values.Max() : 0;
                    scores[choice.Action] += .2 * (reward + future - scores[choice.Action]);
                    log.Add(new { map = map.Id, episode, step, state, choice.Action, probability, reward, after, end });
                    pos = choice.Next;
                    if (end) break;
                }
            }
        Directory.CreateDirectory(output);
        File.WriteAllLines(Path.Combine(output, "exploration.jsonl"), log.Select(x => JsonSerializer.Serialize(x)));
        var model = Path.Combine(output, "q.json");
        File.WriteAllText(model, JsonSerializer.Serialize(q));
        var frozen = JsonSerializer.Deserialize<Dictionary<string, Dictionary<char, double>>>(File.ReadAllText(model))!;
        var trials = new List<Trial>();
        foreach (var map in test)
            foreach (var group in new[] { "mechanical", "shadow", "clone", "learned" })
            {
                int pos = map.Width, falls = 0;
                string path = "";
                bool recovering = false;
                for (int step = 0; step < 12 && pos != map.Goal; step++)
                {
                    var state = map.State(pos, step);
                    var legal = map.Legal(pos).ToArray();
                    char? action = group switch
                    {
                        "learned" => frozen.TryGetValue(state, out var scores) ? scores.OrderByDescending(x => x.Value).ThenBy(x => x.Key).First().Key : null,
                        "clone" => teacher.TryGetValue(state, out var value) ? value : null,
                        _ => map.TeacherRoute[step]
                    };
                    if (action == null || recovering)
                    {
                        recovering = true;
                        falls++;
                        action = map.TeacherRoute.StartsWith(path, StringComparison.Ordinal) && step < map.TeacherRoute.Length
                            ? map.TeacherRoute[step] : map.Recover(pos);
                    }
                    pos = legal.Single(a => a.Action == action).Next;
                    path += action;
                }
                trials.Add(new(map.Id, group, path, pos == map.Goal ? path.Length : 13, falls, pos == map.Goal));
            }
        // Cluster variants by base map. Individual steps are not independent trials.
        double[] saves = held.Select(m => test.Where(t => t.Width == m.Width && t.Barrier == m.Barrier)
            .Average(t => trials.Single(z => z.Map == t.Id && z.Group == "mechanical").Cost -
                trials.Single(z => z.Map == t.Id && z.Group == "learned").Cost)).ToArray();
        var sample = new Random(seed + 1);
        var boots = Enumerable.Range(0, 2000).Select(_ => saves.Average(x => saves[sample.Next(saves.Length)])).Order().ToArray();
        // Each variant remains paired with its own base layout. No automatic promotion.
        var pairs = test.Select(m =>
        {
            var a = trials.Single(t => t.Group == "mechanical" && t.Map == m.Id);
            var d = trials.Single(t => t.Group == "learned" && t.Map == m.Id);
            return new AIEngine.Core.OutcomePair($"{m.Width}-{m.Barrier}", m.Id, a.Cost, d.Cost, a.Reached, d.Reached, d.Fallbacks < d.Path.Length, false);
        }).ToArray();
        var gate = AIEngine.Core.PairedGate.Assess(plan, pairs, 0);
        var report = new Experiment(seed, train.Length * rounds, q.Count, trials.ToArray(), saves.Average(),
            [boots[49], boots[1949]], gate.Verdict, "Related map variants; descriptive interval only. No promotion.", GridComparison.Run(seed, output), gate);
        File.WriteAllText(Path.Combine(output, "report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return report;
    }
}
