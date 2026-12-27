using System.Text.Json.Serialization;

namespace Wow.Core.Skills;

internal sealed record ConfiguredSkill(uint SpellId, string Name)
{
    public override string ToString() => $"{Name}  #{SpellId}";
}

internal enum SkillSelectionMode { Enhanced, Manual, Automatic }

internal sealed record AccountSkillSettings
{
    public SkillSelectionMode SelectionMode { get; init; } = SkillSelectionMode.Enhanced;
    public IReadOnlyList<ConfiguredSkill> Disabled { get; init; } = [];
    [JsonIgnore]
    public IReadOnlySet<uint> Discovered { get; init; } = System.Collections.Immutable.ImmutableHashSet<uint>.Empty;

    internal bool IsDisabled(ConfiguredSkill skill) => Disabled.Any(blocked =>
        blocked.SpellId == skill.SpellId || blocked.Name == skill.Name &&
        blocked.Name != "技能" && !blocked.Name.StartsWith("技能 #", StringComparison.Ordinal));

    public RogueSettings Rogue { get; init; } = new();
    public bool Enabled { get; init; }
    public bool OpeningEnabled { get; init; }
    public bool ReleaseAllOpening { get; init; }
    public IReadOnlyList<ConfiguredSkill> Opening { get; init; } = [];
    public IReadOnlyList<ConfiguredSkill> Priority { get; init; } = [];
    public IReadOnlyList<ConfiguredSkill> Melee { get; init; } = [];
    public IReadOnlyList<StatusSkill> Status { get; init; } = [];

    [JsonIgnore]
    public bool HasWork => Enabled && (Priority.Count != 0 || OpeningEnabled && Opening.Count != 0 || Status.Count != 0);

    internal IEnumerable<uint> HunterRangedSpellIds() => (OpeningEnabled ? Priority.Concat(Opening) : Priority)
        .Select(skill => skill.SpellId).Distinct();

    public AccountSkillSettings Normalize() => this with
    {
        SelectionMode = Enum.IsDefined(SelectionMode) ? SelectionMode : SkillSelectionMode.Manual,
        Disabled = Normalize(Disabled),
        Rogue = (Rogue ?? new()).Normalize(),
        Opening = Normalize(Opening),
        Priority = Normalize(Priority),
        Melee = Normalize(Melee),
        Status = (Status ?? []).Where(skill => skill is { SpellId: > 0 and <= int.MaxValue } && Enum.IsDefined(skill.Timing))
            .DistinctBy(skill => skill.SpellId)
            .Select(skill => skill with { Name = string.IsNullOrWhiteSpace(skill.Name) ? $"技能 #{skill.SpellId}" : skill.Name.Trim() })
            .ToArray()
    };

    internal AccountSkillSettings ForAttack() => Status.Count == 0 ? this : this with
    {
        Opening = Opening.Where(IsAttack).ToArray(),
        Priority = Priority.Where(IsAttack).ToArray(),
        Melee = Melee.Where(IsAttack).ToArray()
    };

    private bool IsAttack(ConfiguredSkill attack) =>
        !Status.Any(status => status.SpellId == attack.SpellId ||
            status.Name != "技能" && !status.Name.StartsWith("技能 #", StringComparison.Ordinal) && status.Name == attack.Name);

    private static ConfiguredSkill[] Normalize(IReadOnlyList<ConfiguredSkill>? source) =>
        (source ?? []).Where(skill => skill is { SpellId: > 0 and <= int.MaxValue })
        .DistinctBy(skill => skill.SpellId)
        .Select(skill => skill with { Name = string.IsNullOrWhiteSpace(skill.Name) ? "技能" : skill.Name.Trim() })
        .ToArray();
}

internal static class HunterCombatDistance
{
    internal const double DefaultMeleeReach = 3.5;
    internal static double NormalizeReach(double yards) => double.IsFinite(yards)
        ? Math.Round(Math.Clamp(yards, 1.5, 5), 1, MidpointRounding.AwayFromZero) : DefaultMeleeReach;
}

internal static class HunterHawkSummon
{
    internal static bool IsSpell(uint spellId) => spellId is 1293241 or >= 1293525 and <= 1293527;
}
