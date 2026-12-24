using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace DecisionPlanning;

internal static class DecisionText
{
    internal static bool IsValidId(string? value) => !string.IsNullOrWhiteSpace(value) && IsWellFormed(value);

    internal static bool IsWellFormed(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i])) continue;
            if (!char.IsSurrogatePair(value, i)) return false;
            i++;
        }
        return true;
    }

    internal static bool IsOrdinal(IEqualityComparer<string> comparer) =>
        ReferenceEquals(comparer, EqualityComparer<string>.Default) || ReferenceEquals(comparer, StringComparer.Ordinal);

    // Rebuild from the actual entries. A caller's comparer can grant aliases or
    // allow duplicate IDs that would become indistinguishable after JSON reload.
    internal static ImmutableDictionary<string, T> Ordinal<T>(ImmutableDictionary<string, T> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (IsOrdinal(source.KeyComparer) && ReferenceEquals(source.ValueComparer, EqualityComparer<T>.Default))
            return source;
        var result = ImmutableDictionary.CreateBuilder<string, T>(StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            if (result.ContainsKey(key)) throw new ArgumentException("Duplicate ordinal key.");
            result.Add(key, value);
        }
        return result.ToImmutable();
    }

    internal static ImmutableHashSet<string> ValidateIds(ImmutableHashSet<string> source, string field)
    {
        ArgumentNullException.ThrowIfNull(source, field);
        var result = IsOrdinal(source.KeyComparer) ? null : ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var key in source)
        {
            if (!IsValidId(key)) throw new ArgumentException("Invalid identifier.", field);
            if (result is not null && !result.Add(key)) throw new ArgumentException("Duplicate ordinal key.", field);
        }
        return result?.ToImmutable() ?? source;
    }
}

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

    public Situation ValidateAndNormalize()
    {
        var facts = DecisionText.ValidateIds(Facts, nameof(Facts));
        var goals = DecisionText.ValidateIds(Goals, nameof(Goals));
        var required = DecisionText.ValidateIds(Required, nameof(Required));
        var blocked = DecisionText.Ordinal(Blocked);
        foreach (var (id, reason) in blocked)
            if (!DecisionText.IsValidId(id) || !DecisionText.IsValidId(reason))
                throw new ArgumentException("Invalid blocked activity or reason.", nameof(Blocked));
        if (facts == Facts && goals == Goals && required == Required && blocked == Blocked) return this;
        return this with { Facts = facts, Goals = goals, Required = required, Blocked = blocked };
    }
}

public sealed class ActivityCatalog
{
    public ImmutableArray<ActivitySpec> Activities { get; }
    private readonly Dictionary<string, ActivitySpec> _byId = new(StringComparer.Ordinal);

    public ActivityCatalog(IEnumerable<ActivitySpec> activities)
    {
        ArgumentNullException.ThrowIfNull(activities);
        foreach (var item in activities)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (!DecisionText.IsValidId(item.Id) || !DecisionText.IsValidId(item.Module)
                || !DecisionText.IsValidId(item.Category) || item.MinMinutes < 1
                || item.MaxMinutes < item.MinMinutes || item.MaxMinutes > 1440
                || item.EnergyPerHour is < -100 or > 100 || !Enum.IsDefined(item.Priority)
                || !Enum.IsDefined(item.DayEnd) || item.RetryDelaySeconds is < 1 or > 86400
                || item.Interests is not { Count: > 0 } || item.Interests.Any(p => !DecisionText.IsValidId(p.Key) || p.Value is <= 0 or > 100))
                throw new ArgumentException($"Invalid activity: {item.Id}");
            var requires = DecisionText.ValidateIds(item.Requires, nameof(item.Requires));
            var provides = DecisionText.ValidateIds(item.Provides, nameof(item.Provides));
            var interests = DecisionText.Ordinal(item.Interests);
            var normalized = requires == item.Requires && provides == item.Provides && interests == item.Interests
                ? item : item with { Requires = requires, Provides = provides, Interests = interests };
            if (!_byId.TryAdd(item.Id, normalized)) throw new ArgumentException($"Duplicate activity: {item.Id}");
        }
        Activities = [.. _byId.Values.OrderBy(x => x.Id, StringComparer.Ordinal)];
    }

    public ActivitySpec? Find(string id) => _byId.GetValueOrDefault(id);
}
