using AIEngine.Data;
using AIEngine.Core;
using System.Text.Json;
using Xunit;
namespace AIEngine.Tests;

public sealed class BlindReviewTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);
    void Populate(ExperienceStore db, bool approved)
    {
        string Read(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file));
        var manifest = Read("m1.json").Replace("\"features\": {",
            """
            "review":{"sessions":["s6","s8","s9"],"fields":["x"],"actions":{"right":"move"}},
            "authorizedHumanSessions":["s6","s8"],"features":{
            """);
        if (!approved) manifest = manifest.Replace("[\"s6\",\"s8\"]", "[\"s6\"]");
        for (int i = 0; i < 10; i++)
        {
            string source = i is 6 or 8 ? "human" : i == 9 ? "ai" : "mechanical";
            var log = Read("golden.jsonl").Replace("map001", "map" + i).Replace("\"s\"", "\"s" + i + "\"")
                .Replace("\"eid\":\"ev", "\"eid\":\"case" + i + "ev")
                .Replace("truncated", "success").Replace("\"mechanical\"", "\"" + source + "\"").Replace("\"shadow\"", "\"trial\"");
            var file = Path.Combine(root, i + ".jsonl");
            File.WriteAllText(file, log);
            Assert.Equal(10, db.Import("sandbox", manifest, file).Inserted);
        }
        db.Freeze("sandbox", "m1", "review");
    }
    [Fact]
    public void TrainingAndUnapprovedHumanSessionsCannotServeAsEvidence()
    {
        using var db = new ExperienceStore(root);
        Populate(db, false);
        var path = Path.Combine(root, "review");
        var status = JsonSerializer.SerializeToElement(db.CreateReview("sandbox", "review", path));
        Assert.Equal("unverified", status.S("status"));
        Assert.False(Directory.Exists(path));
    }
    [Fact]
    public void BlindPacketsOmitSourcesAndAbstentionsNeverCountAsPositiveVotes()
    {
        using var db = new ExperienceStore(root);
        Populate(db, true);
        var deck = Path.Combine(root, "review");
        db.CreateReview("sandbox", "review", deck);
        var file = Path.Combine(deck, "reviewer", "cases.json");
        var json = File.ReadAllText(file);
        foreach (var forbidden in new[] { "human", "\"ai\"", "mechanical", "s8", "s9", "goalX", "right", "case8ev" })
            Assert.DoesNotContain(forbidden, json);
        var cases = Wire.Parse(json).GetProperty("cases").EnumerateArray().Select(x => x.S("id")).ToArray();
        Assert.Equal(2, cases.Length);
        var ratings = Path.Combine(root, "scores.json");
        ReviewSummary Score(params Rating[] rows)
        {
            File.WriteAllText(ratings, JsonSerializer.Serialize(rows, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            return db.ScoreReview("sandbox", "review", deck, ratings);
        }
        var one = new Rating(cases[0], "alpha", false, 5, 4, 5, 4);
        var two = new Rating(cases[0], "beta", false, 3, 4, 3, 4);
        var skip = new Rating(cases[1], "beta", true, null, null, null, null);
        var partial = Score(one, two, skip);
        Assert.Equal("unverified", partial.Status);
        Assert.Equal(1, partial.Abstentions);
        Assert.Equal(1, partial.Missing);
        Assert.Equal(1, partial.MeanAbsoluteDisagreement);
        var complete = Score(one, two, one with { Case = cases[1] }, two with { Case = cases[1] });
        Assert.Equal("reviewed", complete.Status);
        Assert.Single(Directory.GetDirectories(deck));
        Assert.Empty(Directory.GetFiles(deck));
        var daily = JsonSerializer.SerializeToElement(db.Day("sandbox", new DateOnly(2027, 1, 1)));
        Assert.Equal(2, daily.GetProperty("relatedBlindReviews").GetArrayLength());
        Assert.Equal("unverified", daily.S("humanEvaluation"));
        Assert.Equal(new double[] { 4, 4, 4, 4 }, complete.Scores["human"]);
        Assert.Throws<InvalidDataException>(() => Score(one, one with { Reviewer = " Alpha " }));
        Assert.Throws<InvalidDataException>(() => Score(skip with { Consistency = 3 }));
        File.AppendAllText(file, " ");
        Assert.Throws<InvalidDataException>(() => Score(one));
    }
}
