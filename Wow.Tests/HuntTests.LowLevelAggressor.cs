using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FreeHuntClearsLowAggressorAsync(decimal distance, bool aggressive, bool clearFirst, int level = 17)
    {
        var (game, original, low) = LowAggressorScenario(distance, aggressive);
        low = low with { Level = level, Name = $"{level} 级怪" };
        game.Monsters = new(Scope, [original, low]);
        var bot = LowAggressorBot(game);

        await bot.TickAsync(default);
        var expected = clearFirst ? low : original;
        Check(game.FacedPoints.SequenceEqual([expected.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            $"原目标与 {level} 级怪相距 {distance} 米，主动状态 {aggressive}，应先选 {expected.Name}。");
        ConfirmTarget(game, expected);
        if (game.World.TargetDistance > 30)
        {
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                game.World = game.World with { Position = Position(new(2, 0, 0)) };
                Check(!await keepMoving(game.World, token), "接近到 30 码内才停步。");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.Count == 0, "低级主动怪也需先接近再起手。");
        }
        await bot.TickAsync(default);
        Check(game.World.Target.Id == expected.Id && game.Spells.SequenceEqual([Opening.SpellId]) && bot.State == HuntState.Fight,
            "角色还未被攻击时，也能对场景要求的首选目标实际发出攻击技能。");
    }

    internal static async Task FreeHuntDoesNotSeekIsolatedLowAggressorAsync()
    {
        var (game, _, low) = LowAggressorScenario(18, aggressive: true);
        game.Monsters = new(Scope, [low]);
        var bot = LowAggressorBot(game);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 0 && game.FacedPoints.Count == 0, "没有受影响的合格目标时不主动选择单独的低级怪。");
    }

    internal static async Task FreeHuntReconsidersOriginalAfterLowAggressorAsync(bool originalRemains)
    {
        var (game, original, low) = LowAggressorScenario(18, aggressive: true);
        var bot = LowAggressorBot(game);
        await bot.TickAsync(default);
        Check(game.FacedPoints.Single() == low.Position, "先选低级主动怪。");
        ConfirmTarget(game, low);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 1, "开始攻击低级主动怪后才模拟击杀。");
        game.World = game.World with { Target = game.World.Target with { Health = 0, Eligible = false } };
        var next = originalRemains ? original : FreeMonster("新出现的合格怪", 20, 16);
        game.Monsters = new(Scope, [next, low]);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 2 && game.FacedPoints.LastOrDefault() == next.Position,
            "确认低级怪死亡后，即使附近快照还保留它，也应选择原目标或接替目标。");
        ConfirmTarget(game, next);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 2, "锁定确认也应忽略已经证实死亡的低级怪。");
    }

    internal static async Task FreeHuntRechecksLateLowAggressorAsync(bool afterTab)
    {
        var (game, original, low) = LowAggressorScenario(18, aggressive: true);
        game.Monsters = new(Scope, [original]);
        var bot = LowAggressorBot(game);
        if (afterTab)
        {
            await bot.TickAsync(default);
            ConfirmTarget(game, original);
            game.Monsters = new(Scope, [original, low]);
        }
        else game.OnFace = () => game.Monsters = new(Scope, [original, low]);

        await bot.TickAsync(default);
        Check(game.Spells.Count == 0 && (afterTab || game.Inputs.Count == 0), "低级主动怪进入范围时取消对原目标的选怪或开打。");
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == low.Position, "复核到低级主动怪后优先选它。");
    }

    internal static async Task FreeHuntUsesSafeAlternativeWhenLowAggressorIsUnreachableAsync()
    {
        var (game, original, low) = LowAggressorScenario(18, aggressive: true);
        var alternative = FreeMonster("圈外备选", 20, 38) with { Position = new(38, -12, 0) };
        game.Monsters = new(Scope, [original, low, alternative]);
        var nav = new FakeHuntNavigation
        {
            Direct = (_, point) => point != low.Position,
            Local = (start, point, _) => point == low.Position ? null : GroundRoute(start, point)
        };
        await LowAggressorBot(game, nav).TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([alternative.Position!.Value]) && game.Inputs.Count == 1,
            "清不了低级主动怪时换一个安全可打的目标。");
    }

    private static (Fake Game, NearbyMonster Original, NearbyMonster Low) LowAggressorScenario(decimal distance, bool aggressive)
    {
        var original = FreeMonster("原本的 20 级怪", 20, 24);
        var low = FreeMonster("低于等级下限的怪", 17, 24, aggressive) with { Position = new(24, distance, 0) };
        var game = FreeGame(original, low);
        game.World = game.World with { PlayerLevel = 20 };
        return (game, original, low);
    }

    internal static async Task OpeningRecheckAsync(bool group, bool moving, bool enabled = true)
    {
        var (game, original, low) = LowAggressorScenario(16, aggressive: true);
        if (moving) original = original with { Position = new(32, 0, 0) };
        low = low with { Position = new(original.Position!.Value.X, 16, 0) };
        game.Monsters = new(Scope, [original]);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, EnableLoot = false,
            MonsterAvoidance = new() { GroupAvoidance = group && enabled, LowAggressorPriority = !group && enabled }
        });
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "先锁定安全目标。");
        ConfirmTarget(game, original);
        var changed = false;
        void Change()
        {
            changed = true;
            game.Monsters = group
                ? new(Scope, [original, low, low with { Id = Guid.NewGuid(), Position = new(low.Position!.Value.X, 17, 0) }])
                : new(Scope, [original, low]);
        }
        if (moving)
        {
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                Change();
                clock.Advance(750);
                Check(!await keepMoving(game.World, token), "接近时环境变化必须停步。");
                return HuntMove.Interrupted;
            };
        }
        else game.WorldRead = _ =>
        {
            if (bot.State == HuntState.Fight && !changed) Change();
            return Task.FromResult(game.World);
        };
        await bot.TickAsync(default);
        Check(changed, "必须走到锁定后的移动或出手阶段。");
        Check(game.Spells.Count == (enabled ? 0 : 1), "出手前必须遵循对应避让开关。");
        if (!enabled) return;
        game.WorldRead = null;
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0, "不能继续攻击旧目标。");
        if (!group) Check(game.FacedPoints.Last() == low.Position, "应改选需要先清的主动怪。");
    }

    internal static async Task HunterOpeningRecheckAsync(bool defending, bool missing)
    {
        var (game, original, low) = LowAggressorScenario(16, true);
        original = original with { Position = new(2, 0, 0) };
        low = low with { Position = new(2, 16, 0) };
        game.Monsters = new(Scope, [original]);
        game.World = game.World with { HasActivePet = true };
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), HunterMeleeSettings(HuntMode.Free));
        await bot.TickAsync(default);
        ConfirmTarget(game, original);
        game.Combat = game.Combat with { Attack = new(0, 2, "D7"), HunterRange = HunterRange.Pending };
        var changed = false;
        game.OnCombatRead = () =>
        {
            changed = true;
            game.Monsters = new(Scope, [original, low]);
            if (defending) game.World = game.World with { Target = game.World.Target with { Defending = true } };
            if (missing) game.CurrentMonsterRead = _ => Task.FromResult<HuntMonsters?>(null);
        };
        await bot.TickAsync(default);
        Check(changed, "必须在确认目标后进入近战起手判断。");
        Check(defending ? game.Spells.SequenceEqual([6603u]) : game.Spells.Count == 0,
            "猎人普攻前复核先清、同会话快照和自卫状态。");
        if (!missing) return;
        game.OnCombatRead = null;
        game.CurrentMonsterRead = null;
        game.Monsters = new(Scope, [original]);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([6603u]), "恢复安全快照后只启动一次普攻。");
    }

    private static HuntController LowAggressorBot(Fake game, FakeHuntNavigation? nav = null) =>
        FreeBot(game, new Clock(), nav ?? new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, EnableLoot = false });
}
