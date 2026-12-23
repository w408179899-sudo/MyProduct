using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace DecisionPlanning;

public enum DecisionKind { Start, Continue, Resume, Wait, Blocked, Idle, End }
[JsonConverter(typeof(JsonStringEnumConverter<Outcome>))]
public enum Outcome { Running, Confirming, Yielded, Completed, Failed, Cancelled }

public sealed record Ticket(string PersonaId, DateOnly Date, long DispatchId, long WorkId,
    string ActivityId, int ElapsedMinutes, int TargetMinutes);

public sealed record Decision(DecisionKind Kind, string Reason, Ticket? Ticket = null);
public sealed record PlanItem(string Id, int Minutes);
public sealed record Progress(int Minutes = 0, int Starts = 0, int Completed = 0,
    bool Suppressed = false, double Boredom = 0, int LastMinute = 0,
    int Unsuccessful = 0, int CarriedMinutes = 0);
public sealed record DaySummary(DateOnly Date, ImmutableDictionary<string, int> Minutes);
public sealed record History(long Minutes = 0, int Completed = 0);
public sealed record PendingWork(Ticket Ticket, [property: JsonRequired] Outcome Status, [property: JsonRequired] int ElapsedMinutes);

public sealed record DayState(DateOnly Date, int BudgetMinutes, int Mood, double Energy,
    ImmutableArray<PlanItem> Plan)
{
    public int SpentMinutes { get; init; }
    [JsonRequired] public ImmutableDictionary<string, Progress> Usage { get; init; } = ImmutableDictionary<string, Progress>.Empty;
    [JsonRequired] public ImmutableDictionary<string, Ticket> Paused { get; init; } = ImmutableDictionary<string, Ticket>.Empty;
    [JsonRequired] public PendingWork? Pending { get; init; }
    public string? LastYield { get; init; }
    [JsonIgnore] public int RemainingMinutes => Math.Max(0, BudgetMinutes - SpentMinutes);

    public double Boredom(string id)
    {
        var usage = Usage.GetValueOrDefault(id);
        return usage is null ? 0 : Math.Max(0, usage.Boredom - (SpentMinutes - usage.LastMinute) * 0.8);
    }
}

public sealed record PlannerState(Persona Profile)
{
    [JsonRequired] public int Version { get; init; } = 2;
    [JsonRequired] public long Sequence { get; init; }
    [JsonRequired] public DayState? Day { get; init; }
    public ImmutableArray<DaySummary> Recent { get; init; } = [];
    public ImmutableDictionary<string, History> Lifetime { get; init; } = ImmutableDictionary<string, History>.Empty;
    public ImmutableDictionary<string, DateTimeOffset> RetryAfter { get; init; } = ImmutableDictionary<string, DateTimeOffset>.Empty;
}
