using AIEngine.Core;
using AIEngine.Data;
using AIEngine.Sandbox;
using Xunit;

namespace AIEngine.Tests;

public sealed class ReplayTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory("engine-").FullName;
    static string Fixture(string f) => Path.Combine(AppContext.BaseDirectory, "Fixtures", f);
    readonly string manifest = File.ReadAllText(Fixture("m1.json"));
    readonly string[] lines = File.ReadAllLines(Fixture("golden.jsonl"));
    public void Dispose() => Directory.Delete(dir, true);
    string Segment(IEnumerable<string> content)
    {
        var path = Path.Combine(dir, Guid.NewGuid() + ".jsonl");
        File.WriteAllLines(path, content);
        return path;
    }
    [Fact]
    public void GoldenTwice()
    {
        using var s = new ExperienceStore(dir);
        var f = Fixture("golden.jsonl");
        Assert.Equal(10, s.Import("sandbox", manifest, f).Inserted);
        Assert.Equal(0, s.Import("sandbox", manifest, f).Read);
        Assert.Equal(10, s.Import("sandbox", manifest, f, "second").Duplicate);
        var r = s.Replay("sandbox", "s", "ep1");
        Assert.Equal((1, 1, 0, 1, 1, 0, 120L), (r.Decisions, r.Disagreements, r.AiSelected, r.Confirmed, r.Transitions, r.TerminalLabels, r.ElapsedMs));
        Assert.Equal("right", Assert.Single(r.Samples).Action);
        Assert.Throws<InvalidDataException>(() => s.Replay("other", "s", "ep1"));
    }
    [Fact]
    public void LateSnapshotRestoresOnlyOneSample()
    {
        using var s = new ExperienceStore(dir);
        s.Import("sandbox", manifest, Segment(lines.Where((_, i) => i != 5).Reverse()));
        Assert.Equal(0, s.Replay("sandbox", "s", "ep1").Transitions);
        s.Import("sandbox", manifest, Segment([lines[5]]));
        Assert.Equal(1, s.Replay("sandbox", "s", "ep1").Transitions);
    }
    [Fact]
    public void CorrectionsAreAppendOnlyAndForksRejected()
    {
        using var s = new ExperienceStore(dir);
        var original = lines[6];
        lines[6] = original.Replace("confirmed", "unknown");
        s.Import("sandbox", manifest, Segment(lines));
        Assert.Equal(0, s.Replay("sandbox", "s", "ep1").Transitions);
        string Fix(int n) => original.Replace("ev7", "fix" + n).Replace("\"seq\":7", "\"seq\":" + n)
            .Replace("\"costMs\"", "\"supersedes\":\"ev7\",\"costMs\"");
        s.Import("sandbox", manifest, Segment([Fix(11), Fix(11)]));
        Assert.Equal(1, s.Replay("sandbox", "s", "ep1").Transitions);
        s.Import("sandbox", manifest, Segment([Fix(12)]));
        Assert.Throws<InvalidDataException>(() => s.Replay("sandbox", "s", "ep1"));
    }
    [Fact]
    public void PartialAndTruncated()
    {
        var file = Path.Combine(dir, "x.open");
        File.WriteAllText(file, lines[0] + "\n" + lines[1][..15]);
        using var s = new ExperienceStore(dir);
        Assert.Equal(1, s.Import("sandbox", manifest, file).Read);
        File.AppendAllText(file, lines[1][15..] + "\n");
        Assert.Equal(1, s.Import("sandbox", manifest, file).Inserted);
        File.WriteAllText(file, "");
        Assert.Throws<InvalidDataException>(() => s.Import("sandbox", manifest, file));
    }
    [Fact]
    public void BadAndConflictingEvents()
    {
        using var s = new ExperienceStore(dir);
        var path = Segment([lines[0],lines[0].Replace("ev1","evX"),lines[0].Replace("c1","other"),
            "{",lines[3].Replace("\"probability\":1","\"probability\":0"),lines[0].Replace("\"v\":1","\"v\":1,\"v\":1")]);
        var stat = s.Import("sandbox", manifest, path);
        Assert.Equal(5, stat.Quarantined);
        Assert.Equal(1, stat.Inserted);
        Assert.Throws<InvalidDataException>(() => s.Replay("sandbox", "s", "ep1"));
    }
    [Fact]
    public async Task QueueRefusesExcess()
    {
        await using var w = new EventWriter(dir, bytes: 1);
        Assert.False(w.TryAppend(lines[0]));
        Assert.False(w.Healthy);
    }
    [Fact]
    public async Task ShadowCannotChangeRoute()
    {
        foreach (var mode in GridHost.Modes)
        {
            var d = await GridHost.Run(dir, mode);
            Assert.Equal("RLURRRRD", d.Route);
            Assert.Equal(0, d.Replay.AiSelected);
            Assert.Equal(8, d.Replay.Transitions);
            Assert.Equal(1, d.Replay.TerminalLabels);
            Assert.Equal(mode == "timeout" ? 8 : 0, d.Timeouts);
            Assert.Equal(mode == "fault" ? 8 : 0, d.Failures);
            Assert.Equal(mode == "shadow" ? 8 : 0, d.Replay.Disagreements);
        }
    }
}
