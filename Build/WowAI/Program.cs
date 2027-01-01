using AIEngine.Adapters.Wow;
using AIEngine.Core;
using AIEngine.Data;
using AIEngine.Learning;
using System.Text.Json.Serialization;
using System.Text.Json;

int ownerId = 0;
bool managed = args.Length == 4 && args[2] == "--owner" && int.TryParse(args[3], out ownerId) && ownerId > 0;
if (!managed && (args.Length is < 2 or > 3 || args.Length == 3 && args[2] != "--watch"))
{
    Console.Error.WriteLine("WowAI <export-directory> <analysis-directory> [--watch]");
    return 2;
}
var input = Path.GetFullPath(args[0]);
var output = Path.GetFullPath(args[1]);
Directory.CreateDirectory(output);
using var owner = managed ? System.Diagnostics.Process.GetProcessById(ownerId) : null;
using var exclusive = new FileStream(Path.Combine(output, "analysis.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
bool watch = args.Length >= 3;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    PropertyNameCaseInsensitive = false,
    NumberHandling = JsonNumberHandling.Strict
};
string? previous = null;
long nextBatch = 0;
do
{
    if (owner?.HasExited == true) break;
    if (managed)
    {
        Save(Path.Combine(output, "heartbeat.json"), JsonSerializer.Serialize(new
        {
            pid = Environment.ProcessId, ownerId, utc = DateTimeOffset.UtcNow,
            assembly = typeof(CountPolicy).Assembly.ManifestModule.ModuleVersionId, mode = "shadow"
        }));
        foreach (var path in Directory.EnumerateFiles(input, "*.instance"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Entry.Id(id)) continue;
            var target = Path.Combine(output, id + ".profile.json");
            if (!File.Exists(target))
                Save(target, JsonSerializer.Serialize(AIEngine.Runtime.ProfileFactory.Create(), json));
        }
    }
    var files = Directory.GetFiles(input, "*.wow.jsonl").Order(StringComparer.Ordinal).ToArray();
    var watermark = string.Join("|", files.Select(p => p + ":" + new FileInfo(p).Length + ":" + File.GetLastWriteTimeUtc(p).Ticks));
    if (previous != watermark && Environment.TickCount64 >= nextBatch)
    {
        try
        {
            var rows = new List<Entry>();
            int malformed = 0, partial = 0;
            foreach (var file in files)
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                // Pin the end so a concurrent append cannot complete a different batch.
                var length = stream.Length;
                if (!managed && length > 64L * 1024 * 1024)
                    throw new InvalidDataException("Manual batch exceeds 64 MiB. Rotate the export folder between runs.");
                var buffer = new byte[Wire.MaxBytes];
                int used = 0;
                while (stream.Position < length)
                {
                    int valueByte = stream.ReadByte();
                    if (valueByte < 0) throw new IOException("Export truncated");
                    if (valueByte != 10)
                    {
                        if (used < buffer.Length) buffer[used] = (byte)valueByte;
                        if (used <= buffer.Length) used++;
                        continue;
                    }
                    if (used > buffer.Length) { malformed++; used = 0; continue; }
                    var line = System.Text.Encoding.UTF8.GetString(buffer, 0, used);
                    used = 0;
                    try
                    {
                        var value = Wire.Parse(line);
                        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("lost", out _) ||
                            !value.TryGetProperty("tick", out _)) { malformed++; continue; }
                        var e = value.Deserialize<Entry>(json);
                        if (e?.Kind == "submitted" && (!value.TryGetProperty("legacyAdvice", out _) ||
                            !value.TryGetProperty("acknowledged", out _) || !value.TryGetProperty("restricted", out _)))
                        { malformed++; continue; }
                        if (e is { Linked: true } && Path.GetFileName(file) == e.Instance + ".wow.jsonl") rows.Add(e);
                        else malformed++;
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException) { malformed++; }
                }
                if (used != 0) partial++;
            }
            var duplicates = rows.Where(x => x.Kind == "submitted").GroupBy(x => x.Receipt)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            var accepted = new List<(Entry Start, Entry? End)>();
            int rejected = 0;
            foreach (var group in rows.GroupBy(e => e.Decision))
            {
                var pair = group.ToArray();
                var first = pair[0];
                if (!first.Submission || duplicates.Contains(first.Receipt) || pair.Length > 2 ||
                    pair.Length == 2 && (pair[1].Session != first.Session || pair[1].Root != first.Root ||
                    pair[1].Instance != first.Instance || pair[1].Kind is not ("confirmed" or "unknown" or "no_effect") ||
                    pair[1].Tick < first.Tick))
                { rejected++; continue; }
                accepted.Add((first, pair.ElementAtOrDefault(1)));
            }
            var reports = new List<object>();
            foreach (var group in accepted.GroupBy(p => p.Start.Configuration))
                reports.Add(await Analyze(group.ToArray(), output, json));
            var result = JsonSerializer.Serialize(new { malformed, partial, rejected,
                dropped = rows.GroupBy(e => e.Instance).Sum(g => g.Max(e => e.Lost)), reports, activated = false }, json);
            Save(Path.Combine(output, "summary.json"), result);
            Console.WriteLine(result);
            previous = watermark;
            // Coalesce larger daily runs. Always process immediately on a fresh supervisor.
            if (managed)
                nextBatch = Environment.TickCount64 + (rows.Count >= 2000 ? 900000 : rows.Count >= 200 ? 60000 : 0);
        }
        catch (Exception ex) when (watch && ex is IOException or InvalidDataException or JsonException)
        {
            Save(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, error = ex.GetType().Name }));
            Console.Error.WriteLine(ex.Message);
        }
    }
    if (watch) await Task.Delay(3000);
} while (watch);
return 0;

