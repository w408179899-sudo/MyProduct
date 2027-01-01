using AIEngine.Core;
using System.Security.Cryptography;
using System.Text.Json;

namespace AIEngine.Runtime;

public sealed class CountAdvisor : IAdvisor
{
    sealed record Model(string Project, string Manifest, int MinGroups, Dictionary<string, Cell> Cells);
    readonly Model model;
    readonly string policy;
    public CountAdvisor(string path, string digest)
    {
        var data = File.ReadAllBytes(path);
        if (Convert.ToHexString(SHA256.HashData(data)) != digest) throw new InvalidDataException("Bad artifact digest");
        model = JsonSerializer.Deserialize<Model>(data) ?? throw new InvalidDataException("Empty model");
        if (model.MinGroups < 1 || model.Cells == null || model.Cells.Values.Any(c => c.Roots == null ||
            c.Counts == null || c.Counts.Count == 0 || c.Counts.Values.Any(n => n <= 0))) throw new InvalidDataException("Invalid counts");
        policy = digest;
    }
    public ValueTask<Advice> DecideAsync(Request r, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        ValueTask<Advice> Reply(Reject code, string? id = null, double? score = null) =>
            ValueTask.FromResult(new Advice(r.Id, r.Scope, r.State.Id, id, code, score, null));
        if (!r.State.Valid || r.Scope.Project != model.Project || r.Scope.Manifest != model.Manifest || r.Scope.Policy != policy)
            return Reply(Reject.Stale);
        var actions = r.Candidates.Select(x => x.Id).ToArray();
        if (actions.Length < 2 || actions.Distinct().Count() != actions.Length ||
            !model.Cells.TryGetValue(CountKey.Create(r.State.DataJson, actions), out var cell) ||
            cell.Roots.Count < model.MinGroups) return Reply(Reject.Uncovered);
        string answer = actions.OrderByDescending(x => cell.Counts.GetValueOrDefault(x)).ThenBy(x => x, StringComparer.Ordinal).First();
        if (!cell.Counts.TryGetValue(answer, out long count)) return Reply(Reject.Uncovered);
        return Reply(Reject.None, answer, (count + 1d) / (cell.Counts.Values.Sum() + actions.Length));
    }
}
