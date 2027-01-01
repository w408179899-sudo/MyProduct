using AIEngine.Core;
using AIEngine.Runtime;
using AIEngine.Host;
using Xunit;

namespace AIEngine.Tests;

public sealed class ControlTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("control-").FullName;
    readonly Binding scope = new("p", "i", "s", "episode", "route", "manifest", "profile", "model", 1);
    static Limits Cap(Level top = Level.Control) => new(top, top, top, top);
    Permit Ticket => new("token", scope, Level.Shadow, Level.Trial, 20);
    public void Dispose() => Directory.Delete(dir, true);

    [Fact]
    public void GrantAndRevoke()
    {
        using var h = new ControlStore(dir);
        h.Bind(scope, Level.Shadow);
        Assert.Equal(Level.Shadow, h.Change(scope, Cap(), 10, Ticket).Level);
        Assert.False(h.Register(Ticket, new(5, 1, "baseline", "stop", "test"), 1));
        Assert.True(h.Register(Ticket, new(1, 1, "baseline", "stop", "test"), 1));
        Assert.Equal(Level.Shadow, h.Change(scope, Cap(), 20, Ticket).Level);
        Assert.Equal(Level.Shadow, h.Change(scope, Cap(), 19, Ticket with { Binding = scope with { Policy = "other" } }).Level);
        Assert.Equal(Level.Trial, h.Change(scope, Cap(), 19, Ticket).Level);
        var changed = scope with { Epoch = 2 };
        Assert.Equal(Level.Trial, h.Change(changed, Cap(), 19, Ticket with { Binding = changed, From = Level.Trial, To = Level.Lead }).Level);
        Assert.Equal(Level.Off, h.Change(changed, Cap(Level.Off), 19).Level);
        Assert.Equal(Level.Off, h.Change(changed, Cap(), 19, Ticket).Level);
    }

    [Fact]
    public void PendingSurvivesReopenAndConflictsRemainBlocked()
    {
        var b = scope with { Epoch = 2 };
        Request Req(string id) => new(id, b, new("s1", 1, 1, "sim", "{}", true),
            [new Candidate("r", "right", "{}", ["motion"], true)], 50);
        Advice Adv(string id) => new(id, b, "s1", "r", Reject.None, null, null);
        using (var h = new ControlStore(dir))
        {
            h.Bind(scope, Level.Shadow);
            Assert.True(h.Register(Ticket, new(1, 2, "baseline", "stop", "test"), 1));
            h.Change(scope, Cap(), 10, Ticket);
            Assert.True(h.TryClaim(Req("d1"), Adv("d1"), "a1", () => 10));
            Assert.False(h.TryClaim(Req("d1"), Adv("d1"), "a2", () => 10));
            Assert.True(h.Record(b, "a1", "rec", "Unknown", "{}"));
        }
        using var next = new ControlStore(dir);
        Assert.False(next.TryClaim(Req("d2"), Adv("d2"), "a2", () => 10));
        Assert.False(next.Record(b with { Session = "other" }, "a1", "rec2", "Confirmed", "{}"));
        Assert.True(next.Record(b, "a1", "rec2", "Confirmed", "{}"));
        Assert.False(next.TryClaim(Req("d1"), Adv("d1"), "a2", () => 10));
        Assert.True(next.TryClaim(Req("d2"), Adv("d2"), "a2", () => 10));
    }
    [Fact]
    public void LaunchReconnectRestoresExactParameters()
    {
        Profile first;
        using (var host = new ControlStore(dir)) first = host.ProfileForLaunch("p", "i", "launch", 17);
        using var other = new ControlStore(dir);
        var saved = other.ProfileForLaunch("p", "i", "launch");
        Assert.Equal(first.Id, saved.Id);
        Assert.Equal(first.Weights.AsEnumerable(), saved.Weights.AsEnumerable());
        Assert.Throws<InvalidOperationException>(() => other.ProfileForLaunch("p", "i", "launch", 18));
        Assert.NotEqual(first.Id, other.ProfileForLaunch("p", "i", "new-launch").Id);
        Assert.NotEqual(first.Id, other.ProfileForLaunch("second", "i", "launch").Id);
    }
    [Fact]
    public void RestoreDoesNotResetExternalUnknownOrBridgeClocks()
    {
        var root = Path.Combine(dir, "experience");
        var ledger = Path.Combine(dir, "host");
        using var data = new AIEngine.Data.ExperienceStore(root);
        string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        var log = Path.Combine(root, "domain.jsonl");
        var rows = File.ReadAllLines(Fixture("golden.jsonl"));
        rows[5] = rows[5].Replace("\"c1\"", "\"after-reboot\"");
        File.WriteAllLines(log, rows);
        data.Import("sandbox", File.ReadAllText(Fixture("m1.json")), log);
        var lease = data.Claim("sandbox", data.Enqueue("sandbox", "next", "{}"), "owner", 1, 100)!;
        var archive = data.BackupSnapshot(Path.Combine(dir, "backup"));
        var live = scope with { Epoch = 2 };
        var req = new Request("r", live, new("s1", 0, 1, "old", "{}", true), [new("a", "move", "{}", ["movement"], true)], 30);
        Advice Answer(Request r) => new(r.Id, r.Scope, "s1", "a", Reject.None, null, null);
        using (var first = new ControlStore(ledger))
        {
            first.Bind(scope, Level.Shadow);
            Assert.True(first.Register(Ticket, new(1, 1, "baseline", "stop", "test"), 0));
            first.Change(scope, Cap(), 1, Ticket);
            Assert.True(first.TryClaim(req, Answer(req), "pending", () => 2));
        }
        var target = Path.Combine(dir, "restored");
        AIEngine.Data.ExperienceStore.RestoreSnapshot(archive, target);
        using var recovered = new AIEngine.Data.ExperienceStore(target);
        Assert.Equal(0, recovered.Replay("sandbox", "s", "ep1").Transitions);
        Assert.False(recovered.Step(lease, 2, "Evaluating", "old"));
        using var second = new ControlStore(ledger);
        second.Bind(scope with { Session = "reboot" }, Level.Shadow);
        Assert.Equal("Unknown", second.Pending("p", "i")["pending"]);
        Assert.False(second.TryClaim(req, Answer(req), "retry", () => 2));
    }
    [Fact]
    public void CrashDuringSubmissionRequiresOriginalScopeAndAcknowledgedCancellation()
    {
        var live = scope with { Epoch = 2 };
        Request Req(Binding b, string id) => new(id, b, new("s1", 0, 1, "clock", "{}", true),
            [new("a", "move", "{}", ["movement"], true)], 30);
        Advice Answer(Request r) => new(r.Id, r.Scope, "s1", "a", Reject.None, null, null);
        using (var first = new ControlStore(dir))
        {
            first.Bind(scope, Level.Shadow);
            Assert.True(first.Register(Ticket, new(1, 1, "baseline", "stop", "test"), 0));
            first.Change(scope, Cap(), 1, Ticket);
            var r = Req(live, "r");
            Assert.True(first.TryClaim(r, Answer(r), "initial", () => 2));
        }
        using var second = new ControlStore(dir);
        var next = live with { Policy = "new", Profile = "new", Session = "new" };
        next = next with { Epoch = second.Bind(next, Level.Shadow).Epoch };
        Assert.Equal("Unknown", second.Pending("p", "i")["initial"]);
        var ticket2 = new Permit("ticket2", next, Level.Shadow, Level.Trial, 20);
        Assert.True(second.Register(ticket2, new(2, 1, "baseline", "stop", "test"), 0));
        next = next with { Epoch = second.Change(next, Cap(), 1, ticket2).Epoch };
        var stale = Req(live, "stale");
        Assert.False(second.TryClaim(stale, Answer(stale), "old", () => 2));
        var fresh = Req(next, "r2");
        Assert.False(second.TryClaim(fresh, Answer(fresh), "new", () => 2));
        Assert.False(second.Record(next, "initial", "bad", "Cancelled", "{}"));
        Assert.True(second.Record(live, "initial", "receipt", "Cancelled", "{}"));
        Assert.Empty(second.Pending("p", "i"));
        Assert.True(second.TryClaim(fresh, Answer(fresh), "new", () => 2));
    }
    [Fact]
    public void FrozenBoundsIgnoreConstantsAndRespectHardQualityAndMainTolerance()
    {
        Ranked near = new("near", 10, [100, 0, 5], true);
        Ranked far = new("far", 11, [0, 200, 5], true);
        var rejected = new Ranked("bad", 1, [0, 0, -100], false);
        var scale = PolicyScale.Fit([near, far, rejected]);
        var profile = new Profile(Guid.NewGuid(), 7, [.6, .1, .3]);
        Assert.Equal("near", scale.Choose(profile, [near, far, rejected], 0, "near"));
        Assert.Equal("far", scale.Choose(profile, [near, far with { Costs = [0, 200, 1000] }, rejected], 1, "near"));
        Assert.Equal("near", scale.Choose(profile, [near, far with { Costs = [] }], 1, "near"));
        Assert.Null(scale.Choose(profile, [near, far with { Costs = [] }, rejected], 1, "bad"));
        Assert.Equal("near", scale.Choose(profile, [near, rejected], 1, "bad"));
        Assert.Equal(ProfileFactory.ConfigDigest, ProfileFactory.Create(9).ConfigDigest);
    }
    [Fact]
    public void PreferencesCannotOverrideConstraints()
    {
        var a = ProfileFactory.Create(10); var b = ProfileFactory.Create(10);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(a.Weights.AsEnumerable(), b.Weights.AsEnumerable());
        var legal = new Ranked("ok", 2, [.8, .8, .8], true);
        var bad = new Ranked("no", 1, [0, 0, 0], false);
        Assert.Equal("ok", PolicySelector.Select(a, [legal, bad], 1));
        Assert.Null(PolicySelector.Select(b, [bad], 1));
    }

    sealed class Probe : IDisposable { public bool Closed; public void Dispose() => Closed = true; }
    [Fact]
    public async Task SwapWaitsForOutstandingReader()
    {
        using var h = new ModelHandle<Probe>();
        var first = new Probe();
        h.Swap(first);
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = h.WithAsync<int>(_ => new(done.Task));
        h.Swap(new Probe());
        Assert.False(first.Closed);
        done.SetResult(3);
        Assert.Equal(3, await pending);
        Assert.True(first.Closed);
    }
}
