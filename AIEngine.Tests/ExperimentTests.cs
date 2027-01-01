using AIEngine.Runtime;
using AIEngine.Sandbox;
using AIEngine.Core;
using Xunit;

namespace AIEngine.Tests;

public sealed class ExperimentTests
{
    [Fact]
    public void MatchedContexts()
    {
        var result = Wire.Parse(OfflineProbe.Ablation(17));
        Assert.Equal(0, result.GetProperty("fixedProfile").GetProperty("Between").GetDouble());
        Assert.True(result.GetProperty("randomProfile").GetProperty("Between").GetDouble() > 0);
    }
    [Fact]
    public void DiversityExtremes()
    {
        var same = Diversity.Evaluate([[50, 50], [50, 50]], 1);
        Assert.Equal(1, same.Within); Assert.Equal(0, same.Between);
        var apart = Diversity.Evaluate([[0, 50], [50, 0]], 1);
        Assert.Equal(0, apart.Within); Assert.Equal(1, apart.Between);
        Assert.Null(Diversity.Evaluate([[1], [2]], 1).Within);
        Assert.Null(Diversity.Evaluate([[1, 2], [0, 0]], 3).Between);
    }

    [Fact]
    public void ExperimentIsReproducibleAndCannotPromote()
    {
        string root = Directory.CreateTempSubdirectory("trial").FullName;
        try
        {
            var first = ExperimentRunner.Run(17, root);
            var again = ExperimentRunner.Run(17, root);
            Assert.Equal(first.Trials.AsEnumerable(), again.Trials.AsEnumerable());
            Assert.Equal("insufficient", again.Verdict);
            Assert.True(again.States > 0);
            foreach (var group in again.Trials.GroupBy(t => t.Map))
            {
                Assert.Equal(group.Single(t => t.Group == "mechanical").Path, group.Single(t => t.Group == "shadow").Path);
                Assert.InRange(group.Single(t => t.Group == "learned").Cost, 1, 13);
            }
        }
        finally { Directory.Delete(root, true); }
    }
    [Fact]
    public async Task PipeFraming()
    {
        using var buf = new MemoryStream();
        var r = new AdminRequest(Guid.NewGuid(), "overview", "p");
        await Management.Write(buf, r, CancellationToken.None);
        buf.Position = 0;
        Assert.Equal(r, await Management.Read<AdminRequest>(buf, CancellationToken.None));
        using var invalid = new MemoryStream([255, 255, 255, 255]);
        await Assert.ThrowsAsync<InvalidDataException>(() => Management.Read<AdminRequest>(invalid, CancellationToken.None));
    }
}
