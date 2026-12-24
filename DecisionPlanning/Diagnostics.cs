using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DecisionPlanning;

public sealed record Candidate(string Id, double Weight, string Reason, double? Affinity = null,
    double? Boredom = null, int? RecentDays = null, bool Planned = false, bool Goal = false, bool Paused = false);

public sealed record DecisionEvent(string PersonaId, DateOnly? Date, long Sequence, string Name, string Reason,
    int? SpentMinutes, int? BudgetMinutes, double? Energy, int? Mood, Ticket? Ticket, int? ElapsedMinutes,
    IReadOnlyList<Candidate>? Candidates, ImmutableArray<PlanItem>? Plan,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SuppressedPolls = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SkippedReports = 0,
    long? Revision = null);

public sealed class DecisionLog : IDisposable
{
    private readonly StreamWriter _writer;
    public DecisionLog(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _writer = new StreamWriter(path, true, new UTF8Encoding(false)) { AutoFlush = true };
    }

    public void Write(DecisionEvent entry) => _writer.WriteLine(JsonSerializer.Serialize(entry, DecisionFiles.Options));
    public void Dispose() => _writer.Dispose();
}
