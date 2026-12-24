using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    private static readonly UTF8Encoding StrictUtf8 = new(true, true);
    // Test UTF-32 before UTF-16 because the little-endian signatures share a prefix.
    private static readonly Encoding[] BomEncodings =
    [
        new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true), StrictUtf8
    ];

    public static string ReadJsonText(string path)
    {
        ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
        try
        {
            foreach (var encoding in BomEncodings)
                if (bytes.StartsWith(encoding.Preamble))
                    return encoding.GetString(bytes[encoding.Preamble.Length..]);
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Invalid JSON file encoding.", ex);
        }
    }

    public static void ValidateJsonKeys(JsonElement element)
    {
        // JsonProperty.Name resolves escapes. Compare within each object before
        // deserializing to a model or dictionary that could discard earlier entries.
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                string name;
                try { name = property.Name; }
                catch (InvalidOperationException ex) { throw new InvalidDataException("Invalid JSON property name.", ex); }
                if (!keys.Add(name)) throw new InvalidDataException("Duplicate JSON property name.");
                ValidateJsonKeys(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) ValidateJsonKeys(item);
    }

    // Check the stored property order, not the enumeration order of a reconstructed dictionary.
    private static string Checksum(JsonObject payload) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload, CheckpointOptions)));

    public static string Encode(PlannerState state) => EncodeValidated(Validate(state));

    private static string EncodeValidated(PlannerState state)
    {
        var payload = JsonSerializer.SerializeToNode(state, CheckpointOptions)!.AsObject();
        payload.Add("Checksum", Checksum(payload));
        return payload.ToJsonString(CheckpointOptions);
    }

    public static PlannerState Decode(string json) => Decode(json, out _);

    private static PlannerState Decode(string json, out int version)
    {
        version = 0;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            ValidateJsonKeys(root);
            // Name missing protection fields in diagnostics without logging the JSON payload.
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!root.TryGetProperty("Version", out var schema) || schema.ValueKind != JsonValueKind.Number
                    || !schema.TryGetInt32(out version) || version is < 1 or > 5)
                    throw new InvalidDataException("Invalid checkpoint Version.");
                if (version >= 5) Require(root, "Revision");
                else if (root.TryGetProperty("Revision", out _))
                    throw new InvalidDataException("Unexpected revision in legacy checkpoint.");
                if (version >= 2) Require(root, "RetryAfter");
                if (root.TryGetProperty("Day", out var day) && day.ValueKind == JsonValueKind.Object)
                {
                    Require(day, "Date");
                    if (!day.TryGetProperty("Usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Invalid checkpoint Usage.");
                    foreach (var entry in usage.EnumerateObject())
                    {
                        Require(entry.Value, "Suppressed");
                        if (version == 1) continue;
                        Require(entry.Value, "Unsuccessful");
                        Require(entry.Value, "CarriedMinutes");
                        if (version >= 3) Require(entry.Value, "ClosedMinutes");
                    }
                }
                if (version >= 4)
                {
                    Require(root, "Checksum");
                    var payload = root.Deserialize<JsonObject>()!;
                    var expected = payload["Checksum"];
                    payload.Remove("Checksum");
                    if (expected is not JsonValue value || !value.TryGetValue<string>(out var checksum)
                        || !string.Equals(checksum, Checksum(payload), StringComparison.Ordinal))
                        throw new InvalidDataException("Checkpoint checksum mismatch.");
                    return Validate(payload.Deserialize<PlannerState>(CheckpointOptions));
                }
            }
            return Validate(root.Deserialize<PlannerState>(CheckpointOptions));
        }
        // JsonNode may defer decoding a malformed surrogate in a property name or value.
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("Invalid decision checkpoint.", ex);
        }
    }

    private static void Require(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out _))
            throw new InvalidDataException($"Missing checkpoint field {name}.");
    }

    internal static PlannerState Validate(PlannerState? state)
    {
        if (state is not { Version: >= 1 and <= 5, Profile: not null, Sequence: >= 0, Lifetime: not null, RetryAfter: not null }
            || state.Version >= 5 && state.Revision < state.Sequence
            || state.Recent.IsDefault || state.Recent.Length > 7
            || !ValidIds(state.Lifetime) || !ValidIds(state.RetryAfter)
            || state.Lifetime.Values.Any(h => h is null || h.Minutes < 0 || h.Completed < 0))
            throw new InvalidDataException("Invalid planner state or unsupported schema.");
        state.Profile.Validate();
        if (state.Day is { } day)
        {
            // Missing days are allowed. Each retained date must be a distinct prior
            // day so appending today on rollover cannot produce an eighth entry.
            DateOnly previous = default;
            foreach (var summary in state.Recent)
            {
                if (summary?.Minutes is null || summary.Date <= previous || summary.Date >= day.Date
                    || day.Date.DayNumber - summary.Date.DayNumber > 7
                    || !ValidIds(summary.Minutes) || summary.Minutes.Values.Any(v => v < 0))
                    throw new InvalidDataException("Invalid checkpoint Recent history.");
                previous = summary.Date;
            }
            if (state.Version < 3 && day.Usage is not null && day.Paused is not null)
            {
                var usage = day.Usage.ToBuilder();
                foreach (var (id, progress) in day.Usage)
                {
                    if (progress is null) throw new InvalidDataException("Missing activity progress.");
                    // V1 always suppressed an unsuccessful activity. V1/V2 did not keep a
                    // separate closed balance. Only infer it if a previous attempt actually ended.
                    int unsuccessful = state.Version == 1 && progress.Suppressed ? 1 : progress.Unsuccessful;
                    int elapsed = day.Pending?.Ticket?.ActivityId == id ? day.Pending.ElapsedMinutes
                        : day.Paused.GetValueOrDefault(id)?.ElapsedMinutes ?? 0;
                    long closed = progress.Completed > 0 || unsuccessful > 0
                        ? (long)progress.Minutes + progress.CarriedMinutes - elapsed : 0;
                    usage[id] = progress with { Unsuccessful = unsuccessful, ClosedMinutes = closed };
                }
                day = day with { Usage = usage.ToImmutable() };
                state = state with { Day = day };
            }
            ValidateDay(state, day);
        }
        else if (state.Sequence != 0 || !state.Recent.IsEmpty) throw new InvalidDataException("Missing day.");
        return state.Version == 5 ? state : state with { Version = 5, Revision = state.Sequence };
    }

    private static bool ValidIds<T>(ImmutableDictionary<string, T> map) =>
        DecisionText.IsOrdinal(map.KeyComparer) && ReferenceEquals(map.ValueComparer, EqualityComparer<T>.Default)
        && map.Keys.All(DecisionText.IsValidId);

    private static void ValidateDay(PlannerState state, DayState day)
    {
        if (day.Date == default || day.BudgetMinutes is < 1 or > 1440 || day.Energy is < 0 or > 100 || day.Mood is < -15 or > 15
            || day.Plan.IsDefault || day.Plan.Any(p => p is null || p.Minutes < 1 || !DecisionText.IsValidId(p.Id))
            || day.Plan.Sum(p => (long)p.Minutes) > day.BudgetMinutes || day.Plan.DistinctBy(p => p.Id).Count() != day.Plan.Length
            || day.Usage is null || day.Paused is null || !ValidIds(day.Usage) || !ValidIds(day.Paused)
            || day.Usage.Values.Any(p => p is null || p.Minutes < 0
                || p.Starts < 1 || p.Completed < 0 || p.Completed > p.Starts || p.Boredom is < 0 or > 100
                || p.LastMinute < 0 || p.LastMinute > day.SpentMinutes)
            || day.Usage.Values.Sum(p => (long)p.Minutes) != day.SpentMinutes)
            throw new InvalidDataException("Invalid decision day.");

        bool Valid(Ticket? t) => t is not null && t.PersonaId == state.Profile.Id && t.Date == day.Date
            && t.DispatchId <= state.Sequence && t.WorkId > 0 && t.WorkId <= t.DispatchId
            && t.ElapsedMinutes >= 0 && t.ElapsedMinutes < t.TargetMinutes && t.TargetMinutes <= 1440
            && DecisionText.IsValidId(t.ActivityId) && day.Usage.ContainsKey(t.ActivityId);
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
            int elapsed = active?.ElapsedMinutes ?? ticket?.ElapsedMinutes ?? 0;
            var lifetime = state.Lifetime.GetValueOrDefault(id, new History());
            long recentMinutes = state.Recent.Sum(d => (long)d.Minutes.GetValueOrDefault(id));
            // Exactly one outstanding work item is possible for an activity, including a carried one.
            if (progress.Unsuccessful < 0 || progress.CarriedMinutes is < 0 or >= 1440
                || progress.Starts != (long)progress.Completed + progress.Unsuccessful + (ticket is null ? 0 : 1)
                || progress.Suppressed && (ticket is not null || progress.Unsuccessful == 0)
                || progress.Unsuccessful > 0 && progress.Completed == 0 && ticket is null &&
                    !progress.Suppressed && !state.RetryAfter.ContainsKey(id)
                || ticket is not null && (!workIds.Add(ticket.WorkId) || !dispatchIds.Add(ticket.DispatchId)))
                throw new InvalidDataException($"Inconsistent work history for {id}.");
            if (progress.ClosedMinutes < progress.Completed
                || progress.Completed == 0 && progress.Unsuccessful == 0 && progress.ClosedMinutes != 0
                || progress.ClosedMinutes != (long)progress.Minutes + progress.CarriedMinutes - elapsed
                || lifetime.Minutes < progress.Minutes + Math.Max(recentMinutes, progress.CarriedMinutes)
                || lifetime.Completed < progress.Completed)
                throw new InvalidDataException($"Inconsistent minute balance for {id}.");
        }
    }

    public static PlannerState Load(string path, string personaId, Action<DecisionEvent>? log = null)
    {
        try
        {
            var state = Decode(ReadJsonText(path));
            if (state.Profile.Id != personaId) throw new InvalidDataException("Wrong persona.");
            var day = state.Day;
            var reason = day?.Pending?.Status.ToString() ?? (day?.Paused.Count > 0 ? "paused" : "ready");
            Notify(new(personaId, day?.Date, state.Sequence, "checkpoint.loaded",
                reason, day?.SpentMinutes, day?.BudgetMinutes, day?.Energy,
                day?.Mood, day?.Pending?.Ticket, day?.Pending?.ElapsedMinutes, null, null, Revision: state.Revision));
            return state;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            string reason = error is InvalidDataException ? error.Message : error.GetType().Name;
            Notify(new(personaId, null, 0, "checkpoint.rejected", reason,
                null, null, null, null, null, null, null, null));
            // The previous save may precede a dispatch. Never resume it automatically.
            string backup = path + ".bak";
            if (File.Exists(backup))
            {
                string status;
                try { status = Decode(ReadJsonText(backup)).Profile.Id == personaId ? "available" : "wrong_persona"; }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    status = "unusable";
                }
                Notify(new(personaId, null, 0, "checkpoint.backup", status,
                    null, null, null, null, null, null, null, null));
            }
            throw;
        }

        void Notify(DecisionEvent entry)
        {
            try { log?.Invoke(entry); }
            catch (Exception) { /* Diagnostics cannot change a load result or mask its failure. */ }
        }
    }

    public static void Save(string path, PlannerState state)
    {
        state = Validate(state);
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string backup = path + ".bak";
        bool replacing = File.Exists(path);
        if (replacing)
        {
            var previous = Decode(ReadJsonText(path), out int version);
            if (previous.Profile.Id != state.Profile.Id) throw new InvalidDataException("Wrong persona.");
            if (previous.Revision > state.Revision || previous.Sequence > state.Sequence
                || previous.Day is { } day && (state.Day is null || day.Date > state.Day.Date))
                throw new InvalidDataException("Refusing to replace a newer checkpoint.");
            if (previous.Revision == state.Revision)
            {
                // A retry after an ambiguous file replacement must not rotate the backup.
                // Compare decoded values because dictionary iteration order can change on reload.
                if (!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(previous, CheckpointOptions),
                        JsonSerializer.SerializeToNode(state, CheckpointOptions)))
                    throw new InvalidDataException("Conflicting checkpoint at the same revision.");
                if (version == state.Version) return;
            }
        }
        else if (File.Exists(backup))
            throw new InvalidDataException("Missing primary checkpoint with existing backup.");
        var json = EncodeValidated(state);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(StrictUtf8.GetBytes(json));
                file.Flush(flushToDisk: true);
            }
            if (replacing) File.Replace(temp, path, backup);
            else File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }
}
