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
    public void SameIdsAndSegmentGenerationAreIndependentAcrossProjects()
    {
        using var db = new ExperienceStore(dir);
        var a = Segment(lines);
        var b = Segment(lines.Select(x => x.Replace("sandbox", "other").Replace("\"costMs\":120", "\"costMs\":140")));
        Assert.Equal(10, db.Import("sandbox", manifest, a, "same").Inserted);
        Assert.Equal(10, db.Import("other", manifest.Replace("sandbox", "other"), b, "same").Inserted);
        Assert.Equal(120, Assert.Single(db.Replay("sandbox", "s", "ep1").Samples).CostMs);
        Assert.Equal(140, Assert.Single(db.Replay("other", "s", "ep1").Samples).CostMs);
        Assert.Equal(10, db.Import("sandbox", manifest, a, "second").Duplicate);
        Assert.Throws<InvalidDataException>(() => db.Import("sandbox", manifest.Replace("cell", "meter"), a, "third"));
        Assert.Throws<InvalidDataException>(() => db.Import("other", manifest, b));
    }
    [Fact]
    public void TraceDoesNotInventMissingEvidence()
    {
        using var db = new ExperienceStore(dir);
        db.Import("sandbox", manifest, Segment(lines.Take(5)));
        System.Text.Json.JsonElement Read() => System.Text.Json.JsonSerializer.SerializeToElement(db.Trace("sandbox", "s", "ep1", "i1", "d1"));
        var partial = Read();
        Assert.Equal("right", partial.GetProperty("submission").GetProperty("payload").S("action"));
        Assert.Equal(2, partial.GetProperty("missing").GetArrayLength());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, partial.GetProperty("sample").ValueKind);
        db.Import("sandbox", manifest, Segment(lines.Skip(5)));
        var full = Read();
        Assert.Equal(0, full.GetProperty("missing").GetArrayLength());
        Assert.Equal("s2", full.GetProperty("after").GetProperty("payload").S("snapshot"));
        Assert.Equal("wait", full.GetProperty("decision").GetProperty("payload").S("suggestion"));
        Assert.Throws<InvalidDataException>(() => db.Trace("sandbox", "s", "ep1", "i1", "no"));
        Assert.Throws<InvalidDataException>(() => db.Trace("sandbox", "s", "ep1", "other", "d1"));
    }

    [Fact]
    public void QuarantineCursorIgnoresNewerRows()
    {
        using var db = new ExperienceStore(dir);
        db.Import("sandbox", manifest, Segment(Enumerable.Range(0, 103).Select(i => "bad" + i)));
        var first = System.Text.Json.JsonSerializer.SerializeToElement(db.RecentIssues("sandbox"));
        Assert.Equal(100, first.GetProperty("rows").GetArrayLength());
        db.Import("sandbox", manifest, Segment(["another"]));
        var second = System.Text.Json.JsonSerializer.SerializeToElement(db.RecentIssues("sandbox", first.GetProperty("next").GetInt64()));
        Assert.Equal(3, second.GetProperty("rows").GetArrayLength());
        Assert.Equal(0, second.GetProperty("next").GetInt64());
    }
    [Fact]
    public void RegisteredImportsPinFileAndReturnDurableReceipt()
    {
        var file = Segment(lines);
        var registry = new SegmentRegistry();
        registry.Register("first", manifest, file);
        Assert.Empty(registry.List("other"));
        var info = Assert.Single(registry.List("sandbox"));
        var command = new AdminRequest(Guid.NewGuid(), "import-segment", "sandbox", Scope: info.Id, Digest: info.Digest, CommandId: Guid.NewGuid());
        AdminResult result;
        using (var db = new ExperienceStore(dir))
        {
            var invalid = command with { CommandId = Guid.NewGuid(), Scope = file };
            Assert.Equal("Conflict", db.ImportSegment(invalid, registry).Code);
            result = db.ImportSegment(command, registry);
            Assert.Equal("OK", result.Code);
            Assert.Equal(10, Wire.Parse(result.Payload).GetProperty("Inserted").GetInt32());
        }
        File.AppendAllText(file, "changed");
        using var next = new ExperienceStore(dir);
        Assert.Equal(result, next.ImportSegment(command with { Id = Guid.NewGuid() }, registry));
        Assert.Equal("Conflict", next.ImportSegment(command with { Scope = "other" }, registry).Code);
        Assert.Equal("Rejected", next.ImportSegment(command with { CommandId = Guid.NewGuid() }, registry).Code);
        Assert.Equal(1, next.Replay("sandbox", "s", "ep1").Transitions);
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
    public void TerminalRewardWaitsForCorrectionsAndCountsOnce()
    {
        using var s = new ExperienceStore(dir);
        string Copy(int line, int seq, int tick, Action<System.Text.Json.Nodes.JsonObject> edit)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(lines[line - 1])!.AsObject();
            node["seq"] = seq; node["eid"] = "copy" + seq; node["mono"] = tick;
            edit(node["payload"]!.AsObject());
            return node.ToJsonString();
        }
        string Reward(int seq) => Copy(8, seq, 315, p => { p["scope"] = "episode"; p["value"] = 240; p["refs"] = new System.Text.Json.Nodes.JsonArray("a1", "a2"); });
        var tail = new[]{
            Copy(4,8,170,p=>{p["snapshot"]="s2";p["decision"]="d2";}),
            Copy(5,9,180,p=>{p["actionId"]="a2";p["decision"]="d2";}),
            Copy(6,10,300,p=>{p["snapshot"]="s3";p["state"]!["x"]=2;}),
            Copy(7,11,310,p=>{p["decision"]="d2";p["actionId"]="a2";p["outcome"]="unknown";p["nextSnapshot"]=null;}),
            Reward(12),Reward(13),Copy(9,14,320,p=>{p["result"]="success";p["elapsedMs"]=300;})};
        Assert.Equal(14, s.Import("sandbox", manifest, Segment(lines.Take(7).Concat(tail))).Inserted);
        var pending = s.Replay("sandbox", "s", "ep1");
        Assert.Empty(pending.Rewards);
        Assert.Equal(0, pending.TerminalLabels);
        var fix = Copy(7, 15, 325, p => { p["decision"] = "d2"; p["actionId"] = "a2"; p["nextSnapshot"] = "s3"; p["supersedes"] = "copy11"; });
        s.Import("sandbox", manifest, Segment([fix, fix]));
        var replay = s.Replay("sandbox", "s", "ep1");
        Assert.Equal(2, replay.Transitions);
        Assert.Equal(1, replay.TerminalLabels);
        var reward = Assert.Single(replay.Rewards);
        Assert.Equal(240, reward.Value);
        Assert.Equal(new[] { "d1", "d2" }, reward.Decisions);
        Assert.Equal(0, replay.PendingRewards);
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
        var w = new EventWriter(dir, bytes: 1);
        await using (w)
        {
            foreach (var line in lines) Assert.False(w.TryAppend(line));
            Assert.False(w.Healthy);
        }
        Assert.Equal(10, w.Dropped);
        Assert.Equal(0, w.UnrecordedDrops);
        var gap = new AIEngine.Core.SchemaCatalog(manifest).Validate(Assert.Single(File.ReadAllLines(w.Segment)));
        Assert.Equal("Gap", gap.GetProperty("event").GetString());
        Assert.Equal(1, gap.GetProperty("payload").GetProperty("first").GetInt32());
        Assert.Equal(10, gap.GetProperty("payload").GetProperty("last").GetInt32());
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
