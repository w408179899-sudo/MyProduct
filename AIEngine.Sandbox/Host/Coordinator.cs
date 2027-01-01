using AIEngine.Core;

namespace AIEngine.Sandbox.Host;

public enum FrameSource { Unknown, Published, Training, Raw }
public sealed record Frame(FrameSource Origin, Request Request);
public sealed record Submission(string ActionId, string Selected, Choice Source, string Status, Reject Reason, Binding Scope);
public sealed record HostState(Binding Binding, Level Level, bool Stopped, string? DesiredPolicy, string? LastError);

// Only the host has these methods. No executor or ledger crosses the advisor boundary.
public interface IPublishedHost
{
    Frame? CapturePublished(Binding live);
    bool StillLegal(Request request, Candidate intent);
    bool TrySubmit(string actionId, Candidate intent);
}

public sealed class Coordinator : IDisposable
{
    readonly object sync = new();
    readonly ControlStore controls;
    readonly IPublishedHost host;
    readonly Func<long> clock;
    readonly AdvisorSlot slot = new();
    readonly TimeSpan budget;
    CancellationTokenSource lifetime = new();
    HostState state;
    IAdvisor? advisor;
    int deciding, stopping;
    long loadVersion;

    public Coordinator(ControlStore controls, IPublishedHost host, Binding scope, Func<long> clock,
        TimeSpan budget, IAdvisor? plugin = null, Level start = Level.Shadow)
    {
        if (budget <= TimeSpan.Zero || budget > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(budget));
        this.controls = controls;
        this.host = host;
        this.clock = clock;
        this.budget = budget;
        advisor = plugin;
        var authority = controls.Bind(scope, plugin == null ? Level.Off : start);
        state = new(scope with { Epoch = authority.Epoch }, authority.Level, false, plugin == null ? null : scope.Policy, null);
    }
    public HostState State { get { lock (sync) return state; } }
    public Diagnostic? LastDiagnostic => slot.Last;
    void Rotate()
    {
        var old = lifetime;
        lifetime = new();
        _ = Cancel(old);
    }
    static async Task Cancel(CancellationTokenSource old)
    {
        try { await old.CancelAsync().ConfigureAwait(false); } catch (Exception) { } finally { old.Dispose(); }
    }
    public HostState Configure(Limits caps, Permit? permit = null)
    {
        lock (sync)
        {
            if (Volatile.Read(ref stopping) != 0 || advisor == null) return state;
            var result = controls.ChangeIfCurrent(state.Binding, caps, clock(), permit);
            if (result == null) { Stop(); return state; }
            if (result.Epoch != state.Binding.Epoch)
            {
                Rotate();
                state = state with { Binding = state.Binding with { Epoch = result.Epoch }, Level = result.Level };
            }
            return state;
        }
    }

