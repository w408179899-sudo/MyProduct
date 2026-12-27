using Wow.Core.Accounts;
using Wow.Core.Hunting;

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

internal sealed record RogueState(int Energy, int Maximum, int Points, long Health, long MaximumHealth, bool SliceActive)
{
    internal bool Stealthed { get; init; }
    internal uint? TargetCast { get; init; } = 0;
}
internal enum RogueAction { Unknown, Kick, Evade, Escape, Sprint, Gouge, Riposte, Shank, Slice, Expose, Finish, Backstab, Build, Attack }
internal readonly record struct RogueDecision(uint SpellId, RogueAction Action, string Reason, string Skipped,
    string? Preference = null);
internal sealed record RogueAdvice(SkillGameSession Session, Guid Target, RogueState State, uint SpellId)
{
    internal bool UtilityTrial { get; init; }
    internal bool Sequence { get; init; }
    internal bool GapThrow { get; init; }
    internal uint Tick { get; init; }
}

internal static class RoguePlanner
{
    internal static ConfiguredSkill[] BoundSkills(SkillCatalog catalog) => catalog.BoundPlayerSkills()
        .Where(skill => skill.SpellId != 2764 && !AccountAutomationSettings.IsStealth(skill.SpellId))
        .OrderBy(skill => Identify(skill) == RogueAction.Unknown ? int.MaxValue : (int)Identify(skill)).ToArray();

    // The catalog supplies the actual rank and binding. Custom ranks can have different IDs.
    internal static RogueAction Identify(ConfiguredSkill skill) => skill.Name.Trim() switch
    {
        "凿击" or "Gouge" => RogueAction.Gouge,
        "脚踢" or "Kick" => RogueAction.Kick,
        "闪避" or "Evasion" => RogueAction.Evade,
        "疾跑" or "Sprint" => RogueAction.Sprint,
        "破甲" or "Expose Armor" => RogueAction.Expose,
        "邪恶攻击" or "Sinister Strike" => RogueAction.Build,
        "刺骨" or "剔骨" or "Eviscerate" => RogueAction.Finish,
        "还击" or "Riposte" => RogueAction.Riposte,
        "刺击" or "Shank" => RogueAction.Shank,
        "切割" or "Slice and Dice" => RogueAction.Slice,
        "背刺" or "Backstab" => RogueAction.Backstab,
        _ => skill.SpellId switch
        {
            53 => RogueAction.Backstab,
            1776 or 1777 or 8629 or 11285 or 11286 => RogueAction.Gouge,
            1766 or 1767 or 1768 or 1769 => RogueAction.Kick,
            5277 => RogueAction.Evade,
            2983 => RogueAction.Sprint,
            8647 => RogueAction.Expose,
            20589 => RogueAction.Escape,
            MeleeStart.Spell => RogueAction.Attack,
            1752 or 1757 => RogueAction.Build,
            2098 or 6760 => RogueAction.Finish,
            14251 => RogueAction.Riposte,
            5171 => RogueAction.Slice,
            _ => RogueAction.Unknown
        }
    };

    internal static RogueDecision Choose(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> priority, RogueSettings rules,
        CombatPreferences style = default)
    {
        var original = ChooseConfigured(frame, priority, rules, style);
        if (style.Advice is { UtilityTrial: true } trial)
        {
            if (trial.Session != frame.Session || trial.Target != frame.Target || trial.State != frame.Rogue ||
                trial.Tick == 0 || unchecked(frame.GameTick - trial.Tick) > 500 ||
                !style.Enabled ||
                !priority.Any(skill => skill.SpellId == trial.SpellId && CanTrial(frame, skill, rules, style)))
                return original;
            return new(trial.SpellId, RogueAction.Unknown, "Unknown", "", "utility_trial");
        }
        if (style.Advice is { Sequence: true } sequence)
        {
            // Failed sequence advice must not be interpreted as the older two-point predictor.
            if (!MatchesSequence(frame, sequence) || sequence.SpellId == original.SpellId ||
                !SequenceCandidates(frame, priority, rules, style, original).Contains(sequence.SpellId)) return original;
            var action = Identify(priority.First(skill => skill.SpellId == sequence.SpellId));
            return new(sequence.SpellId, action, action.ToString(), "", "learned_sequence");
        }
        // Both the initial selection and the provider's final published frame pass here.
        // Never displace a reserved execute, opener, defensive ability, or an explicit wait.
        if (style.Advice is not { } advice || !style.Enabled || style.Finisher <= 0 ||
            frame.Session != advice.Session || frame.Target != advice.Target || frame.Rogue != advice.State ||
            original.Action != RogueAction.Build || !CanCompare(frame, priority, rules, out var builder, out var finisher) ||
            original.SpellId != builder || advice.SpellId != finisher) return original;
        return new(advice.SpellId, RogueAction.Finish, "Finish", "", "learned_finish");
    }

