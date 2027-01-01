using AIEngine.Core;
using System.Text.Json;

namespace AIEngine.Runtime;

// The interface exposed to the isolated sandbox contains no execution or host handles.
public sealed class OfflineProbe : IAdvisor
{
    public ValueTask<Advice> DecideAsync(Request request, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        using var state = JsonDocument.Parse(request.State.DataJson);
        var selected = state.RootElement.GetProperty("strategy").GetString();
        string? id = request.Candidates.FirstOrDefault(x => x.Id == selected)?.Id;
        return ValueTask.FromResult(new Advice(request.Id, request.Scope, request.State.Id, id,
            id == null ? Reject.Uncovered : Reject.None, null, null));
    }

    public static string Ablation(int seed)
    {
        int[][] fixedRows = Enumerable.Range(0, 8).Select(_ => new int[2]).ToArray();
        int[][] independent = Enumerable.Range(0, 8).Select(_ => new int[2]).ToArray();
        var neutral = new Profile(Guid.Empty, 0, [.5, .5, 0]);
        for (int i = 0; i < independent.Length; i++)
        {
            var p = ProfileFactory.Create(seed + i);
            // Synthetic matched contexts with two equally short paths and different resource costs.
            for (int j = 0; j < 100; j++)
            {
                double u = (j + .5) / 100;
                Ranked[] choices = [new("upper", 6, [u, 0, .2], true), new("lower", 6, [0, 1 - u, .2], true)];
                fixedRows[i][PolicySelector.Select(neutral, choices, 0) == "upper" ? 0 : 1]++;
                independent[i][PolicySelector.Select(p, choices, 0) == "upper" ? 0 : 1]++;
            }
        }
        return JsonSerializer.Serialize(new
        {
            seed,
            contexts = 100,
            agents = 8,
            fixedProfile = Diversity.Evaluate(fixedRows, 100),
            randomProfile = Diversity.Evaluate(independent, 100),
            counts = independent,
            source = "synthetic-matched-costs"
        });
    }
}
