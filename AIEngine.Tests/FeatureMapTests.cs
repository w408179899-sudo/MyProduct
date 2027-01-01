using AIEngine.Core;
using AIEngine.Data;
using AIEngine.Learning;
using Xunit;
namespace AIEngine.Tests;

public sealed class FeatureMapTests
{
    static readonly FeatureSpec Spec = new("route", Wire.Parse("""
        {"class":{"type":"string","unit":"name"},"known":{"type":"bool","unit":"flag"},
         "d":{"type":"number","unit":"m","cuts":[2,5],"knownBy":"known"}}
        """), []);
    const string Near = """{"d":2,"class":"A","known":true}""";
    const string Other = """{"d":4.9,"class":"B","known":true}""";
    const string Missing = """{"class":"A","known":false}""";
    [Fact]
    public void FrozenCategoriesMasksAndCutsStayDistinct()
    {
        var map = FeatureMap.Fit(Spec, [Near, Missing]);
        var actions = new[] { "go", "wait" };
        string? Key(string state) => map.Key(state, actions);
        Assert.Equal(new[] { "class", "d", "known" }, map.Columns.Select(x => x.Name));
        Assert.Equal(new[] { "A" }, map.Columns[0].Categories);
        Assert.Equal(new double[] { 2, 2, 2 }, map.Columns[1].Quartiles);
        Assert.Equal(Key(Near), map.Key(Other.Replace("B", "A"), actions.Reverse()));
        Assert.NotEqual(Key(Near), Key(Near.Replace("2", "1.99")));
        Assert.NotEqual(Key(Near), Key(Near.Replace("2", "5")));
        Assert.NotEqual(Key(Near), Key(Other));
        Assert.Equal(Key(Other), Key(Other.Replace("B", "C")));
        Assert.NotEqual(Key(Missing), Key(Near.Replace("2", "0")));
        Assert.Null(Key(Missing.Replace("false", "true")));
        Assert.Null(Key(Near.Replace("true", "false")));
        Assert.Null(Key(Near.Replace("known", "unknown")));
        Assert.Null(FeatureMap.Fit(Spec with { RequiredForTraining = ["d"] }, [Near]).Key(Missing, actions));
    }
    [Fact]
    public void ModelUsesBinnedTrainOnlyFeaturesDuringInference()
    {
        Example Row(string root) => new(root, root, "mechanical", Near, ["go", "wait"], "go", 10, Other, []);
        var model = CountPolicy.Fit(new Dataset("ds", "p", "manifest", [Row("a"), Row("b")], Spec));
        Assert.Equal("go", model.Predict(Other.Replace("B", "A"), ["wait", "go"]).Action);
        Assert.Null(model.Predict(Other, ["go", "wait"]).Action);
        Assert.Null(model.Predict(Near, ["go", "other"]).Action);
        Assert.Equal(new[] { "A" }, model.Encoder!.Columns[0].Categories);
    }
}
