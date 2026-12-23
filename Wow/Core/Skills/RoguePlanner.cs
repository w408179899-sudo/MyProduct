namespace Wow.Core.Skills;

internal sealed record RogueSettings
{
    public bool Enabled { get; init; }
    public int FinishAt { get; init; } = 4;
    public int DamagePerPoint { get; init; } = 6;
    public int RecoverBelow { get; init; } = 60;
    public int Refund { get; init; } = 40;
    public int SliceHealth { get; init; } = 150;
    public int BuilderCost { get; init; } = 45;
    public int FinisherCost { get; init; } = 35;
    public int ShankCost { get; init; }
    public RogueSettings Normalize() => this with
    {
        FinishAt = Math.Clamp(FinishAt,1,5), DamagePerPoint = Math.Clamp(DamagePerPoint,0,100000),
        RecoverBelow = Math.Clamp(RecoverBelow,0,200), Refund = Math.Clamp(Refund,0,200),
        SliceHealth = Math.Clamp(SliceHealth,1,10000000), BuilderCost = Math.Clamp(BuilderCost,0,200),
        FinisherCost = Math.Clamp(FinisherCost,0,200), ShankCost = Math.Clamp(ShankCost,0,200)
    };
}

internal sealed record RogueState(int Energy, int Maximum, int Points, long Health, long MaximumHealth, bool SliceActive);
internal enum RogueAction { Unknown, Riposte, Shank, Slice, Finish, Build }
internal readonly record struct RogueDecision(uint SpellId, RogueAction Action, string Reason, string Skipped);

internal static class RoguePlanner
{
    internal static ConfiguredSkill[] BoundSkills(SkillCatalog catalog) => catalog.Learned
        .Where(skill => !skill.Pet && catalog.Slots.Any(slot => !slot.PetBar && slot.Kind == SkillBarActionKind.Spell &&
            slot.Id == skill.SpellId && !slot.Keys.IsDefaultOrEmpty))
        .Select(skill => new ConfiguredSkill(skill.SpellId, skill.Name))
        .Where(skill => Identify(skill) != RogueAction.Unknown).OrderBy(Identify).DistinctBy(skill => skill.SpellId).ToArray();

    // The catalog supplies the actual rank and binding. Custom ranks can have different IDs.
    internal static RogueAction Identify(ConfiguredSkill skill) => skill.SpellId switch
    {
        1752 => RogueAction.Build,
        2098 => RogueAction.Finish,
        14251 => RogueAction.Riposte,
        5171 => RogueAction.Slice,
        _ => skill.Name switch
        {
            "邪恶攻击" or "Sinister Strike" => RogueAction.Build,
            "刺骨" or "剔骨" or "Eviscerate" => RogueAction.Finish,
            "还击" or "Riposte" => RogueAction.Riposte,
            "刺击" or "Shank" => RogueAction.Shank,
            "切割" or "Slice and Dice" => RogueAction.Slice,
            _ => RogueAction.Unknown
        }
    };

    internal static RogueDecision Choose(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> priority, RogueSettings rules)
    {
        if (!frame.CanFight || frame.BlockedByClaim || frame.Target == Guid.Empty ||
            frame.Rogue is not { Health: > 0, Points: >= 0 and <= 5 } state)
            return new(0,default,"no_rogue_target","");
        if (frame.Busy) return new(0,default,frame.BusyReason.ToString()!, "");
        var execute = state.Points > 0 && state.Health <= (long)rules.DamagePerPoint * state.Points &&
            priority.Any(skill => Identify(skill) == RogueAction.Finish &&
                (frame.ReadyKey(skill.SpellId) is not null ||
                 frame.RangedUnavailableReason(skill.SpellId) == SkillReadiness.InsufficientResources));
        var skipped = new List<string>();
        // Reserve energy for a lethal finisher. Otherwise respect the account's ordered priority list.
        foreach (var skill in priority)
        {
            var action = Identify(skill);
            var cost = action switch
            {
                RogueAction.Finish => rules.FinisherCost,
                RogueAction.Build => rules.BuilderCost,
                RogueAction.Shank => rules.ShankCost,
                RogueAction.Riposte => 10,
                RogueAction.Slice => 25,
                _ => 0
            };
            var skip = action switch
            {
                RogueAction.Unknown => "unsupported",
                RogueAction.Slice or RogueAction.Finish when state.Points == 0 => "no_points",
                RogueAction.Build when state.Points >= 5 => "point_cap",
                RogueAction.Build or RogueAction.Slice or RogueAction.Riposte when execute => "reserve_execute",
                RogueAction.Shank when execute && state.Energy >= rules.FinisherCost => "reserve_execute",
                RogueAction.Shank when state.Energy > rules.RecoverBelow => "energy_above_threshold",
                RogueAction.Shank when
                    state.Energy - cost + rules.Refund > state.Maximum => "energy_overflow",
                RogueAction.Slice when state.SliceActive || state.Health < rules.SliceHealth => "slice_low_value",
                RogueAction.Finish when !execute && state.Points < rules.FinishAt => "pool_points",
                _ when state.Energy < cost => "energy",
                _ when frame.RangedStatus(skill.SpellId) is { Reason: not SkillReadiness.Ready } status => status.Reason.ToString(),
                _ when frame.ReadyKey(skill.SpellId) is null => "not_learned_or_unbound",
                _ => null
            };
            if (skip is null)
                return new(skill.SpellId,action,execute && action == RogueAction.Finish ? "execute" : action.ToString(),
                    string.Join(",", skipped));
            skipped.Add($"{skill.SpellId}:{skip}");
        }
        return new(0,default,"wait",string.Join(",", skipped));
    }
}
