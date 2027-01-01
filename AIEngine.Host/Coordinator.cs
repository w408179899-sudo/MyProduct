using AIEngine.Core;

namespace AIEngine.Host;

// A host supplies all eligible modules for one mutually exclusive decision slot.
public sealed record ModuleIntent(string Id, int SafetyPriority, int StagePriority, long DeadlineTick,
    ITeacher Teacher, System.Collections.Immutable.ImmutableArray<string> Allowed);
public sealed record ModuleBatch(Binding Scope, string SnapshotId, string Clock,
    System.Collections.Immutable.ImmutableArray<ModuleIntent> Modules, bool EmergencyStop = false);

public enum FrameSource { Unknown, Published, Training, Raw }
public sealed record Frame(FrameSource Origin, Request Request);
public sealed record Submission(string ActionId, string Selected, Choice Source, string Status, Reject Reason, Binding Scope, long? WaitUntilTick = null);
public sealed record HostState(Binding Binding, Level Level, bool Stopped, string? DesiredPolicy, string? LastError);

// Only the host has these methods. No executor or ledger crosses the advisor boundary.
public interface IPublishedHost
{
    Frame? CapturePublished(Binding live);
    bool StillLegal(Request request, Candidate intent);
    bool TrySubmit(string actionId, Candidate intent);
}

// Stateful hosts reconstruct their mechanical controller from the next published frame.
// Stateless hosts compute the fallback directly from the frame and need no callback.
public interface IMechanicalRecovery
{
    bool Rebuild(Request published);
}

// Implementations must be isolated from the live teacher. Diagnostic output has no submit path.
public interface IMechanicalShadow : IAdvisor { }

public sealed class Coordinator : IDisposable
{
    readonly object sync = new();
    readonly ControlStore controls;
    readonly IPublishedHost host;
    readonly Func<long> clock;
    readonly AdvisorSlot slot = new();
    readonly AdvisorSlot background = new();
    readonly IMechanicalShadow? comparison;
    bool rebuild;
    public Diagnostic? LastMechanicalShadow => background.Last;
    readonly TimeSpan budget;
    CancellationTokenSource lifetime = new();
    HostState state;
    IAdvisor? advisor;
    (IVersionedAdvisor Model, string Bundle)? standby;
    string? activeBundle;
    int deciding, stopping;
    long loadVersion;

