using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;

namespace AIEngine.Learning;

public sealed record ForecastStep(int Step, string Action, Dictionary<string, double> Predicted,
    Dictionary<string, double> AbsoluteError, double DurationMs, double CumulativeTimeErrorMs);
public sealed record Forecast(ForecastStep[] Accepted, int? StoppedAt, string Reason);

public sealed partial class CountPolicy
{
    // Condition on the recorded action sequence and available actions, but never feed the observed next
    // state back into the simulation. A failed step cannot be used to seed its successor.
    public Forecast ForecastSequence(Dataset held, int horizon, Dictionary<string, double> tolerances, double maxTimeErrorMs)
    {
        if (horizon is < 1 or > 1000 || tolerances.Count == 0 || !double.IsFinite(maxTimeErrorMs) || maxTimeErrorMs < 0 ||
           tolerances.Values.Any(x => !double.IsFinite(x) || x < 0)) throw new ArgumentException("Invalid forecast budget");
        if (held.Project != Project || held.Manifest != Manifest || held.Id != DatasetId ||
           held.Rows.Any(x => TrainingRoots.Contains(x.Root) || TrainingRoots.Contains(x.Ancestor ?? x.Root)))
            throw new InvalidDataException("Overlapping or incompatible trajectory");
        List<ForecastStep> steps = [];
        Forecast Stop(string reason) => new(steps.ToArray(), steps.Count + 1, reason);
        if (held.Rows.Length == 0) return Stop("no-observations");
        var state = Wire.Parse(held.Rows[0].State);
        if (state.EnumerateObject().Any(f => f.Value.ValueKind != JsonValueKind.Number || !tolerances.ContainsKey(f.Name)) ||
           tolerances.Keys.Any(k => !state.TryGetProperty(k, out _))) return Stop("unsupported-feature");
        var predicted = state.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetDouble());
        double elapsed = 0, actual = 0;
        Example? previous = null;
        foreach (var row in held.Rows.Take(horizon))
        {
            if (row.Lineage.Length < 4 || previous != null && (row.Root != previous.Root || previous.Lineage[3] != row.Lineage[0]))
                return Stop("discontinuous");
            if (Key(JsonSerializer.Serialize(predicted), row.Candidates) is not { } encoded) return Stop("unsupported-feature");
            string key = encoded + ":" + row.Action;
            if (!row.Candidates.Contains(row.Action) || !Transitions.TryGetValue(key, out var fit) ||
               fit.Roots.Count < MinGroups || !Times.TryGetValue(key, out var time)) return Stop("uncovered");
            var observed = Wire.Parse(row.Next);
            var errors = new Dictionary<string, double>();
            var next = new Dictionary<string, double>();
            foreach (var (name, limit) in tolerances)
            {
                if (!fit.Delta.TryGetValue(name, out var delta) || delta.Count < MinGroups ||
                   !observed.TryGetProperty(name, out var truth) || truth.ValueKind != JsonValueKind.Number) return Stop("missing-feature");
                double value = predicted[name] + delta.Mean;
                double error = Math.Abs(value - truth.GetDouble());
                if (!double.IsFinite(error) || error > limit) return Stop("error:" + name);
                next[name] = value;
                errors[name] = error;
            }
            elapsed += time.Mean; actual += row.CostMs;
            if (!double.IsFinite(elapsed) || Math.Abs(elapsed - actual) > maxTimeErrorMs) return Stop("time-error");
            steps.Add(new(steps.Count + 1, row.Action, next, errors, time.Mean, Math.Abs(elapsed - actual)));
            predicted = next;
            previous = row;
        }
        return new(steps.ToArray(), null, steps.Count == horizon ? "horizon" : "end");
    }

    public Forecast[] ForecastPartition(Dataset held, int horizon, Dictionary<string, double> tolerances, double maxTimeErrorMs)
    {
        if (held.Rows.Any(r => r.Lineage.Length < 4)) throw new InvalidDataException("Missing lineage");
        var byStart = held.Rows.GroupBy(r => r.Lineage[0]).ToDictionary(g => g.Key, g => g.ToArray());
        var visited = new HashSet<string>();
        var ends = held.Rows.Select(r => r.Lineage[3]).ToHashSet();
        List<Forecast> reports = [];
        foreach (var start in held.Rows.Where(r => !ends.Contains(r.Lineage[0])))
        {
            var row = start;
            List<Example> chain = [];
            while (true)
            {
                if (!visited.Add(row.Lineage[0])) throw new InvalidDataException("Overlapping trajectory");
                chain.Add(row);
                if (!byStart.TryGetValue(row.Lineage[3], out var successors)) break;
                if (successors.Length != 1) throw new InvalidDataException("Forked trajectory");
                row = successors[0];
            }
            reports.Add(ForecastSequence(held with { Rows = chain.ToArray() }, horizon, tolerances, maxTimeErrorMs));
        }
        if (visited.Count != held.Rows.Length) throw new InvalidDataException("Cyclic trajectory");
        return reports.ToArray();
    }
}
