using System.Text.Json.Serialization;

namespace Wow.Core.Skills;

internal sealed record ConfiguredSkill(uint SpellId, string Name)
{
    public override string ToString() => $"{Name}  #{SpellId}";
}

internal sealed record AccountSkillSettings
{
    public bool Enabled { get; init; }
    public bool OpeningEnabled { get; init; }
    public bool ReleaseAllOpening { get; init; }
    public IReadOnlyList<ConfiguredSkill> Opening { get; init; } = [];
    public IReadOnlyList<ConfiguredSkill> Priority { get; init; } = [];

    [JsonIgnore]
    public bool HasWork => Enabled && (Priority.Count != 0 || OpeningEnabled && Opening.Count != 0);

    public AccountSkillSettings Normalize() => this with
    {
        Opening = Normalize(Opening),
        Priority = Normalize(Priority)
    };

    private static ConfiguredSkill[] Normalize(IReadOnlyList<ConfiguredSkill>? source) =>
        (source ?? []).Where(skill => skill is { SpellId: > 0 and <= int.MaxValue })
        .DistinctBy(skill => skill.SpellId)
        .Select(skill => skill with { Name = string.IsNullOrWhiteSpace(skill.Name) ? "技能" : skill.Name.Trim() })
        .ToArray();
}
