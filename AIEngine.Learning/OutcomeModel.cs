using AIEngine.Data;
using AIEngine.Core;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AIEngine.Learning;

public sealed class BinaryCell
{
    public int Seen { get; set; }
    public int Positive { get; set; }
    public HashSet<string> Groups { get; init; } = new();
    public void Observe(string root, bool positive)
    {
        Groups.Add(root);
        Seen++;
        if (positive) Positive++;
    }
    public double? Estimate(int minimum) => Groups.Count >= minimum ? (Positive + 1d) / (Seen + 2d) : null;
}
public sealed class ReturnCell
{
    public BinaryCell Failure { get; init; } = new();
    public Moments Duration { get; init; } = new();
    public Dictionary<string, Moments> Rewards { get; init; } = new();
}
public sealed record PredictionQuality(int Eligible, int Answered, double? Coverage, double? Brier, double? DurationMae);
public sealed record OutcomeReport(PredictionQuality Risk, PredictionQuality Return, string Scope);

public sealed partial class CountPolicy
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, BinaryCell>? Risks { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ReturnCell>? Returns { get; set; }
    static string RiskKey(Example row, RiskOutcome label) => JsonSerializer.Serialize(new
    {
        label.Feature,
        label.WindowMs,
        state = CountKey.Create(row.State, row.Candidates),
        row.Action
    });
    static string ReturnKey(EpisodeOutcome result) => JsonSerializer.Serialize(new { result.Policy, result.Arm });
    void AddOutcome(Example row)
    {
        string group = row.Ancestor ?? row.Root;
        if (row.Risk is { } label)
        {
            Risks ??= new();
            var key = RiskKey(row, label);
            if (!Risks.TryGetValue(key, out var cell)) Risks[key] = cell = new();
            cell.Observe(group, label.Occurred);
        }
        if (row.Outcome is { } episode)
        {
            Returns ??= new();
            var key = ReturnKey(episode);
            if (!Returns.TryGetValue(key, out var cell)) Returns[key] = cell = new();
            cell.Failure.Observe(group, episode.Result == "failure");
            cell.Duration.Add(episode.ElapsedMs);
            foreach (var reward in episode.Rewards)
            {
                var metric = JsonSerializer.Serialize(new { reward.Metric, reward.Unit });
                if (!cell.Rewards.TryGetValue(metric, out var values)) cell.Rewards[metric] = values = new();
                values.Add(reward.Value);
            }
        }
    }
    public OutcomeReport EvaluateOutcomes(Dataset held, Action? check = null)
    {
        if (held.Project != Project || held.Manifest != Manifest || held.Id != DatasetId ||
            held.Rows.Any(r => TrainingRoots.Contains(r.Root) || TrainingRoots.Contains(r.Ancestor ?? r.Root)))
            throw new InvalidDataException("Incompatible/overlapping outcomes");
        int risk = 0, episodes = 0, n = 0;
        var errors = new List<double>();
        var brier = new List<double>();
        var durations = new List<double>();
        foreach (var row in held.Rows)
        {
            if (n++ % 128 == 0) check?.Invoke();
            if (row.Risk is { } label)
            {
                risk++;
                if (Risks?.GetValueOrDefault(RiskKey(row, label))?.Estimate(MinGroups) is double p)
                    errors.Add(Math.Pow(p - (label.Occurred ? 1 : 0), 2));
            }
            if (row.Outcome is { } episode)
            {
                episodes++;
                var cell = Returns?.GetValueOrDefault(ReturnKey(episode));
                if (cell?.Failure.Estimate(MinGroups) is double p)
                {
                    brier.Add(Math.Pow(p - (episode.Result == "failure" ? 1 : 0), 2));
                    durations.Add(Math.Abs(cell.Duration.Mean - episode.ElapsedMs));
                }
            }
        }
        static PredictionQuality Score(int count, List<double> scores, double? mae) => new(count, scores.Count,
            count == 0 ? null : (double)scores.Count / count, scores.Count == 0 ? null : scores.Average(), mae);
        return new(Score(risk, errors, null), Score(episodes, brier, durations.Count == 0 ? null : durations.Average()),
            "Observed policy outcomes only. No counterfactual or promotion.");
    }
}