    internal static bool CanTrial(SkillCombatFrame frame, ConfiguredSkill skill, RogueSettings rules, CombatPreferences style) =>
        rules.Enabled && Identify(skill) == RogueAction.Unknown && style.SpentUtility?.Contains(skill.SpellId) != true &&
        frame.GameTick != 0 && frame.CanFight && frame.Target != Guid.Empty && !frame.GlobalCooldown &&
        frame.PlayerLife is not (HuntLife.Dead or HuntLife.Ghost) &&
        frame.Rogue is { Points: >= 0 and <= 5, Health: > 0 } &&
        frame.RangedStatus(skill.SpellId) is { Reason: SkillReadiness.Ready, BlockingCooldown: null } &&
        !frame.Cooldowns.IsDefault && !frame.Cooldowns.Any(c => c.Blocks(frame.GameTick, skill.SpellId, 0)) &&
        Available(frame, skill, rules, utilityTrial: true);

    private static bool MatchesSequence(SkillCombatFrame frame, RogueAdvice proposal) =>
        frame.Session == proposal.Session && frame.Target == proposal.Target &&
        SameSequenceState(proposal.State,frame.Rogue,frame.GameTick!=proposal.Tick) &&
        proposal.Tick != 0 && unchecked(frame.GameTick - proposal.Tick) <= 500;

    // Ordinary energy regeneration often occurs between the two publications.
    // Require identical features, including the full 20-energy estimate bucket.
    // Below 49 HP the older linear veto uses continuous energy, so keep it exact.
    private static bool SameSequenceState(RogueState? before, RogueState? after, bool advanced) =>
        before != null && after != null && (before==after ||
            advanced && before.Health>48 && after.Energy-before.Energy is 1 or 2 &&
            before.Energy/20==after.Energy/20 && after==before with {Energy=after.Energy});

    // Use only spells with a feedback path. The ordinary planner can still
    // recognize a custom rank by name without automatically authorizing a trial with it.
    private static RogueAction SequenceAction(uint spell) => spell switch
    {
        53 => RogueAction.Backstab,
        1752 or 1757 => RogueAction.Build,
        2098 or 6760 => RogueAction.Finish,
        14251 => RogueAction.Riposte,
        _ => RogueAction.Unknown
    };

    internal static bool CanThrowAcrossGap(SkillCombatFrame frame)
    {
        if (!frame.CanFight || frame.Busy || frame.BlockedByClaim || frame.PlayerLife is HuntLife.Dead or HuntLife.Ghost ||
            frame.TargetDistance is not { } range || !float.IsFinite(range) || range <= frame.MeleeReach ||
            frame.OpeningSkills?.GetValueOrDefault(2764u) is not { Reason: SkillReadiness.Ready, Key: { } key } ||
            string.IsNullOrWhiteSpace(key)) return false;
        // A published, usable melee action takes precedence over a geometric inference.
        foreach (var (spell, status) in frame.RangedReadiness)
            if (SequenceAction(spell) != RogueAction.Unknown && status.Reason == SkillReadiness.Ready) return false;
        return true;
    }

    internal static uint[] SequenceCandidates(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> priority,
        RogueSettings rules, CombatPreferences style) =>
        SequenceCandidates(frame, priority, rules, style, ChooseConfigured(frame, priority, rules, style));

