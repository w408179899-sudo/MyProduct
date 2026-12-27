namespace Wow.Core.Accounts;

using System.Text.Json.Serialization;
using Wow.Core.Paths;
using Wow.Core.Skills;

internal enum NearbyPlayerStrategy { None, AvoidCompetition, Logout, RogueStealth }

internal enum HuntMode
{
    Stationary,
    Path,
    Free
}

internal sealed record DeathStopSettings
{
    internal const int MaxMinutes = 1440;
    internal const int MaxCount = 100;
    public bool Enabled { get; init; } = true;
    public int Minutes { get; init; } = 30;
    public int Count { get; init; } = 2;

    internal DeathStopSettings Normalize() => this with
    {
        Minutes = Math.Clamp(Minutes, 1, MaxMinutes),
        Count = Math.Clamp(Count, 1, MaxCount)
    };
}

internal sealed record AccountAutomationSettings
{
#if WOW_LOCAL_AUCTION
    public AuctionScanSettings AuctionScan { get; init; } = new();
#endif

    // Keep deserialization of older accounts and schemes independent of new account defaults.
    internal static AccountAutomationSettings ForNewAccount() => new()
    {
        PlayerRadius = 60,
        Mode = HuntMode.Free,
        TargetAcquireDistance = 40,
        HunterEnabled = true,
        Maintenance = new()
        {
            BagFilter = new()
            {
                SellWhiteEquipment = true,
                SellGreenEquipment = true,
                Keep = ["剥皮小刀", "矿工锄"]
            }
        },
        Care = new() { Rest = new() { Enabled = true, BelowHealth = 80, ResumeHealth = 90 } }
    };


