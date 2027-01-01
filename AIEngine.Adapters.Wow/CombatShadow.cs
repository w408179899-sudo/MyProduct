using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using AIEngine.Core;

namespace AIEngine.Adapters.Wow;

// Values must be exported by the host after publication and its normal input checks.
// This assembly has no reader, executor, process handle, training entry point or action callback.
public sealed record Observation(string Origin, string Instance, string Session, string Snapshot, long Tick,
    long Hz, string Clock, int ClassId, int? Energy, int? Points, long Health, long MaximumHealth);
public sealed record SubmissionReceipt(string Instance, string Session, string Snapshot, string Decision,
    string Clock, long Tick, uint Skill, string Receipt);
public sealed record CombatRow(Observation Observation, string Episode, string Decision,
    string BaselineSource, uint Mechanical, ImmutableArray<uint> Candidates, long Deadline, SubmissionReceipt Receipt);
public sealed record Comparison(int Input, int RejectedInputs, Dictionary<string, int> Exclusions, ShadowSummary Disabled,
    ShadowSummary Shadow, string RecordedSequenceDigest, bool SameRecordedSequence, string OutcomeEvidence);
public static class CombatShadow
{
    static string Id(uint skill) => skill.ToString(CultureInfo.InvariantCulture);
    static string? Validate(CombatRow row)
    {
        var s = row.Observation;
        var a = row.Receipt;
        if (s.Origin != "provider-published") return "unpublished";
        if (row.BaselineSource != "mechanical-only") return "mixed-baseline";
        if (new[] { s.Instance, s.Session, s.Snapshot, s.Clock, row.Episode, row.Decision, a.Receipt }.Any(string.IsNullOrWhiteSpace) ||
            s.Instance != a.Instance || s.Session != a.Session || s.Snapshot != a.Snapshot || s.Clock != a.Clock || row.Decision != a.Decision)
            return "unlinked-receipt";
        if (s.Tick < 0 || s.Hz <= 0 || a.Tick < s.Tick || a.Tick >= row.Deadline) return "invalid-time";
        if (s.ClassId <= 0 || s.Health <= 0 || s.MaximumHealth < s.Health || s.Points < 0 || s.Energy < 0) return "invalid-state";
        if (row.Candidates.IsDefaultOrEmpty || row.Candidates.Contains(0u) ||
            row.Candidates.Distinct().Count() != row.Candidates.Length || !row.Candidates.Contains(row.Mechanical) ||
            !row.Candidates.Contains(a.Skill)) return "invalid-candidates";
        return null;
    }
    public static async Task<Comparison> CompareAsync(SchemaCatalog catalog, IEnumerable<CombatRow> input, IAdvisor? advisor,
        TimeSpan budget, CancellationToken stop = default)
    {
        var manifest = catalog.Manifest;
        if (catalog.Project != "wow" || manifest.S("environment") != "combat" || manifest.S("trialArm") != "shadow")
            throw new InvalidDataException("combat:manifest");
        var features = manifest.GetProperty("features");
        foreach (var (name, unit, kind, mask) in new[]{
            ("classId","id","int",""),("health","hp","int",""),("maximumHealth","hp","int",""),
            ("energy","energy","int","energyKnown"),("points","points","int","pointsKnown"),
            ("energyKnown","flag","bool",""),("pointsKnown","flag","bool","")})
            if (!features.TryGetProperty(name, out var f) || f.S("unit") != unit || f.S("type") != kind ||
                (f.TryGetProperty("knownBy", out _) ? f.S("knownBy") : "") != mask)
                throw new InvalidDataException("combat:feature:" + name);
        var rows = input.ToArray();
        if (rows.Any(r => r is not { Observation: not null, Receipt: not null })) throw new InvalidDataException("combat:missing");
        var duplicateRequests = rows.GroupBy(r => (r.Observation.Instance, r.Observation.Session, r.Decision))
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var duplicateReceipts = rows.GroupBy(r => (r.Receipt.Instance, r.Receipt.Session, r.Receipt.Receipt))
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        Dictionary<string, int> errors = new();
        List<RecordedDecision> tape = [];
        foreach (var row in rows)
        {
            stop.ThrowIfCancellationRequested();
            var o = row.Observation;
            var reason = Validate(row);
            if (reason == null && row.Candidates.Any(x => !catalog.Allows(Id(x)))) reason = "unknown-skill";
            if (reason == null && (decimal)(row.Deadline - o.Tick) * 1000 > (decimal)o.Hz * manifest.GetProperty("maxTransitionMs").GetInt64()) reason = "window";
            if (duplicateRequests.Contains((o.Instance, o.Session, row.Decision)) ||
                duplicateReceipts.Contains((row.Receipt.Instance, row.Receipt.Session, row.Receipt.Receipt))) reason = "ambiguous";
            if (reason != null) { errors[reason] = errors.GetValueOrDefault(reason) + 1; continue; }
            var state = JsonSerializer.Serialize(new
            {
                classId = o.ClassId,
                health = o.Health,
                maximumHealth = o.MaximumHealth,
                energy = o.Energy,
                energyKnown = o.Energy.HasValue,
                points = o.Points,
                pointsKnown = o.Points.HasValue
            });
            catalog.ValidateState(Wire.Parse(state), true);
            var binding = new Binding(catalog.Project, o.Instance, o.Session, row.Episode, "combat", catalog.Id, catalog.Profile, manifest.S("policy"), 1);
            var request = new Request(row.Decision, binding, new(o.Snapshot, o.Tick, o.Hz, o.Clock, state, true),
                [.. row.Candidates.Select(x => new Candidate(Id(x), "skill", "{}", [], true))], row.Deadline);
            tape.Add(new(request, Id(row.Mechanical), Id(row.Receipt.Skill)));
        }
        string Digest() => Bundle.Digest(JsonSerializer.SerializeToUtf8Bytes(tape.Select(x => new
        {
            x.Request.Scope.Instance,
            x.Request.Scope.Session,
            x.Request.Id,
            x.Submitted
        })));
        var before = Digest();
        var off = await ShadowAdapter.CompareAsync(tape, null, budget, stop);
        var on = await ShadowAdapter.CompareAsync(tape, advisor, budget, stop);
        return new(rows.Length, rows.Length - tape.Count, errors, off, on, before, tape.Count > 0 && before == Digest(),
            "Recorded submissions only. No execution or counterfactual reward.");
    }
}