    private static uint[] SequenceCandidates(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> priority,
        RogueSettings rules, CombatPreferences style, RogueDecision baseline)
    {
        if (!rules.Enabled || !style.Enabled || style.Finisher <= 0 || rules.DamagePerPoint <= 0 ||
            rules.BuilderCost <= 0 || rules.FinisherCost <= 0 || rules.FinishAt is < 1 or > 5 ||
            !frame.CanFight || frame.Busy || frame.BlockedByClaim || frame.Session.Player == Guid.Empty ||
            frame.Target == Guid.Empty || frame.PlayerLife is HuntLife.Dead or HuntLife.Ghost ||
            frame.PlayerHealth is not { Maximum: > 0 } hp || hp.Current > hp.Maximum || hp.Below(75) ||
            frame.GameTick == 0 || frame.Cooldowns.IsDefault || frame.TargetDistance is not (>= 0) || frame.TargetDistance > frame.MeleeReach ||
            frame.Rogue is not { Points: >= 1 and <= 4, Health: > 0 } s || s.Energy > s.Maximum ||
            s.Health > s.MaximumHealth || s.Health <= (long)rules.DamagePerPoint * s.Points ||
            baseline.Action is not (RogueAction.Build or RogueAction.Finish or RogueAction.Backstab)) return [];

        var candidates = new List<uint>(4);
        bool build = false, finish = false;
        foreach (var skill in priority)
        {
            var id = skill.SpellId;
            var action = Identify(skill);
            if (action is not (RogueAction.Build or RogueAction.Finish) && id is not (14251 or 53) || candidates.Contains(id) ||
                !Available(frame, skill, rules) || string.IsNullOrWhiteSpace(frame.ReadyKey(id)) ||
                frame.RangedStatus(id) is not { Reason: SkillReadiness.Ready, Distance: >= 0,
                    BlockingCooldown: null } status || status.Distance > frame.MeleeReach || frame.Cooldowns.Any(row => row.Blocks(frame.GameTick, id, 0))) continue;
            foreach (var other in candidates)
                if (string.Equals(frame.ReadyKey(id), frame.ReadyKey(other), StringComparison.OrdinalIgnoreCase)) return [];
            if (id == baseline.SpellId) candidates.Insert(0, id);
            else candidates.Add(id);
            build |= action == RogueAction.Build;
            finish |= action == RogueAction.Finish;
        }
        if (candidates.Count == 0 || candidates[0] != baseline.SpellId) return [];
        // A reactive strike is a short-lived alternative to building, never to a reserved finish.
        if (baseline.Action == RogueAction.Build && candidates.Contains(14251u))
            return [baseline.SpellId, 14251u];
        candidates.Remove(14251u);
        // Keep rear-only comparisons separate from ordinary builder vs finisher trials.
        if (candidates.Contains(53u) && baseline.Action is RogueAction.Build or RogueAction.Backstab)
        {
            var builder=candidates.FirstOrDefault(id=>SequenceAction(id)==RogueAction.Build);
            if(builder!=0) return baseline.SpellId==53 ? [53u,builder] : [baseline.SpellId,53u];
        }
        candidates.Remove(53u);
        return build && finish ? candidates.ToArray() : [];
    }

    internal static bool RecheckSequence(SkillCombatFrame expected, SkillCombatFrame observed,
        AccountSkillSettings configured, CombatPreferences style, uint spellId)
    {
        if (!configured.Enabled || style.Advice is not { Sequence: true } proposal || spellId != proposal.SpellId ||
            expected.GameTick != proposal.Tick || !MatchesSequence(expected, proposal) ||
            !MatchesSequence(observed, proposal)) return false;
        return SameSequenceOpportunity(expected,observed,configured,style,spellId);
    }

    // Apply the same comparison criteria to the configured action after its
    // ordinary input check. An ineligible control still runs as configured.
    internal static bool SameSequenceOpportunity(SkillCombatFrame expected, SkillCombatFrame observed,
        AccountSkillSettings configured, CombatPreferences style, uint alternative)
    {
        if (observed.Session != expected.Session || observed.Target != expected.Target ||
            !SameSequenceState(expected.Rogue,observed.Rogue,expected.GameTick!=observed.GameTick) ||
            unchecked(observed.GameTick-expected.GameTick)>500) return false;
        var before = SequenceCandidates(expected, configured.Priority, configured.Rogue, style);
        if (Array.IndexOf(before, alternative) <= 0) return false;
        var after = SequenceCandidates(observed, configured.Priority, configured.Rogue, style);
        return before.AsSpan().SequenceEqual(after) &&
            before.All(id => expected.ReadyKey(id) == observed.ReadyKey(id));
    }

