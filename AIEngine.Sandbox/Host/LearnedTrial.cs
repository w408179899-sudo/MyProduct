using AIEngine.Host;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIEngine.Core;
using AIEngine.Data;

namespace AIEngine.Sandbox.Host;

// A closed simulation with its own permit issuer. No caller-supplied executor or grant.
internal sealed class LearnedTrial(bool alternate) : IPublishedHost, ITeacher, IMechanicalRecovery
{
    readonly Grid map = new(5, 2);
    readonly List<string> submitted = [];
    int position = 5;
    string route = "";
    bool recovered;
    Request? frame;
    int Tick => route.Length * 100;
    string SnapshotId => "s" + route.Length;
    object State => new { x = position % map.Width, y = position / map.Width, step = route.Length };
    public Frame CapturePublished(Binding live)
    {
        frame = new Request("d" + route.Length, live, new(SnapshotId, Tick, 1000, "sim", JsonSerializer.Serialize(State), true),
            [.. map.Legal(position).Select(a => new Candidate(a.Action.ToString(), a.Action == 'W' ? "wait" : "move", "{}", a.Action == 'W' ? [] : ["motion"], true))], Tick + 1000);
        return new(FrameSource.Published, frame);
    }
    public bool Rebuild(Request published)
    {
        recovered = published == frame && published.State.Id == SnapshotId;
        return recovered;
    }
    string Baseline() => !alternate && map.TeacherRoute.StartsWith(route, StringComparison.Ordinal) && route.Length < map.TeacherRoute.Length
        ? map.TeacherRoute[route.Length].ToString() : map.Recover(position).ToString();
    public string Suggest(Request request) => Baseline();
    public bool StillLegal(Request request, Candidate intent) => request == frame && request.State.Id == SnapshotId &&
        map.Legal(position).Any(a => a.Action.ToString() == intent.Id);
    public bool TrySubmit(string actionId, Candidate intent)
    {
        position = map.Legal(position).Single(a => a.Action.ToString() == intent.Id).Next;
        route += intent.Id;
        submitted.Add(actionId);
        return true;
    }

