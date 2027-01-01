using AIEngine.Core;
using AIEngine.Data;
using System.Diagnostics;
using System.Runtime.Loader;
using System.Text.Json;
namespace AIEngine.Sandbox;

// Same teacher, grid, action set, rate and number of instances in every arm.
internal static class LoadProbe
{
    sealed record Sample(long Decisions, int Answers, long Mismatches, long Violations, long Bytes, int Drops,
        List<double> Loop, List<double> Inference);
    public static async Task<int> Run(string[] args)
    {
        var options = args.Skip(1).Chunk(2).ToDictionary(k => k[0], k => k[1]);
        string Arg(string name) => options["--" + name];
        int N(string name, int min, int max) => int.TryParse(Arg(name), out var n) && n >= min && n <= max ? n : throw new ArgumentException(name);
        int agents = N("agents", 1, 64), seconds = N("seconds", 1, 3600), warm = N("warmup", 1, 120), hz = N("hz", 1, 100);
        if ((long)agents * hz * seconds > 2000000) throw new ArgumentException("Too many measurements");
        var mode = Arg("mode");
        if (mode is not ("off" or "log" or "shadow" or "concurrent")) throw new ArgumentException("Unknown arm");
        var root = Arg("output");
        var source = Arg("source");
        var manifest = new SchemaCatalog(File.ReadAllText(Path.Combine(source, "manifests", "grid-off.json")));
        var grid = new Grid(5, 2);
        var teacher = new Teacher(grid.TeacherRoute);
        IAdvisor? advisor = null;
        if (mode is "shadow" or "concurrent")
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "AIEngine.Runtime.dll"));
            advisor = (IAdvisor)Activator.CreateInstance(assembly.GetType("AIEngine.Runtime.CountAdvisor", true)!,
                Path.Combine(Bundle.DirectoryFor(source, "sandbox", Arg("bundle")), "model"), Arg("digest"))!;
        }
        async Task<Sample> Agent(int i, int duration, string phase, Task barrier, Stopwatch clock)
        {
            string instance = "agent-" + i;
            string session = Guid.NewGuid().ToString("N");
            var binding = new Binding("sandbox", instance, session, "ep", "grid", manifest.Id, "fixed", Arg("digest"), 1);
            var loop = new List<double>(); var infer = new List<double>();
            int count = 0, answers = 0, mismatch = 0, violations = 0, seq = 0, pos = grid.Width;
            var writer = mode == "off" ? null : new EventWriter(Path.Combine(root, phase, instance));
            void Emit(string name, object payload)
            {
                var raw = JsonSerializer.Serialize(new
                {
                    v = 1,
                    project = "sandbox",
                    instance,
                    session,
                    episode = binding.Episode,
                    stream = "probe",
                    seq = ++seq,
                    eid = session + "-" + seq,
                    utc = DateTimeOffset.UtcNow,
                    mono = clock.ElapsedTicks,
                    clock = session,
                    hz = Stopwatch.Frequency,
                    profile = binding.Profile,
                    manifest = binding.Manifest,
                    @event = name,
                    payload
                });
                manifest.Validate(raw);
                writer!.TryAppend(raw);
            }
            await barrier.ConfigureAwait(false);
            try
            {
                while (count < duration * hz && clock.Elapsed.TotalSeconds < duration)
                {
                    long start = Stopwatch.GetTimestamp();
                    int step = count % grid.TeacherRoute.Length;
                    if (step == 0) { pos = grid.Width; binding = binding with { Episode = "ep" + count }; }
                    var state = new { x = pos % grid.Width, y = pos / grid.Width, step };
                    var snapshot = new Snapshot("s" + count, clock.ElapsedTicks, Stopwatch.Frequency, session, JsonSerializer.Serialize(state), true);
                    var request = new Request("d" + count, binding, snapshot,
                        [.. grid.Legal(pos).Select(m => new Candidate(m.Action.ToString(), "move", "{}", [], true))], long.MaxValue);
                    var selected = teacher.Suggest(request);
                    string? suggestion = null;
                    if (advisor != null)
                    {
                        long t = Stopwatch.GetTimestamp();
                        var answer = await advisor.DecideAsync(request, CancellationToken.None);
                        infer.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                        if (answer.Scope != binding || answer.RequestId != request.Id || answer.SnapshotId != snapshot.Id) mismatch++;
                        if (Guard.Check(request, answer, binding, clock.ElapsedTicks) == Reject.None) { suggestion = answer.Id; answers++; }
                    }
                    if (writer != null)
                    {
                        Emit("Observation", new { snapshot = snapshot.Id, state, valid = true });
                        Emit("Decision", new
                        {
                            snapshot = snapshot.Id,
                            decision = request.Id,
                            candidates = request.Candidates.Select(c => c.Id),
                            baseline = selected,
                            suggestion,
                            selected,
                            source = "mechanical",
                            mode = advisor == null ? "mechanical" : "shadow",
                            probability = 1,
                            epoch = 1,
                            reason = "benchmark"
                        });
                    }
                    pos = grid.Legal(pos).Single(a => a.Action.ToString() == selected).Next;
                    if (step == grid.TeacherRoute.Length - 1 && pos != grid.Goal) violations++;
                    loop.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    count++;
                    double delay = count * 1000d / hz - clock.Elapsed.TotalMilliseconds;
                    if (delay >= 1) await Task.Delay(TimeSpan.FromMilliseconds(delay)).ConfigureAwait(false);
                    else await Task.Yield();
                }
            }
            finally { if (writer != null) await writer.DisposeAsync(); }
            return new(count, answers, mismatch, violations, writer == null ? 0 : new FileInfo(writer.Segment).Length, writer?.Dropped ?? 0, loop, infer);
        }
        async Task<Sample[]> Phase(string name, int duration)
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new Stopwatch();
            var tasks = Enumerable.Range(0, agents).Select(i => Agent(i, duration, name, start.Task, clock)).ToArray();
            clock.Start(); start.SetResult();
            return await Task.WhenAll(tasks);
        }
        object? Percentiles(IEnumerable<double> source)
        {
            var a = source.Order().ToArray();
            double P(double p) => a[(int)Math.Ceiling(p * a.Length) - 1];
            return a.Length == 0 ? null : new { p50 = P(.5), p95 = P(.95), p99 = P(.99), max = a[^1] };
        }
        await Phase("warmup", warm);
        using var process = Process.GetCurrentProcess();
        var usage = new List<object>();
        var begin = process.TotalProcessorTime;
        var clock = Stopwatch.StartNew();
        var sampling = Phase("sample", seconds);
        while (!sampling.IsCompleted)
        {
            process.Refresh();
            long estimated = GC.GetTotalMemory(false);
            usage.Add(new { ms = clock.ElapsedMilliseconds, workingSet = process.WorkingSet64, managed = estimated < 0 ? (long?)null : estimated, cpuMs = (process.TotalProcessorTime - begin).TotalMilliseconds });
            await Task.WhenAny(sampling, Task.Delay(250));
        }
        var data = await sampling;
        process.Refresh();
        var report = new
        {
            mode,
            agents,
            seconds,
            warm,
            hz,
            elapsedMs = clock.Elapsed.TotalMilliseconds,
            usage,
            cpuMs = (process.TotalProcessorTime - begin).TotalMilliseconds,
            peakBytes = process.PeakWorkingSet64,
            decisions = data.Sum(s => s.Decisions),
            answers = data.Sum(s => s.Answers),
            bytes = data.Sum(s => s.Bytes),
            drops = data.Sum(s => s.Drops),
            mismatches = data.Sum(s => s.Mismatches),
            violations = data.Sum(s => s.Violations),
            loopMs = Percentiles(data.SelectMany(s => s.Loop)),
            inferenceMs = Percentiles(data.SelectMany(s => s.Inference))
        };
        Console.WriteLine(JsonSerializer.Serialize(report));
        return 0;
    }
}
