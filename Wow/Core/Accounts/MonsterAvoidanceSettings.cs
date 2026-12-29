namespace Wow.Core.Accounts;

internal sealed record MonsterAvoidanceSettings
{
    internal const decimal MinimumDistance = 0.1m;
    internal const decimal MaximumDistance = 500;
    internal const decimal MaximumHeight = 100;
    internal const int MaximumLevelDifference = FreeHuntSettings.MaximumLevelDifference;
    internal static MonsterAvoidanceSettings Default { get; } = new();

    public bool DangerAvoidance { get; init; } = true;
    public bool GroupAvoidance { get; init; } = true;
    public bool LowAggressorPriority { get; init; } = true;
    public bool ReviveAvoidance { get; init; } = true;
    public bool CombatAvoidance { get; init; } = true;
    public decimal CombatAvoidanceRadius { get; init; }
    public bool AutoRetreat { get; init; } = true;
    public decimal DangerRadius { get; init; } = 40;
    public int DangerLevelDifference { get; init; } = 3;
    public decimal FloorTolerance { get; init; } = 3;
    public decimal GroupDistance { get; init; } = 10;
    public decimal GroupHeightTolerance { get; init; } = 10;
    public decimal GroupRadius { get; init; } = 18;
    public decimal LowAggressorRadius { get; init; } = 20;
    public decimal ReviveEliteRadius { get; init; } = 40;
    public decimal ReviveAggressiveRadius { get; init; } = 25;

    internal MonsterAvoidanceSettings ForCombat() =>
        CombatAvoidance && CombatAvoidanceRadius > 0
            ? this with { DangerRadius = CombatAvoidanceRadius, GroupRadius = CombatAvoidanceRadius, LowAggressorRadius = CombatAvoidanceRadius }
            : this;

    internal MonsterAvoidanceSettings? NormalizeOverride()
    {
        var settings = this with
        {
            CombatAvoidanceRadius = CombatAvoidanceRadius <= 0 ? 0 : Distance(CombatAvoidanceRadius),
            DangerRadius = Distance(DangerRadius),
            DangerLevelDifference = Math.Clamp(DangerLevelDifference, 1, MaximumLevelDifference),
            FloorTolerance = Math.Clamp(FloorTolerance, MinimumDistance, MaximumHeight),
            GroupDistance = Distance(GroupDistance),
            GroupHeightTolerance = Math.Clamp(GroupHeightTolerance, 0, MaximumHeight),
            GroupRadius = Distance(GroupRadius),
            LowAggressorRadius = Distance(LowAggressorRadius),
            ReviveEliteRadius = Distance(ReviveEliteRadius),
            ReviveAggressiveRadius = Distance(ReviveAggressiveRadius)
        };
        return settings == Default ? null : settings;

        static decimal Distance(decimal value) => Math.Clamp(value, MinimumDistance, MaximumDistance);
    }
}