    public async Task<object> Run(string source, string bundle, string output)
    {
        const string project = "sandbox", manifest = "grid-off";
        const int limit = 3;
        string session = Guid.NewGuid().ToString("N");
        string root = Path.Combine(output, session);
        using var origin = new ExperienceStore(source, readOnly: true);
        var schema = new SchemaCatalog(origin.ManifestSource(project, manifest));
        var knowledge = origin.Knowledge(project, manifest);
        using var controls = new ControlStore(Path.Combine(root, "host"));
        var profile = controls.ProfileForLaunch(project, "trial", session, 17);
        var binding = new Binding(project, "trial", session, "ep", "grid", manifest, profile.Id.ToString("N"), "mechanical", 1);
        using var host = new Coordinator(controls, this, binding, () => Tick, TimeSpan.FromMilliseconds(500));
        if (!await host.SwitchAsync(bundle, token => LiveSandbox.Loader().LoadAsync(source, bundle, schema, knowledge, token)))
            throw new InvalidDataException("Trial bundle rejected: " + host.State.LastError);
        var loaded = host.State.Binding;
        if (loaded.Policy == "mechanical" || schema.Manifest.S("environment") != binding.Scenario)
            throw new InvalidDataException("Unexpected host scope");
        var permit = new Permit(session, loaded, Level.Shadow, Level.Trial, 2000);
        if (!controls.Register(permit, new(controls.Inspect(loaded)!.Revision, limit, alternate ? "grid-recovery" : "grid-teacher", "three submissions or end of episode", session), Tick) ||
            host.Configure(new(Level.Trial, Level.Trial, Level.Trial, Level.Trial), permit).Level != Level.Trial)
            throw new InvalidOperationException("Sandbox grant refused");
        var doc = JsonNode.Parse(schema.Manifest.GetRawText())!.AsObject();
        doc["id"] = "trial-" + session;
        doc["parentManifest"] = manifest;
        doc["policy"] = loaded.Policy;
        doc["bundle"] = bundle;
        doc["trialArm"] = alternate ? "alternate-trial" : "sandbox-trial";
        doc["profile"] = JsonSerializer.SerializeToNode(new { id = binding.Profile, generator = profile.Generator, configDigest = profile.ConfigDigest, seed = profile.Seed, weights = profile.Weights });
        var text = doc.ToJsonString();
        File.WriteAllText(Path.Combine(root, "manifest.json"), text);
        var outputCatalog = new SchemaCatalog(text);
        var writer = new EventWriter(Path.Combine(root, "events"));
        int seq = 0, applied = 0, mechanical = 0;
        var reference = new LearnedTrial(alternate);
        while (reference.position != map.Goal && reference.route.Length < 16)
            reference.TrySubmit("reference", new(reference.Baseline(), "move", "{}", ["motion"], true));
        void Emit(string kind, object payload, int tick)
        {
            var line = JsonSerializer.Serialize(new
            {
                v = 1,
                project,
                instance = binding.Instance,
                session,
                episode = binding.Episode,
                stream = "grid",
                seq = ++seq,
                eid = session + "-" + seq,
                utc = DateTimeOffset.UnixEpoch.AddMilliseconds(tick),
                mono = tick,
                clock = "sim",
                hz = 1000,
                profile = binding.Profile,
                manifest = outputCatalog.Id,
                @event = kind,
                payload
            });
            outputCatalog.Validate(line);
            if (!writer.TryAppend(line)) throw new IOException("Trial log rejected");
        }
        void Observe() => Emit("Observation", new { snapshot = SnapshotId, state = State, valid = true }, Tick);
        await using (writer)
        {
            Emit("SessionStart", new { environment = "grid" }, Tick);
            Emit("EpisodeStart", new { root = map.Id, objective = "reach" }, Tick);
            Observe();
            while (position != map.Goal && route.Length < 16)
            {
                int before = Tick;
                var baseline = Baseline();
                var executed = await host.TickAsync(this);
                if (executed is not { Status: "Submitted" } || frame == null ||
                   controls.RecordAt(executed.Scope, executed.ActionId, executed.ActionId + "-end", "Confirmed", JsonSerializer.Serialize(new { next = SnapshotId, costMs = Tick - before }), 1).Code != "Applied")
                    throw new InvalidOperationException("Unresolved sandbox action");
                bool ai = executed.Source == Choice.Ai;
                if (ai) applied++; else mechanical++;
                Emit("Decision", new
                {
                    snapshot = frame.State.Id,
                    decision = frame.Id,
                    candidates = frame.Candidates.Select(x => x.Id),
                    baseline,
                    suggestion = ai ? executed.Selected : null,
                    selected = executed.Selected,
                    source = ai ? "ai" : "mechanical",
                    mode = host.State.Level == Level.Trial ? "trial" : "mechanical",
                    probability = 1,
                    epoch = executed.Scope.Epoch,
                    reason = executed.Reason.ToString()
                }, before);
                Emit("ActionSubmitted", new { decision = frame.Id, actionId = executed.ActionId, action = executed.Selected }, before);
                Observe();
                Emit("Feedback", new { actionId = executed.ActionId, decision = frame.Id, outcome = "confirmed", nextSnapshot = SnapshotId, costMs = Tick - before }, Tick);
            }
            Emit("Reward", new { scope = "episode", metric = "elapsed", value = Tick, unit = "ms", refs = submitted }, Tick);
            Emit("EpisodeEnd", new { result = position == map.Goal ? "success" : "failure", elapsedMs = Tick }, Tick);
            Emit("SessionEnd", new { reason = "trial-ended" }, Tick);
        }
        using var data = new ExperienceStore(root);
        var stats = data.Import(project, text, writer.Segment);
        var replay = data.Replay(project, session, binding.Episode, binding.Instance);
        if (stats.Quarantined != 0 || replay.Transitions != submitted.Count || replay.AiSelected != applied ||
            controls.Pending(project, binding.Instance).Count != 0 || applied > limit) throw new InvalidDataException("Trial evidence mismatch");
        return new
        {
            session,
            bundle,
            policy = loaded.Policy,
            route,
            baseline = reference.route,
            savedSteps = reference.route.Length - route.Length,
            replay.Disagreements,
            success = position == map.Goal,
            applied,
            mechanical,
            recovered,
            level = host.State.Level.ToString(),
            replay.Transitions,
            replay.TerminalLabels,
            activated = false,
            scope = "sandbox only"
        };
    }
}