    // A load can be superseded, including by unplugging. The old compatible instance keeps serving until success.
    public async Task<bool> SwitchAsync(string policy, Func<CancellationToken, Task<IAdvisor>> load, CancellationToken stop = default)
    {
        if (string.IsNullOrWhiteSpace(policy)) throw new ArgumentException("Missing policy ID");
        long version;
        lock (sync)
        {
            if (Volatile.Read(ref stopping) != 0) return false;
            version = ++loadVersion;
            state = state with { DesiredPolicy = policy, LastError = null };
        }
        IAdvisor next;
        try { next = await Task.Run(() => load(stop), stop).ConfigureAwait(false) ?? throw new InvalidDataException("Empty advisor"); }
        catch (Exception ex)
        {
            lock (sync) if (version == loadVersion) state = state with { LastError = ex.GetType().Name };
            return false;
        }
        lock (sync)
        {
            if (version != loadVersion || stop.IsCancellationRequested || Volatile.Read(ref stopping) != 0) return false;
            bool installed = Rebind(state.Binding with { Policy = (next as IVersionedAdvisor)?.PolicyId ?? policy }, next, Level.Shadow);
            if (installed) state = state with { DesiredPolicy = policy };
            return installed;
        }
    }
    bool Rebind(Binding scope, IAdvisor? next, Level level)
    {
        var bound = controls.BindIfCurrent(scope, level, state.Binding);
        if (bound == null) { Stop(); return false; }
        Rotate();
        advisor = next;
        state = new(scope with { Epoch = bound.Epoch }, bound.Level, false, next == null ? null : scope.Policy, null);
        return true;
    }
    public AdminResult Disable(AdminRequest command)
    {
        lock (sync)
        {
            var result = controls.Disable(state.Binding, command);
            if (result.Code == "OK" && result.Revision > state.Binding.Epoch)
            {
                ++loadVersion;
                Rotate();
                advisor = null;
                state = new(state.Binding with { Policy = "mechanical", Epoch = result.Revision }, Level.Off, false, null, null);
            }
            return result;
        }
    }
    public void Unplug()
    {
        lock (sync)
        {
            if (Volatile.Read(ref stopping) != 0) return;
            ++loadVersion;
            Rebind(state.Binding with { Policy = "mechanical" }, null, Level.Off);
        }
    }
    public void Stop()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        lock (sync)
        {
            ++loadVersion;
            _ = Cancel(lifetime);
            advisor = null;
            state = state with { Stopped = true, Level = Level.Off, DesiredPolicy = null };
            var bound = controls.BindIfCurrent(state.Binding, Level.Off, state.Binding);
            if (bound != null) state = state with { Binding = state.Binding with { Epoch = bound.Epoch } };
        }
    }

    public async Task<Submission?> TickAsync(ITeacher teacher, CancellationToken stop = default)
    {
        if (Interlocked.CompareExchange(ref deciding, 1, 0) != 0) return null;
        try
        {
            HostState captured;
            IAdvisor? model;
            CancellationTokenSource linked;
            CancellationToken generation;
            lock (sync)
            {
                if (Volatile.Read(ref stopping) != 0) return null;
                if (state.Level >= Level.Trial && !controls.Eligible(state.Binding, clock()))
                {
                    Unplug();
                    if (state.Stopped) return null;
                }
                captured = state;
                model = advisor;
                generation = lifetime.Token;
                linked = CancellationTokenSource.CreateLinkedTokenSource(stop, generation);
            }
            using var cancel = linked;
            var frame = host.CapturePublished(captured.Binding);
            if (frame is not { Origin: FrameSource.Published }) return null;
            var r = frame.Request;
            if (r.Scope != captured.Binding || !AdvisorSlot.Valid(r) || clock() < r.State.Tick || clock() >= r.DeadlineTick || linked.IsCancellationRequested) return null;
            var baseline = teacher.Suggest(r);
            var answer = model != null && captured.Level >= Level.Shadow ?
                await slot.Ask(model, r, clock, budget, captured.Level == Level.Shadow, captured.Level == Level.Shadow ? generation : linked.Token).ConfigureAwait(false)
                : new AdvisoryResult(null, Reject.Disabled);
            lock (sync)
            {
                if (linked.IsCancellationRequested || Volatile.Read(ref stopping) != 0 || captured.Binding != state.Binding || clock() >= r.DeadlineTick) return null;
                var advice = answer.Advice;
                var selected = advice?.Id ?? baseline;
                var candidate = r.Candidates.FirstOrDefault(x => x.Id == selected);
                if (candidate == null || !host.StillLegal(r, candidate)) return null;
                if (candidate.Kind == "wait") return new("", candidate.Id, advice == null ? Choice.Mechanical : Choice.Ai, "Waiting", answer.Reason, r.Scope);
                var action = Guid.NewGuid().ToString("N");
                if (Volatile.Read(ref stopping) != 0 || linked.IsCancellationRequested) return null;
                if (!(advice == null ? controls.ClaimMechanical(r, candidate.Id, action, clock) : controls.TryClaim(r, advice, action, clock))) return null;
                string status;
                try
                {
                    if (!host.StillLegal(r, candidate) || Volatile.Read(ref stopping) != 0 || linked.IsCancellationRequested ||
                        clock() < r.State.Tick || clock() >= r.DeadlineTick)
                        status = "Cancelled";
                    else status = host.TrySubmit(action, candidate) ? "Submitted" : "Failed";
                }
                catch (Exception) { status = "Unknown"; }
                if (!controls.Record(r.Scope, action, action + "-submit", status, "{}")) status = "Unknown";
                return new(action, candidate.Id, advice == null ? Choice.Mechanical : Choice.Ai, status, answer.Reason, r.Scope);
            }
        }
        finally { Volatile.Write(ref deciding, 0); }
    }
    public void Dispose() => Stop();
}
