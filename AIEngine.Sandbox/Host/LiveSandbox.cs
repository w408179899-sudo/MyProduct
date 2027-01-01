using AIEngine.Host;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Loader;
using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;

namespace AIEngine.Sandbox.Host;

// Current-user simulation only. No game or input backend is attached.
internal sealed class LiveSandbox : IPublishedHost, ITeacher
{
    readonly Grid grid = new(5, 2);
    readonly Stopwatch clock = Stopwatch.StartNew();
    long decisions, answers;
    int position = 5;
    string stepId = "";
    string? lastDiagnostic;
    public Frame CapturePublished(Binding live)
    {
        int step = (int)(decisions % grid.TeacherRoute.Length);
        if (step == 0) position = grid.Width;
        stepId = "state-" + decisions;
        var state = new Snapshot(stepId, clock.ElapsedTicks, Stopwatch.Frequency, "launch",
            JsonSerializer.Serialize(new { x = position % grid.Width, y = position / grid.Width, step }), true);
        return new(FrameSource.Published, new("request-" + decisions, live, state,
            [.. grid.Legal(position).Select(a => new Candidate(a.Action.ToString(), "move", "{}", ["motion"], true))],
            state.Tick + Stopwatch.Frequency));
    }
    public string Suggest(Request r) => grid.TeacherRoute[(int)(decisions % grid.TeacherRoute.Length)].ToString();
    public bool StillLegal(Request request, Candidate candidate) => request.State.Id == stepId &&
        grid.Legal(position).Any(a => a.Action.ToString() == candidate.Id);
    public bool TrySubmit(string actionId, Candidate candidate)
    {
        position = grid.Legal(position).Single(a => a.Action.ToString() == candidate.Id).Next;
        Interlocked.Increment(ref decisions);
        return true;
    }
    async Task Loop(Coordinator coordinator, ControlStore store, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            var action = await coordinator.TickAsync(this, stop);
            if (action is { Status: "Submitted" })
            {
                if (action.Source != Choice.Mechanical) throw new InvalidOperationException("Unexpected AI execution");
                if (!store.Record(action.Scope, action.ActionId, action.ActionId + "-ok", "Confirmed", "{}"))
                    throw new InvalidOperationException("Unresolved sandbox submission");
            }
            await Task.Delay(100, stop);
            if (coordinator.LastDiagnostic is { Reason: Reject.None, Shadow: true } d && lastDiagnostic != d.RequestId)
            { lastDiagnostic = d.RequestId; Interlocked.Increment(ref answers); }
        }
    }
    InstanceHealth Health(Coordinator c, ControlStore db)
    {
        var state = c.State;
        var b = state.Binding;
        int pending = db.Pending(b.Project, b.Instance).Count;
        return new(b.Instance, b.Session, b.Epoch, state.Level.ToString(), b.Profile, b.Policy, state.DesiredPolicy,
            state.LastError, pending, Interlocked.Read(ref decisions), Interlocked.Read(ref answers),
            pending > 0 ? "Reconciling" : state.Level == Level.Off ? "Mechanical" : "Shadow");
    }
    internal static IBundleLoader Loader()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "AIEngine.Runtime.dll");
        return (IBundleLoader)Activator.CreateInstance(AssemblyLoadContext.Default.LoadFromAssemblyPath(path).GetType("AIEngine.Runtime.BundleLoader", true)!)!;
    }
    public async Task<int> Run(string root, string instance, string? source, string? candidate, CancellationToken shutdown, string? follow = null)
    {
        string session = Guid.NewGuid().ToString("N");
        const string project = "sandbox";
        using var pipe = new NamedPipeServerStream(Management.HostPipe(project, instance), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var store = new ControlStore(root);
        var profile = store.ProfileForLaunch(project, instance, session);
        var binding = new Binding(project, instance, session, "demo", "grid", "grid-off", profile.Id.ToString("N"), "mechanical", 1);
        using var coordinator = new Coordinator(store, this, binding, () => clock.ElapsedTicks, TimeSpan.FromMilliseconds(50));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        if (follow != null && (source == null || candidate != null)) throw new ArgumentException("Follow needs --source and excludes --bundle");
        if (source != null && candidate != null)
        {
            await coordinator.SwitchAsync(candidate, async token =>
            {
                var loader = Loader();
                if (!File.Exists(Path.Combine(source, "experience.db"))) throw new FileNotFoundException("Missing experience");
                using var data = new ExperienceStore(source, readOnly: true);
                var schema = new SchemaCatalog(data.ManifestSource(project, binding.Manifest));
                return await loader.LoadAsync(source, candidate, schema, data.Knowledge(project, binding.Manifest), token);
            }, stop.Token);
        }
        var follower = follow == null ? null : new ReleaseFollower(coordinator, source!, follow, Loader);
        var watch = follower == null ? Task.CompletedTask : Task.Run(() => follower.Watch(stop.Token));
        var worker = Loop(coordinator, store, stop.Token);
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                var connected = pipe.WaitForConnectionAsync(stop.Token);
                if (await Task.WhenAny(connected, worker) == worker) { await worker; break; }
                await connected;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(3000);
                try
                {
                    var req = await Management.Read<AdminRequest>(pipe, timeout.Token);
                    if (req.Protocol != 1 || req.Project != project || req.Instance != instance || req.Id == Guid.Empty) throw new InvalidDataException("Invalid request");
                    object value = req.Method switch
                    {
                        "health" => Health(coordinator, store),
                        "disable" => coordinator.Disable(req),
                        _ => throw new InvalidDataException("Unsupported host method")
                    };
                    await Management.Write(pipe, new AdminReply(req.Id, true, JsonSerializer.Serialize(value)), timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException or OperationCanceledException)
                { Console.Error.WriteLine(e.Message); }
                finally { pipe.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(worker, watch); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        return 0;
    }
}