    public Coordinator(ControlStore controls, IPublishedHost host, Binding scope, Func<long> clock,
        TimeSpan budget, IAdvisor? plugin = null, Level start = Level.Shadow, IMechanicalShadow? mechanicalShadow = null)
    {
        if (budget <= TimeSpan.Zero || budget > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(budget));
        this.controls = controls;
        this.host = host;
        if (ReferenceEquals(host, mechanicalShadow)) throw new ArgumentException("Shadow must be isolated");
        comparison = mechanicalShadow;
        rebuild = controls.Pending(scope.Project, scope.Instance).Count > 0;
        this.clock = clock;
        this.budget = budget;
        advisor = plugin;
        activeBundle = plugin == null ? null : scope.Policy;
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
    public async Task<bool> SwitchAsync(string policy, Func<CancellationToken, Task<IAdvisor>> load, CancellationToken stop = default, Binding? expected = null)
    {
        if (string.IsNullOrWhiteSpace(policy)) throw new ArgumentException("Missing policy ID");
        long version;
        lock (sync)
        {
            if (Volatile.Read(ref stopping) != 0 || expected != null && expected != state.Binding) return false;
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
            var previous = advisor as IVersionedAdvisor;
            var oldBundle = activeBundle;
            bool installed = Rebind(state.Binding with { Policy = (next as IVersionedAdvisor)?.PolicyId ?? policy }, next, Level.Shadow);
            if (installed)
            {
                standby = previous != null && oldBundle != null && previous.PolicyId != state.Binding.Policy &&
                    !string.IsNullOrWhiteSpace(previous.CompatibilityId) && previous.CompatibilityId == (next as IVersionedAdvisor)?.CompatibilityId
                    ? (previous, oldBundle) : null;
                activeBundle = policy;
                state = state with { DesiredPolicy = policy };
            }
            return installed;
        }
    }
    // Only the owning host can flag measured degradation. Never transfer execution authority.
    public bool Degrade(Binding expected, string reason)
    {
        lock (sync)
        {
            if (stopping != 0 || advisor == null || expected != state.Binding || string.IsNullOrWhiteSpace(reason)) return false;
            ++loadVersion;
            var fallback = standby;
            standby = null;
            var failed = activeBundle;
            if (!Rebind(expected with { Policy = fallback?.Model.PolicyId ?? "mechanical" }, fallback?.Model,
                fallback == null ? Level.Off : Level.Shadow)) return false;
            activeBundle = fallback?.Bundle;
            state = state with { DesiredPolicy = failed, LastError = "rollback:" + reason };
            return true;
        }
    }
    bool Rebind(Binding scope, IAdvisor? next, Level level)
    {
        var bound = controls.BindIfCurrent(scope, level, state.Binding);
        if (bound == null) { Stop(); return false; }
        Rotate();
        advisor = next;
        if (next == null) { standby = null; activeBundle = null; }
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
                advisor = null; standby = null; activeBundle = null;
                state = new(state.Binding with { Policy = "mechanical", Epoch = result.Revision }, Level.Off, false, null, null);
            }
            return result;
        }
    }
    public bool Withdraw(Binding expected)
    {
        lock (sync)
        {
            if (stopping != 0 || state.Binding != expected) return false;
            Unplug();
            return !state.Stopped;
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
            advisor = null; standby = null; activeBundle = null;
            state = state with { Stopped = true, Level = Level.Off, DesiredPolicy = null };
            var bound = controls.BindIfCurrent(state.Binding, Level.Off, state.Binding);
            if (bound != null) state = state with { Binding = state.Binding with { Epoch = bound.Epoch } };
        }
    }

    public Task<Submission?> TickAsync(ITeacher teacher, CancellationToken stop = default) => DecideAsync(teacher, null, stop);

    public Task<Submission?> DispatchAsync(ModuleBatch batch, CancellationToken stop = default)
    {
        if (batch.EmergencyStop) { Stop(); return Task.FromResult<Submission?>(null); }
        return DecideAsync(null, batch, stop);
    }

    async Task<Submission?> DecideAsync(ITeacher? teacher, ModuleBatch? batch, CancellationToken stop)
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
                if (slot.Last is { } prior && prior.Epoch == state.Binding.Epoch &&
                    (prior.ConsecutiveFailures >= 3 || (prior.Reason == Reject.Timeout && slot.Busy &&
                    System.Diagnostics.Stopwatch.GetElapsedTime(prior.CompletedAt) >= TimeSpan.FromSeconds(1))))
                {
                    Degrade(state.Binding, prior.Reason.ToString());
                    if (state.Stopped) return null;
                }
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
            if (batch != null)
            {
                if (batch.Scope != r.Scope || batch.SnapshotId != r.State.Id || batch.Clock != r.State.Clock ||
                    batch.Modules.IsDefaultOrEmpty || batch.Modules.Any(m => m == null || string.IsNullOrWhiteSpace(m.Id) ||
                    m.Teacher == null || m.Allowed.IsDefaultOrEmpty || m.SafetyPriority < 0 || m.StagePriority < 0) ||
                    batch.Modules.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != batch.Modules.Length) return null;
                var now = clock();
                var winner = batch.Modules.Where(m => m.DeadlineTick > now)
                    .OrderByDescending(m => m.SafetyPriority).ThenByDescending(m => m.StagePriority)
                    .ThenBy(m => m.DeadlineTick).ThenBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault();
                if (winner == null) return null;
                teacher = winner.Teacher;
                r = r with
                {
                    DeadlineTick = Math.Min(r.DeadlineTick, winner.DeadlineTick),
                    Candidates = [.. r.Candidates.Where(c => winner.Allowed.Contains(c.Id))]
                };
                if (!AdvisorSlot.Valid(r)) return null;
            }
            if (comparison != null && captured.Level >= Level.Trial && !ReferenceEquals(teacher, comparison))
                _ = background.Ask(comparison, r, clock, budget, true, generation);
            if (linked.IsCancellationRequested || Volatile.Read(ref stopping) != 0 || clock() >= r.DeadlineTick) return null;
            var answer = model != null && captured.Level >= Level.Shadow ?
                await slot.Ask(model, r, clock, budget, captured.Level == Level.Shadow, captured.Level == Level.Shadow ? generation : linked.Token).ConfigureAwait(false)
                : new AdvisoryResult(null, Reject.Disabled);
            string? baseline = null;
            if (answer.Advice == null)
            {
                if (linked.IsCancellationRequested || stopping != 0 || clock() >= r.DeadlineTick) return null;
                if (rebuild)
                {
                    if (controls.Pending(r.Scope.Project, r.Scope.Instance).Count != 0) return null;
                    if (host is IMechanicalRecovery recovery && !recovery.Rebuild(r)) return null;
                    if (linked.IsCancellationRequested || stopping != 0 || clock() >= r.DeadlineTick) return null;
                    rebuild = false;
                }
                baseline = teacher!.Suggest(r);
            }
            lock (sync)
            {
                if (linked.IsCancellationRequested || Volatile.Read(ref stopping) != 0 || captured.Binding != state.Binding || clock() >= r.DeadlineTick) return null;
                var advice = answer.Advice;
                var selected = advice?.Id ?? baseline;
                var candidate = r.Candidates.FirstOrDefault(x => x.Id == selected);
                if (candidate == null || !host.StillLegal(r, candidate)) return null;
                if (candidate.Kind == "wait")
                {
                    if (stopping != 0 || linked.IsCancellationRequested || !controls.RegisterWait(r, candidate, advice, clock)) return null;
                    long until = Wire.Parse(candidate.ParametersJson).TryGetProperty("untilTick", out var end) ? end.GetInt64() : r.DeadlineTick;
                    return new("", candidate.Id, advice == null ? Choice.Mechanical : Choice.Ai, "Waiting", answer.Reason, r.Scope, until);
                }
                var action = Guid.NewGuid().ToString("N");
                if (Volatile.Read(ref stopping) != 0 || linked.IsCancellationRequested) return null;
                if (!(advice == null ? controls.ClaimMechanical(r, candidate.Id, action, clock) : controls.TryClaim(r, advice, action, clock))) return null;
                if (advice != null) rebuild = true;
                string status;
                try
                {
                    if (!host.StillLegal(r, candidate) || Volatile.Read(ref stopping) != 0 || linked.IsCancellationRequested ||
                        clock() < r.State.Tick || clock() >= r.DeadlineTick)
                        status = "Cancelled";
                    else status = host.TrySubmit(action, candidate) ? "Submitted" : "Failed";
                }
                catch (Exception) { status = "Unknown"; }
                if (controls.RecordAt(r.Scope, action, action + "-submit", status, "{}", 0).Code != "Applied") status = "Unknown";
                return new(action, candidate.Id, advice == null ? Choice.Mechanical : Choice.Ai, status, answer.Reason, r.Scope);
            }
        }
        finally { Volatile.Write(ref deciding, 0); }
    }
    public void Dispose() => Stop();
}
