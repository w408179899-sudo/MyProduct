using AIEngine.Core;
using AIEngine.Adapters.Wow;
using System.Reflection;
using Xunit;
namespace AIEngine.Tests;

public sealed class CombatAdapterTests
{
    static string Fixture(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file + ".json"));
    static SchemaCatalog Catalog() => new(Fixture("wow-shadow-v1"));
    [Fact]
    public async Task RejectsMismatchedUnitsMasksAndActions()
    {
        var wow = Catalog();
        var grid = new SchemaCatalog(Fixture("m1"));
        grid.ValidateState(Wire.Parse("""{"x":0,"goalX":1}"""), true);
        foreach (var c in new[] { grid, new SchemaCatalog(Fixture("wow-shadow-v1").Replace("\"hp\"", "\"percent\"")) })
            await Assert.ThrowsAsync<InvalidDataException>(() => CombatShadow.CompareAsync(c, [Tape()], null, TimeSpan.FromSeconds(1)));
        const string json = """{"classId":4,"health":80,"maximumHealth":90,"energyKnown":false,"pointsKnown":false}""";
        wow.ValidateState(Wire.Parse(json), true);
        Assert.Throws<InvalidDataException>(() => wow.ValidateState(Wire.Parse(json.Replace("false", "true")), true));
        Assert.Throws<InvalidDataException>(() => wow.ValidateState(Wire.Parse(json.Replace("}", ",\"energy\":0}")), true));
        var result = await CombatShadow.CompareAsync(wow, [Tape() with { Candidates = [101, 999] }], null, TimeSpan.FromSeconds(1));
        Assert.Equal(1, result.Exclusions["unknown-skill"]);
    }
    static CombatRow Tape() => new(new("provider-published", "i", "s", "snap", 1, 1000, "clock", 4, null, 0, 99, 100),
        "ep", "request", "mechanical-only", 101, [101, 102], 100, new("i", "s", "snap", "request", "clock", 5, 101, "receipt"));
    sealed class Probe : IAdvisor
    {
        public Request? Request;
        public ValueTask<Advice> DecideAsync(Request r, CancellationToken stop)
        {
            Request = r;
            return ValueTask.FromResult(new Advice(r.Id, r.Scope, r.State.Id, "102", Reject.None, null, null));
        }
    }
    [Fact]
    public async Task SameInputRemainsDiagnosticAndMissingEnergyDoesNotBecomeZero()
    {
        var probe = new Probe();
        var result = await CombatShadow.CompareAsync(Catalog(), [Tape()], probe, TimeSpan.FromSeconds(1));
        Assert.True(result.SameRecordedSequence);
        Assert.Equal(1, result.Shadow.Disagreements);
        Assert.Equal(0, result.Shadow.DifferentFromMechanical);
        Assert.Equal(0, result.Disabled.Answered);
        var state = Wire.Parse(probe.Request!.State.DataJson);
        Assert.False(state.GetProperty("energyKnown").GetBoolean());
        Assert.True(state.GetProperty("pointsKnown").GetBoolean());
        Assert.False(state.TryGetProperty("mechanical", out _));
        Assert.False(state.TryGetProperty("receipt", out _));
    }
    [Fact]
    public async Task RejectsRawMixedAmbiguousAndCrossSessionInputs()
    {
        var t = Tape();
        var probe = new Probe();
        foreach (var row in new[]{t with{Observation=t.Observation with{Origin="raw"}},t with{BaselineSource="adaptive"},
            t with{Receipt=t.Receipt with{Session="another"}},t with{Receipt=t.Receipt with{Clock="other"}},
            t with{Receipt=t.Receipt with{Tick=100}},t with{Candidates=[101,101]}})
        {
            var result = await CombatShadow.CompareAsync(Catalog(), [row], probe, TimeSpan.FromSeconds(1));
            Assert.Equal(1, result.RejectedInputs);
            Assert.False(result.SameRecordedSequence);
        }
        Assert.Equal(2, (await CombatShadow.CompareAsync(Catalog(), [t, t], probe, TimeSpan.FromSeconds(1))).RejectedInputs);
        Assert.Null(probe.Request);
    }
    [Fact]
    public void IsolatedAssemblyHasNoHostTrainerOrNativeInputBridge()
    {
        var assembly = typeof(CombatShadow).Assembly;
        Assert.DoesNotContain(typeof(Request).Assembly.GetReferencedAssemblies(), a => a.Name!.StartsWith("AIEngine."));
        Assert.All(assembly.GetReferencedAssemblies(), a => Assert.Contains(a.Name, new[]{
            "System.Runtime","System.Collections","System.Collections.Immutable","System.Linq",
            "System.Text.Json","AIEngine.Core","System.Threading","System.Threading.Tasks"}));
        Assert.DoesNotContain(assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static)), m => m.Attributes.HasFlag(MethodAttributes.PinvokeImpl));
        Assert.DoesNotContain(typeof(Comparison).GetProperties(), p => p.PropertyType == typeof(Advice) || p.PropertyType == typeof(Candidate));
    }
}
