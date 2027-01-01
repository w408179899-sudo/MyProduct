using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Core.Skills;

internal sealed record StatusSkill(uint SpellId, string Name, CareTiming Timing = CareTiming.Always, uint AuraId = 0)
{
    internal uint AuraFor(uint effectiveSpell) => AuraId == 0 ? effectiveSpell : AuraId;

    internal uint? MatchBound(IEnumerable<uint> bound, IReadOnlyDictionary<uint, string> names)
    {
        if (bound.Contains(SpellId)) return SpellId;
        var name = names.GetValueOrDefault(SpellId) ?? Name;
        var matches = bound.Where(id => names.GetValueOrDefault(id) == name).Distinct().Take(2).ToArray();
        return matches is [var match] ? match : null;
    }

    internal bool Allows(bool inCombat) => Timing == CareTiming.Always || inCombat == (Timing == CareTiming.InCombat);
}

internal sealed record StatusSkillAction(uint SpellId, uint AuraId, string Key, bool Ready);

internal sealed record StatusSkillFrame(SkillGameSession Session, HuntLife Life, bool InCombat, bool Casting,
    ImmutableHashSet<uint> Auras, ImmutableDictionary<uint, StatusSkillAction> Bindings)
{
    internal StatusSkillAction? ReadyAction(StatusSkill skill) => Life == HuntLife.Alive && !Casting && skill.Allows(InCombat) &&
        Bindings.GetValueOrDefault(skill.SpellId) is { Ready: true } action && !Auras.Contains(action.AuraId) ? action : null;
}

internal sealed record CityBuffState(SkillGameSession Session, HuntLife Life, bool InCombat, ImmutableHashSet<uint>? Auras);

internal interface ICityBuffSession
{
    Task<CityBuffState?> ReadCityBuffsAsync(CancellationToken token);
}

internal sealed record StatusAuraFeedback(SkillGameSession Session, HuntLife Life, ImmutableHashSet<uint> Auras);

internal interface IStatusSkillSession
{
    Task<StatusAuraFeedback?> ReadStatusFeedbackAsync(CancellationToken token);
    Task<StatusSkillFrame?> ReadStatusAsync(CancellationToken token);
    Task<bool> TryStatusSkillAsync(StatusSkillFrame expected, StatusSkill skill, StatusSkillAction action, CancellationToken token);
}
