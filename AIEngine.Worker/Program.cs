using AIEngine.Data;
using AIEngine.Learning;
using System.Text.Json;
using System.Text;

Console.OutputEncoding = new UTF8Encoding(false);
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
try
{
    if (args.Length < 1 || args.Length % 2 == 0) throw new ArgumentException("import|replay --project ID --data-root DIR [--manifest FILE --input FILE | --session ID --episode ID]");
    var pairs = args.Skip(1).Chunk(2).ToDictionary(x => x[0], x => x[1]);
    string Arg(string name) => pairs.TryGetValue("--" + name, out var s) && !string.IsNullOrWhiteSpace(s) ? s : throw new ArgumentException("Missing --" + name);
    int Limit(string name, int value) => pairs.TryGetValue("--" + name, out var v) ?
        int.TryParse(v, out var n) ? n : throw new ArgumentException("Invalid limit " + name) : value;
    var budget = new AIEngine.Core.ResourceBudget(Limit("max-memory-mib", 512), Limit("min-free-mib", 256),
        Limit("cpu-percent", 80), Limit("concurrency", 1)).Validate();
    if (args[0] == "manage")
    {
        var method = Arg("method");
        var write = method is "import-segment" or "submit" or "pause" or "resume" or "rollback";
        var request = new AIEngine.Core.AdminRequest(Guid.NewGuid(), method, Arg("project"), Scope: write ? Arg("scope") : "",
            ExpectedRevision: write || method == "disable" ? long.Parse(Arg("revision")) : 0, CommandId: write || method == "disable" ? Guid.Parse(Arg("command")) : Guid.Empty,
            Digest: pairs.GetValueOrDefault("--digest", ""), Args: pairs.GetValueOrDefault("--reason", ""), Instance: method is "health" or "disable" ? Arg("instance") : "",
            Session: method == "disable" ? Arg("session") : "");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await AIEngine.Core.Management.Query(request, deadline.Token);
        Console.WriteLine(JsonSerializer.Serialize(AIEngine.Core.Wire.Parse(response), options));
        return 0;
    }
    if (args[0] == "serve")
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        var source = pairs.ContainsKey("--source-root") ? new ManagementServer.Source(Arg("project"), Arg("manifest-id"), Arg("source-root"), Arg("index")) : null;
        var segments = new SegmentRegistry();
        if (pairs.ContainsKey("--segment")) segments.Register(Arg("segment-id"), File.ReadAllText(Arg("manifest")), Arg("segment"));
        return await ManagementServer.Run(Arg("data-root"), cancel.Token, budget, source, segments);
    }
    if (args[0] == "compare-wow")
    {
        Console.WriteLine(JsonSerializer.Serialize(await CombatComparison.Read(Arg("input"), Arg("manifest"), CancellationToken.None), options));
        return 0;
    }
    if (args[0] == "audit-wow")
    {
        Console.WriteLine(JsonSerializer.Serialize(HistoricalReader.Audit(Arg("input")), options));
        return 0;
    }
    var command = args[0];
    if (args[0] == "restore")
    {
        if (Directory.Exists(Arg("backup"))) ExperienceStore.RestoreSnapshot(Arg("backup"), Arg("data-root"));
        else ExperienceStore.RestoreIsolated(Arg("backup"), Arg("data-root"));
        Console.WriteLine("{\"restored\":true}"); return 0;
    }
    using var store = new ExperienceStore(Arg("data-root"), readOnly: command is "overview" or "reports" or "quarantine" or "trace" or "replay" or "day");
    var project = command is "train" or "evaluate" or "transitions" or "outcomes" && !pairs.ContainsKey("--project")
        ? store.ResolveProject(Arg("dataset")) : Arg("project");
    using var resources = new TrainingResources(Arg("data-root"), budget);
    if (command == "measure-fit")
    {
        var data = store.Partition(project, Arg("dataset"), "train");
        if (!int.TryParse(Arg("seconds"), out var seconds) || seconds is < 1 or > 4000) throw new ArgumentException("Duration");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        int iterations = 0;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            _ = CountPolicy.Fit(data);
            iterations++;
            if (iterations == 1) Console.WriteLine("ready");
        }
        Console.WriteLine(JsonSerializer.Serialize(new { iterations, cpuMs = process.TotalProcessorTime.TotalMilliseconds, peakBytes = process.PeakWorkingSet64 }));
        return 0;
    }
    if (args[0] == "watch")
    {
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        var path = Arg("input");
        var manifest = File.ReadAllText(Arg("manifest"));
        var catalog = new AIEngine.Core.SchemaCatalog(manifest);
        if (project != catalog.Project) throw new InvalidDataException("Project mismatch");
        var seconds = int.Parse(pairs.GetValueOrDefault("--interval", "30"));
        if (seconds is < 0 or > 86400) throw new ArgumentException("Expected 0..86400 seconds");
        var known = new Dictionary<string, (long, DateTime)>();
        long previousRevision = -1;
        bool scan = true;
        do
        {
            int inserted = 0, quarantined = 0;
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*.jsonl").OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                cancel.Token.ThrowIfCancellationRequested();
                var stamp = (file.Length, file.LastWriteTimeUtc);
                if (known.TryGetValue(file.FullName, out var prior) && prior == stamp) continue;
                var stats = store.Import(project, manifest, file.FullName);
                inserted += stats.Inserted; quarantined += stats.Quarantined;
                known[file.FullName] = stamp;
            }
            var revision = store.Knowledge(project, catalog.Id).Revision;
            var health = resources.Sample();
            if (!health.Allowed)
            {
                scan = true;
                Console.WriteLine(JsonSerializer.Serialize(new { inserted, quarantined, health, training = (object?)null }, options));
                if (seconds == 0) break;
                await Task.Delay(TimeSpan.FromSeconds(seconds), cancel.Token);
                continue;
            }
            var discovery = scan || revision != previousRevision || inserted > 0 || quarantined > 0 ? store.Discover(manifest) : null;
            previousRevision = revision;
            scan = false;
            object? training = null;
            if (discovery is { Status: "Ready", Dataset: { } dataset }) training = TrainingJob.Run(store, Arg("data-root"), project, dataset, cancel.Token, scheduled: discovery.JobId, resources: resources);
            else if (store.NextReady(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), project, catalog.Id) is { } retry)
                training = TrainingJob.Run(store, Arg("data-root"), project, retry.Task.id, cancel.Token, retry.Task.seed, retry.Id, resources);
            Console.WriteLine(JsonSerializer.Serialize(new { inserted, quarantined, discovery, training }, options));
            if (seconds == 0 || cancel.IsCancellationRequested) break;
            await Task.Delay(TimeSpan.FromSeconds(seconds), cancel.Token);
        } while (!cancel.IsCancellationRequested);
        return 0;
    }
    object Freeze()
    {
        var data = store.Freeze(project, Arg("manifest-id"), Arg("dataset"));
        return new { data.Id, samples = data.Rows.Length, roots = data.Rows.Select(x => x.Root).Distinct().Count() };
    }
    object Train()
    {
        if (pairs.ContainsKey("--task") || pairs.ContainsKey("--seed"))
        {
            if (Arg("task") != "clone-v1" || !int.TryParse(Arg("seed"), out int seed)) throw new ArgumentException("Expected --task clone-v1 --seed INT");
            return TrainingJob.Run(store, Arg("data-root"), project, Arg("dataset"), CancellationToken.None, seed, resources: resources);
        }
        resources.Check();
        var model = CountPolicy.Fit(store.Partition(project, Arg("dataset"), "train", resources.Check), check: resources.Check);
        var digest = model.Save(Arg("data-root"));
        return new { model.DatasetId, model.Manifest, cells = model.Cells.Count, digest };
    }
    object Evaluate()
    {
        var dataset = Arg("dataset");
        if (pairs.ContainsKey("--candidate"))
        {
            var candidate = Arg("candidate");
            var source = AIEngine.Core.Bundle.DirectoryFor(Arg("data-root"), project, candidate);
            var spec = AIEngine.Core.Bundle.Verify(source, candidate);
            if (spec.Project != project || spec.Dataset != dataset) throw new InvalidDataException("Wrong project or dataset");
            var scope = spec.Algorithm + "/" + spec.Manifest;
            var knowledge = store.Knowledge(project, spec.Manifest);
            if (!knowledge.Ready || knowledge.Revision != spec.KnowledgeRevision) throw new InvalidOperationException("Stale knowledge");
            var parent = store.ReadRelease(project, scope);
            if (parent.Revision != spec.ParentRevision || parent.Bundle != Arg("baseline") || spec.ParentBundle != parent.Bundle)
                throw new InvalidOperationException("Stale baseline");
            if (Arg("objective") != "imitation") throw new ArgumentException("Supported objective: imitation");
            var policy = JsonSerializer.Deserialize<CountPolicy>(File.ReadAllBytes(Path.Combine(source, "model")))
                ?? throw new InvalidDataException("Missing model");
            var score = policy.Evaluate(store.Partition(project, dataset, "test"));
            string reportId = Guid.NewGuid().ToString("N");
            var result = new
            {
                reportId,
                score.Verdict,
                score.Coverage,
                score.Hits,
                score.Eligible,
                score.Answered,
                reason = "Held-out agreement only. Independent paired task outcomes required.",
                baseline = parent.Bundle,
                objective = "imitation"
            };
            store.AddEvaluation(project, scope, reportId, dataset, candidate, parent.Revision, score.Verdict, JsonSerializer.Serialize(result));
            return result;
        }
        var model = CountPolicy.Load(Arg("data-root"), project, dataset, Arg("digest"));
        var part = Arg("partition");
        if (part is not ("validation" or "test")) throw new ArgumentException("Expected validation or test");
        var held = store.Partition(project, dataset, part);
        if (command == "outcomes") return model.EvaluateOutcomes(held);
        if (command == "forecast")
        {
            var limits = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(Arg("limits"))) ?? throw new ArgumentException("Missing limits");
            var forecasts = model.ForecastPartition(held, int.Parse(Arg("horizon")), limits, double.Parse(Arg("time-limit"), System.Globalization.CultureInfo.InvariantCulture));
            return new { trajectories = forecasts.Length, accepted = forecasts.Sum(f => f.Accepted.Length), forecasts };
        }
        return args[0] == "transitions" ? model.EvaluateTransitions(held) : model.Evaluate(held);
    }
    object output = args[0] switch
    {
        "review-pack" => store.CreateReview(project, Arg("dataset"), Arg("output")),
        "review-score" => store.ScoreReview(project, Arg("dataset"), Arg("deck"), Arg("ratings")),
        "pipeline" => TrainingJob.Run(store, Arg("data-root"), project, Arg("dataset"), CancellationToken.None, resources: resources),
        "knowledge-preview" => store.InspectKnowledge(project, Arg("manifest-id"), Arg("source-root"), Arg("index")),
        "knowledge-apply" => store.InspectKnowledge(project, Arg("manifest-id"), Arg("source-root"), Arg("index"), Arg("digest")),
        "knowledge" => store.Knowledge(project, Arg("manifest-id")),
        "knowledge-review" => store.KnowledgeCommand(new(Guid.NewGuid(), "knowledge-" + Arg("operation"), project, Dataset: Arg("entry"),
            Scope: Arg("manifest-id"), ExpectedRevision: long.Parse(Arg("revision")), CommandId: Guid.Parse(Arg("command")),
            Digest: Arg("digest"), Args: Arg("evidence")), Arg("manifest-id"), Arg("source-root"), Arg("index")),
        "trace" => store.Trace(project, Arg("session"), Arg("episode"), Arg("instance"), pairs.GetValueOrDefault("--decision", "")),
        "quarantine" => store.RecentIssues(project, pairs.TryGetValue("--before", out var before) ? long.Parse(before) : 0),
        "overview" => store.Overview(project),
        "day" => store.Day(project, DateOnly.ParseExact(Arg("date"), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), pairs.GetValueOrDefault("--zone", "UTC")),
        "reports" => store.Reports(project),
        "backup" => new { path = store.BackupSnapshot(Arg("destination")) },
        "freeze" => Freeze(),
        "train" => Train(),
        "evaluate" or "transitions" or "forecast" or "outcomes" => Evaluate(),
        "import" => store.Import(project, File.ReadAllText(Arg("manifest")), Arg("input"), pairs.GetValueOrDefault("--generation")),
        "replay" => store.Replay(project, Arg("session"), Arg("episode"), pairs.GetValueOrDefault("--instance")),
        _ => throw new ArgumentException("Expected import, replay, overview, freeze, pipeline, train, evaluate, day, reports, backup, restore, serve or audit-wow")
    };
    var serialized = JsonSerializer.Serialize(output, options);
    if (command == "day" && pairs.ContainsKey("--output")) AIEngine.Core.ReportExport.Write(Arg("output"), serialized);
    Console.WriteLine(serialized);
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = e.Message }));
    return e switch
    {
        InvalidOperationException => 4,
        OperationCanceledException => 6,
        InvalidDataException or FileNotFoundException => 3,
        ArgumentException or JsonException or KeyNotFoundException => 2,
        _ => 5
    };
}
