using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task LockedTargetApproachesBeforeCastingAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        foreach (var hunterMelee in new[] { false, true })
        {
            var enemy = FreeMonster("锁怪射程", 15, 34);
            var game = FreeGame(enemy);
            game.World = game.World with { HasActivePet = true };
            var nav = new FakeHuntNavigation();
            var settings = (hunterMelee ? HunterMeleeSettings(mode) : Settings with { Mode = mode }) with { PathRadius = 40 };
            var bot = FreeBot(game, new Clock(), nav, settings);
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), $"{mode} 先选中射程外的怪。");
            ConfirmTarget(game, enemy);
            game.FollowMovement = async (request, keepMoving, token) =>
            {
                Check(request.PreciseNavigation, $"{mode} 用 A* 接近锁定目标。");
                game.World = game.World with { Position = Position(new(.9m, 0, 0)) };
                Check(await keepMoving(game.World, token), $"{mode} 33.1 米仍继续走。");
                game.World = game.World with { Position = Position(new(1, 0, 0)) };
                Check(!await keepMoving(game.World, token), $"{mode} 正好 33 米时停步。");
                return HuntMove.Interrupted;
            };

            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.Count == 0, $"{mode} 距离超过 33 米时，就绪技能也不发键。");
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId]),
                $"{mode} 停在 33 米即可按已就绪的起手技能。");
        }
    }

    internal static async Task LockedTargetRechecksDistanceAfterTurningAsync()
    {
        foreach (var hunterMelee in new[] { false, true })
        {
            var enemy = FreeMonster("转向时移动的怪", 15, 33);
            var game = FreeGame(enemy);
            game.World = game.World with { HasActivePet = true };
            var settings = hunterMelee ? HunterMeleeSettings(HuntMode.Stationary) : Settings;
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), settings);
            await bot.TickAsync(default);
            ConfirmTarget(game, enemy);
            game.OnFace = () => game.World = game.World with
            {
                Target = game.World.Target with { Position = new HuntRoutePoint(33, 0, 1) }
            };

            await bot.TickAsync(default);
            Check(game.Spells.Count == 0 && game.Moves.Count == 0,
                "转向时目标的实际距离超出 33 米，须取消本次发键。");
        }
    }

    internal static async Task LockedTargetUsesStraightApproachWhenRouteIsBlockedAsync(bool blockedDuringWalk)
    {
        var original = FreeMonster("正在打的怪", 15, 28);
        var other = FreeMonster("旁边更近的怪", 15, 6);
        var targetPoint = new HuntRoutePoint(32.9m, 0, 3);
        var detour = new HuntRoutePoint(10, 6, 0);
        var game = FreeGame(original);
        var navigation = new FakeHuntNavigation
        {
            Local = (start, goal, _) => blockedDuringWalk
                ? GroundRoute(start, goal) with { Waypoints = [detour, goal] }
                : null
        };
        var bot = FreeBot(game, new Clock(), navigation);
        await bot.TickAsync(default);
        ConfirmTarget(game, original);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Spells.SequenceEqual([Opening.SpellId]),
            "先锁定并攻击原怪。");

        game.World = game.World with { Target = game.World.Target with { Position = targetPoint, Health = 85 } };
        game.Monsters = new(Scope, [original with { Position = targetPoint }, other]);
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            if (request.Route.Points.Contains(detour)) return HuntMove.Blocked;

            Check(await keepMoving(game.World, token), "原怪活着且超出三维施法距离时，继续接近。");
            game.World = game.World with { Position = Position(new(1, 0, 0)) };
            Check(!await keepMoving(game.World, token), "直线接近进入施法距离后停步。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);

        Check(navigation.LocalCalls.Single().Destinations.SequenceEqual([targetPoint]) &&
            game.Moves.Count == (blockedDuringWalk ? 2 : 1) &&
            game.Moves[^1].Route.Points.SequenceEqual([targetPoint]),
            "A* 无路或走路受阻后，直接朝锁定原怪的位置接近。");
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.World.Target.Id == original.Id,
            "直线接近期间保留原来锁定的活怪。");
    }

    internal static async Task BlockedApproachKeepsLockedTargetUntilDeathAsync()
    {
        var original = FreeMonster("未死亡的锁定怪", 15, 28);
        var other = FreeMonster("可选的近怪", 15, 6);
        var targetPoint = new HuntRoutePoint(36, 0, 0);
        var game = FreeGame(original);
        var clock = new Clock();
        var navigation = new FakeHuntNavigation { Local = (_, _, _) => null };
        var bot = FreeBot(game, clock, navigation, Settings with { Mode = HuntMode.Free, EnableLoot = false });
        await bot.TickAsync(default);
        ConfirmTarget(game, original);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]), "原怪已经开打，再模拟接近受阻。");

        game.World = game.World with { Target = game.World.Target with { Position = targetPoint } };
        game.Monsters = new(Scope, [original with { Position = targetPoint }, other]);
        game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Blocked);
        await bot.TickAsync(default);
        clock.Advance(1_000);
        await bot.TickAsync(default);
        clock.Advance(9_000);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.All(point => point != other.Position),
            "直线接近也受阻或超过停滞时间时，原怪活着就继续保留锁定。");

        game.World = game.World with { Target = game.World.Target with { Health = 0, Eligible = false } };
        game.Monsters = new(Scope, [other]);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemy]) &&
            game.FacedPoints.LastOrDefault() == other.Position,
            "原怪确认死亡后，才能选下一只怪。");
    }

    internal static async Task LockedTargetUsesLatestPositionWhenReplanFailsAsync()
    {
        var original = FreeMonster("移动中的锁定怪", 15, 28);
        var firstAim = new HuntRoutePoint(40, 0, 0);
        var latestAim = new HuntRoutePoint(44, 3, 0);
        var game = FreeGame(original);
        var clock = new Clock();
        var navigation = new FakeHuntNavigation
        {
            Local = (start, goal, _) => goal == firstAim ? GroundRoute(start, goal) : null
        };
        var bot = FreeBot(game, clock, navigation);
        await bot.TickAsync(default);
        ConfirmTarget(game, original);
        await bot.TickAsync(default);
        game.World = game.World with { Target = game.World.Target with { Position = firstAim } };
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            if (request.RefreshRoute is { } replan)
            {
                game.World = game.World with { Target = game.World.Target with { Position = latestAim } };
                clock.Advance(750);
                Check(await keepMoving(game.World, token), "原怪移动后仍需接近。");
                Check(replan(game.World.Position, false, token) is { Waypoints.Count: 0 },
                    "重算失败时结束原 A* 路线。");
                return HuntMove.Arrived;
            }

            Check(request.Route.Points.SequenceEqual([latestAim]), "直走使用同一只怪的最新位置。");
            game.World = game.World with { Position = Position(new(12, 0, 0)) };
            Check(!await keepMoving(game.World, token), "接近到三维施法距离后停步。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && navigation.LocalCalls.Count == 2 &&
            game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "A* 途中重算走不通后直接接近原怪。");
    }

    internal static async Task ChangedSelectionKeepsLivingEngagementAsync()
    {
        var original = FreeMonster("原先锁定的怪", 15, 18);
        var other = FreeMonster("客户端切中的怪", 15, 10);
        var game = FreeGame(original);
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(),
            Settings with { Mode = HuntMode.Free, EnableLoot = false });
        await bot.TickAsync(default);
        ConfirmTarget(game, original);
        await bot.TickAsync(default);

        ConfirmTarget(game, other);
        game.Monsters = new(Scope, [other]);
        game.Loot = LootFrame(original.Id, Start, null) with { TargetAlive = true };
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId]),
            "客户端选中了另一只怪且原怪未进候选名单时，按原怪 GUID 确认存活，继续保留原锁定。");

        game.Loot = null;
        game.Corpses[original.Id] = new(original.Position!.Value, false, false);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1 && game.FacedPoints.Last() == other.Position,
            "确认原怪尸体后可以接手客户端已经选中的新目标。");
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId, Opening.SpellId]), "确认新目标后施法。");
    }
}