static void Save(string path, string value)
{
    var tmp = path + "." + Guid.NewGuid().ToString("N");
    File.WriteAllText(tmp, value);
    File.Move(tmp, path, true);
}

static async Task<object> Analyze((Entry Start, Entry? End)[] pairs, string output, JsonSerializerOptions json)
{
    var manifest = pairs[0].Start.Manifest();
    var schema = new SchemaCatalog(manifest);
    var folder = Path.Combine(output, schema.Id);
    Directory.CreateDirectory(folder);
    Save(Path.Combine(folder, "manifest.json"), manifest);
    var eligible = pairs.Where(x => x.Start.Skill == x.Start.Mechanical && x.Start.LegacyAdvice == null && !x.Start.Restricted && x.Start.Acknowledged != false &&
        x.End is { Kind: "confirmed", Origin: "provider-published", State: true, Presses: 1 } end && end.Lost == x.Start.Lost &&
        end.Tick - x.Start.Tick <= x.Start.Hz * 8 && end.Snapshot != x.Start.Snapshot &&
        unchecked((int)(end.GameTick!.Value - x.Start.GameTick!.Value)) > 0).ToArray();
    var events = string.Concat(eligible.SelectMany(x => x.Start.Events(x.End!, schema)).Select(x => x + "\n"));
    var eventPath = Path.Combine(folder, "events.jsonl");
    Save(eventPath, events);
    CountPolicy? model = null;
    Score? score = null;
    Evolution? evolution = null;
    string? digest = null;
    int inserted = 0;
    if (events.Length > 0)
    {
        using var store = new ExperienceStore(folder);
        var import = store.Import("wow", manifest, eventPath);
        if (import.Quarantined > 0) throw new InvalidDataException("Quarantined training evidence");
        inserted = import.Inserted;
        var frozen = store.PendingTraining("wow", schema.Id);
        if (frozen != null)
        {
            var current = eligible.Select(x => x.Start.Decision + "-3").ToHashSet();
            if (!current.SetEquals(frozen.Rows.Select(x => x.Episode)))
                throw new InvalidDataException("Input changed or disappeared. Rebuild into an empty analysis directory.");
            var train = store.Partition("wow", frozen.Id, "train");
            var test = store.Partition("wow", frozen.Id, "test");
            var trained = CountPolicy.Fit(train);
            var artifact = CountPolicy.ModelPath(folder, "wow", frozen.Id);
            try { digest = trained.Save(folder); }
            catch (IOException) when (File.Exists(artifact))
            {
                // A frozen dataset has deterministic model bytes. Preserve a damaged file for diagnosis.
                File.Move(artifact, artifact + "." + Guid.NewGuid().ToString("N") + ".invalid");
                digest = trained.Save(folder);
            }
            model = CountPolicy.Load(folder, "wow", frozen.Id, digest);
            score = model.Evaluate(test);
            (evolution, model) = Evolution.Select(folder, model, digest, store.Partition("wow", frozen.Id, "validation"));
        }
    }
    var advisor = new Observer(model);
    var tape = pairs.Select(x => x.Start.Row()).ToArray();
    var comparison = await CombatShadow.CompareAsync(schema, tape, advisor, TimeSpan.FromMilliseconds(500));
    var decisions = pairs.Select(x => JsonSerializer.Serialize(new
    {
        x.Start.Decision, x.Start.Mechanical, x.Start.LegacyAdvice, submitted = x.Start.Skill,
        outcome = x.End?.Kind ?? "pending", engine = advisor.Suggestions.GetValueOrDefault(x.Start.Decision),
        trainingRoot = model?.TrainingRoots.Contains(x.Start.Root) ?? false
    }, json));
    Save(Path.Combine(folder, "decisions.jsonl"), string.Join("\n", decisions) + "\n");
    var lines = tape.Select(row => JsonSerializer.Serialize(new { row, suggestion = advisor.Suggestions.GetValueOrDefault(row.Decision) }, json));
    Save(Path.Combine(folder, "combat-shadow.jsonl"), string.Join("\n", lines) + "\n");
    return new { manifest = schema.Id, submitted = pairs.Length, confirmed = pairs.Count(x => x.End?.Kind == "confirmed"), eligible = eligible.Length,
        noEffect = pairs.Count(x => x.End?.Kind == "no_effect"),
        unknown = pairs.Count(x => x.End == null || x.End.Kind == "unknown"), inserted,
        dataset = evolution?.Candidate.Dataset, digest, score, evolution, comparison };
}

internal sealed class Observer(CountPolicy? policy) : IAdvisor
{
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, uint?> Suggestions = new();
    public ValueTask<Advice> DecideAsync(Request r, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var p = policy != null && !policy.TrainingRoots.Contains(r.Scope.Episode)
            ? policy.Predict(r.State.DataJson, r.Candidates.Select(x => x.Id).ToArray()) : null;
        if (uint.TryParse(p?.Action, out var id)) Suggestions[r.Id] = id;
        return ValueTask.FromResult(new Advice(r.Id, r.Scope, r.State.Id, p?.Action,
            p?.Action == null ? Reject.Uncovered : Reject.None, p?.Probability, null));
    }
}
