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
            if (state is not { Version: 1, Profile: not null, Sequence: >= 0, Lifetime: not null }
                || state.Recent.IsDefault || state.Recent.Length > 7
                || state.Recent.Any(x => x?.Minutes is null || x.Minutes.Values.Any(v => v < 0))
                || state.Lifetime.Values.Any(h => h is null || h.Minutes < 0 || h.Completed < 0))
                throw new InvalidDataException("Invalid planner state or unsupported schema.");
            state.Profile.Validate();
            if (state.Day is { } day) ValidateDay(state, day);
            else if (state.Sequence != 0) throw new InvalidDataException("Missing day.");
            return state;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid decision checkpoint.", ex);
        }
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
            || pending.ElapsedMinutes < pending.Ticket.ElapsedMinutes || pending.ElapsedMinutes > 1440
            || day.Paused.ContainsKey(pending.Ticket.ActivityId))
            || day.Paused.Any(p => !Valid(p.Value) || p.Key != p.Value.ActivityId)
            || day.LastYield is not null && !day.Paused.ContainsKey(day.LastYield))
            throw new InvalidDataException("Invalid decision ticket.");
    }

    public static PlannerState Load(string path, string personaId)
    {
        var state = Decode(File.ReadAllText(path));
        return state.Profile.Id == personaId ? state : throw new InvalidDataException("Wrong persona.");
    }

    public static void Save(string path, PlannerState state)
    {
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