    public bool AutoHuntEnabled { get; init; }
    public bool HunterEnabled { get; init; }
    // Accept retired bindings when strictly editing older cloud plans. Never store or serialize them.
    public string? PetSummonKey { init { } }
    public string? PetReviveKey { init { } }
    public string? PetAttackKey { init { } }
    internal const int MaximumPetLevelLimit = 255;
    public bool PetLevelLimitEnabled { get; init; }
    public int PetLevelLimit { get; init; } = 12;
    internal int EffectivePetLevelLimit => PetLevelLimitEnabled ? PetLevelLimit : 0;
    internal bool AllowsPetCare(int? playerLevel) => !PetLevelLimitEnabled || playerLevel > PetLevelLimit;
    public HuntMode Mode { get; init; }
    public decimal StationaryRadius { get; init; } = 30;
    public decimal PathRadius { get; init; } = 30;
    public decimal TargetAcquireDistance { get; init; } = 29;
    public bool EnableLoot { get; init; } = true;
    public Wow.Core.Input.MouseMotionSettings MouseMotion { get; init; } = new();
    public MonsterSnapSettings MonsterSnap { get; init; } = new();
    public bool UseMiddleMouse { get; init; }
    public bool KeepRightMouseDown { get; init; } = true;
    public bool ReleaseRightInCombat { get; init; } = true;
    public AutoEquipSettings AutoEquip { get; init; } = new();
    public NearbyPlayerStrategy PlayerStrategy { get; init; }
    // Older accounts and schemes only store the logout switch.
    public bool LogoutNearPlayers
    {
        get => PlayerStrategy == NearbyPlayerStrategy.Logout;
        init
        {
            if (value && PlayerStrategy == NearbyPlayerStrategy.None) PlayerStrategy = NearbyPlayerStrategy.Logout;
            else if (!value && PlayerStrategy == NearbyPlayerStrategy.Logout) PlayerStrategy = NearbyPlayerStrategy.None;
        }
    }
    internal static bool IsStealth(uint spellId) => spellId is 1784 or 1785 or 1786 or 1787;
    internal IReadOnlyList<StatusSkill> ObservedStatusSkills()
    {
        IReadOnlyList<StatusSkill> configured = Skills.Enabled ? Skills.Status : [];
        return PlayerStrategy == NearbyPlayerStrategy.RogueStealth
            ? configured.Where(s => !IsStealth(s.SpellId)).ToArray() : configured;
    }
    public int PlayerRadius { get; init; } = 100;
    public int ReentrySeconds { get; init; } = 5;
    public bool ContestMonster { get; init; }
    public bool CounterEnemyRace { get; init; }
    public bool SmartTargeting { get; init; } = true;
    public bool PreferAggressiveMonster { get; init; }
    public FreeHuntStart? StationaryCenter { get; init; }
    public IReadOnlyList<HuntArea> HuntAreas { get; init; } = [];
    public FreeHuntSettings FreeHunt { get; init; } = new();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MonsterAvoidanceSettings? MonsterAvoidance { get; init; }
    public bool ReturnHomeWhenIdle { get; init; } = true;
    public bool SitWhenIdle { get; init; }
    public bool ReturnHomeAfterCombat { get; init; }
    public decimal ReturnHomeDistance { get; init; } = 5;
    public int StalledTargetExclusionSeconds { get; init; } = 60;
    internal const int DefaultCombatYawTolerance = 15;
    internal const int DefaultChaseStartAngle = 1;
    public decimal CombatYawTolerance { get; init; } = DefaultCombatYawTolerance;
    public int ChaseStartAngle { get; init; } = DefaultChaseStartAngle;
    public double MeleeReach { get; init; } = HunterCombatDistance.DefaultMeleeReach;
    public int AttackDistance { get; init; } = 30;
    public DeathStopSettings DeathStop { get; init; } = new();
    public int AttackBuffer { get; init; } = 5;
    internal int AttackLimit => AttackDistance + AttackBuffer;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SmoothNavigation { get; init; }
    public decimal NavigationReach { get; init; } = 3m;
    public decimal PathReachDistance { get; init; } = 5;
    public decimal PathPointSpacing { get; init; } = 5;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    // Preserve custom gains when loading older accounts and local or cloud schemes.
    private readonly CameraTurnCalibration _cameraCalibration = new() { PrecisionTurning = true };
    public CameraTurnCalibration CameraCalibration
    {
        get => _cameraCalibration;
        init => _cameraCalibration = value with { PrecisionTurning = true };
    }
    // Accept the retired allowlist in existing account, local scheme and cloud settings.
    public IReadOnlyList<string>? TargetNames { init { } }
    public HuntRouteSettings ReviveRoute { get; init; } = new();
    public HuntRouteSettings HuntRoute { get; init; } = new();
    public HuntRouteSettings CleanupRoute { get; init; } = new() { Loop = false };
    public MaintenanceSettings Maintenance { get; init; } = new();
    public ObstacleSettings Obstacle { get; init; } = new();
    public AccountSkillSettings Skills { get; init; } = new();
    public HuntCareSettings Care { get; init; } = new();
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PortablePlanRules? PortableRules { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? UnboundMonsterPriorities { get; init; }

    internal bool UsesHunterMelee => AutoHuntEnabled && HunterEnabled && Skills.Enabled && Skills.Melee.Count != 0;
    // An empty enabled list can be populated from the logged-in rogue's skill book.
    internal bool CanResolveSkills => Skills.Enabled;
    internal bool HasSkillWork => Skills.HasWork || UsesHunterMelee;
    internal MonsterAvoidanceSettings EffectiveMonsterAvoidance => MonsterAvoidance ?? MonsterAvoidanceSettings.Default;

    internal AccountAutomationSettings Normalize() => this with
    {
        Mode = Enum.IsDefined(Mode) ? Mode : HuntMode.Stationary,
        PetLevelLimit = Math.Clamp(PetLevelLimit, 1, MaximumPetLevelLimit),
        HuntAreas = (HuntAreas ?? []).Where(a => a?.Center is not null)
            .Select(a => a with { Radius = Math.Clamp(a.Radius, 1, 500) }).ToArray(),
#if WOW_LOCAL_AUCTION
        AuctionScan = (AuctionScan ?? new()).Normalize(),
#endif
        FreeHunt = (FreeHunt ?? new()).Normalize(),
        MouseMotion = (MouseMotion ?? new()).Normalize(),
        MonsterSnap = (MonsterSnap ?? new()).Normalize(),
        MonsterAvoidance = MonsterAvoidance?.NormalizeOverride(),
        AutoEquip = (AutoEquip ?? new()).Normalize(),
        StationaryRadius = Math.Clamp(StationaryRadius, 1, 500),
        PathRadius = Math.Clamp(PathRadius, 1, 500),
        TargetAcquireDistance = Math.Clamp(TargetAcquireDistance, 1, 500),
        ReturnHomeDistance = Math.Clamp(ReturnHomeDistance, 1, 500),
        StalledTargetExclusionSeconds = Math.Clamp(StalledTargetExclusionSeconds, 1, 300),
        CombatYawTolerance = Math.Clamp(CombatYawTolerance, .5m, 15m),
        ChaseStartAngle = Math.Clamp(ChaseStartAngle, 0, 45),
        MeleeReach = HunterCombatDistance.NormalizeReach(MeleeReach),
        AttackDistance = Math.Clamp(AttackDistance, 5, 35),
        PlayerStrategy = Enum.IsDefined(PlayerStrategy) ? PlayerStrategy : NearbyPlayerStrategy.None,
        PlayerRadius = Math.Clamp(PlayerRadius, 1, 500),
        ReentrySeconds = Math.Clamp(ReentrySeconds, 1, 3600),
        DeathStop = (DeathStop ?? new()).Normalize(),
        AttackBuffer = Math.Clamp(AttackBuffer, 0, 10),
        NavigationReach = Math.Clamp(NavigationReach, .85m, 5m),
        PathReachDistance = Math.Clamp(PathReachDistance, 0.5m, 50),
        PathPointSpacing = Math.Clamp(PathPointSpacing, 0.3m, 100),
        CameraCalibration = CameraCalibration.Normalize(),
        ReviveRoute = (ReviveRoute ?? new()).Normalize(),
        UnboundMonsterPriorities = MonsterSelection.NormalizeNames(UnboundMonsterPriorities) is { Length: > 0 } names ? names : null,
        HuntRoute = (HuntRoute ?? new()).Normalize(),
        CleanupRoute = (CleanupRoute ?? new()).Normalize() with { Loop = false, ReverseAtEnd = false },
        Maintenance = (Maintenance ?? new()).Normalize(),
        Obstacle = (Obstacle ?? new()).Normalize(),
        Skills = (Skills ?? new()).Normalize(),
        Care = (Care ?? new()).Normalize()
    };
}

internal sealed record AutoEquipSettings
{
    internal const int MaximumLevelLimit = 255;
    public bool Enabled { get; init; }
    public int LevelLimit { get; init; } = 30;