    internal static bool CanCompare(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> priority, RogueSettings rules) =>
        CanCompare(frame, priority, rules, out _, out _);

    internal static bool CanCompare(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> priority, RogueSettings rules,
        out uint builder, out uint finisher)
    {
        builder = finisher = 0;
        if (!rules.Enabled || rules.DamagePerPoint <= 0 || rules.BuilderCost != 45 || rules.FinisherCost != 35 ||
            frame.BlockedByClaim || frame.Target == Guid.Empty ||
            frame.Rogue is not { } state || !RogueLearningModel.InWindow(state.Health, state.MaximumHealth, state.Points, state.Energy) ||
            state.Points >= rules.FinishAt ||
            state.Health <= (long)rules.DamagePerPoint * state.Points) return false;

        // Keep the configured finisher-before-builder order, ignoring only inactive utilities.
        foreach (var skill in priority)
        {
            var role = Identify(skill);
            if (finisher == 0 && role == RogueAction.Finish) finisher = skill.SpellId;
            else if (builder == 0 && role == RogueAction.Build)
            {
                if (finisher == 0) return false;
                builder = skill.SpellId;
            }
            else if (role != RogueAction.Attack && Available(frame, skill, rules)) return false;
        }
        return builder != 0 && finisher != builder && Ready(finisher) && Ready(builder);

        bool Ready(uint spell) => frame.ReadyKey(spell) is not null &&
            frame.RangedStatus(spell) is null or { Reason: SkillReadiness.Ready };
    }

    internal static int EnergyCost(RogueAction action, RogueSettings rules) => action switch
    {
        RogueAction.Finish => rules.FinisherCost,
        RogueAction.Build => rules.BuilderCost,
        RogueAction.Shank => rules.ShankCost,
        RogueAction.Riposte => 10,
        RogueAction.Gouge => 45,
        RogueAction.Kick or RogueAction.Expose or RogueAction.Slice => 25,
        _ => 0
    };

    // Both proposal and final input recheck use the same published combat state.
    private static bool Situation(SkillCombatFrame frame, uint id, RogueAction action, RogueState state, RogueSettings rules)
    {
        var hurt = frame.PlayerHealth is { Current: > 0 } hp && hp.Below(60);
        return action switch
        {
            RogueAction.Backstab => state.Points < 5 && frame.CanBackstab &&
                frame.RangedStatus(id) is { Reason: SkillReadiness.Ready, TargetedRange: true },
            RogueAction.Kick => state.TargetCast is > 0,
            RogueAction.Gouge => state.Points < 5 && state.Health > (long)rules.DamagePerPoint * (state.Points + 1) &&
                (state.TargetCast is > 0 || hurt || state.Energy < rules.RecoverBelow),
            RogueAction.Evade => hurt && frame.TargetDistance is >= 0 and <= MeleeStart.Reach,
            RogueAction.Sprint => frame.TargetDistance is > 15 and <= 40,
            RogueAction.Escape => frame.RangedStatus(id) is { Reason: SkillReadiness.Ready, Action.Requirements: > 0 }
                && frame.Effects?.Player?.Any(a => a.Harmful) == true,
            RogueAction.Expose => state.Points >= rules.FinishAt && state.Health >= rules.SliceHealth &&
                frame.Effects?.Target is { } auras && !auras.Any(a => a.SpellId == id),
            RogueAction.Attack => frame.MeleeStartKey is not null,
            // Unclassified actions need a verified targeted range. Self-only buttons cannot be inferred from readiness.
            RogueAction.Unknown => frame.RangedStatus(id) is { Reason: SkillReadiness.Ready, TargetedRange: true },
            _ => true
        };
    }

