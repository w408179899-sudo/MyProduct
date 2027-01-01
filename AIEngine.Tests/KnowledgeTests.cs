using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;
using Xunit;

namespace AIEngine.Tests;

public sealed class KnowledgeTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("knowledge-").FullName;
    readonly ExperienceStore store;
    public KnowledgeTests()
    {
        store = new(dir);
        var fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        store.Import("sandbox", File.ReadAllText(Path.Combine(fixtures, "m1.json")), Path.Combine(fixtures, "golden.jsonl"));
        foreach (var name in new[] { "a.cs", "b.cs", "c.cs" }) File.WriteAllText(Path.Combine(dir, name), "not retained: " + name);
    }
    public void Dispose() { store.Dispose(); Directory.Delete(dir, true); }
    KnowledgeRule Rule(string id, string file, params string[] parents) => new(id, "strategy", file, parents, new() { { "x", "cell" } }, ["right"], "test", "contradiction", "stop");
    void Index(params KnowledgeRule[] rules) => File.WriteAllText(Path.Combine(dir, "index.json"), JsonSerializer.Serialize(
        new KnowledgeIndex(1, "sandbox", "m1", rules), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    KnowledgeDiff Scan(string? digest = null) => store.InspectKnowledge("sandbox", "m1", dir, "index.json", digest);
    KnowledgeState Review(string id, string op, string evidence) => store.ReviewKnowledge("sandbox", "m1", id, store.Knowledge("sandbox", "m1").Revision, op, evidence);
    void Verify(string id) { Review(id, "test", "task-" + id); Review(id, "verify", "report-" + id); }

    [Fact]
    public void RenameAndDeleteOnlyInvalidateTransitiveDependencies()
    {
        Index(Rule("a", "a.cs"), Rule("b", "b.cs", "a"), Rule("c", "c.cs"));
        var first = Scan();
        Assert.Equal(0, store.Knowledge("sandbox", "m1").Revision);
        Assert.DoesNotContain("not retained", JsonSerializer.Serialize(first));
        Scan(first.Digest);
        Assert.Throws<InvalidOperationException>(() => Review("b", "test", "early"));
        Verify("a"); Verify("b"); Verify("c");
        Assert.True(store.Knowledge("sandbox", "m1").Ready);
        Assert.Empty(Scan().Affected);
        var prior = Scan();
        File.Move(Path.Combine(dir, "a.cs"), Path.Combine(dir, "renamed.cs"));
        Assert.Throws<InvalidOperationException>(() => Scan(prior.Digest));
        var gone = Scan(Scan().Digest);
        Assert.Equal(new[] { "a", "b" }, gone.Affected);
        Assert.Equal("Verified", gone.Candidate.Items.Single(i => i.Rule.Id == "c").Status);
        Assert.Throws<InvalidOperationException>(() => Review("a", "test", "missing-source"));
        Index(Rule("a", "renamed.cs"), Rule("b", "b.cs", "a"), Rule("c", "c.cs"));
        Scan(Scan().Digest);
        Verify("a"); Verify("b");
        var dispute = Review("a", "dispute", "failure-chain");
        Assert.Equal("Disputed", dispute.Items[0].Status);
        Assert.Equal("Stale", dispute.Items[1].Status);
        Assert.Equal("Verified", dispute.Items[2].Status);
        Index(Rule("a", "renamed.cs"), Rule("b", "b.cs", "a"), Rule("d", "c.cs"));
        var delta = Scan(Scan().Digest);
        Assert.Equal(new[] { "d" }, delta.Added);
        Assert.Equal(new[] { "c" }, delta.Removed);
        Assert.Equal("Archived", delta.Candidate.Items.Single(i => i.Rule.Id == "c").Status);
    }

    [Fact]
    public void ConfirmedObservationDisputesOnlyExplicitRange()
    {
        Index(Rule("a", "a.cs") with { Kind = "observation", Range = new("x", 0, 3) }, Rule("b", "b.cs", "a"));
        Scan(Scan().Digest);
        Verify("a"); Verify("b");
        string fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        string line = File.ReadLines(Path.Combine(fixtures, "golden.jsonl")).First(l => l.Contains("Observation"))
            .Replace("\"x\":0", "\"x\":12").Replace("\"ev3\"", "\"new-event\"").Replace("\"s\"", "\"s2\"");
        var path = Path.Combine(dir, "new.jsonl");
        File.WriteAllText(path, line + "\n");
        string manifest = File.ReadAllText(Path.Combine(fixtures, "m1.json"));
        Assert.Equal(1, store.Import("sandbox", manifest, path).Inserted);
        var state = store.Knowledge("sandbox", "m1");
        Assert.Equal("Disputed", state.Items[0].Status);
        Assert.Equal("event:new-event", Assert.Single(state.Items[0].Counterexamples));
        Assert.Equal("Stale", state.Items[1].Status);
        Assert.Equal(0, store.Import("sandbox", manifest, path).Inserted);
        Assert.Equal(state.Revision, store.Knowledge("sandbox", "m1").Revision);
    }
    [Fact]
    public void SourceReviewIsBoundToPreviewAcrossConnections()
    {
        Index(Rule("a", "a.cs"));
        var diff = Scan();
        var apply = new AdminRequest(Guid.NewGuid(), "knowledge-apply", "sandbox", Scope: "m1", Digest: diff.Digest, CommandId: Guid.NewGuid());
        AdminResult Send(AdminRequest request)
        {
            using var db = new ExperienceStore(dir);
            return db.KnowledgeCommand(request, "m1", dir, "index.json");
        }
        var result = Send(apply);
        Assert.Equal("OK", result.Code);
        Assert.Equal(result, Send(apply with { Id = Guid.NewGuid() }));
        Assert.Equal("Conflict", Send(apply with { Method = "knowledge-test" }).Code);
        var test = apply with { Method = "knowledge-test", Dataset = "a", Args = "trial", Digest = Scan().Digest, ExpectedRevision = result.Revision, CommandId = Guid.NewGuid() };
        Assert.Equal("OK", Send(test).Code);
        var verify = test with { Method = "knowledge-verify", Args = "report", Digest = Scan().Digest, ExpectedRevision = 2, CommandId = Guid.NewGuid() };
        File.AppendAllText(Path.Combine(dir, "a.cs"), "changed");
        Assert.Equal("Conflict", Send(verify).Code);
        Assert.False(store.Knowledge("sandbox", "m1").Ready);
    }
    [Fact]
    public void InvalidScopeUnitsCapabilitiesCyclesAndPathsFailClosed()
    {
        var a = Rule("a", "a.cs");
        foreach (var bad in new[]{a with{SourceRef="../a.cs"},a with{SourceRef="C:/a.cs"},a with{SourceRef="secret.cs"},
            a with{Features=new(){{"x","ms"}}},a with{Actions=["new"]},a with{DependsOn=["a"]},a with{DependsOn=["absent"]}})
        { Index(bad); Assert.Throws<InvalidDataException>(() => Scan()); }
        Index(a with { Features = new() { { "unavailable", "count" } } });
        var delta = Scan(Scan().Digest);
        Assert.Equal(new[] { "unavailable" }, delta.MissingFields);
        Assert.Throws<InvalidOperationException>(() => Review("a", "test", "t"));
        Assert.Throws<InvalidOperationException>(() => store.ReviewKnowledge("sandbox", "m1", "a", 0, "test", "t"));
        Assert.Empty(store.Knowledge("other", "m1").Items);
    }
}