    internal AutoEquipSettings Normalize() => this with { LevelLimit = Math.Clamp(LevelLimit, 1, MaximumLevelLimit) };
    internal bool Allows(int? level) => Enabled && level is > 0 && level < LevelLimit;
}

internal readonly record struct CameraTurnCalibration(decimal? YawPixelsPerDegree, decimal? PitchPixelsPerDegree)
{
    internal const decimal Minimum = 0.1m;
    internal const decimal Maximum = 100m;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PrecisionTurning { get; init; }

    internal CameraTurnCalibration Normalize() => this with
    {
        YawPixelsPerDegree = Normalize(YawPixelsPerDegree),
        PitchPixelsPerDegree = Normalize(PitchPixelsPerDegree)
    };

    private static decimal? Normalize(decimal? value) => value is > 0 ? Math.Clamp(value.Value, Minimum, Maximum) : null;
}

internal sealed record HuntArea(FreeHuntStart Center, decimal Radius, string? Name = null)
{
    internal bool Contains(uint map, HuntRoutePoint point)
    {
        if (map != Center.MapId) return false;
        var x = point.X - Center.Point.X;
        var y = point.Y - Center.Point.Y;
        return x * x + y * y <= Radius * Radius;
    }
}

internal sealed record FreeHuntStart(uint MapId, HuntRoutePoint Point);

internal sealed record FreeHuntSettings
{
    internal const int MaximumLevelDifference = 255;

    public int LevelsBelow { get; init; } = 2;
    public int LevelsAbove { get; init; } = 2;
    [JsonPropertyName("clientDirectory"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyClientDirectory { get; init; }
    public FreeHuntStart? Start { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StartPresetName { get; init; }

    internal FreeHuntSettings Normalize() => this with
    {
        LevelsBelow = Math.Clamp(LevelsBelow, 0, MaximumLevelDifference),
        LevelsAbove = Math.Clamp(LevelsAbove, 0, MaximumLevelDifference),
        LegacyClientDirectory = null,
        StartPresetName = Start is not null && StartPresetName?.Trim() is { Length: > 0 and <= AccountScheme.MaximumNameLength } name &&
            !name.Any(char.IsControl) ? name : null
    };

    internal bool Allows(int? playerLevel, int? monsterLevel) =>
        playerLevel is > 0 && monsterLevel is > 0 &&
        monsterLevel - playerLevel >= -LevelsBelow && monsterLevel - playerLevel <= LevelsAbove;
}

internal sealed record HuntRouteSettings
{
    public string Name { get; init; } = "";
    public uint? MapId { get; init; }
    public IReadOnlyList<HuntRoutePoint> Points { get; init; } = [];
    public bool Loop { get; init; } = true;
    public bool ReverseAtEnd { get; init; }
    public bool StopOnDeath { get; init; } = true;
    public bool BindStationaryRadius { get; init; }
    public decimal StationaryRadius { get; init; } = 30;
    public decimal ClearThreatRadius { get; init; } = 10;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CleanupNpcBinding? CleanupNpc { get; init; }

    internal HuntRouteSettings WithSharedStationaryRadius(decimal? radius) => radius is { } value && value is >= 1 and <= 500
        ? this with { BindStationaryRadius = true, StationaryRadius = value } : this;

    internal HuntRouteSettings Normalize() => this with
    {
        Name = Name?.Trim() ?? "",
        Points = (Points ?? []).ToArray(),
        MapId = MapId ?? (CleanupNpc is { IsValid: true, SellsGoods: true } binding ? binding.MapId : null),
        CleanupNpc = CleanupNpc is { IsValid: true, SellsGoods: true } npc && (MapId is null || MapId == npc.MapId)
            ? npc with { Name = npc.Name.Trim() } : null,
        StationaryRadius = Math.Clamp(StationaryRadius, 1, 500),
        ClearThreatRadius = Math.Clamp(ClearThreatRadius, 1, 500)
    };
}

internal readonly record struct HuntRoutePoint(decimal X, decimal Y, decimal Z)
{
    public DateTimeOffset? RecordedAt { get; init; }
}

internal sealed record ObstacleSettings
{
    public bool Enabled { get; init; }
    public decimal Precision { get; init; } = 1.70m;
    public IReadOnlyList<ObstacleSegment> Segments { get; init; } = [];

    internal ObstacleSettings Normalize() => this with
    {
        Precision = Math.Clamp(Precision, 0.1m, 100),
        Segments = (Segments ?? []).ToArray()
    };
}

internal readonly record struct ObstacleSegment(decimal X1, decimal Y1, decimal X2, decimal Y2);
