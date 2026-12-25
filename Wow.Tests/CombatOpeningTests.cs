using System.Collections.Immutable;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static class CombatOpeningTests
{
    internal static async Task PreferenceAsync()
    {
        ConfiguredSkill arcane = new(3044, "奥术射击"), sting = new(1978, "毒蛇钉刺"), last = new(5116, "震荡射击");
        var plan = new AccountSkillSettings
        {
            Enabled = true, OpeningEnabled = true, Opening = [arcane, sting, last], Priority = [sting, last]
        };
        var style = new CombatPreferences(true, Opener: 100);
        var target = Guid.NewGuid();
        var ready = new SkillCombatFrame(new(1, 2, 3, Guid.NewGuid()), target, true, 1000, 0, 0, 0, 0, 0, 0, false, [],
            plan.Opening.ToImmutableDictionary(s => s.SpellId, s => (string?)s.Name))
        {
            HunterRange = HunterRange.InRange,
            ShotRanges = plan.Opening.ToImmutableDictionary(s => s.SpellId, _ => HunterRange.InRange),
            OpeningSkills = plan.Opening.ToImmutableDictionary(s => s.SpellId,
                s => new OpeningSkillStatus(s.Name, SkillReadiness.Ready)),
            RangedReadiness = plan.Opening.ToImmutableDictionary(s => s.SpellId,
                _ => new RangedSkillStatus(SkillReadiness.Ready, 25))
        };
        SkillCombatFrame Cooling(uint tick)
        {
            var cooldown = new SkillCooldown(arcane.SpellId, 0, 0, 1173, 100, 6000, 0, 0, 0);
            return ready with
            {
                GameTick = tick, Cooldowns = [cooldown], Keys = ready.Keys.Remove(arcane.SpellId),
                OpeningSkills = ready.OpeningSkills.SetItem(arcane.SpellId, new(null, SkillReadiness.Cooldown)),
                RangedReadiness = ready.RangedReadiness.SetItem(arcane.SpellId, new(SkillReadiness.Cooldown, 25, cooldown))
            };
        }
        var cooling = Cooling(1000);
        var logger = new InMemoryAppLogger();
        var game = new Session();
        SkillRotation Rotation(AccountSkillSettings settings, CombatPreferences preference) =>
            new(settings, game, logger, huntOpening: true) { CombatStyle = preference };
        var rotation = Rotation(plan, style);
        await Rotation(plan, default).TickAsync(cooling, default);
        await Rotation(plan, style with { Opener = 50 }).TickAsync(cooling, default);
        await Rotation(plan, style with { Opener = 51 }).TickAsync(cooling, default);
        await Rotation(plan with { Priority = [last, sting] }, style).TickAsync(cooling, default);
        await Rotation(plan with { Rogue = new() { Enabled = true } }, style).TickAsync(cooling, default);
        await rotation.TickAsync(Cooling(5100), default);
        await rotation.TickAsync(cooling, default, allowPriority: false);
        await rotation.TickAsync(cooling, default, melee: true);
        await rotation.TickAsync(cooling with { GlobalCooldown = true }, default);
        await rotation.TickAsync(cooling with { BlockedByClaim = true }, default);
        await rotation.TickAsync(cooling with { ShotRanges = cooling.ShotRanges.Remove(sting.SpellId) }, default);
        await rotation.TickAsync(cooling with { RangedReadiness = cooling.RangedReadiness.Remove(arcane.SpellId) }, default);
        await rotation.TickAsync(cooling, default, allowedSpells: new HashSet<uint> { arcane.SpellId });
        await rotation.TickAsync(cooling, default, beforeOpeningInput: _ => Task.FromResult(false));
        Check(game.Sent.Count == 0, "开启偏好不能越过短冷却、顺序、射程或输入复核。");
        game.Accept = false;
        await rotation.TickAsync(cooling, default);
        Check(!rotation.HasPendingAction, "发键被拦截不能消耗起手。");
        game.Accept = true;
        await rotation.TickAsync(cooling, default);
        Check(game.Sent.SequenceEqual([1978u]) && rotation.HasPendingAction, "长冷却期间应先释放已就绪的下一项主攻技能。");
        await rotation.TickAsync(cooling with { GlobalCooldown = true }, default);
        Check(game.Sent.Count == 1 && rotation.HasPendingAction, "没有本次技能反馈时不得改选。");
        await ConfirmAsync(sting, 1100);
        var onlySting = cooling with { OpeningSkills = cooling.OpeningSkills!.Remove(last.SpellId) };
        Check(!rotation.HasReadyOpening(onlySting) && rotation.HasReadyOpening(onlySting with { Target = Guid.NewGuid() }),
            "提前释放的技能只从当前锁定的剩余起手里移除。");
        await rotation.TickAsync(Cooling(3000), default);
        Check(game.Sent.Count == 1 && !rotation.HasPendingAction, "同次锁定不重复提前释放。");
        await rotation.TickAsync(ready with { GameTick = 6100 }, default);
        await ConfirmAsync(arcane, 6200);
        await rotation.TickAsync(ready with { GameTick = 8000 }, default);
        Check(game.Sent.SequenceEqual([1978u, 3044u, 5116u]), "恢复冷却中的原起手，接续未释放的其余起手。");
        Check(logger.Entries.Count(e => e.EventName == "skill.opening.advanced" &&
            Equals(e.Fields.GetValueOrDefault("remainingMs"), 5100u)) == 1, "仅实际提前提交后记录一次冷却时长。");
        await rotation.TickAsync(ready with { Target = Guid.NewGuid() }, default);
        Check(game.Sent.Last() == 3044u && game.Sent.Count == 4, "换目标后原起手已就绪，仍按配置顺序。");
        Check(logger.Entries.Any(e => e.EventName == "skill.cast.confirmed" &&
            Equals(e.Fields.GetValueOrDefault("targetId"), target) && Equals(e.Fields.GetValueOrDefault("opening"), true)),
            "起手确认日志可按目标关联。");

        async Task ConfirmAsync(ConfiguredSkill spell, uint tick) =>
            await rotation.TickAsync(ready with
            {
                GameTick = tick, GlobalCooldown = true,
                Cooldowns = [new(spell.SpellId, 0, 0, 0, 0, 0, 133, tick, 1500)]
            }, default);

        static void Check(bool valid, string message)
        {
            if (!valid) throw new Exception(message);
        }
    }

    private sealed class Session : ISkillCombatSession
    {
        internal readonly List<uint> Sent = [];
        internal bool Accept = true;
        public Task<SkillCombatFrame> ReadAsync(CancellationToken token) => throw new Exception("不应额外读取。");
        public Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected, uint spellId,
            CancellationToken token, bool opening = false, bool melee = false, CombatPreferences style = default,
            Func<SkillCombatFrame, bool>? confirmCast = null)
        {
            if (confirmCast?.Invoke(expected) == false) return Task.FromResult<SkillCombatFrame?>(null);
            if (!opening || melee || expected.OpeningKey(spellId) is null) throw new Exception("需要原起手发键复核。");
            if (Accept) Sent.Add(spellId);
            return Task.FromResult<SkillCombatFrame?>(Accept ? expected : null);
        }
    }
}
