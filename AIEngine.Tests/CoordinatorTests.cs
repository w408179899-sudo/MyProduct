using AIEngine.Core;
using AIEngine.Host;
using Xunit;

namespace AIEngine.Tests;

public sealed class CoordinatorTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("host-").FullName;
    readonly ControlStore store;
    readonly Port host = new();
    readonly Binding b = new("project", "instance", "session", "ep", "demo", "v1", "random", "p1", 1);
    readonly Limits cap = new(Level.Trial, Level.Trial, Level.Trial, Level.Trial);
    public CoordinatorTests() => store = new ControlStore(root);
    public void Dispose() { store.Dispose(); Directory.Delete(root, true); }
    Coordinator Open(IAdvisor advisor, int ms = 2000) => new(store, host, b, () => 1, TimeSpan.FromMilliseconds(ms), advisor);
    void Promote(Coordinator c)
    {
        var binding = c.State.Binding;
        var permit = new Permit(Guid.NewGuid().ToString(), binding, Level.Shadow, Level.Trial, 100);
        Assert.True(store.Register(permit, new(store.Inspect(binding)!.Revision, 3, "baseline", "after 3", "test"), 1));
        Assert.Equal(Level.Trial, c.Configure(cap, permit).Level);
    }
    sealed class Port : IPublishedHost, ITeacher, IMechanicalRecovery
    {
        public FrameSource Origin = FrameSource.Published;
        public int Count, Checks, StopAt = int.MaxValue;
        public int Timer, Budget = 5, Rebuilds;
        public bool CanRecover = true;
        public bool Rebuild(Request frame)
        {
            if (!CanRecover || frame.Id != "r" + Count) return false;
            Rebuilds++;
            Timer = Count * 10;
            return true;
        }
        public Candidate? Alternate;
        public bool Throw;
        public string? Last;
        public Frame CapturePublished(Binding live) => new(Origin, new("r" + Count, live, new("snap", 1, 1000, "host", "{}", true),
            [new("a", "move", "{}", ["motion"], true), Alternate ?? new("b", "move", "{}", ["motion"], true)], 10000));
        public bool StillLegal(Request request, Candidate candidate) => ++Checks < StopAt;
        public bool TrySubmit(string id, Candidate candidate)
        {
            Count++; Last = candidate.Id;
            if (Throw) throw new IOException();
            return true;
        }
        public string Suggest(Request request) { Timer++; Budget--; return "a"; }
    }
    sealed class Isolated : IMechanicalShadow
    {
        public ValueTask<Advice> DecideAsync(Request r, CancellationToken stop) =>
            ValueTask.FromResult(new Advice(r.Id, r.Scope, r.State.Id, "a", Reject.None, null, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MechanicalShadowPreservesBudgetAndRecoveryWaitsForReconciliation(bool enabled)
    {
        using var c = new Coordinator(store, host, b, () => 1, TimeSpan.FromSeconds(2), new Probe(),
            mechanicalShadow: enabled ? new Isolated() : null);
        Promote(c);
        var ai = Assert.IsType<Submission>(await c.TickAsync(host));
        Assert.Equal(Choice.Ai, ai.Source);
        Assert.Equal("b", ai.Selected);
        if (enabled) Assert.True(SpinWait.SpinUntil(() => c.LastMechanicalShadow?.Suggestion == "a", 2000));
        else Assert.Null(c.LastMechanicalShadow);
        Assert.Equal((0, 5, 0), (host.Timer, host.Budget, host.Rebuilds));
        c.Unplug();
        Assert.Null(await c.TickAsync(host));
        Assert.Equal((0, 5, 0), (host.Timer, host.Budget, host.Rebuilds));
        Assert.True(store.Record(ai.Scope, ai.ActionId, "done", "Confirmed", "{}"));
        host.CanRecover = false;
        Assert.Null(await c.TickAsync(host));
        host.CanRecover = true;
        Assert.Equal(Choice.Mechanical, (await c.TickAsync(host))!.Source);
        Assert.Equal((11, 4, 1), (host.Timer, host.Budget, host.Rebuilds));
    }

    sealed class Probe(bool wait = false) : IAdvisor
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public async ValueTask<Advice> DecideAsync(Request request, CancellationToken stop)
        {
            Interlocked.Increment(ref Calls); Entered.TrySetResult();
            if (wait) await Finish.Task;
            return new(request.Id, request.Scope, request.State.Id, "b", Reject.None, null, null);
        }
    }

    sealed class Teacher(string id) : ITeacher
    {
        public int Calls;
        public string Suggest(Request r) { Calls++; return id; }
    }
    [Fact]
    public async Task ArbitrationUsesPriorityDeadlineAndOrdinalThenRestrictsModel()
    {
        var winner = new Teacher("a");
        var loser = new Teacher("b");
        using var c = Open(new Probe());
        Promote(c);
        var batch = new ModuleBatch(c.State.Binding, "snap", "host", [
            new("expired",99,0,1,loser,["b"]),
            new("safety",0,99,3,loser,["b"]),
            new("stage",1,0,3,loser,["b"]),
            new("later",1,1,9999,loser,["b"]),
            new("z",1,1,9998,loser,["b"]),
            new("a",1,1,9998,winner,["a"])]);
        Assert.Null(await c.DispatchAsync(batch with { SnapshotId = "expired" }));
        Assert.Null(await c.DispatchAsync(batch with { Modules = [batch.Modules[1], batch.Modules[1]] }));
        var result = await c.DispatchAsync(batch);
        Assert.Equal("a", result?.Selected);
        Assert.Equal(Choice.Mechanical, result?.Source);
        Assert.Equal("a", host.Last);
        Assert.Equal(1, winner.Calls);
        Assert.Equal(0, loser.Calls);
    }
    [Fact]
    public async Task EmergencyBatchPreemptsOccupiedSlotAndCannotRearm()
    {
        var slow = new Probe(true);
        using var c = Open(slow, 8000);
        Promote(c);
        var batch = new ModuleBatch(c.State.Binding, "snap", "host", [
            new("x",0,0,9000,host,["a","b"]),new("y",1,0,9000,host,["a","b"])]);
        var pending = c.DispatchAsync(batch);
        try
        {
            await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(await c.DispatchAsync(batch with { EmergencyStop = true }));
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally { slow.Finish.TrySetResult(); }
        Assert.Null(await c.DispatchAsync(batch));
        Assert.True(c.State.Stopped);
        Assert.Equal(0, host.Count);
    }
    sealed class Version(string id, string contract, bool fault) : IVersionedAdvisor
    {
        public string PolicyId => id;
        public string? CompatibilityId => contract;
        public int Calls;
        public ValueTask<Advice> DecideAsync(Request request, CancellationToken stop)
        {
            Interlocked.Increment(ref Calls);
            if (fault) throw new IOException();
            return ValueTask.FromResult(new Advice(request.Id, request.Scope, request.State.Id, "b", Reject.None, null, null));
        }
    }
    [Fact]
    public async Task DisableFencesConcurrentLoaderAndFutureRefreshes()
    {
        using var c = Open(new Probe());
        var live = c.State.Binding;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new TaskCompletionSource<IAdvisor>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loading = c.SwitchAsync("pending", _ => { started.TrySetResult(); return model.Task; }, expected: live);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var command = new AdminRequest(Guid.NewGuid(), "disable", live.Project, Session: live.Session, Instance: live.Instance,
            ExpectedRevision: live.Epoch, CommandId: Guid.NewGuid());
        Assert.Equal("OK", c.Disable(command).Code);
        model.SetResult(new Probe());
        Assert.False(await loading);
        Assert.False(await c.SwitchAsync("late", _ => model.Task, expected: live));
        Assert.Equal(Level.Off, c.State.Level);
        Assert.Equal("mechanical", c.State.Binding.Policy);
        Assert.Equal(Choice.Mechanical, (await c.TickAsync(host))!.Source);
    }
    [Theory]
    [InlineData("v1", "p1")]
    [InlineData("v2", "mechanical")]
    public async Task FaultingTrialRevokesAuthorityAndRestoresOnlyCompatibleShadow(string schema, string expected)
    {
        var stable = new Version("p1", "v1", false);
        using var c = Open(stable);
        var broken = new Version("p2", schema, true);
        Assert.True(await c.SwitchAsync("bundle-2", _ => Task.FromResult<IAdvisor>(broken)));
        Promote(c);
        var stale = c.State.Binding;
        for (int i = 0; i < 3; i++)
        {
            var action = Assert.IsType<Submission>(await c.TickAsync(host));
            Assert.Equal(Choice.Mechanical, action.Source);
            Assert.Equal(Reject.Fault, action.Reason);
            Assert.True(store.Record(stale, action.ActionId, "ack" + i, "Confirmed", "{}"));
        }
        var next = Assert.IsType<Submission>(await c.TickAsync(host));
        Assert.Equal(expected, next.Scope.Policy);
        Assert.True(next.Scope.Epoch > stale.Epoch);
        Assert.Equal(Choice.Mechanical, next.Source);
        Assert.Equal("rollback:Fault", c.State.LastError);
        Assert.Equal("bundle-2", c.State.DesiredPolicy);
        Assert.Equal(3, broken.Calls);
        Assert.False(c.Degrade(stale, "obsolete"));
        if (schema == "v1")
        {
            Assert.Equal(Level.Shadow, c.State.Level);
            Assert.True(SpinWait.SpinUntil(() => c.LastDiagnostic?.Epoch == next.Scope.Epoch, 2000));
            Assert.Equal(Reject.None, c.LastDiagnostic!.Reason);
            Assert.Equal(1, stable.Calls);
            Assert.True(c.Degrade(next.Scope, "loss"));
        }
        Assert.Equal(Level.Off, c.State.Level);
        Assert.Equal("mechanical", c.State.Binding.Policy);
    }
    [Fact]
    public async Task ShadowFailuresRollBackOnceAndCannotResurrectAfterDisable()
    {
        using var c = Open(new Version("p1", "v1", false));
        var broken = new Version("broken", "v1", true);
        Assert.True(await c.SwitchAsync("bad", _ => Task.FromResult<IAdvisor>(broken)));
        for (int n = 1; n <= 3; n++)
        {
            var action = Assert.IsType<Submission>(await c.TickAsync(host));
            Assert.True(store.Record(action.Scope, action.ActionId, "ok" + n, "Confirmed", "{}"));
            Assert.True(SpinWait.SpinUntil(() => c.LastDiagnostic?.ConsecutiveFailures == n, 2000));
        }
        var restored = Assert.IsType<Submission>(await c.TickAsync(host));
        Assert.Equal("p1", restored.Scope.Policy);
        c.Unplug();
        Assert.False(c.Degrade(restored.Scope, "late"));
        Assert.Equal(Level.Off, c.State.Level);
    }

    [Theory]
    [InlineData(FrameSource.Raw)]
    [InlineData(FrameSource.Training)]
    [InlineData(FrameSource.Unknown)]
    public async Task RejectsUnpublishedFrames(FrameSource source)
    {
        var probe = new Probe();
        using var c = Open(probe);
        Promote(c); host.Origin = source;
        Assert.Null(await c.TickAsync(host));
        Assert.Equal(0, probe.Calls); Assert.Equal(0, host.Count);
    }
    [Fact]
    public async Task UncooperativeAdvisorCannotBlockStopOrSubmitAfterwards()
    {
        var slow = new Probe(true);
        using var c = Open(slow, 8000);
        Promote(c);
        var pending = c.TickAsync(host);
        try
        {
            await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(await c.TickAsync(host));
            c.Stop();
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal(Level.Off, c.State.Level);
            Assert.Null(await c.TickAsync(host));
            Assert.Empty(store.Pending(b.Project, b.Instance));
        }
        finally { slow.Finish.TrySetResult(); }
        Assert.Equal(0, host.Count);
    }
    [Fact]
    public async Task TimeoutKeepsOneSlotAndMechanicalRechecks()
    {
        var slow = new Probe(true);
        using var c = Open(slow, 100);
        Promote(c);
        try
        {
            var first = await c.TickAsync(host);
            Assert.Equal(Reject.Timeout, first!.Reason);
            Assert.Equal("a", host.Last);
            Assert.True(store.Record(c.State.Binding, first.ActionId, "ok", "Confirmed", "{}"));
            var next = await c.TickAsync(host);
            Assert.Equal(Reject.Busy, next!.Reason);
            Assert.Equal(1, slow.Calls);
            Assert.Equal(2, host.Count);
        }
        finally { slow.Finish.TrySetResult(); }
    }
    [Fact]
    public async Task ShadowIsImmediateAndLateAdviceIsDiagnosticOnly()
    {
        var slow = new Probe(true);
        using var c = Open(slow);
        var first = await c.TickAsync(host).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(Choice.Mechanical, first!.Source);
        slow.Finish.TrySetResult();
        for (int i = 0; i < 200 && c.LastDiagnostic == null; i++) await Task.Delay(5);
        Assert.Equal("b", c.LastDiagnostic?.Suggestion);
        Assert.Equal("a", host.Last);
        Assert.Equal(1, host.Count);
    }
    [Fact]
    public async Task FailedLoadKeepsModelAndSuccessfulReplacementFencesInflightCalls()
    {
        var slow = new Probe(true);
        using var c = Open(slow);
        Promote(c);
        var live = c.State.Binding;
        Assert.False(await c.SwitchAsync("broken", _ => throw new InvalidDataException()));
        Assert.Equal(live, c.State.Binding);
        var pending = c.TickAsync(host);
        await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            Assert.True(await c.SwitchAsync("new", _ => Task.FromResult<IAdvisor>(new Probe())));
            Assert.Null(await pending);
            Assert.True(c.State.Binding.Epoch > live.Epoch);
            Assert.Equal(Level.Shadow, c.State.Level);
        }
        finally { slow.Finish.TrySetResult(); }
        c.Unplug();
        Assert.Equal(Choice.Mechanical, (await c.TickAsync(host))!.Source);
        Assert.Equal("a", host.Last);
    }
    [Fact]
    public async Task RetiredCoordinatorCannotRevokeNewOwner()
    {
        using var old = Open(new Probe());
        using var next = Open(new Probe());
        Promote(next); old.Stop();
        Assert.Equal(Choice.Ai, (await next.TickAsync(host))!.Source);
        Assert.Equal("b", host.Last);
    }
    [Fact]
    public async Task CheckAfterClaimCanCancelBeforeHostCall()
    {
        using var c = Open(new Probe());
        Promote(c); host.StopAt = 2;
        Assert.Equal("Cancelled", (await c.TickAsync(host))!.Status);
        Assert.Empty(store.Pending(b.Project, b.Instance));
        Assert.Equal(0, host.Count);
    }
    [Fact]
    public async Task WaitConsumesTrialBudgetOnceWithoutFabricatingExecution()
    {
        using var c = Open(new Probe());
        var ticket = new Permit("one", c.State.Binding, Level.Shadow, Level.Trial, 100);
        Assert.True(store.Register(ticket, new(1, 1, "baseline", "stop", "test"), 1));
        c.Configure(cap, ticket);
        host.Alternate = new("b", "wait", "{\"untilTick\":101}", [], true);
        Assert.Null(await c.TickAsync(host));
        host.Alternate = new("b", "wait", "{\"untilTick\":20}", [], true);
        var first = Assert.IsType<Submission>(await c.TickAsync(host));
        Assert.Equal("Waiting", first.Status);
        Assert.Equal("", first.ActionId);
        Assert.Equal(20L, first.WaitUntilTick);
        Assert.Empty(store.Pending(b.Project, b.Instance));
        Assert.Null(await c.TickAsync(host));
        Assert.Equal(Level.Off, c.State.Level);
        Assert.Equal(0, host.Count);
    }

    [Fact]
    public async Task ReceiptRevisionConflictAndCrashRecoveryNeverRepeatInput()
    {
        using var c = Open(new Probe());
        Promote(c);
        var action = Assert.IsType<Submission>(await c.TickAsync(host));
        var key = action.Scope;
        var id = action.ActionId;
        var log = store.History(key, id)!;
        Assert.Equal(1, log.Revision);
        Assert.Equal("Submitted", Assert.Single(log.Evidence).Status);
        Assert.Equal("Stale", store.RecordAt(key, id, "feedback", "Confirmed", "{}", 0).Code);
        var result = store.RecordAt(key, id, "feedback", "Confirmed", "{\"next\":\"x\"}", 1);
        Assert.Equal("Applied", result.Code);
        Assert.Equal(2, result.Revision);
        using var reopened = new ControlStore(root);
        Assert.Equal("Duplicate", reopened.RecordAt(key, id, "feedback", "Confirmed", "{\"next\":\"x\"}", 1).Code);
        Assert.Equal("Conflict", reopened.RecordAt(key, id, "feedback", "Failed", "{}", 2).Code);
        Assert.Null(reopened.History(key with { Policy = "other" }, id));
        var recovered = reopened.History(key, id)!;
        Assert.Equal("b", recovered.Intent.Id);
        Assert.Equal(2, recovered.Evidence.Length);
        Assert.Equal("Confirmed", recovered.Status);
        Assert.Equal("{\"next\":\"x\"}", recovered.Evidence[1].Body);
        Assert.Equal(1, recovered.Conflicts);
        Assert.Equal(1, host.Count);
    }

    [Fact]
    public async Task FullControlRequiresRealHandoffAndFreshReceipts()
    {
        using var c = Open(new OneThenAbstain());
        Promote(c);
        var trial = c.State.Binding;
        var caps = new Limits(Level.Control, Level.Control, Level.Control, Level.Control);
        var lead = new Permit("lead", trial, Level.Trial, Level.Lead, 80);
        var plan = new GatePlan(2, 12, .1, 0, .9, 17, 100);
        OutcomePair[] pairs = [new("first", "test", 8, 6, true, true, true, false), new("second", "test", 8, 6, true, true, true, false)];
        var review = new TrialReview(store.Inspect(trial)!.Revision, 5, "baseline", "stop", "gate", plan, pairs);
        Assert.False(store.Register(lead, review with { Outcomes = [pairs[0]] }, 1));
        Assert.True(store.Register(lead, review, 1));
        Assert.Equal(Level.Lead, c.Configure(caps, lead).Level);
        var live = c.State.Binding;
        var control = new Permit("control", live, Level.Lead, Level.Control, 60);
        Assert.False(store.Register(control, review with { HandoffReceipt = "invented" }, 1));
        var ai = Assert.IsType<Submission>(await c.TickAsync(host));
        Assert.Equal(Choice.Ai, ai.Source);
        Assert.False(store.Record(live with { Profile = "wrong" }, ai.ActionId, "a", "Confirmed", "{}"));
        Assert.True(store.Record(live, ai.ActionId, "a", "Confirmed", "{}"));
        Assert.False(store.Register(control, review with { HandoffReceipt = "a" }, 1));
        var back = Assert.IsType<Submission>(await c.TickAsync(host));
        Assert.Equal(Choice.Mechanical, back.Source);
        Assert.Equal(1, host.Rebuilds);
        Assert.False(store.Register(control, review with { HandoffReceipt = "m" }, 1));
        Assert.True(store.Record(live, back.ActionId, "m", "Confirmed", "{}"));
        Assert.True(store.Register(control, review with { HandoffReceipt = "m" }, 1));
        var pending = Assert.IsType<Submission>(await c.TickAsync(host));
        Assert.Equal(Level.Lead, c.Configure(caps, control).Level);
        Assert.True(store.Record(live, pending.ActionId, "ack", "Confirmed", "{}"));
        Assert.Equal(Level.Control, c.Configure(caps, control).Level);
        Assert.Equal(Level.Off, c.Configure(caps with { Health = (Level)99 }).Level);
        Assert.Equal(Level.Off, c.Configure(caps, control).Level);
    }
    sealed class OneThenAbstain : IAdvisor
    {
        int calls;
        public ValueTask<Advice> DecideAsync(Request r, CancellationToken stop)
        {
            bool first = Interlocked.Increment(ref calls) == 1;
            return ValueTask.FromResult(new Advice(r.Id, r.Scope, r.State.Id, first ? "b" : null, first ? Reject.None : Reject.Uncovered, null, null));
        }
    }
    [Fact]
    public async Task LastApprovedSubmissionReturnsToMechanicalNextTick()
    {
        using var c = Open(new Probe());
        var ticket = new Permit("one", c.State.Binding, Level.Shadow, Level.Trial, 100);
        Assert.True(store.Register(ticket, new(1, 1, "teacher", "single step", "demo"), 1));
        c.Configure(cap, ticket);
        var first = await c.TickAsync(host);
        Assert.Equal(Choice.Ai, first!.Source);
        Assert.True(store.Record(first.Scope, first.ActionId, "ok", "Confirmed", "{}"));
        var next = await c.TickAsync(host);
        Assert.Equal(Choice.Mechanical, next!.Source);
        Assert.Equal(Level.Off, c.State.Level);
    }
    [Fact]
    public async Task ConcurrentGrantAndReplayOnlyAdvanceOnce()
    {
        using var c = Open(new Probe());
        var ticket = new Permit("grant", c.State.Binding, Level.Shadow, Level.Trial, 100);
        Assert.True(store.Register(ticket, new(1, 1, "teacher", "single step", "demo"), 1));
        using var other = new ControlStore(root);
        var grants = await Task.WhenAll(Task.Run(() => store.Change(ticket.Binding, cap, 1, ticket)),
            Task.Run(() => other.Change(ticket.Binding, cap, 1, ticket)));
        Assert.All(grants, g => Assert.Equal(2, g.Epoch));
        var live = ticket.Binding with { Epoch = 2 };
        Assert.Equal(Level.Trial, store.Inspect(live)!.Level);
        var forged = ticket with { From = Level.Trial, To = Level.Lead, Binding = live };
        Assert.False(store.Register(forged, new(1, 1, "teacher", "stop", "missing-evaluation"), 1));
        Assert.Equal(Level.Trial, other.Change(live, new(Level.Control, Level.Control, Level.Control, Level.Control), 2, forged).Level);
    }
    [Fact]
    public async Task UnknownOutcomeBlocksRetriesEvenAfterRemoval()
    {
        using var c = Open(new Probe());
        Promote(c); host.Throw = true;
        Assert.Equal("Unknown", (await c.TickAsync(host))!.Status);
        c.Unplug(); host.Throw = false;
        Assert.Null(await c.TickAsync(host));
        Assert.Equal(1, host.Count);
    }
}
