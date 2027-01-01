using AIEngine.Core;
using System.Security.Cryptography;
using System.Text.Json;

namespace AIEngine.Runtime;

public sealed class CountAdvisor : IVersionedAdvisor
{
    public string PolicyId => policy;
    public string? CompatibilityId { get; private set; }
    sealed record Model(string Project, string Manifest, int MinGroups, Dictionary<string, Cell> Cells, FeatureMap? Encoder = null);
    readonly Model model;
    readonly string policy;
    public CountAdvisor(string path, string digest)
    {
        var data = File.ReadAllBytes(path);
        if (Convert.ToHexString(SHA256.HashData(data)) != digest) throw new InvalidDataException("Bad artifact digest");
        model = JsonSerializer.Deserialize<Model>(data) ?? throw new InvalidDataException("Empty model");
        if (model.MinGroups < 1 || model.Cells == null || model.Cells.Values.Any(c => c.Roots == null ||
            c.Counts == null || c.Counts.Count == 0 || c.Counts.Values.Any(n => n <= 0))) throw new InvalidDataException("Invalid counts");
        policy = digest;
    }
    public static Task<CountAdvisor> LoadForHostAsync(string root, string revision, SchemaCatalog catalog, KnowledgeState knowledge, CancellationToken stop = default)
    {
        var dir = Bundle.DirectoryFor(root, catalog.Project, revision);
        var spec = Bundle.Verify(dir, revision);
        if (knowledge.Project != catalog.Project || knowledge.Manifest != catalog.Id || !knowledge.Ready || knowledge.Revision != spec.KnowledgeRevision)
            throw new InvalidDataException("Stale knowledge");
        foreach (var section in new[] { "features", "actions" })
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(catalog.Manifest.GetProperty(section));
            if (Bundle.Digest(bytes) != spec.Files[section + ".json"].Digest)
                throw new InvalidDataException("Incompatible " + section);
        }
        return WithEncoding();
        async Task<CountAdvisor> WithEncoding()
        {
            var loaded = await LoadBundleAsync(root, revision, catalog.Project, catalog.Manifest.S("environment"), catalog.Id, stop).ConfigureAwait(false);
            if (loaded.model.Encoder?.SpecDigest != FeatureMap.Digest(FeatureSpec.From(catalog.Manifest)))
                throw new InvalidDataException("Incompatible feature encoder. Retrain on a new dataset.");
            return loaded;
        }
    }
    public static async Task<CountAdvisor> LoadBundleAsync(string root, string revision, string project,
        string scenario, string manifest, CancellationToken stop = default)
    {
        string dir = Bundle.DirectoryFor(root, project, revision);
        var spec = Bundle.Verify(dir, revision);
        if (spec.Project != project || spec.Scenario != scenario || spec.Manifest != manifest)
            throw new InvalidDataException("Incompatible bundle scope");
        var advisor = new CountAdvisor(Path.Combine(dir, "model"), spec.ModelRevision);
        if (advisor.model.Project != project || advisor.model.Manifest != manifest) throw new InvalidDataException("Incompatible model");
        var cases = JsonSerializer.Deserialize<GoldenCase[]>(await File.ReadAllBytesAsync(Path.Combine(dir, "golden-predictions.json"), stop));
        if (cases == null || cases.Length == 0 || !cases.Any(x => x.Answer != null)) throw new InvalidDataException("No positive self-test");
        var binding = new Binding(project, "probe", "probe", "probe", scenario, manifest, "probe", spec.ModelRevision, 0);
        foreach (var item in cases)
        {
            var request = new Request("gold", binding, new("state", 0, 1, "fixture", item.State, true),
                [.. item.Candidates.Select(id => new Candidate(id, id, "{}", [], true))], 1);
            var advice = await advisor.DecideAsync(request, stop);
            if (advice.Id != item.Answer || advice.Score != item.Probability ||
               advice.Reason != (item.Answer == null ? Reject.Uncovered : Reject.None)) throw new InvalidDataException("Golden prediction mismatch");
        }
        advisor.CompatibilityId = Bundle.Digest(JsonSerializer.SerializeToUtf8Bytes(new
        {
            project,
            scenario,
            manifest,
            spec.KnowledgeRevision,
            features = spec.Files["features.json"].Digest,
            actions = spec.Files["actions.json"].Digest
        }));
        advisor.scenario = scenario;
        return advisor;
    }
    string? scenario;
    public ValueTask<Advice> DecideAsync(Request r, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        ValueTask<Advice> Reply(Reject code, string? id = null, double? score = null) =>
            ValueTask.FromResult(new Advice(r.Id, r.Scope, r.State.Id, id, code, score, null));
        if (!r.State.Valid || (scenario != null && scenario != r.Scope.Scenario) || r.Scope.Project != model.Project || r.Scope.Manifest != model.Manifest || r.Scope.Policy != policy)
            return Reply(Reject.Stale);
        var actions = r.Candidates.Select(x => x.Id).ToArray();
        if (model.Encoder != null && model.Encoder.Environment != r.Scope.Scenario) return Reply(Reject.Stale);
        string? key;
        try
        {
            foreach (var c in r.Candidates)
            {
                var parameters = Wire.Parse(c.ParametersJson);
                if (parameters.ValueKind != JsonValueKind.Object || parameters.EnumerateObject().Any()) return Reply(Reject.Uncovered);
            }
            key = model.Encoder == null ? CountKey.Create(r.State.DataJson, actions) : model.Encoder.Key(r.State.DataJson, actions);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException) { return Reply(Reject.Illegal); }
        if (key == null || actions.Length < 2 || actions.Distinct().Count() != actions.Length ||
            !model.Cells.TryGetValue(key, out var cell) ||
            cell.Roots.Count < model.MinGroups) return Reply(Reject.Uncovered);
        string answer = actions.OrderByDescending(x => cell.Counts.GetValueOrDefault(x)).ThenBy(x => x, StringComparer.Ordinal).First();
        if (!cell.Counts.TryGetValue(answer, out long count)) return Reply(Reject.Uncovered);
        return Reply(Reject.None, answer, (count + 1d) / (cell.Counts.Values.Sum() + actions.Length));
    }
}
