using AIEngine.Data;
using AIEngine.Learning;
using AIEngine.Sandbox;
using Xunit;

namespace AIEngine.Tests;

public sealed class LearningTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("learn-").FullName;
    public void Dispose() => Directory.Delete(dir, true);
    static string Fixture(string f) => Path.Combine(AppContext.BaseDirectory, "Fixtures", f);
    void Populate(ExperienceStore store)
    {
        for (int n = 0; n < 5; n++)
        {
            var raw = File.ReadAllText(Fixture("golden.jsonl")).Replace("ev1", "a" + n + "ev1")
                .Replace("\"eid\":\"ev", "\"eid\":\"b" + n + "ev").Replace("map001", "map" + n)
                .Replace("\"session\":\"s\"", "\"session\":\"s" + n + "\"");
            string path = Path.Combine(dir, n + ".jsonl"); File.WriteAllText(path, raw);
            Assert.Equal(10, store.Import("sandbox", File.ReadAllText(Fixture("m1.json")), path).Inserted);
        }
        store.Freeze("sandbox", "m1", "ds");
    }
    [Fact]
    public async Task RehydrateInRuntimeWithoutTrainingAssemblyReference()
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        var policy = CountPolicy.Fit(store.Partition("sandbox", "ds", "train"));
        var hash = policy.Save(dir);
        var advisor = new Runtime.CountAdvisor(CountPolicy.ModelPath(dir, "sandbox", "ds"), hash);
        var b = new Core.Binding("sandbox", "i", "s", "ep1", "route", "m1", "p", hash, 1);
        var r = new Core.Request("d", b, new("s", 1, 1000, "c", "{\"goalX\":3,\"x\":0}", true),
            [new("wait", "wait", "{}", [], true), new("right", "right", "{}", [], true)], 5);
        Assert.Equal("right", (await advisor.DecideAsync(r, CancellationToken.None)).Id);
        Core.RecordedDecision[] tape = [new(r, "wait", "wait"), new(r with { Id = "d2" }, "right", "right")];
        var off = await Core.ShadowAdapter.CompareAsync(tape, null, TimeSpan.FromSeconds(1));
        var on = await Core.ShadowAdapter.CompareAsync(tape, advisor, TimeSpan.FromSeconds(1));
        Assert.Equal(2, off.Rejected);
        Assert.Equal(2, on.Answered);
        Assert.Equal(1, on.Disagreements);
        Assert.Equal(0, on.DifferentFromMechanical);
        Assert.Equal(off.DifferentFromMechanical, on.DifferentFromMechanical);
        Assert.Equal(Core.Reject.Stale, (await advisor.DecideAsync(r with { Scope = b with { Project = "different" } }, CancellationToken.None)).Reason);
    }
    [Fact]
    public void AutomaticFreezeResumesUntilEvaluated()
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        var first = store.PendingTraining("sandbox", "m1")!;
        Assert.Equal(first.Id, store.PendingTraining("sandbox", "m1")!.Id);
        store.AddEvaluation("sandbox", "clone-v1/m1", "r", first.Id, "candidate", 0, "insufficient", "{}");
        Assert.Null(store.PendingTraining("sandbox", "m1"));
        var raw = File.ReadAllText(Path.Combine(dir, "0.jsonl")).Replace("a0ev", "a6ev").Replace("b0ev", "b6ev")
            .Replace("map0", "map6").Replace("\"s0\"", "\"s6\"");
        var file = Path.Combine(dir, "6.jsonl");
        File.WriteAllText(file, raw);
        Assert.Equal(10, store.Import("sandbox", File.ReadAllText(Fixture("m1.json")), file).Inserted);
        Assert.NotEqual(first.Id, store.PendingTraining("sandbox", "m1")!.Id);
    }
    [Fact]
    public void TrainAndReload()
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        var train = store.Partition("sandbox", "ds", "train");
        Assert.Equal(3, train.Rows.Length);
        var policy = CountPolicy.Fit(train);
        Assert.Throws<InvalidDataException>(() => policy.Evaluate(train));
        var hash = policy.Save(dir);
        var restored = CountPolicy.Load(dir, "sandbox", "ds", hash);
        Assert.Throws<InvalidDataException>(() => CountPolicy.Load(dir, "sandbox", "ds", "bad"));
        var score = restored.Evaluate(store.Partition("sandbox", "ds", "test"));
        Assert.Equal(1, score.Hits);
        Assert.Equal(0, score.TimeMae);
        Assert.Equal("insufficient", score.Verdict);
    }
    [Fact]
    public void TransitionPredictionUsesActualActionAndRefusesUnobservedPairs()
    {
        Example Row(int i, string action = "a") => new("r" + i, "e" + i, "mechanical", "{\"x\":1,\"busy\":false}", ["a", "b"], action, 100 + i * 20, "{\"x\":3,\"busy\":true}", []);
        var fit = CountPolicy.Fit(new("d", "p", "m", [Row(0), Row(1), Row(2)]));
        var score = fit.EvaluateTransitions(new("d", "p", "m", [Row(3), Row(4, "b")]));
        Assert.Equal(1, score.Covered);
        Assert.Equal(40, score.TimeMae);
        Assert.Equal(2, score.StationaryMae["x"]);
        Assert.Equal(0, score.DeltaMae["x"]);
        Assert.Equal(.04, score.Brier["busy"], 8);
        Assert.Throws<InvalidDataException>(() => fit.EvaluateTransitions(new("d", "p", "m", [Row(0)])));
    }

    [Fact]
    public void EstimatesAndUnknown()
    {
        Example Row(int i) => new("root" + i, "id" + i, "mechanical", "{}", ["a", "b"], i == 3 ? "b" : "a", 100 + i * 20, "{}", []);
        var p = CountPolicy.Fit(new("d", "p", "m", Enumerable.Range(0, 4).Select(Row).ToArray()));
        var est = p.Predict("{}", ["b", "a"]);
        Assert.Equal("a", est.Action);
        Assert.Equal(4d / 6, est.Probability);
        Assert.Equal(120, est.TimeMs);
        Assert.Equal(400, p.Times.Values.Single(t => t.Count == 3).Variance);
        Assert.Null(p.Predict("{\"new\":1}", ["a", "b"]).Action);
    }
    [Fact]
    public void LeaseAndPublish()
    {
        using var a = new ExperienceStore(dir);
        Populate(a);
        using var b = new ExperienceStore(dir);
        var job = a.Enqueue("sandbox", "task", "{}");
        Assert.Equal(job, b.Enqueue("sandbox", "task", "{}"));
        var old = a.Claim("sandbox", job, "A", 1, 10)!;
        Assert.Null(b.Claim("sandbox", job, "B", 9, 20));
        var current = b.Claim("sandbox", job, "B", 10, 20)!;
        Assert.False(a.Step(old, 11, "Evaluating", "model"));
        Assert.True(b.Step(current, 11, "Evaluating", "model"));
        b.AddEvaluation("sandbox", "scope", "r1", "ds", "model", 42, "pass", "{}");
        Assert.False(b.Publish(current, 12, "r1", "scope", "ds", "model", 42));
        b.AddEvaluation("sandbox", "scope", "r2", "ds", "model", 0, "pass", "{}");
        Assert.True(b.Publish(current, 12, "r2", "scope", "ds", "model", 0));
        Assert.Equal("model", a.ReadRelease("sandbox", "scope").Bundle);
        Assert.False(a.Rollback("sandbox", "scope", 0));
        Assert.True(a.Rollback("sandbox", "scope", 1));
        Assert.Equal("mechanical", b.ReadRelease("sandbox", "scope").Bundle);
    }
    [Fact]
    public void BackupRestoresEventsOnlyIntoFreshDirectory()
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        string backup = store.Backup(dir);
        string target = Path.Combine(dir, "recovered");
        ExperienceStore.RestoreIsolated(backup, target);
        using var restored = new ExperienceStore(target);
        Assert.Equal(1, restored.Replay("sandbox", "s0", "ep1").Transitions);
        Assert.Throws<IOException>(() => ExperienceStore.RestoreIsolated(backup, target));
    }
    [Fact]
    public void SearchIsNotTraining()
    {
        var paths = ExperimentRunner.Search(new Grid(5, 2));
        Assert.Contains("URRRRD", paths);
        Assert.Contains("DRRRRU", paths);
        Assert.All(paths, p => Assert.Equal(6, p.Length));
    }
}
