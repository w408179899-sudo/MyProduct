namespace Wow.Core.Diagnostics;

public sealed record AppLogEntry(
    DateTimeOffset Timestamp,
    string Level,
    string EventName,
    IReadOnlyDictionary<string, object?> Fields,
    string? Error);