    // Record choices before applying the configured saving and priority rules.
    internal static bool Available(SkillCombatFrame frame, ConfiguredSkill skill, RogueSettings rules, bool utilityTrial = false)
    {
        var action = Identify(skill);
        return frame.Rogue is { } state && !frame.BlockedByClaim && !frame.Busy &&
            (action == RogueAction.Attack || frame.ReadyKey(skill.SpellId) is not null) &&
            ((utilityTrial && action == RogueAction.Unknown) || Situation(frame, skill.SpellId, action, state, rules)) &&
            frame.RangedStatus(skill.SpellId) is null or { Reason: SkillReadiness.Ready } &&
            state.Energy >= EnergyCost(action, rules) && action switch
            {
                RogueAction.Build => state.Points < 5,
                RogueAction.Finish => state.Points > 0,
                RogueAction.Slice => state.Points > 0 && !state.SliceActive && state.Health >= rules.SliceHealth,
                _ => true
            };
    }

    private static RogueDecision ChooseConfigured(SkillCombatFrame frame, IReadOnlyList<ConfiguredSkill> priority,
        RogueSettings rules, CombatPreferences style)
    {
        if (!frame.CanFight || frame.BlockedByClaim || frame.Target == Guid.Empty ||
            frame.Rogue is not { Health: > 0, Points: >= 0 and <= 5 } state)
            return new(0,default,"no_rogue_target","");
        if (frame.Busy) return new(0,default,frame.BusyReason.ToString()!, "");
        var execute = state.Points > 0 && state.Health <= (long)rules.DamagePerPoint * state.Points &&
            priority.Any(skill => Identify(skill) == RogueAction.Finish &&
                (frame.ReadyKey(skill.SpellId) is not null ||
                 frame.RangedUnavailableReason(skill.SpellId) == SkillReadiness.InsufficientResources));
        var earlyFinish = !execute && CanSpendEarly(state, rules, style);
        RogueDecision? deferredSlice = null;
        RogueDecision? alternateFinish = null;
        var waitingForBuilder = false;
        var skipped = new List<string>();
        // Reserve energy for a lethal finisher. Otherwise respect the account's ordered priority list.
        foreach (var skill in priority)
        {
            var action = Identify(skill);
            var cost = EnergyCost(action, rules);
            var skip = action switch
            {
                _ when style.SpentUtility?.Contains(skill.SpellId) == true => "already_attempted",
                _ when execute && action is not (RogueAction.Finish or RogueAction.Shank) => "reserve_execute",
                RogueAction.Backstab when !frame.CanBackstab => frame.TargetAspect is null ? "facing_unknown" : "not_behind",
                RogueAction.Unknown when frame.RangedStatus(skill.SpellId) is not { Reason: SkillReadiness.Ready }
                    => frame.RangedStatus(skill.SpellId)?.Reason.ToString() ?? "readiness_missing",
                RogueAction.Unknown when frame.RangedStatus(skill.SpellId) is { TargetedRange: false }
                    => "target_range_unverified",
                _ when !Situation(frame, skill.SpellId, action, state, rules) => "situation",
                RogueAction.Attack => null,
                RogueAction.Slice or RogueAction.Finish when state.Points == 0 => "no_points",
                RogueAction.Build when state.Points >= 5 => "point_cap",
                RogueAction.Shank when execute && state.Energy >= rules.FinisherCost => "reserve_execute",
                RogueAction.Shank when state.Energy > rules.RecoverBelow => "energy_above_threshold",
                RogueAction.Shank when
                    state.Energy - cost + rules.Refund > state.Maximum => "energy_overflow",
                RogueAction.Slice when state.SliceActive || state.Health < rules.SliceHealth => "slice_low_value",
                RogueAction.Finish when !execute && !earlyFinish && state.Points < rules.FinishAt => "pool_points",
                _ when state.Energy < cost => "energy",
                _ when frame.RangedStatus(skill.SpellId) is { Reason: not SkillReadiness.Ready } status => status.Reason.ToString(),
                _ when frame.ReadyKey(skill.SpellId) is null => "not_learned_or_unbound",
                _ => null
            };
            if (skip is null)
            {
                if (action == RogueAction.Build && skill.SpellId == 1757 &&
                    alternateFinish is { Preference: "energy_reserve" or "rank_finish" } spare)
                    return spare;
                // A short fight can favor direct damage up to 20% above the configured
                // Slice minimum. Never turn a ready buff into an idle tick.
                if (action == RogueAction.Slice && style.Enabled &&
                    state.Health < rules.SliceHealth + (long)rules.SliceHealth * (100 - style.Sustain - style.Duration) / 500)
                {
                    deferredSlice ??= new(skill.SpellId, action, action.ToString(), string.Join(",", skipped));
                    skipped.Add($"{skill.SpellId}:slice_short_fight");
                    continue;
                }
                return new(skill.SpellId, action, execute && action == RogueAction.Finish ? "execute" : action.ToString(),
                    string.Join(",", skipped), action == RogueAction.Finish && earlyFinish ? "early_finish" :
                        deferredSlice.HasValue ? "direct_damage" : null);
            }
            if (skip == "pool_points" && style.Enabled && alternateFinish is null &&
                frame.ReadyKey(skill.SpellId) is not null &&
                frame.RangedStatus(skill.SpellId) is null or { Reason: SkillReadiness.Ready })
            {
                var option = CanBridgeEnergyGap(state, rules, style) ? "energy_gap" :
                    TwoPointOption(skill.SpellId, state, rules, style);
                if (option is not null)
                    alternateFinish = new(skill.SpellId, action, "Finish", string.Join(",", skipped), option);
            }
            if (style.Enabled && action == RogueAction.Build && skip == "energy" &&
                (frame.ReadyKey(skill.SpellId) is not null ||
                 frame.RangedUnavailableReason(skill.SpellId) == SkillReadiness.InsufficientResources))
                waitingForBuilder = true;
            skipped.Add($"{skill.SpellId}:{skip}");
        }
        if (deferredSlice is { } buff) return buff;
        if (waitingForBuilder && alternateFinish is { Preference: "energy_gap" } finish) return finish;
        return new(0,default,"wait",string.Join(",", skipped));
    }

