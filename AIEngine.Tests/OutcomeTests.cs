using AIEngine.Data;
using AIEngine.Learning;
using Xunit;
namespace AIEngine.Tests;

public sealed class OutcomeTests : IDisposable
{
    readonly string dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(dir, true);
    static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
    Dataset Prepare(ExperienceStore store, int window = 120, string? edit = null)
    {
        string schema = Read("m1.json").Replace("\"features\": {",
            "\"risk\":{\"feature\":\"danger\",\"definition\":\"latched\",\"windowMs\":" + window + "},\"features\":{\"danger\":{\"type\":\"bool\",\"unit\":\"flag\"},");
        if (edit == "authorized") schema = schema.Replace("\"schema\": 1", "\"authorizedHumanSessions\":[\"s0\"],\"schema\": 1");
        for (int n = 0; n < 5; n++)
        {
            var file = Path.Combine(dir, n + ".jsonl");
            var raw = Read("golden.jsonl").Replace("\"eid\":\"ev", "\"eid\":\"n" + n + "ev")
                .Replace("map001", "map" + n).Replace("\"s\"", "\"s" + n + "\"")
                .Replace("\"x\":0", "\"danger\":false,\"x\":0")
                .Replace("\"x\":1", "\"danger\":" + (n == 0 || n == 4 ? "true" : "false") + ",\"x\":1")
                .Replace("truncated", edit == "truncated" ? "truncated" : n == 1 ? "failure" : "success");
            if (edit == "human" || edit == "authorized") raw = raw.Replace("\"mechanical\"", "\"human\"");
            if (edit == "unknown") raw = raw.Replace("\"probability\":1", "\"probability\":null");
            File.WriteAllText(file, raw);
            Assert.Equal(10, store.Import("sandbox", schema, file).Inserted);
        }
        return store.Freeze("sandbox", "m1", "ds");
    }

    [Fact]
    public void FrozenOutcomesReloadAndUseOnlyTrainingRoots()
    {
        using var db = new ExperienceStore(dir);
        var data = Prepare(db);
        Assert.Equal(2, data.Rows.Count(x => x.Risk?.Occurred == true));
        Assert.Equal(3, data.Rows.Count(x => x.Risk?.Occurred == false));
        var train = db.Partition("sandbox", "ds", "train");
        var model = CountPolicy.Fit(train);
        var hash = model.Save(dir);
        var reload = CountPolicy.Load(dir, "sandbox", "ds", hash);
        Assert.Equal(3, Assert.Single(reload.Returns!).Value.Duration.Count);
        var scores = reload.EvaluateOutcomes(db.Partition("sandbox", "ds", "test"));
        Assert.Equal(1, scores.Risk.Answered);
        Assert.Equal(.36, scores.Risk.Brier!.Value, 8);
        Assert.Equal(.16, scores.Return.Brier!.Value, 8);
        Assert.Equal(0, scores.Return.DurationMae);
        Assert.Throws<InvalidDataException>(() => reload.EvaluateOutcomes(train));
    }

    [Theory]
    [InlineData(121, 2)]
    [InlineData(119, 3)]
    public void NoNegativeWithShortWindowAndNoBackdatingLatePositive(int horizon, int expected)
    {
        using var db = new ExperienceStore(dir);
        var labeled = Prepare(db, horizon).Rows.Where(x => x.Risk != null).ToArray();
        Assert.Equal(expected, labeled.Length);
        Assert.All(labeled, x => Assert.Equal(horizon == 121, x.Risk!.Occurred));
    }
    [Theory]
    [InlineData("truncated")]
    [InlineData("unknown")]
    public void IncompleteOrUnassignedTaskHasNoReturn(string reason)
    {
        using var db = new ExperienceStore(dir);
        var data = Prepare(db, edit: reason);
        Assert.All(data.Rows, x => Assert.Null(x.Outcome));
        if (reason == "truncated") Assert.All(data.Rows, x => Assert.Null(x.Risk));
    }
    [Fact]
    public void HumanSessionAuthorizationIsExplicit()
    {
        using var db = new ExperienceStore(dir);
        var rows = Prepare(db, edit: "authorized").Rows;
        Assert.Single(rows, r => r.Source == "human");
        Assert.Equal(4, rows.Count(r => r.Source == "unreviewed"));
        Assert.Single(rows, r => r.Outcome != null);
    }
}
