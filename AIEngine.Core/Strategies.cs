using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace AIEngine.Core;

// Conditions are opaque host-defined state keys. No executable code is loaded.
public sealed record StrategyStep(string Id, string Requires, string Action, ImmutableDictionary<string, string> Next);
public sealed record Strategy(string Id, string Task, string Constraints, string Entry, string Exit, string Abort,
    int MaxSteps, ImmutableArray<string> Dependencies, ImmutableArray<string> Coverage, ImmutableArray<StrategyStep> Graph,
    ImmutableSortedDictionary<string, double> Costs, bool Fallback = false);
public sealed record StrategyPack(int Version, string Project, string Manifest, ImmutableArray<Strategy> Strategies)
{
    public static StrategyPack Load(byte[] bytes, string expected, string project, string manifest)
    {
        if (bytes.Length > 8 * 1024 * 1024 || Bundle.Digest(bytes) != expected) throw new InvalidDataException("Strategy digest mismatch");
        var pack = Wire.Parse(new UTF8Encoding(false, true).GetString(bytes)).Deserialize<StrategyPack>()
            ?? throw new InvalidDataException("Missing strategy pack");
        if (pack.Version != 1 || pack.Project != project || pack.Manifest != manifest || string.IsNullOrWhiteSpace(project) ||
            string.IsNullOrWhiteSpace(manifest) || pack.Strategies.IsDefaultOrEmpty)
            throw new InvalidDataException("Strategy scope mismatch");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in pack.Strategies)
        {
            if (s == null || !ids.Add(s.Id)) throw new InvalidDataException("Duplicate strategy");
            Validate(s);
        }
        return pack;
    }
    internal static void Validate(Strategy s)
    {
        static bool Unique(ImmutableArray<string> values) => !values.IsDefault && !values.Any(string.IsNullOrWhiteSpace) &&
            values.Distinct(StringComparer.Ordinal).Count() == values.Length;
        if (new[] { s.Id, s.Task, s.Constraints, s.Entry, s.Exit, s.Abort }.Any(string.IsNullOrWhiteSpace) ||
            s.Exit == s.Abort || s.MaxSteps is < 1 or > 4096 || !Unique(s.Dependencies) || !Unique(s.Coverage) ||
            s.Coverage.Length == 0 || s.Graph.IsDefaultOrEmpty || s.Graph.Length > 4096 || s.Costs == null || s.Costs.Count == 0 ||
            s.Costs.Any(c => string.IsNullOrWhiteSpace(c.Key) || !double.IsFinite(c.Value)))
            throw new InvalidDataException("Invalid strategy");
        var graph = new Dictionary<string, StrategyStep>(StringComparer.Ordinal);
        foreach (var node in s.Graph)
            if (node == null || new[] { node.Id, node.Requires, node.Action }.Any(string.IsNullOrWhiteSpace) ||
                !graph.TryAdd(node.Id, node) || node.Next == null || node.Next.Count == 0 || node.Id == s.Exit || node.Id == s.Abort)
                throw new InvalidDataException("Invalid strategy node");
        if (!graph.ContainsKey(s.Entry)) throw new InvalidDataException("Missing entry");
        var visited = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(s.Entry);
        bool exit = false;
        while (queue.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;
            foreach (var (state, target) in graph[id].Next)
            {
                if (string.IsNullOrWhiteSpace(state)) throw new InvalidDataException("Empty state");
                if (target == s.Exit) { exit = true; continue; }
                if (target == s.Abort) continue;
                if (target == null || !graph.TryGetValue(target, out var next) || next.Requires != state)
                    throw new InvalidDataException("Invalid step link");
                queue.Enqueue(target);
            }
        }
        if (!exit || visited.Count != graph.Count) throw new InvalidDataException("Unreachable strategy node or exit");
    }
    public StrategyPack Frontier()
    {
        static bool Dominates(Strategy a, Strategy b) => !a.Fallback && a.Task == b.Task && a.Constraints == b.Constraints &&
            a.Coverage.Order(StringComparer.Ordinal).SequenceEqual(b.Coverage.Order(StringComparer.Ordinal)) &&
            a.Dependencies.Order(StringComparer.Ordinal).SequenceEqual(b.Dependencies.Order(StringComparer.Ordinal)) &&
            a.Costs.Keys.SequenceEqual(b.Costs.Keys) && a.Costs.All(x => x.Value <= b.Costs[x.Key]) &&
            a.Costs.Any(x => x.Value < b.Costs[x.Key]);
        foreach (var s in Strategies) Validate(s);
        return this with { Strategies = [.. Strategies.Where(b => b.Fallback || !Strategies.Any(a => Dominates(a, b)))] };
    }
}

public sealed class StrategyCursor
{
    readonly Strategy plan;
    readonly string target;
    readonly Dictionary<string, StrategyStep> graph;
    string node;
    int steps;
    string? pending;
    readonly HashSet<string> requests = new(StringComparer.Ordinal);
    public bool Finished => node == plan.Exit;
    public bool Aborted => node == plan.Abort;
    public StrategyCursor(Strategy strategy, string target)
    {
        StrategyPack.Validate(strategy);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        this.target = target;
        plan = strategy;
        graph = plan.Graph.ToDictionary(x => x.Id);
        node = plan.Entry;
    }
    public string? Next(string requestId, string currentTarget, string state, IReadOnlySet<string> available, IReadOnlySet<string> legal, bool stop = false)
    {
        if (Aborted || Finished) return null;
        if (stop || target != currentTarget || pending != null || string.IsNullOrWhiteSpace(requestId) || !requests.Add(requestId) || steps >= plan.MaxSteps || !plan.Dependencies.All(available.Contains) ||
            graph[node].Requires != state || !legal.Contains(graph[node].Action))
        {
            node = plan.Abort; return null;
        }
        pending = requestId; steps++;
        return graph[node].Action;
    }
    public void Resolve(string requestId, string currentTarget, string observed, Result result)
    {
        if (Aborted || Finished) return;
        if (pending == null || pending != requestId || currentTarget != target || result != Result.Confirmed || !graph[node].Next.TryGetValue(observed, out var next))
            node = plan.Abort;
        else node = next;
        pending = null;
    }
}
