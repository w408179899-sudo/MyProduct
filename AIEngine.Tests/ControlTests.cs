using AIEngine.Core;
using AIEngine.Runtime;
using AIEngine.Sandbox.Host;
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
