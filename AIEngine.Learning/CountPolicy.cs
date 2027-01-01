using AIEngine.Data;
using AIEngine.Core;
using System.Text.Json;
using System.Security.Cryptography;

namespace AIEngine.Learning;

public sealed class Moments
{
    public int Count { get; set; }
    public double Mean { get; set; }
    public double M2 { get; set; }
    public double? Variance => Count < 2 ? null : M2 / (Count - 1);
    public void Add(double x)
    {
        double delta = x - Mean;
        Mean += delta / ++Count;
        M2 += delta * (x - Mean);
    }
}
public record Estimate(string? Action, double? Probability, double? TimeMs);
public sealed record Score(int Eligible, int Answered, int Hits, double? Accuracy, double? Coverage, double? TimeMae, string Verdict);
public sealed partial class CountPolicy
{
    public required string Manifest { get; init; }
    public required string Project { get; init; }
    public required string DatasetId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FeatureMap? Encoder { get; init; }
    string? Key(string raw, string[] actions) => Encoder == null ? CountKey.Create(raw, actions) : Encoder.Key(raw, actions);
    public int MinGroups { get; init; } = 2;
    public HashSet<string> TrainingRoots { get; init; } = new();
    public Dictionary<string, Cell> Cells { get; init; } = new();
    public Dictionary<string, Moments> Times { get; init; } = new();

    public static CountPolicy Fit(Dataset data, int minGroups = 2, Action? check = null)
    {
        if (minGroups < 1) throw new ArgumentOutOfRangeException(nameof(minGroups));
        var model = new CountPolicy { Encoder = data.Features == null ? null : FeatureMap.Fit(data.Features, data.Rows.Select(r => r.State), check), Manifest = data.Manifest, Project = data.Project, DatasetId = data.Id, MinGroups = minGroups };
        int processed = 0;
        foreach (var ex in data.Rows)
        {
            if (processed++ % 128 == 0) check?.Invoke();
            if (!ex.Candidates.Contains(ex.Action) || ex.CostMs < 0) throw new InvalidDataException("Bad labels");
            model.TrainingRoots.Add(ex.Root);
            if (ex.Ancestor != null) model.TrainingRoots.Add(ex.Ancestor);
            var key = model.Key(ex.State, ex.Candidates) ?? throw new InvalidDataException("Incompatible training state");
            var timing = key + ":" + ex.Action;
            if (!model.Times.TryGetValue(timing, out var t)) model.Times[timing] = t = new();
            t.Add(ex.CostMs);
            if (!model.Transitions.TryGetValue(timing, out var dynamics)) model.Transitions[timing] = dynamics = new();
            dynamics.Add(ex);
            model.AddOutcome(ex);
            if (ex.Source is not ("mechanical" or "human")) continue;
            if (!model.Cells.TryGetValue(key, out var cell)) model.Cells[key] = cell = new();
            cell.Roots.Add(ex.Ancestor ?? ex.Root);
            cell.Counts[ex.Action] = cell.Counts.GetValueOrDefault(ex.Action) + 1;
        }
        if (model.Cells.Count == 0) throw new InvalidDataException("No confirmed demonstrations");
        return model;
    }
    public Estimate Predict(string state, string[] candidates)
    {
        var key = Key(state, candidates);
        if (key == null) return new(null, null, null);
        if (candidates.Length < 2 || candidates.Distinct().Count() != candidates.Length ||
            !Cells.TryGetValue(key, out var cell) || cell.Roots.Count < MinGroups) return new(null, null, null);
        var action = candidates.OrderByDescending(c => cell.Counts.GetValueOrDefault(c)).ThenBy(x => x, StringComparer.Ordinal).First();
        return new(action, (cell.Counts[action] + 1d) / (cell.Counts.Values.Sum() + candidates.Length),
            Times.GetValueOrDefault(key + ":" + action)?.Mean);
    }
    public Score Evaluate(Dataset held, Action? check = null)
    {
        if (held.Project != Project || held.Manifest != Manifest || held.Id != DatasetId ||
           held.Rows.Any(x => TrainingRoots.Contains(x.Root) || TrainingRoots.Contains(x.Ancestor ?? x.Root))) throw new InvalidDataException("Incompatible/overlapping evaluation set");
        int eligible = 0, hits = 0, answered = 0;
        var errors = new List<double>();
        foreach (var ex in held.Rows.Where(x => x.Source is "mechanical" or "human" && x.Candidates.Length >= 2))
        {
            if (eligible % 128 == 0) check?.Invoke();
            eligible++;
            var est = Predict(ex.State, ex.Candidates);
            if (est.Action == null) continue;
            answered++;
            if (est.Action != ex.Action) continue;
            hits++;
            if (est.TimeMs.HasValue) errors.Add(Math.Abs(est.TimeMs.Value - ex.CostMs));
        }
        return new(eligible, answered, hits, answered == 0 ? null : (double)hits / answered,
            eligible == 0 ? null : (double)answered / eligible, errors.Count == 0 ? null : errors.Average(), "insufficient");
    }
    public static string ModelPath(string root, string project, string dataset)
    {
        var name = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { project, dataset })));
        return Path.Combine(root, "models", name + ".json");
    }
    public string Save(string root)
    {
        string path = ModelPath(root, Project, DatasetId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this);
        string tmp = path + "." + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(tmp, bytes);
        try
        {
            try { File.Move(tmp, path); }
            catch (IOException) when (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes)) { }
        }
        finally { File.Delete(tmp); }
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
    public static CountPolicy Load(string root, string project, string dataset, string digest)
    {
        var bytes = File.ReadAllBytes(ModelPath(root, project, dataset));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != digest) throw new InvalidDataException("Artifact digest mismatch");
        return JsonSerializer.Deserialize<CountPolicy>(bytes) ?? throw new InvalidDataException("Empty model");
    }
}
