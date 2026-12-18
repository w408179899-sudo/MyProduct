namespace Wow.Core.Diagnostics;

// Keys are stable BehaviorSocket IDs, never positions in a UI list.
public sealed record WorkerBehavior(long Revision, DateTimeOffset AppliedAt, DateTimeOffset NextAt,
    IReadOnlyDictionary<int, int> Values, string First, string Second, bool Suspended = false);