    // The two-point observations in docs/game-data/rogue.md cover this rank only.
    // Both actions must be ready. Covering the cost of a follow-up builder
    // allows the upper half of the observed range even for conservative styles.
    private static string? TwoPointOption(uint spell, RogueState state, RogueSettings rules, CombatPreferences style)
    {
        if (spell != 6760 || state.Points != 2 || style.Finisher == 0 ||
            rules.FinisherCost >= rules.BuilderCost || state.Energy < rules.BuilderCost ||
            state.Health > state.MaximumHealth / 5) return null;
        var limit = Math.Min(48, 2L * rules.DamagePerPoint * rules.FinishAt);
        var reserve = state.Energy >= rules.FinisherCost + rules.BuilderCost;
        var threshold = reserve ? limit * (400 + Willingness(style)) / 800 : limit * Willingness(style) / 400;
        if (state.Health > threshold) return null;
        return reserve ? "energy_reserve" : "rank_finish";
    }

    private static int Willingness(CombatPreferences style) =>
        2 * style.Finisher + style.Resource + (100 - style.Duration);

    // Only replace an idle tick. At three or more points a cheap finisher can
    // use the gap before the next builder, without displacing any ready action.
    private static bool CanBridgeEnergyGap(RogueState state, RogueSettings rules, CombatPreferences style)
    {
        if (!style.Enabled || style.Finisher == 0 || state.Points < 3 || state.Energy < rules.FinisherCost ||
            state.Energy >= rules.BuilderCost || state.Health > state.MaximumHealth / 6 ||
            state.Health > 2L * rules.DamagePerPoint * state.Points) return false;
        var saving = rules.BuilderCost - rules.FinisherCost;
        return rules.BuilderCost - state.Energy >= 1 + (saving - 1) * (400 - Willingness(style)) / 400;
    }

    // Only spend fewer points for a cheaper, immediately payable finisher near
    // the execute window. The estimate never exceeds the normal finish threshold.
    private static bool CanSpendEarly(RogueState state, RogueSettings rules, CombatPreferences style)
    {
        if (!style.Enabled || style.Finisher == 0 || rules.DamagePerPoint == 0 ||
            state.Points < 2 || state.Points >= rules.FinishAt || state.Energy < rules.FinisherCost ||
            rules.FinisherCost >= rules.BuilderCost) return false;
        var extra = Math.Min(rules.FinishAt - state.Points, state.Energy < rules.BuilderCost ? 2 : 1);
        var margin = (long)rules.DamagePerPoint * extra * Willingness(style) / 400;
        return state.Health <= (long)rules.DamagePerPoint * state.Points + margin;
    }
}
