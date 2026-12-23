using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DecisionPlanning;

public static class DecisionFiles
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions CheckpointOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static string Encode(PlannerState state) => JsonSerializer.Serialize(state, CheckpointOptions);

    public static PlannerState Decode(string json)
    {
        try
        {
            var state = JsonSerializer.Deserialize<PlannerState>(json, CheckpointOptions);
            return Validate(state);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid decision checkpoint.", ex);
        }
    }

    internal static PlannerState Validate(PlannerState? state)
    {
        if (state is not { Version: 1 or 2, Profile: not null, Sequence: >= 0, Lifetime: not null, RetryAfter: not null }
            || state.Recent.IsDefault || state.Recent.Length > 7
            || state.Recent.Any(x => x?.Minutes is null || x.Minutes.Values.Any(v => v < 0))
            || state.Lifetime.Values.Any(h => h is null || h.Minutes < 0 || h.Completed < 0))
            throw new InvalidDataException("Invalid planner state or unsupported schema.");
        state.Profile.Validate();
        if (state.Day is { } day)
        {
            // V1 stopped after the first failure/cancellation. Never infer failure from a missing ticket.
            if (state.Version == 1 && day.Usage is not null)
            {
                var usage = day.Usage.ToBuilder();
                foreach (var (id, progress) in day.Usage)
                    if (progress is { Suppressed: true })
                        usage[id] = progress with { Unsuccessful = 1 };
                day = day with { Usage = usage.ToImmutable() };
                state = state with { Day = day };
            }
            ValidateDay(state, day);
        }
        else if (state.Sequence != 0) throw new InvalidDataException("Missing day.");
        return state.Version == 1 ? state with { Version = 2 } : state;
    }

    private static void ValidateDay(PlannerState state, DayState day)
    {
        if (day.BudgetMinutes is < 1 or > 1440 || day.Energy is < 0 or > 100 || day.Mood is < -15 or > 15
            || day.Plan.IsDefault || day.Plan.Any(p => p is null || p.Minutes < 1 || string.IsNullOrWhiteSpace(p.Id))
            || day.Plan.Sum(p => (long)p.Minutes) > day.BudgetMinutes || day.Plan.DistinctBy(p => p.Id).Count() != day.Plan.Length
            || day.Usage is null || day.Paused is null || day.Usage.Values.Any(p => p is null || p.Minutes < 0
                || p.Starts < 1 || p.Completed < 0 || p.Completed > p.Starts || p.Boredom is < 0 or > 100
                || p.LastMinute < 0 || p.LastMinute > day.SpentMinutes)
            || day.Usage.Values.Sum(p => (long)p.Minutes) != day.SpentMinutes)
            throw new InvalidDataException("Invalid decision day.");

        bool Valid(Ticket? t) => t is not null && t.PersonaId == state.Profile.Id && t.Date == day.Date
            && t.DispatchId <= state.Sequence && t.WorkId > 0 && t.WorkId <= t.DispatchId
            && t.ElapsedMinutes >= 0 && t.ElapsedMinutes < t.TargetMinutes && t.TargetMinutes <= 1440
            && !string.IsNullOrWhiteSpace(t.ActivityId) && day.Usage.ContainsKey(t.ActivityId);
        if (day.Pending is { } pending && (!Valid(pending.Ticket) || pending.Ticket.DispatchId != state.Sequence
            || pending.Status is not (Outcome.Running or Outcome.Confirming)
            || pending.ElapsedMinutes < pending.Ticket.ElapsedMinutes
            || day.Paused.ContainsKey(pending.Ticket.ActivityId))
            || day.Paused.Any(p => !Valid(p.Value) || p.Key != p.Value.ActivityId || p.Value.ElapsedMinutes == 0)
            || day.LastYield is not null && (day.Pending is not null
                || !day.Paused.TryGetValue(day.LastYield, out var last) || last.DispatchId != state.Sequence))
            throw new InvalidDataException("Invalid decision ticket.");

        var workIds = new HashSet<long>();
        var dispatchIds = new HashSet<long>();
        if (day.Usage.Values.Sum(p => (long)p.Starts) > state.Sequence)
            throw new InvalidDataException("Dispatch count precedes starts.");
        foreach (var (id, progress) in day.Usage)
        {
            var active = day.Pending?.Ticket.ActivityId == id ? day.Pending : null;
            var ticket = active?.Ticket ?? day.Paused.GetValueOrDefault(id);
            var elapsed = active?.ElapsedMinutes ?? ticket?.ElapsedMinutes ?? 0;
            // Exactly one outstanding work item is possible for an activity, including a carried one.
            if (progress.Unsuccessful < 0 || progress.CarriedMinutes is < 0 or >= 1440
                || progress.Starts != (long)progress.Completed + progress.Unsuccessful + (ticket is null ? 0 : 1)
                || progress.Suppressed && (ticket is not null || progress.Unsuccessful == 0)
                || elapsed > (long)progress.Minutes + progress.CarriedMinutes
                || ticket is not null && (!workIds.Add(ticket.WorkId) || !dispatchIds.Add(ticket.DispatchId)))
                throw new InvalidDataException($"Inconsistent work history for {id}.");
        }
    }

    public static PlannerState Load(string path, string personaId)
    {
        var state = Decode(File.ReadAllText(path));
        return state.Profile.Id == personaId ? state : throw new InvalidDataException("Wrong persona.");
    }

    public static void Save(string path, PlannerState state)
    {
        state = Validate(state);
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, Encode(state));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
