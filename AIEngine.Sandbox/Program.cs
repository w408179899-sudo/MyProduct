using AIEngine.Sandbox;
using System.Text.Json;
if (args.FirstOrDefault() == "measure") return await LoadProbe.Run(args);
if (args.FirstOrDefault() == "host")
{
    var opts = args.Skip(1).Chunk(2).ToDictionary(p => p[0], p => p[1]);
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    return await new AIEngine.Sandbox.Host.LiveSandbox().Run(opts["--data-root"], opts["--instance"],
        opts.GetValueOrDefault("--source"), opts.GetValueOrDefault("--bundle"), stop.Token, opts.GetValueOrDefault("--follow"));
}

if (args.Length == 2 && args[0] == "collect")
{
    int maps = 0, transitions = 0;
    for (int width = 5; width <= 9; width++)
        for (int barrier = 2; barrier <= width - 2; barrier++)
        {
            var result = await GridHost.Run(args[1], "off", new Grid(width, barrier));
            if (result.Replay.TerminalLabels != 1 || result.Import.Quarantined != 0) return 1;
            maps++; transitions += result.Replay.Transitions;
        }
    Console.WriteLine(JsonSerializer.Serialize(new { maps, transitions, manifest = "grid-off" }));
    return 0;
}
if (args.Length is 7 or 9 && args[0] == "learned-trial")
{
    var opts = args.Skip(1).Chunk(2).ToDictionary(x => x[0], x => x[1]);
    string baseline = opts.GetValueOrDefault("--baseline", "teacher");
    if (baseline is not ("teacher" or "recovery") || opts.Count == 4 && !opts.ContainsKey("--baseline") || !opts.ContainsKey("--source") || !opts.ContainsKey("--output") || !opts.ContainsKey("--bundle")) return 2;
    try
    {
        Console.WriteLine(JsonSerializer.Serialize(await new AIEngine.Sandbox.Host.LearnedTrial(baseline == "recovery").Run(opts["--source"], opts["--bundle"], opts["--output"]), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return 0;
    }
    catch (Exception e) { Console.Error.WriteLine(e.Message); return e is InvalidDataException ? 3 : 5; }
}
if (args.Length == 2 && args[0] == "handoff")
{
    Console.WriteLine(JsonSerializer.Serialize(await AIEngine.Sandbox.Host.Handoff.Run(args[1])));
    return 0;
}
if (args.Length == 7 && args[0] == "run-experiment")
{
    var options = args.Skip(1).Chunk(2).ToDictionary(x => x[0], x => x[1]);
    if (options.GetValueOrDefault("--suite") != "grid" || !int.TryParse(options.GetValueOrDefault("--seed"), out var seed) ||
        !options.TryGetValue("--output", out var root)) return 2;
    string runId = Guid.NewGuid().ToString("N");
    var r = ExperimentRunner.Run(seed, Path.Combine(root, runId));
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        runId,
        r.Episodes,
        r.States,
        r.MeanSaving,
        r.Interval,
        verdict = r.Verdict,
        groupReports = r.GroupReports,
        violations = r.GroupReports.Violations,
        gate = r.Gate,
        groups = r.Trials.GroupBy(t => t.Group).Select(g => new { g.Key, mean = g.Average(x => x.Cost), completed = g.Count(x => x.Reached), fallbacks = g.Sum(x => x.Fallbacks) })
    }));
    return 0;
}
if (args.Length != 2 || args[0] != "demo")
{
    Console.Error.WriteLine("Usage: AIEngine.Sandbox demo <data-root>");
    return 2;
}
var results = new List<Demo>();
foreach (var mode in GridHost.Modes)
    results.Add(await GridHost.Run(args[1], mode));
Console.WriteLine(JsonSerializer.Serialize(results.Select(d => new
{
    d.Mode,
    d.Route,
    d.Session,
    d.Failures,
    d.Timeouts,
    d.Replay.Disagreements,
    d.Replay.Transitions,
    d.Replay.AiSelected,
    d.Replay.ElapsedMs,
    d.Import.Quarantined
})));
return results.All(d => d.Route == Teacher.Route && d.Replay.Transitions == 8 && d.Replay.AiSelected == 0 &&
    d.Import.Quarantined == 0 && d.Replay.TerminalLabels == 1) ? 0 : 1;
