using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal readonly record struct CareResource(long Current, long Maximum)
{
    internal bool Below(int percent) => Maximum > 0 && (decimal)Current * 100 < (decimal)Maximum * percent;
}

internal sealed record CareUnit(Guid Id, CareResource? Health, CareResource? Mana, ImmutableHashSet<uint>? Auras)
{
    internal CareResource? Resource(CareSubject subject) =>
        subject is CareSubject.PetMana or CareSubject.PlayerMana ? Mana : Health;
}

internal readonly record struct CareChannelTiming(uint Started, uint Ends);

internal sealed record HuntCareSnapshot(SkillGameSession Session, HuntLife Life, bool InCombat, bool Casting,
    CareUnit Player, CareUnit? Pet, ImmutableDictionary<CareAction, string?> ReadyKeys)
{
    internal uint GameTick { get; init; }
    internal uint CastingSpell { get; init; }
    internal uint ChannelSpell { get; init; }
    internal CareChannelTiming? ChannelTiming { get; init; }
    internal ImmutableDictionary<CareAction, SkillReadiness> MendPetReadiness { get; init; } =
        ImmutableDictionary<CareAction, SkillReadiness>.Empty;
    internal ImmutableDictionary<CareAction, SkillReadiness> HealthSkillReadiness { get; init; } =
        ImmutableDictionary<CareAction, SkillReadiness>.Empty;
    internal ImmutableDictionary<CareAction, bool> ReadyBagItems { get; init; } = ImmutableDictionary<CareAction, bool>.Empty;
    internal int ObservedActionCount => ReadyKeys.Count + ReadyBagItems.Count;

    internal CareUnit? Recipient(CareRule rule) => rule.TargetsPet ? Pet : Player;

    internal bool Needs(CareRule rule) => Recipient(rule) is { Health.Current: > 0 } unit && (rule.UsesAura
        ? unit.Auras?.Contains(rule.AuraId) == false
        : unit.Resource(rule.Subject)?.Below(rule.BelowPercent) == true);

    internal string? ReadyKey(CareRule rule) => CanTrigger(rule) ? ReadyKeys.GetValueOrDefault(rule.Action) : null;

    internal bool CanUseBagItem(CareRule rule) => rule.IsConfigured && rule.Action.UsesBagItem &&
        CanTrigger(rule) && ReadyBagItems.GetValueOrDefault(rule.Action);

    internal bool CanActivate(CareRule rule) => rule.Action.UsesBagItem ? CanUseBagItem(rule) : ReadyKey(rule) is not null;

    private bool CanTrigger(CareRule rule) => Life == HuntLife.Alive && !Casting && rule.Allows(InCombat) && Needs(rule);

    internal CareResource? LivePetHealth => Pet?.Health is { Current: > 0 } health ? health : null;

    internal bool NeedsPlayerRest(CareRestSettings rest) =>
        Player.Health?.Below(rest.BelowHealth) == true || Player.Mana?.Below(rest.BelowMana) == true;

    internal bool ShouldRest(CareRestSettings rest) => Life == HuntLife.Alive && !InCombat && !Casting &&
        (NeedsPlayerRest(rest) || LivePetHealth?.Below(rest.BelowPetHealth) == true);
}

internal interface IHuntCareSession
{
    Task<HuntCareSnapshot> ReadCareAsync(CancellationToken token);
    async Task<HuntCareSnapshot?> ReadCareForRulesAsync(SkillGameSession session, CareRule[] rules,
        CareRestSettings? rest, CancellationToken token) => await ReadCareAsync(token).ConfigureAwait(false);
    async Task<HuntCareSnapshot?> ReadCareFeedbackAsync(SkillGameSession session, CareRule? rule, CareRestSettings? rest,
        CancellationToken token) => await ReadCareAsync(token).ConfigureAwait(false);
    Task<bool> TryCarePostureAsync(HuntCareSnapshot expected, CareRestSettings rest, bool sit, CancellationToken token);

    Task<bool> TryCareActionAsync(HuntCareSnapshot expected, CareRule rule, CancellationToken token);
}
