using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Core.Skills;

internal enum SkillBarActionKind { Spell, PetSpell, PetCommand, Item, Other }

internal sealed record LearnedSkill(uint SpellId, string Name, bool Pet);

internal sealed record SkillBarEntry(int Slot, bool PetBar, SkillBarActionKind Kind, uint Id, ImmutableArray<string> Keys);

internal sealed record SkillCatalog(int MainPage, ImmutableArray<LearnedSkill> Learned, ImmutableArray<SkillBarEntry> Slots)
{
    public SkillGameSession? Session { get; init; }
    // In a bar-only catalog Learned contains slot descriptions, not evidence of training.
    internal bool ActionBarOnly { get; init; }
    private static readonly StartupSkillRanks NoStartupRanks = new(ImmutableHashSet<uint>.Empty, []);
    internal StartupSkillRanks StartupRanks { get; init; } = NoStartupRanks;

    internal IEnumerable<ConfiguredSkill> BoundPlayerSkills()
    {
        // A published startup plan already excludes inactive action pages and unresolved keys.
        var ids = ReferenceEquals(StartupRanks, NoStartupRanks)
            ? Slots.Where(s => !s.PetBar && s.Kind == SkillBarActionKind.Spell && !s.Keys.IsDefaultOrEmpty)
                .Select(s => s.Id).ToImmutableHashSet()
            : StartupRanks.BoundSpells;
        return Learned.Where(s => !s.Pet && ids.Contains(s.SpellId)).DistinctBy(s => s.SpellId)
            .Select(s => new ConfiguredSkill(s.SpellId, s.Name));
    }
}

internal sealed record StartupSkillRanks(ImmutableHashSet<uint> BoundSpells, ImmutableArray<LearnedSkill> Candidates);

internal readonly record struct SkillGameSession(uint ProcessId, ulong Module, ulong World, Guid Player, uint Map = 0);

internal enum SkillReadiness
{
    Ready, NotReady, OutsideMeleeReach, Cooldown, SpecialActionBar, ActionMissing, ActionRequirements,
    InsufficientResources, NoBinding, RangeUnavailable, OutsideSkillRange, ReadIncomplete,
    Casting, Channeling, GlobalCooldown, WaitingForConfirmation, AlreadyReleased, RetryDelay,
    TargetOrFacingRecheck, SnapshotUnavailable, SessionChanged, TargetChanged, BindingChanged, OutsideAllowedSkills,
    ActionBarPageChanged, PlayerOutOfCombat, SummonLimitReached, TargetFacingUnknown, NotBehind
}

internal readonly record struct SkillCooldown(uint SpellId, uint Start, uint Duration, uint Category, uint CategoryStart,
    uint CategoryDuration, uint GlobalCategory, uint GlobalStart, uint GlobalDuration, bool Held = false, uint ItemId = 0)
{
    public static bool IsActive(uint now, uint start, uint duration) =>
        duration != 0 && unchecked(now - start) < duration;

    public bool Blocks(uint now, uint spellId, uint category) =>
        (ItemId == 0 && SpellId == spellId && (Held || IsActive(now, Start, Duration))) ||
        ((SpellId == spellId || category != 0 && Category == category) && IsActive(now, CategoryStart, CategoryDuration));
}

internal readonly record struct SkillActionState(int Slot, byte Requirements, byte Resources);
internal readonly record struct RangedSkillStatus(SkillReadiness Reason, float Distance,
    SkillCooldown? BlockingCooldown = null, SkillActionState? Action = null)
{
    internal bool TargetedRange { get; init; }
}
internal readonly record struct OpeningSkillStatus(string? Key, SkillReadiness Reason, float? ApproachRange = null);

internal enum HunterRange { InRange, TooClose, TooFar, Pending }

internal sealed record MeleeStart(uint Mode, float Distance, string? Key)
{
    internal const uint Spell = 6603;
    internal const float Reach = 5;
}

