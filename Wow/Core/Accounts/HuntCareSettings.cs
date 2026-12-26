using System.Text.Json.Serialization;

namespace Wow.Core.Accounts;

internal enum CareSubject { PlayerHealth, PlayerMana, PetHealth, PetMana, PlayerAura, PetAura }
internal enum CareTiming { InCombat, AfterCombat, Always }
internal enum CareMethod { Skill, Potion, Food }

internal sealed record CareAction(CareMethod Method, uint ActionId = 0, string Key = "")
{
    internal bool IsConfigured => ActionId != 0 || Key.Length != 0;
    internal bool IsMendPetSkill => Method == CareMethod.Skill && ActionId == CareRule.MendPetSpellId;
    internal bool UsesBagItem => Method is CareMethod.Potion or CareMethod.Food && ActionId != 0 && Key.Length == 0;
    internal CareAction Normalize() => this with { Key = NormalizeKey(Key) };

    internal static string NormalizeKey(string? key) => string.Join("+",
        (key ?? "").Split('+', StringSplitOptions.TrimEntries).Select(part => part is [>= '0' and <= '9']
            ? "D" + part : part.Length == 1 ? part.ToUpperInvariant() : part));
}

internal sealed record CareRule(CareSubject Subject, CareTiming Timing, CareAction Action,
    int BelowPercent = 50, uint AuraId = 0, int RepeatSeconds = 10, bool Enabled = true)
{
    internal const uint MendPetSpellId = 3661;
    internal bool IsMendPet => Subject == CareSubject.PetHealth && Action.IsMendPetSkill;
    internal bool TargetsPet => Subject is CareSubject.PetHealth or CareSubject.PetMana or CareSubject.PetAura;
    internal bool UsesAura => Subject is CareSubject.PlayerAura or CareSubject.PetAura;
    internal bool IsConfigured => Enabled && Action.IsConfigured && (!UsesAura || AuraId != 0);
    internal bool Allows(bool inCombat) => Action.Method == CareMethod.Food
        ? !inCombat && Timing != CareTiming.InCombat
        : Timing == CareTiming.Always || inCombat == (Timing == CareTiming.InCombat);

    internal CareRule Normalize() => this with
    {
        Action = (Action ?? new(CareMethod.Skill)).Normalize(),
        BelowPercent = Math.Clamp(BelowPercent, 1, 100),
        RepeatSeconds = Math.Clamp(RepeatSeconds, 2, 600)
    };
}

internal sealed record CareRestSettings
{
    internal const string DefaultToggleKey = "X";

    public bool Enabled { get; init; }
    [JsonPropertyName("sitKey")]
    public string ToggleKey { get; init; } = DefaultToggleKey;
    // Accept the retired field in existing account and cloud settings.
    public string? StandKey { init { } }
    public int BelowHealth { get; init; } = 60;
    public int BelowMana { get; init; } = 40;
    public int BelowPetHealth { get; init; }
    public int ResumeHealth { get; init; } = 90;
    public int ResumeMana { get; init; } = 85;
    public int ResumePetHealth { get; init; } = 90;
    internal bool IsConfigured => Enabled && ToggleKey.Length != 0;

    internal CareRestSettings Normalize() => this with
    {
        ToggleKey = CareAction.NormalizeKey(ToggleKey) is { Length: > 0 } key ? key : DefaultToggleKey,
        BelowHealth = Math.Clamp(BelowHealth, 0, 99),
        BelowMana = Math.Clamp(BelowMana, 0, 99),
        BelowPetHealth = Math.Clamp(BelowPetHealth, 0, 99),
        ResumeHealth = Math.Clamp(ResumeHealth, Math.Clamp(BelowHealth, 0, 99) + 1, 100),
        ResumeMana = Math.Clamp(ResumeMana, Math.Clamp(BelowMana, 0, 99) + 1, 100),
        ResumePetHealth = Math.Clamp(ResumePetHealth, Math.Clamp(BelowPetHealth, 0, 99) + 1, 100)
    };
}

internal sealed record HuntCareSettings
{
    public CareRestSettings Rest { get; init; } = new();
    public IReadOnlyList<CareRule> Rules { get; init; } = [];
    internal bool HasWork => Rest.IsConfigured || Rules.Any(rule => rule.IsConfigured);

    internal HuntCareSettings Normalize() => this with
    {
        Rest = (Rest ?? new()).Normalize(),
        Rules = (Rules ?? []).Where(rule => rule is not null && Enum.IsDefined(rule.Subject) &&
            Enum.IsDefined(rule.Timing) && rule.Action is not null && Enum.IsDefined(rule.Action.Method))
            .Select(rule => rule.Normalize()).Distinct().ToArray()
    };
}
