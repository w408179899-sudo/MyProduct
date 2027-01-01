using System.Text.Json;
using AIEngine.Core;
using AIEngine.Data;
using Xunit;

namespace AIEngine.Tests;

public sealed class SchedulingTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("budget-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public async Task MissingFieldRecoveryKeepsOneJobAndFencesPreviousOwner()
    {
        string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
        var schema = Read("m1.json").Replace("\"features\": {",
            """ "trainingRequires":["extra"],"features":{"extra":{"type":"int","unit":"cell","knownBy":"known"},"known":{"type":"bool","unit":"flag"},""");
        Assert.Throws<InvalidDataException>(() => new SchemaCatalog(schema.Replace("[\"extra\"]", "[\"typo\"]")));
        void Append(ExperienceStore db, int first, bool known)
        {
            for (int n = first; n < first + 3; n++)
            {
                var data = Read("golden.jsonl").Replace("2027-01-01", $"2027-01-{25 - n:00}").Replace("map001", "map" + n).Replace("\"s\"", "\"s" + n + "\"")
                    .Replace("\"eid\":\"ev", "\"eid\":\"copy" + n + "ev")
                    .Replace("\"state\":{", known ? "\"state\":{\"extra\":0,\"known\":true," : "\"state\":{\"known\":false,");
                string path = Path.Combine(root, n + ".jsonl");
                File.WriteAllText(path, data);
                Assert.Equal(10, db.Import("sandbox", schema, path).Inserted);
            }
        }
        string job;
        using (var db = new ExperienceStore(root))
        {
            var empty = db.Discover(schema)!;
            Assert.Equal("WaitingForData", empty.Status);
            job = empty.JobId;
            Append(db, 1, false);
            var blocked = db.Discover(schema)!;
            Assert.Equal("WaitingForCapability", blocked.Status);
            Assert.Equal("extra", Assert.Single(blocked.Missing));
            Assert.Equal(job, blocked.JobId);
            Assert.Null(db.NextReady(1));
            Assert.Null(db.Claim("sandbox", job, "A", 1, 10));
            Append(db, 4, true);
        }
        using var a = new ExperienceStore(root);
        using var b = new ExperienceStore(root);
        var results = await Task.WhenAll(Task.Run(() => a.Discover(schema)), Task.Run(() => b.Discover(schema)));
        Assert.All(results, item => Assert.Equal(job, item!.JobId));
        Assert.Equal(results[0]!.Dataset, results[1]!.Dataset);
        var old = a.Claim("sandbox", job, "A", 1, 10)!;
        var live = b.Claim("sandbox", job, "B", 10, 20)!;
        Assert.False(a.Step(old, 11, "Evaluating", "stale"));
        Assert.True(b.Step(live, 11, "Evaluating", "now"));
        Assert.Single(a.Work("sandbox"), w => w.Kind == "job");
        Assert.Equal("map6", Assert.Single(a.Partition("sandbox", results[0]!.Dataset!, "train").Rows).Root);
        Append(a, 7, true);
        var obsolete = a.Discover(schema)!;
        Append(b, 10, true);
        var newest = b.Discover(schema)!;
        Assert.Equal("Archived", a.Work("sandbox").Single(w => w.Name == obsolete.JobId).Status);
        Assert.Equal("Evaluating", a.Work("sandbox").Single(w => w.Name == job).Status);
        Assert.Equal(newest.JobId, Assert.Single(a.Work("sandbox"), w => w.Status == "Ready").Name);
        Assert.Null(b.Claim("sandbox", obsolete.JobId, "C", 12, 30));
    }

    [Fact]
    public void PressureAndClockJumpNeedSpacedHealthyReadings()
    {
        var governor = new TrainingGovernor(new(10, 5, 40));
        ResourceReading ok = new(100, 10000000, 1, 0, 0);
        Assert.True(governor.Sample(ok).Allowed);
        Assert.Equal("memory", governor.Sample(ok with { WorkingBytes = 11000000 }).Reason);
        Assert.Equal("disk", governor.Sample(ok with { AvailableBytes = 0 }).Reason);
        Assert.Equal("cpu", governor.Sample(ok with { CpuPercent = 90 }).Reason);
        Assert.False(governor.Sample(ok).Allowed);
        Assert.False(governor.Sample(ok with { ElapsedMs = 500, UtcMs = 500 }).Allowed);
        Assert.True(governor.Sample(ok with { ElapsedMs = 1000, UtcMs = 1000 }).Allowed);
        Assert.Equal("clock-jump", governor.Sample(ok with { ElapsedMs = 1500, UtcMs = 99999 }).Reason);
        Assert.Throws<ArgumentOutOfRangeException>(() => new TrainingGovernor(new(0, 5, 40)));
    }
    [Fact]
    public void ConcurrentClaimsAndStaleHeartbeatAreFenced()
    {
        using var a = new ExperienceStore(root);
        using var b = new ExperienceStore(root);
        var one = a.Enqueue("p", "a", "{}");
        var two = b.Enqueue("p", "b", "{}");
        var owner = a.Claim("p", one, "worker", 1, 10, 1)!;
        Assert.Null(b.Claim("p", two, "another", 2, 10, 1));
        Assert.True(a.Renew(owner, 5, 20));
        Assert.Null(b.Claim("p", one, "takeover", 10, 100, 1));
        Assert.False(a.Renew(owner, 20, 100));
        var successor = b.Claim("p", one, "takeover", 20, 100, 1)!;
        Assert.False(a.Renew(owner, 8, 100));
        Assert.Null(a.Backoff(owner, 8, "io", "digest", 17));
        Assert.True(b.Step(successor, 21, "Rejected", "test"));
        Assert.NotNull(a.Claim("p", two, "second", 22, 100, 1));
    }
    [Fact]
    public void IoBackoffSurvivesRestartAndEventuallyPauses()
    {
        var config = JsonSerializer.Serialize(new JobConfig("p", "d"));
        string job;
        using (var db = new ExperienceStore(root)) job = db.Enqueue("p", config, config);
        long now = 0;
        foreach (int delay in new[] { 1000, 2000, 4000, 0 })
        {
            using var db = new ExperienceStore(root);
            Assert.Equal(job, db.NextReady(now)!.Value.Id);
            var lease = db.Claim("p", job, "worker", now, now + 20000)!;
            Assert.Equal(delay > 0 ? "Retry" : "Paused", db.Backoff(lease, now, "io", "input", 17));
            Assert.Null(db.NextReady(now + delay - 1));
            Assert.Null(db.Claim("p", job, "early", now + delay - 1, now + 20000));
            now += delay;
        }
        using var next = new ExperienceStore(root);
        Assert.Null(next.NextReady(now + 999999));
        var item = Assert.Single(next.Work("p"));
        Assert.Equal("Paused", item.Status);
        Assert.Contains("from-start", item.Detail);
        Assert.Contains("input", item.Detail);
        Assert.Equal("OK", next.Command(new(Guid.NewGuid(), "resume", "p", Scope: job, ExpectedRevision: item.Revision, CommandId: Guid.NewGuid())).Code);
        Assert.Equal(job, next.NextReady(now)!.Value.Id);
    }
}
