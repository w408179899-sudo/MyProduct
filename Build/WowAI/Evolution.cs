using AIEngine.Data;
using AIEngine.Learning;
using System.Text.Json;

// Shadow revisions are independent of the execution registry. They never grant control.
internal sealed record ShadowVersion(string Dataset, string Digest, int Roots);
internal sealed record Validation(int Groups, int Eligible, int Answered, int Hits)
{
    public bool Pass => Groups >= 2 && Answered >= 2 && Answered * 2 >= Eligible && Hits * 5 >= Answered * 4;
}
internal sealed record Evolution(int Revision, ShadowVersion? Active, ShadowVersion? Previous,
    ShadowVersion Candidate, Validation Trial, Validation? Baseline, string Reason)
{
    internal static (Evolution State, CountPolicy? Selected) Select(string folder, CountPolicy candidate,
        string digest, Dataset validation)
    {
        var file = Path.Combine(folder, "shadow.json");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Evolution? old = null;
        try { if (File.Exists(file)) old = JsonSerializer.Deserialize<Evolution>(File.ReadAllText(file), options); }
        catch (JsonException) { }
        CountPolicy? Load(ShadowVersion? v)
        {
            if (v == null) return null;
            try
            {
                var policy = CountPolicy.Load(folder, "wow", v.Dataset, v.Digest);
                return policy.Project == "wow" && policy.Manifest == candidate.Manifest && policy.DatasetId == v.Dataset
                    && policy.Encoder != null && policy.TrainingRoots.Count == v.Roots ? policy : null;
            }
            catch (Exception e) when (e is InvalidDataException or IOException or JsonException) { return null; }
        }
        var active = old?.Active;
        var prior = Load(active);
        var previous = old?.Previous;
        bool restored = active != null && prior == null;
        if (restored)
        {
            active = previous;
            prior = Load(active);
            if (prior == null) active = null;
            previous = null;
        }

        var cases = validation.Rows.Where(x => x.Source == "mechanical" && x.Candidates.Length > 1 &&
            !candidate.TrainingRoots.Contains(x.Root) && prior?.TrainingRoots.Contains(x.Root) != true).ToArray();
        Validation Evaluate(CountPolicy model)
        {
            int answered = 0, hits = 0;
            var roots = new HashSet<string>();
            foreach (var x in cases)
            {
                var action = model.Predict(x.State, x.Candidates).Action;
                if (action == null) continue;
                roots.Add(x.Root);
                answered++;
                if (action == x.Action) hits++;
            }
            return new(roots.Count, cases.Length, answered, hits);
        }

        var trial = Evaluate(candidate);
        var baseline = prior == null ? null : Evaluate(prior);
        var next = new ShadowVersion(candidate.DatasetId, digest, candidate.TrainingRoots.Count);
        int revision = old?.Revision ?? 0;
        string reason;
        if (restored) { revision++; reason = "integrity-fallback"; }
        else if (active == next) reason = "unchanged";
        else if (!trial.Pass) reason = "insufficient-validation";
        else if (baseline != null && (trial.Hits < baseline.Hits || trial.Answered < baseline.Answered ||
                 (long)trial.Hits * baseline.Answered < (long)baseline.Hits * trial.Answered ||
                 next.Roots <= active!.Roots)) reason = "no-improvement";
        else
        {
            reason = active == null ? "initial-shadow" : "more-roots-without-regression";
            revision++;
            previous = active;
            active = next;
            prior = candidate;
        }
        var state = new Evolution(revision, active, previous, next, trial, baseline, reason);
        string temp = file + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(state, options));
        File.Move(temp, file, true);
        return (state, prior);
    }
}
