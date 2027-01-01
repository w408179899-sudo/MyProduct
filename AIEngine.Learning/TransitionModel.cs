using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;

namespace AIEngine.Learning;

// Only common numeric and binary fields are observable. Missing is never converted to zero.
public sealed class TransitionCell
{
    public HashSet<string> Roots { get; init; } = new();
    public Dictionary<string, Moments> Delta { get; init; } = new();
    public Dictionary<string, Moments> Binary { get; init; } = new();
    public void Add(Example row)
    {
        Roots.Add(row.Ancestor ?? row.Root);
        var before = Wire.Parse(row.State);
        foreach (var p in Wire.Parse(row.Next).EnumerateObject())
        {
            if (!before.TryGetProperty(p.Name, out var start)) continue;
            if (p.Value.ValueKind == JsonValueKind.Number && start.ValueKind == JsonValueKind.Number)
            {
                double difference = p.Value.GetDouble() - start.GetDouble();
                if (!double.IsFinite(difference)) continue;
                if (!Delta.TryGetValue(p.Name, out var m)) Delta[p.Name] = m = new();
                m.Add(difference);
            }
            if (p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False &&
               start.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                if (!Binary.TryGetValue(p.Name, out var m)) Binary[p.Name] = m = new();
                m.Add(p.Value.GetBoolean() ? 1 : 0);
            }
        }
    }
}
public sealed record TransitionScore(int Total, int Covered, double? TimeMae, double? MeanTimeBaselineMae,
    Dictionary<string, double> DeltaMae, Dictionary<string, double> StationaryMae, Dictionary<string, double> Brier);
public sealed partial class CountPolicy
{
    public Dictionary<string, TransitionCell> Transitions { get; init; } = new();
    public TransitionScore EvaluateTransitions(Dataset held)
    {
        if (held.Project != Project || held.Manifest != Manifest || held.Id != DatasetId ||
           held.Rows.Any(x => TrainingRoots.Contains(x.Root) || TrainingRoots.Contains(x.Ancestor ?? x.Root))) throw new InvalidDataException("Incompatible/overlapping evaluation set");
        var delta = new Dictionary<string, Moments>();
        var baseline = new Dictionary<string, Moments>();
        var binary = new Dictionary<string, Moments>();
        var error = new Moments(); var constant = new Moments();
        double avg = Times.Values.Sum(t => t.Count * t.Mean) / Times.Values.Sum(t => (double)t.Count);
        foreach (var row in held.Rows)
        {
            if (Key(row.State, row.Candidates) is not { } encoded) continue;
            var key = encoded + ":" + row.Action;
            if (!Transitions.TryGetValue(key, out var fit) || fit.Roots.Count < MinGroups) continue;
            error.Add(Math.Abs(Times[key].Mean - row.CostMs));
            constant.Add(Math.Abs(avg - row.CostMs));
            var truth = new TransitionCell(); truth.Add(row);
            foreach (var (name, obs) in truth.Delta)
            {
                if (!fit.Delta.TryGetValue(name, out var prediction) || prediction.Count < MinGroups) continue;
                if (!delta.ContainsKey(name)) { delta[name] = new(); baseline[name] = new(); }
                delta[name].Add(Math.Abs(prediction.Mean - obs.Mean));
                baseline[name].Add(Math.Abs(obs.Mean));
            }
            foreach (var (name, obs) in truth.Binary)
            {
                if (!fit.Binary.TryGetValue(name, out var m) || m.Count < MinGroups) continue;
                if (!binary.ContainsKey(name)) binary[name] = new();
                var probability = (1 + m.Mean * m.Count) / (2 + m.Count);
                binary[name].Add(Math.Pow(probability - obs.Mean, 2));
            }
        }
        return new(held.Rows.Length, error.Count, error.Count == 0 ? null : error.Mean, error.Count == 0 ? null : constant.Mean,
            delta.ToDictionary(p => p.Key, p => p.Value.Mean), baseline.ToDictionary(p => p.Key, p => p.Value.Mean),
            binary.ToDictionary(p => p.Key, p => p.Value.Mean));
    }
}
