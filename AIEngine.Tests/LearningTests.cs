using AIEngine.Sandbox.Host;
using AIEngine.Host;
using AIEngine.Data;
using AIEngine.Learning;
using AIEngine.Sandbox;
using Xunit;

namespace AIEngine.Tests;

public sealed class LearningTests : IDisposable
{
    sealed class GridTestPort : IPublishedHost, Core.ITeacher
    {
        int count;
        public Frame CapturePublished(Core.Binding live) => new(FrameSource.Published, new("request" + count++, live,
            new("state", 1, 1000, "clock", "{\"goalX\":3,\"x\":0}", true), [new("right", "move", "{}", ["move"], true), new("wait", "wait", "{}", [], true)], 9000));
        public bool StillLegal(Core.Request r, Core.Candidate c) => true;
        public bool TrySubmit(string id, Core.Candidate c) => true;
        public string Suggest(Core.Request r) => "right";
    }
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
        var b = new Core.Binding("sandbox", "i", "s", "ep1", "grid-v1", "m1", "p", hash, 1);
        var r = new Core.Request("d", b, new("s", 1, 1000, "c", "{\"goalX\":3,\"x\":0}", true),
            [new("wait", "wait", "{}", [], true), new("right", "right", "{}", [], true)], 5);
        Assert.Equal("right", (await advisor.DecideAsync(r, CancellationToken.None)).Id);
        Assert.Equal(Core.Reject.Stale, (await advisor.DecideAsync(r with { Scope = b with { Scenario = "other" } }, default)).Reason);
        Assert.Equal(Core.Reject.Uncovered, (await advisor.DecideAsync(r with { Candidates = [r.Candidates[0], r.Candidates[1] with { ParametersJson = "{\"distance\":1}" }] }, default)).Reason);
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
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateContradictionsInvalidateOnlyRelatedReports(bool conflict)
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        store.AddEvaluation("sandbox", "clone-v1/m1", "old", "ds", "candidate", 0, "insufficient", "{}");
        var old = File.ReadLines(Path.Combine(dir, "0.jsonl")).Single(x => x.Contains("Feedback"));
        string path = Path.Combine(dir, "late.jsonl");
        File.WriteAllText(path, (conflict ? old.Replace("120", "121") :
            old.Replace("b0ev7", "new-feedback").Replace("\"seq\":7", "\"seq\":11")) + "\n");
        var import = store.Import("sandbox", File.ReadAllText(Fixture("m1.json")), path);
        Assert.Equal(1, conflict ? import.Quarantined : import.Inserted);
        Assert.Equal("stale", System.Text.Json.JsonSerializer.SerializeToElement(store.Reports("sandbox"))[0].GetProperty("verdict").GetString());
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
    public void DerivedEpisodesStayWithOriginalAcrossSplits()
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        var original = File.ReadAllText(Path.Combine(dir, "0.jsonl"));
        string Child(string root, string parent)
        {
            var path = Path.Combine(dir, root + ".jsonl");
            var copy = original.Replace("a0ev", root + "aev").Replace("b0ev", root + "bev").Replace("\"s0\"", "\"" + root + "\"")
                .Replace("\"root\":\"map0\"", "\"root\":\"" + root + "\",\"ancestor\":\"" + parent + "\"");
            File.WriteAllText(path, copy);
            return path;
        }
        foreach (var path in new[] { Child("zz-child", "map0"), Child("zz-grandchild", "zz-child") })
            Assert.Equal(10, store.Import("sandbox", File.ReadAllText(Fixture("m1.json")), path).Inserted);
        store.Freeze("sandbox", "m1", "derived");
        var train = store.Partition("sandbox", "derived", "train");
        Assert.Equal(3, train.Rows.Count(r => r.Root == "map0"));
        Assert.Equal(2, train.Rows.Count(r => r.Ancestor == "map0"));
        Assert.DoesNotContain(store.Partition("sandbox", "derived", "test").Rows, r => r.Root == "map0");
        var bad = Child("circular", "circular");
        store.Import("sandbox", File.ReadAllText(Fixture("m1.json")), bad);
        Assert.Throws<InvalidDataException>(() => store.Freeze("sandbox", "m1", "cycle"));
    }
    [Fact]
    public void ForecastRejectsThirdStepAndSharedAncestor()
    {
        Example[] PathFor(string root) => Enumerable.Range(0, 4).Select(n => new Example(root, "d" + n, "mechanical",
            "{\"x\":" + n + "}", ["move", "stop"], "move", 20, "{\"x\":" + (n + 1) + "}", ["s" + n, "d" + n, "a" + n, "s" + (n + 1)])).ToArray();
        var train = new Dataset("d", "p", "m", [.. PathFor("a"), .. PathFor("b")]);
        var model = CountPolicy.Fit(train);
        var held = train with { Rows = PathFor("other") };
        var limits = new Dictionary<string, double> { { "x", 0 } };
        Assert.Equal(4, Assert.Single(model.ForecastPartition(held, 4, limits, 0)).Accepted.Length);
        held.Rows[2] = held.Rows[2] with { Next = "{\"x\":99}" };
        var report = model.ForecastSequence(held, 4, limits, 0);
        Assert.Equal(2, report.Accepted.Length);
        Assert.Equal(3, report.StoppedAt);
        Assert.Equal("error:x", report.Reason);
        var derived = CountPolicy.Fit(train with { Rows = train.Rows.Select(r => r with { Ancestor = "common" }).ToArray() });
        Assert.Null(derived.Predict("{\"x\":0}", ["move", "stop"]).Action);
        held.Rows[0] = held.Rows[0] with { Ancestor = "common" };
        Assert.Throws<InvalidDataException>(() => derived.ForecastSequence(held, 4, limits, 0));
        Assert.Throws<InvalidDataException>(() => derived.Evaluate(held));
        Assert.Throws<InvalidDataException>(() => derived.EvaluateTransitions(held));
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
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LeaseAndPublish(bool invalidate, bool fork)
    {
        using var a = new ExperienceStore(dir);
        Populate(a);
        using var b = new ExperienceStore(dir);
        Core.GatePlan plan = new(3, 12, .5, 0, 1, 17, 16);
        var config = System.Text.Json.JsonSerializer.Serialize(plan);
        var job = a.Enqueue("sandbox", "task", config);
        Assert.Equal(job, b.Enqueue("sandbox", "task", config));
        var train = a.Partition("sandbox", "ds", "train");
        var model = CountPolicy.Fit(train);
        var revision = BundleWriter.Seal(dir, model, model.Save(dir), train, a.ManifestSource("sandbox", "m1"),
            model.Evaluate(a.Partition("sandbox", "ds", "validation")), new(0, "mechanical", null));
        var pairs = Enumerable.Range(0, 3).Select(i => new Core.OutcomePair("external-" + i, "trial", 8, 6, true, true, true, false)).ToArray();
        var old = a.Claim("sandbox", job, "A", 1, 10)!;
        Assert.Null(b.Claim("sandbox", job, "B", 9, 20));
        var current = b.Claim("sandbox", job, "B", 10, 20)!;
        Assert.False(a.Step(old, 11, "Evaluating", "model"));
        const string scope = "clone-v1/m1";
        Assert.True(b.Step(current, 11, "Evaluating", revision));
        Assert.Throws<ArgumentException>(() => b.AddEvaluation("sandbox", scope, "r", "ds", revision, 0, "pass", "{}"));
        Assert.Throws<InvalidOperationException>(() => b.CompareOutcomes(current, 12, "other", revision, plan with { Seed = 18 }, pairs));
        Assert.Throws<InvalidDataException>(() => b.CompareOutcomes(current, 12, "leak", revision, plan, [pairs[0] with { Root = train.Rows[0].Root }]));
        Assert.Equal("pass", b.CompareOutcomes(current, 12, "r2", revision, plan, pairs).Verdict);
        var comparison = System.Text.Json.JsonSerializer.SerializeToElement(b.Reports("sandbox"))[0];
        Assert.Equal("r2", comparison.GetProperty("report").GetString());
        Assert.Equal(revision, comparison.GetProperty("candidate").GetString());
        Assert.True(comparison.GetProperty("metrics").GetProperty("Lower").GetDouble() > 0);
        Assert.DoesNotContain("Pairs", comparison.ToString());
        Assert.False(b.Publish(current, 16, "r2", scope, "ds", revision, 0));
        Assert.False(b.Publish(current, 13, "r2", scope, "ds", revision, 42));
        if (invalidate)
        {
            var rule = new Core.KnowledgeRule("r", "observation", "s.cs", [], new() { { "x", "cell" } }, [], "hypothesis", "falsifier", "stop");
            File.WriteAllText(Path.Combine(dir, "s.cs"), "// sample");
            File.WriteAllText(Path.Combine(dir, "index.json"), System.Text.Json.JsonSerializer.Serialize(
                new Core.KnowledgeIndex(1, "sandbox", "m1", [rule]), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
            var preview = a.InspectKnowledge("sandbox", "m1", dir, "index.json");
            Assert.Contains(revision, preview.AffectedModels);
            a.InspectKnowledge("sandbox", "m1", dir, "index.json", preview.Digest);
            a.ReviewKnowledge("sandbox", "m1", "r", 1, "test", "fixture");
            a.ReviewKnowledge("sandbox", "m1", "r", 2, "verify", "report");
            Assert.False(b.Publish(current, 13, "r2", scope, "ds", revision, 0));
            Assert.Equal("mechanical", a.ReadRelease("sandbox", scope).Bundle);
            return;
        }
        var binding = new Core.Binding("sandbox", "host", "s", "ep", "grid-v1", "m1", "fixed", "mechanical", 1);
        using var controls = new ControlStore(Path.Combine(dir, "host"));
        var port = new GridTestPort();
        using var host = new Coordinator(controls, port, binding, () => 1, TimeSpan.FromSeconds(1));
        var follower = new ReleaseFollower(host, dir, scope, () => new Runtime.BundleLoader());
        Assert.True(await follower.Refresh(default));
        Assert.Equal(Core.Level.Off, host.State.Level);
        Assert.True(b.Publish(current, 13, "r2", scope, "ds", revision, 0));
        Assert.True(await follower.Refresh(default));
        Assert.Equal(Core.Level.Shadow, host.State.Level);
        Assert.Equal(revision, host.State.DesiredPolicy);
        Assert.Equal(model.Save(dir), host.State.Binding.Policy);
        var action = Assert.IsType<Submission>(await host.TickAsync(port));
        Assert.True(controls.Record(action.Scope, action.ActionId, "ack", "Confirmed", "{}"));
        Assert.True(SpinWait.SpinUntil(() => host.LastDiagnostic?.Suggestion == "right", 2000));
        var secondFollower = new ReleaseFollower(host, dir, scope, () => new Runtime.BundleLoader());
        Assert.Equal(revision, a.ReadRelease("sandbox", scope).Bundle);
        if (fork)
        {
            var late = File.ReadLines(Path.Combine(dir, "0.jsonl")).Single(x => x.Contains("Feedback"))
                .Replace("b0ev7", "fork").Replace("\"seq\":7", "\"seq\":11");
            var path = Path.Combine(dir, "fork.jsonl");
            File.WriteAllText(path, late + "\n");
            Assert.Equal(1, a.Import("sandbox", File.ReadAllText(Fixture("m1.json")), path).Inserted);
            Assert.Equal("mechanical", b.ReadRelease("sandbox", scope).Bundle);
            Assert.False(b.Rollback("sandbox", scope, 2));
            Assert.True(await follower.Refresh(default));
            Assert.Equal(Core.Level.Off, host.State.Level);
            return;
        }
        Assert.False(a.Rollback("sandbox", scope, 0));
        var rollback = new Core.AdminRequest(Guid.NewGuid(), "rollback", "sandbox", Scope: scope, ExpectedRevision: 1, CommandId: Guid.NewGuid());
        Assert.Equal("Invalid", a.Command(rollback).Code);
        rollback = rollback with { CommandId = Guid.NewGuid(), Args = "offline acceptance" };
        Assert.Equal("OK", a.Command(rollback).Code);
        Assert.Equal("OK", b.Command(rollback with { Id = Guid.NewGuid() }).Code);
        Assert.Equal("Conflict", a.Command(rollback with { CommandId = Guid.NewGuid() }).Code);
        Assert.True(await follower.Refresh(default));
        Assert.Equal(Core.Level.Off, host.State.Level);
        Assert.Equal("mechanical", host.State.Binding.Policy);
        Assert.False(await secondFollower.Refresh(default));
        Assert.Equal(Core.Choice.Mechanical, (await host.TickAsync(port))!.Source);
        Assert.Equal(2, b.ReadRelease("sandbox", scope).Revision);
        Assert.Equal("mechanical", b.ReadRelease("sandbox", scope).Bundle);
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
    public void RevisedFeedbackLeavesFrozenPartitionsUnchanged()
    {
        using var db = new ExperienceStore(dir);
        Populate(db);
        var schema = db.ManifestSource("sandbox", "m1");
        var lines = File.ReadAllLines(Fixture("golden.jsonl"));
        var original = lines[6];
        lines[6] = original.Replace("confirmed", "unknown");
        void Add(params string[] input)
        {
            string path = Path.Combine(dir, Guid.NewGuid() + ".jsonl");
            File.WriteAllLines(path, input);
            db.Import("sandbox", schema, path);
        }
        Add(lines);
        Assert.Equal(5, db.Freeze("sandbox", "m1", "before").Rows.Length);
        string Fix(int n) => original.Replace("ev7", "revision" + n).Replace("\"seq\":7", "\"seq\":" + n)
            .Replace("\"costMs\"", "\"supersedes\":\"ev7\",\"costMs\"");
        Add(Fix(11), Fix(11));
        Assert.Equal(6, db.Freeze("sandbox", "m1", "after").Rows.Length);
        Add(Fix(12));
        Assert.Throws<InvalidDataException>(() => db.Freeze("sandbox", "m1", "fork"));
        int Size(string id) => new[] { "train", "validation", "test" }.Sum(p => db.Partition("sandbox", id, p).Rows.Length);
        Assert.Equal(5, Size("before"));
        Assert.Equal(6, Size("after"));
    }
    [Fact]
    public async Task FullSnapshotRestoresVerifiedBundleAndFencesJobs()
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        var train = store.Partition("sandbox", "ds", "train");
        var model = CountPolicy.Fit(train);
        var digest = model.Save(dir);
        var metrics = model.Evaluate(store.Partition("sandbox", "ds", "validation"));
        string Seal() => BundleWriter.Seal(dir, model, digest, train, store.ManifestSource("sandbox", "m1"), metrics, new(0, "mechanical", null));
        var rev = Seal();
        Assert.Equal(rev, Seal());
        store.AddEvaluation("sandbox", "clone-v1/m1", "r", "ds", rev, 0, "insufficient", "{}");
        var lease = store.Claim("sandbox", store.Enqueue("sandbox", "next", "{}"), "A", 1, 100)!;
        var archive = store.BackupSnapshot(Path.Combine(dir, "archive"));
        var restored = Path.Combine(dir, "clean");
        ExperienceStore.RestoreSnapshot(archive, restored);
        using var b = new ExperienceStore(restored);
        Assert.Equal(1, b.Replay("sandbox", "s0", "ep1").Transitions);
        Assert.False(b.Step(lease, 2, "Evaluating", "obsolete"));
        var schema = b.ManifestSource("sandbox", "m1");
        var knowledge = b.Knowledge("sandbox", "m1");
        using var control = new AIEngine.Host.ControlStore(restored);
        var launch = control.ProfileForLaunch("sandbox", "character", "one", 17);
        var policy = await Runtime.CountAdvisor.LoadForHostAsync(restored, rev, new(schema), knowledge);
        var next = control.ProfileForLaunch("sandbox", "character", "two", 18);
        Assert.NotEqual(launch.Id, next.Id);
        var again = b.Knowledge("sandbox", "m1");
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(knowledge), System.Text.Json.JsonSerializer.Serialize(again));
        Assert.Equal(policy.PolicyId, (await Runtime.CountAdvisor.LoadForHostAsync(restored, rev, new(schema), again)).PolicyId);
        Assert.Throws<InvalidDataException>(() => { _ = Runtime.CountAdvisor.LoadForHostAsync(restored, rev, new(schema.Replace("cell", "meters")), knowledge); });
        Assert.Throws<InvalidDataException>(() => { _ = Runtime.CountAdvisor.LoadForHostAsync(restored, rev, new(schema), knowledge with { Revision = 1 }); });
        await Runtime.CountAdvisor.LoadBundleAsync(restored, rev, "sandbox", "grid-v1", "m1");
        await Assert.ThrowsAsync<InvalidDataException>(() => Runtime.CountAdvisor.LoadBundleAsync(restored, rev, "sandbox", "wrong", "m1"));
        var testFile = Path.Combine(Core.Bundle.DirectoryFor(restored, "sandbox", rev), "golden-predictions.json");
        File.AppendAllText(testFile, " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => Runtime.CountAdvisor.LoadBundleAsync(restored, rev, "sandbox", "grid-v1", "m1"));
        File.AppendAllText(Path.Combine(Core.Bundle.DirectoryFor(archive, "sandbox", rev), "model"), "x");
        var bad = Path.Combine(dir, "bad");
        Assert.Throws<InvalidDataException>(() => ExperienceStore.RestoreSnapshot(archive, bad));
        Assert.False(Directory.Exists(bad));
    }
    [Fact]
    public void ExpiredEvaluationCannotSuppressRetraining()
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        var id = store.PendingTraining("sandbox", "m1")!.Id;
        var job = store.Enqueue("sandbox", "k", "{}");
        var lease = store.Claim("sandbox", job, "a", 0, 10)!;
        Assert.True(store.Step(lease, 1, "Evaluating", "m"));
        bool Reject(Lease owner, long now, long revision) => store.RejectCandidate(owner, now, "clone-v1/m1", "r", id, "m", "b", revision, "insufficient", "{}");
        Assert.False(Reject(lease, 10, 0));
        var current = store.Claim("sandbox", job, "b", 10, 20)!;
        Assert.True(store.Step(current, 11, "Evaluating", "m"));
        Assert.False(Reject(lease, 9, 0));
        Assert.False(Reject(current, 12, 1));
        Assert.NotNull(store.PendingTraining("sandbox", "m1"));
        Assert.True(Reject(current, 12, 0));
        Assert.Null(store.PendingTraining("sandbox", "m1"));
    }
    [Fact]
    public void ManagementCommandsPersistAcrossReconnectAndFenceOldGeneration()
    {
        using var store = new ExperienceStore(dir);
        Populate(store);
        var submit = new Core.AdminRequest(Guid.NewGuid(), "submit", "sandbox", Scope: "ds", CommandId: Guid.NewGuid());
        var receipt = store.Command(submit);
        var work = store.NextReady(0)!.Value;
        Assert.Equal(receipt.Payload, work.Id);
        using var other = new ExperienceStore(dir);
        Assert.Equal(receipt, other.Command(submit with { Id = Guid.NewGuid() }));
        Assert.Equal("Conflict", other.Command(submit with { Scope = "other" }).Code);
        Assert.Equal(receipt, other.Command(submit with { CommandId = Guid.NewGuid() }));
        var lease = store.Claim("sandbox", work.Id, "worker", 1, 100)!;
        var pause = submit with { Method = "pause", CommandId = Guid.NewGuid(), Scope = work.Id };
        Assert.Equal("Conflict", other.Command(pause).Code);
        var paused = other.Command(pause with { CommandId = Guid.NewGuid(), ExpectedRevision = lease.Generation });
        Assert.Equal("OK", paused.Code);
        Assert.False(store.Step(lease, 3, "Evaluating", "late"));
        Assert.Null(store.NextReady(3));
        var resume = pause with { Method = "resume", CommandId = Guid.NewGuid(), ExpectedRevision = paused.Revision };
        Assert.Equal("OK", other.Command(resume).Code);
        Assert.Equal(work.Id, store.NextReady(4)!.Value.Id);
        Assert.Single(store.Work("sandbox"), i => i.Kind == "job");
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
