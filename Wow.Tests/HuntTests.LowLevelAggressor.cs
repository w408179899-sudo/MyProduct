using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FreeHuntClearsLowAggressorAsync(decimal distance, bool aggressive, bool clearFirst)
    {
        var (game, original, low) = LowAggressorScenario(distance, aggressive);
        var bot = LowAggressorBot(game);

        await bot.TickAsync(default);
        var expected = clearFirst ? low : original;
        Check(game.FacedPoints.SequenceEqual([expected.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            $"原目标与 17 级怪相距 {distance} 米，主动状态 {aggressive}，应先选 {expected.Name}。");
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

    private static HuntController LowAggressorBot(Fake game, FakeHuntNavigation? nav = null) =>
        FreeBot(game, new Clock(), nav ?? new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, EnableLoot = false });
}
