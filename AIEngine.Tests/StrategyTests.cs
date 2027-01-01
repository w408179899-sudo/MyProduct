using System.Collections.Immutable;
using System.Text.Json;
using AIEngine.Core;
using Xunit;
namespace AIEngine.Tests;

public sealed class StrategyTests
{
    static Strategy Make(string id, double cost = 2) => new(id, "move", "normal", "one", "done", "abort", 2, ["walk"], ["scene"],
        [new("one","A","step",ImmutableDictionary<string,string>.Empty.Add("B","two")),
         new("two","B","step",ImmutableDictionary<string,string>.Empty.Add("C","done"))],
        ImmutableSortedDictionary<string, double>.Empty.Add("cost", cost).Add("risk", 1));
    static HashSet<string> available = ["walk"], legal = ["step"];
    [Fact]
    public void FrontierKeepsFallbackDistinctCoverageAndTradeoffs()
    {
        var plan = Make("fast");
        var pack = new StrategyPack(1, "p", "m", [plan,Make("slow",4),Make("emergency",6) with{Fallback=true},
            Make("rare",5) with{Coverage=["elsewhere"]},Make("careful",3) with{Costs=plan.Costs.SetItem("cost",3).SetItem("risk",0)}]);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(pack.Frontier());
        var saved = StrategyPack.Load(bytes, Bundle.Digest(bytes), "p", "m");
        Assert.Equal(new[] { "fast", "emergency", "rare", "careful" }, saved.Strategies.Select(x => x.Id));
        Assert.Throws<InvalidDataException>(() => StrategyPack.Load(bytes, Bundle.Digest(bytes), "other", "m"));
        Assert.Throws<InvalidDataException>(() => StrategyPack.Load(bytes, "corrupt", "p", "m"));
        Assert.Throws<InvalidDataException>(() => new StrategyCursor(plan with { Graph = [plan.Graph[0]] }, "x"));
    }
    [Theory]
    [InlineData("changed")]
    [InlineData("duplicate")]
    [InlineData("unresolved")]
    [InlineData("unknown")]
    [InlineData("stale")]
    [InlineData("limit")]
    [InlineData("missing")]
    [InlineData("stop")]
    public void PlanCannotAdvanceWithoutCurrentEvidence(string fault)
    {
        var cursor = new StrategyCursor(Make("id") with { MaxSteps = fault == "limit" ? 1 : 2 }, "target");
        Assert.Equal("step", cursor.Next("d1", "target", "A", available, legal));
        if (fault != "unresolved") cursor.Resolve(fault == "stale" ? "obsolete" : "d1", "target", "B", fault == "unknown" ? Result.Unknown : Result.Confirmed);
        Assert.Null(cursor.Next(fault == "duplicate" ? "d1" : "d2", fault == "changed" ? "other" : "target", "B",
            fault == "missing" ? new HashSet<string>() : available, legal, fault == "stop"));
        Assert.True(cursor.Aborted);
        Assert.False(cursor.Finished);
    }
}
