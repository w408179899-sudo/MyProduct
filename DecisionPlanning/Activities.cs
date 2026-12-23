using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace DecisionPlanning;

[JsonConverter(typeof(JsonStringEnumConverter<Priority>))]
public enum Priority { Normal, Maintenance, Safety }

[JsonConverter(typeof(JsonStringEnumConverter<DayEndPolicy>))]
public enum DayEndPolicy { Cancel, Resume, Finish, Reevaluate }

// The stable id names one variant, e.g. craft.alchemy. Modules and categories group variants.
public sealed record ActivitySpec(
    string Id, string Category, string Module, ImmutableDictionary<string, int> Interests,
    int MinMinutes, int MaxMinutes)
{
    public bool Enabled { get; init; } = true;
    public bool Repeatable { get; init; } = true;
    public bool CanPause { get; init; } = true;
    public Priority Priority { get; init; }
    public DayEndPolicy DayEnd { get; init; } = DayEndPolicy.Cancel;
    public int RetryDelaySeconds { get; init; } = 30;
    public int EnergyPerHour { get; init; } = 15;
    public ImmutableHashSet<string> Requires { get; init; } = [];
    public ImmutableHashSet<string> Provides { get; init; } = [];
}

// All facts and vetoes belong to a single decision. Offers never create facts.
public sealed record Situation
{
    public ImmutableHashSet<string> Facts { get; init; } = [];
    public ImmutableHashSet<string> Goals { get; init; } = [];
    public ImmutableHashSet<string> Required { get; init; } = [];
    public ImmutableDictionary<string, string> Blocked { get; init; } = ImmutableDictionary<string, string>.Empty;
}

public sealed class ActivityCatalog
{
    public ImmutableArray<ActivitySpec> Activities { get; }
    private readonly Dictionary<string, ActivitySpec> _byId = new(StringComparer.Ordinal);

    public ActivityCatalog(IEnumerable<ActivitySpec> activities)
    {
        foreach (var item in activities)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Module)
                || string.IsNullOrWhiteSpace(item.Category) || item.MinMinutes < 1
                || item.MaxMinutes < item.MinMinutes || item.MaxMinutes > 1440
                || item.EnergyPerHour is < -100 or > 100 || !Enum.IsDefined(item.Priority)
                || !Enum.IsDefined(item.DayEnd) || item.RetryDelaySeconds is < 1 or > 86400
                || item.Interests is not { Count: > 0 } || item.Interests.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Value is <= 0 or > 100)
                || item.Requires is null || item.Provides is null
                || item.Requires.Concat(item.Provides).Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException($"Invalid activity: {item.Id}");
            if (!_byId.TryAdd(item.Id, item)) throw new ArgumentException($"Duplicate activity: {item.Id}");
        }
        Activities = [.. _byId.Values.OrderBy(x => x.Id, StringComparer.Ordinal)];
    }

    public ActivitySpec? Find(string id) => _byId.GetValueOrDefault(id);
}
