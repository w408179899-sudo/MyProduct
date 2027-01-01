using AIEngine.Core;
using AIEngine.Data;
using System.Text.Json;
using Xunit;
namespace AIEngine.Tests;

public sealed class DayTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);
    static string Read(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file));
    [Fact]
    public void LocalDayEndsAcrossMidnightAndExportPreservesWatermark()
    {
        using var db = new ExperienceStore(root);
        var file = Path.Combine(root, "sample.jsonl");
        File.WriteAllText(file, Read("golden.jsonl").Replace("2027-01-01T00:00:00.0", "2026-12-31T23:59:59.9"));
        db.Import("sandbox", Read("m1.json"), file);
        var day = new DateOnly(2027, 1, 1);
        var utc = JsonSerializer.SerializeToElement(db.Day("sandbox", day));
        Assert.Equal(1, utc.GetProperty("validTransitions").GetInt32());
        Assert.Equal(120, utc.GetProperty("costMs").GetInt32());
        Assert.False(utc.GetProperty("counts").TryGetProperty("Decision", out _));
        var local = JsonSerializer.SerializeToElement(db.Day("sandbox", day, "China Standard Time"));
        Assert.Equal(1, local.GetProperty("counts").GetProperty("Decision").GetInt32());
        Assert.Equal(10, local.GetProperty("watermark").GetInt32());
        var dir = Path.Combine(root, "export");
        ReportExport.Write(dir, local.GetRawText());
        Assert.Throws<IOException>(() => ReportExport.Write(dir, utc.GetRawText()));
        var saved = File.ReadAllText(Path.Combine(dir, "summary.json"));
        Assert.DoesNotContain("ep1", saved);
        Assert.Equal(local.S("summary"), File.ReadAllText(Path.Combine(dir, "summary.txt")));
        Assert.Equal("China Standard Time", Wire.Parse(saved).S("zone"));
    }

    [Fact]
    public void NoEvidenceLeavesOutcomesAndCostUnknown()
    {
        using var db = new ExperienceStore(root);
        var data = JsonSerializer.SerializeToElement(db.Day("sandbox", new DateOnly(2027, 1, 1)));
        foreach (var key in new[] { "costMs", "validTransitions", "gain", "regression" })
            Assert.Equal(JsonValueKind.Null, data.GetProperty(key).ValueKind);
    }
}