internal sealed record SkillCombatFrame(
    SkillGameSession Session,
    Guid Target,
    bool CanFight,
    uint GameTick,
    uint CastingSpell,
    uint CastStart,
    uint ChannelSpell,
    uint CastEnd,
    uint ChannelStart,
    uint ChannelEnd,
    bool GlobalCooldown,
    ImmutableArray<SkillCooldown> Cooldowns,
    ImmutableDictionary<uint, string?> Keys,
    float? ApproachRange = null)
{
    internal CareResource? EnemyHealth { get; init; }
    internal CombatPower? ObservedPower { get; init; }
    internal CombatEffects? Effects { get; init; }
    internal RogueState? Rogue { get; init; }
    internal bool CombatPageBlocked { get; init; }
    public CareResource? PlayerHealth { get; init; }
    internal MeleeStart? Attack { get; init; }
    internal string? MeleeStartKey => CanFight && !BlockedByClaim &&
        Attack is { Mode: 0, Distance: >= 0 and <= MeleeStart.Reach } start ? start.Key : null;
    internal bool BlockedByClaim { get; init; }
    internal ImmutableDictionary<uint, SkillReadiness> MeleeReadiness { get; init; } =
        ImmutableDictionary<uint, SkillReadiness>.Empty;
    internal HunterRange? HunterRange { get; init; }
    internal ImmutableDictionary<uint, HunterRange> ShotRanges { get; init; } = ImmutableDictionary<uint, HunterRange>.Empty;
    // Angle from the target's forward direction to the player. Leave a margin at the flank.
    internal float? TargetAspect { get; init; }
    internal bool CanBackstab => TargetAspect is >= 100 and <= 180 && TargetDistance is > 0 && TargetDistance <= MeleeReach;
    internal float MeleeReach { get; init; } = (float)HunterCombatDistance.DefaultMeleeReach;
    internal float? MeleeDistance { get; init; }
    internal float? TargetDistance { get; init; }
    internal ImmutableDictionary<uint, RangedSkillStatus> RangedReadiness { get; init; } =
        ImmutableDictionary<uint, RangedSkillStatus>.Empty;
    internal ImmutableDictionary<uint, OpeningSkillStatus>? OpeningSkills { get; init; }
    internal HuntLife? PlayerLife { get; init; }
    public bool Busy => BusyReason.HasValue;
    internal SkillReadiness? BusyReason => CastingSpell != 0 ? SkillReadiness.Casting :
        ChannelSpell != 0 ? SkillReadiness.Channeling : GlobalCooldown ? SkillReadiness.GlobalCooldown : null;
    public bool HasReadySkill => Keys.Values.Any(key => key is not null);
    public bool ShouldApproach => CanFight && !Busy && !HasReadySkill && ApproachRange is > 0;
    public string? ReadyKey(uint spellId) => CanFight && !Busy ? Keys.GetValueOrDefault(spellId) : null;
    internal bool IsMeleeReady(uint spellId) =>
        MeleeReadiness.TryGetValue(spellId, out var readiness) && readiness == SkillReadiness.Ready;
    internal string? OpeningKey(uint spellId) => OpeningSkills is null ? ReadyKey(spellId) :
        CanFight && !Busy ? OpeningSkills.GetValueOrDefault(spellId).Key : null;
    internal SkillReadiness MeleeUnavailableReason(uint spellId) => MeleeReadiness.GetValueOrDefault(spellId) switch
    {
        SkillReadiness.Ready when MeleeDistance > MeleeReach => SkillReadiness.OutsideMeleeReach,
        SkillReadiness.Ready => SkillReadiness.NotReady,
        var reason => reason
    };

    internal RangedSkillStatus? RangedStatus(uint spellId) =>
        RangedReadiness.TryGetValue(spellId, out var status) ? status : null;

    internal SkillReadiness RangedUnavailableReason(uint spellId) =>
        RangedStatus(spellId) is { Reason: not SkillReadiness.Ready } status
            ? status.Reason
            : SkillReadiness.NotReady;
}

internal interface ISkillCombatSession
{
    // Diagnostic receipt only. A lost acknowledgement cannot authorize a retry.
    bool? LastCastAcknowledged => null;
    TimeSpan LastCastInputDuration => TimeSpan.Zero;

    Task<SkillCombatFrame> ReadAsync(CancellationToken token);

    // Returns the pre-input baseline when the action was handed to the input adapter.
    // The optional veto sees the same-session, same-target publication before dispatch.
    Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected, uint spellId, CancellationToken token,
        bool opening = false, bool melee = false, CombatPreferences style = default,
        Func<SkillCombatFrame, bool>? confirmCast = null);
}
