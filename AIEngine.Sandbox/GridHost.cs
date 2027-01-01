using System.Collections.Immutable;
using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;

namespace AIEngine.Sandbox;

public sealed class Teacher(string route = "RLURRRRD") : ITeacher
{
    public const string Route = "RLURRRRD";
    public string Suggest(Request r) => route[Wire.Parse(r.State.DataJson).GetProperty("step").GetInt32()].ToString();
}

public sealed class ShadowAdvisor(string mode) : IAdvisor
{
    public async ValueTask<Advice> DecideAsync(Request r, CancellationToken stop)
    {
        if (mode == "fault") throw new InvalidOperationException("injected advisor failure");
        if (mode == "timeout") await Task.Delay(Timeout.Infinite, stop);
        return new(r.Id, r.Scope, r.State.Id, "W", Reject.None, null, null);
    }
}
public sealed record Demo(string Mode, string Route, string Session, string Segment, int Failures, int Timeouts,
    ImportStats Import, ReplayReport Replay);
public static class GridHost
{
    public static readonly string[] Modes = ["off", "shadow", "fault", "timeout"];
    static readonly (string Id, int X, int Y)[] Moves = [("L", -1, 0), ("R", 1, 0), ("U", 0, -1), ("D", 0, 1), ("W", 0, 0)];


    public static async Task<Demo> Run(string root, string mode, Grid? layout = null)
    {
        if (!Modes.Contains(mode)) throw new ArgumentException("Unknown mode");
        string session = Guid.NewGuid().ToString("N");
        var source = new Binding("sandbox", session, session, "ep1", "route", "grid-" + mode, "fixed", mode, 1);
        var feature = new { type = "int", unit = "cell" };
        var manifest = JsonSerializer.Serialize(new
        {
            id = source.Manifest,
            project = source.Project,
            hostBuild = "sandbox-1",
            schema = 1,
            config = "demo",
            environment = "grid",
            objective = "reach",
            features = new { x = feature, y = feature, step = new { type = "int", unit = "count" } },
            actions = Moves.Select(m => m.Id),
            profile = new { id = source.Profile, generator = "fixed", seed = "0" },
            policy = mode,
            trialArm = mode,
            maxTransitionMs = 500
        });
        var catalog = new SchemaCatalog(manifest);
        var manifests = Directory.CreateDirectory(Path.Combine(root, "manifests"));
        string path = Path.Combine(manifests.FullName, source.Manifest + ".json");
        if (!File.Exists(path)) File.WriteAllText(path, manifest);
        var writer = new EventWriter(Path.Combine(root, "events"));
        var grid = layout ?? new Grid(5, 2);
        var teacher = new Teacher(grid.TeacherRoute);
        var shadow = new ShadowAdvisor(mode);
        var pending = new List<Task<Advice>>();
        using var stop = new CancellationTokenSource();
        int seq = 0, tick = 0, x = 0, y = 1, step = 0;
        string route = "";
        string Emit(string name, object payload)
        {
            string eid = session + "-" + (++seq);
            var raw = JsonSerializer.Serialize(new
            {
                v = 1,
                project = source.Project,
                instance = session,
                session,
                episode = source.Episode,
                stream = "grid",
                seq,
                eid,
                utc = DateTimeOffset.UnixEpoch.AddMilliseconds(tick),
                mono = tick,
                clock = "sim",
                hz = 1000,
                profile = source.Profile,
                manifest = source.Manifest,
                @event = name,
                payload
            });
            catalog.Validate(raw);
            if (!writer.TryAppend(raw)) throw new IOException("Event queue rejected record");
            return eid;
        }

        int faults = 0, timeouts = 0;
        await using (writer)
        {
            Emit("SessionStart", new { environment = "grid" });
            Emit("EpisodeStart", new { root = grid.Id, objective = "reach" });
            void Observe() => Emit("Observation", new { snapshot = "s" + step, state = new { x, y, step }, valid = true });
            Observe();
            while ((x, y) != (grid.Width - 1, 1) && step < grid.TeacherRoute.Length)
            {
                var snapshot = new Snapshot("s" + step, tick, 1000, "sim", JsonSerializer.Serialize(new { x, y, step }), true);
                var request = new Request("d" + step, source, snapshot, grid.Legal(y * grid.Width + x).Select(m => new Candidate(m.Action.ToString(), m.Action.ToString(), "{}", [], false)).ToImmutableArray(), tick + 20);
                string selected = teacher.Suggest(request);
                string? suggestion = null;
                string reason = "disabled";
                if (mode != "off")
                {
                    ValueTask<Advice> task;
                    try { task = shadow.DecideAsync(request, stop.Token); }
                    catch (Exception ex) { task = ValueTask.FromException<Advice>(ex); }
                    if (task.IsCompletedSuccessfully)
                    {
                        var a = task.Result;
                        if (Guard.Check(request, a, source, tick) == Reject.None) suggestion = a.Id;
                        reason = "shadow";
                    }
                    else { pending.Add(task.AsTask()); reason = "not-ready"; }
                }
                Emit("Decision", new
                {
                    snapshot = snapshot.Id,
                    decision = request.Id,
                    candidates = request.Candidates.Select(c => c.Id),
                    baseline = selected,
                    suggestion,
                    selected,
                    source = "mechanical",
                    mode = mode == "off" ? "mechanical" : "shadow",
                    probability = 1,
                    epoch = source.Epoch,
                    reason
                });
                var move = Moves.Single(m => m.Id == selected);
                if (!request.Candidates.Any(c => c.Id == selected)) throw new InvalidOperationException("Illegal teacher action");
                string actionId = "a" + step;
                Emit("ActionSubmitted", new { decision = request.Id, actionId, action = selected });
                x += move.X; y += move.Y; tick += 100; step++; route += selected;
                Observe();
                Emit("Feedback", new { actionId, decision = request.Id, outcome = "confirmed", nextSnapshot = "s" + step, costMs = 100 });
            }
            Emit("Reward", new { scope = "episode", metric = "elapsed", value = tick, unit = "ms", refs = Enumerable.Range(0, step).Select(i => "a" + i) });
            Emit("EpisodeEnd", new { result = (x, y) == (grid.Width - 1, 1) ? "success" : "failure", elapsedMs = tick });
            Emit("SessionEnd", new { reason = "demo" });
        }
        stop.Cancel();
        foreach (var task in pending)
        {
            try { await task; }
            catch (OperationCanceledException) { timeouts++; }
            catch (InvalidOperationException) { faults++; }
        }
        using var store = new ExperienceStore(root);
        var import = store.Import("sandbox", manifest, writer.Segment);
        return new(mode, route, session, writer.Segment, faults, timeouts, import, store.Replay("sandbox", session, "ep1"));
    }
}
