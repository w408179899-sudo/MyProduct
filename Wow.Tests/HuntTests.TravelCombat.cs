using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FreeHuntFindsTargetDuringStartupTravelAsync()
    {
        var clock = new Clock();
        var game = FreeGame();
        var badLevel = FreeMonster("等级过高", 19, 25);
        var outsideRange = FreeMonster("锁怪距离外", 15, 56);
        var blocked = FreeMonster("到不了的近怪", 15, 27);
        var target = FreeMonster("寻路中出现的合格怪", 15, 29);
        var start = new FreeHuntStart(Scope.Map, new(90, 0, 0));
        var nav = new FakeHuntNavigation
        {
            Direct = (_, destination) => destination != blocked.Position,
            Local = (from, destination, _) => destination == blocked.Position ? null : GroundRoute(from, destination)
        };
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Free, EnableLoot = false, TargetAcquireDistance = 30, FreeHunt = new() { Start = start }
        });
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            Check(request.PreciseNavigation && request.Route.Points[^1] == start.Point &&
                await keepMoving(game.World, token), "启动时没有目标，先走往保存的挂机起点。");
            game.World = game.World with { Position = Position(new(20, 0, 0)) };
            game.Monsters = new(Scope, [badLevel, outsideRange, blocked]);
            clock.Advance(750);
            Check(await keepMoving(game.World, token), "沿途出现不合等级、超锁怪距离或无路可达的怪时继续走。");
            game.Monsters = new(Scope, [badLevel, outsideRange, blocked, target]);
            clock.Advance(750);
            Check(!await keepMoving(game.World, token), "后续扫描发现可打目标，应中断起点路线。");
            return HuntMove.Interrupted;
        };

        await bot.TickAsync(default);
        Check(game.World.Position.Point != start.Point && game.Inputs.Count == 0, "先松开移动，再选目标。");
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Single() == target.Position &&
            nav.StartCalls == 1, "起点未到也立刻选中途目标，不受起点重试时间限制。");
        ConfirmTarget(game, target);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && game.Spells.Count == 1, "确认目标后在途中实际进入技能流程。");
        game.World = game.World with { Target = game.World.Target with { Health = 0 } };
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.Moves[^1].PreciseNavigation &&
            game.Moves[^1].Route.Points[^1] == start.Point && game.World.Position.Point == start.Point,
            "途中打完且附近没有其他可打的怪时，从交战位置继续回同一个配置中心。");
    }

    internal static async Task ReviveReturnSearchesBeforeAndDuringTravelAsync()
    {
        foreach (var mode in new[] { HuntMode.Stationary, HuntMode.Path })
        foreach (var appearsWhileMoving in new[] { false, true })
        {
            var clock = new Clock();
            var game = FreeGame();
            var target = FreeMonster("复活后的普通怪", 15, 9);
            var foreign = FreeMonster("已有他人归属", 15, 5) with { Tapped = true };
            var first = new HuntRoutePoint(70, 0, 0);
            var route = new HuntRouteSettings { MapId = Scope.Map, Points = [first, new(90, 0, 0)] };
            var plannedStarts = new List<HuntRoutePoint>();
            var navigation = new FakeHuntNavigation
            {
                Near = (position, goal, _) =>
                {
                    plannedStarts.Add(position.Point);
                    return GroundRoute(position, goal);
                }
            };
            var bot = new HuntController(Settings with
            {
                Mode = mode, ReviveRoute = route, HuntRoute = route, EnableLoot = false, PathRadius = 40,
                StationaryRadius = 40
            }, game, NoOpAppLogger.Instance, [], [], clock, navigation);
            game.World = game.World with { Life = HuntLife.Dead };
            await bot.TickAsync(default);
            game.World = game.World with { Life = HuntLife.Alive };
            game.Monsters = new(Scope, appearsWhileMoving ? [foreign] : [foreign, target]);
            if (appearsWhileMoving)
            {
                game.FollowMovement = async (request, keepMoving, token) =>
                {
                    Check(request is { PreciseNavigation: true } && request.Route.Points.Single() == first &&
                        await keepMoving(game.World, token),
                        $"{mode} 周围只有被占的怪时，开始走复活路线首点。");
                    game.World = game.World with { Position = Position(new(3, 0, 0)) };
                    game.Monsters = new(Scope, [foreign, target]);
                    clock.Advance(750);
                    Check(!await keepMoving(game.World, token), $"{mode} 回程途中发现普通合格怪时停步。");
                    return HuntMove.Interrupted;
                };
                await bot.TickAsync(default);
                Check(game.Inputs.Count == 0 && bot.State == HuntState.ReviveReturn, "移动结束后再执行选怪。");
                game.FollowMovement = null;
            }

            await bot.TickAsync(default);
            var travelAttempts = appearsWhileMoving ? 1 : 0;
            Check(game.Moves.Count == travelAttempts && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) &&
                game.FacedPoints.Single() == target.Position, $"{mode} 优先选怪，复活路线索引尚未推进。");
            ConfirmTarget(game, target);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.Count == 1, $"{mode} 在回程恢复前接管普通目标的战斗。");
            ClearTarget(game);
            var gamePositionBeforeResume = game.World.Position.Point;
            await bot.TickAsync(default);
            Check(game.Moves.Count == travelAttempts + 1 && game.Moves[^1] is { PreciseNavigation: true } move &&
                move.Route.Points.Single() == first && plannedStarts.Last() == gamePositionBeforeResume,
                $"{mode} 战斗结束后继续走尚未完成的复活路线首点。");
        }
    }

    internal static async Task FreeHuntSkipsRecordedRoutesAfterRevivalAsync(bool hasCenter)
    {
        var start = new HuntRoutePoint(90, 0, 0);
        var patrol = new HuntRoutePoint(110, 45, 0);
        var revive = new HuntRoutePoint(200, 75, 0);
        var game = FreeGame();
        var plannedStarts = new List<HuntRoutePoint>();
        var navigation = new FakeHuntNavigation
        {
            Start = (from, destination) =>
            {
                plannedStarts.Add(from.Point);
                return GroundRoute(from, destination);
            }
        };
        var bot = FreeBot(game, new Clock(), navigation, Settings with
        {
            Mode = HuntMode.Free,
            FreeHunt = new() { Start = hasCenter ? new(Scope.Map, start) : null },
            HuntRoute = new() { MapId = Scope.Map, Points = [patrol] },
            ReviveRoute = new() { MapId = Scope.Map, Points = [revive] }
        });

        await bot.TickAsync(default);
        Check(hasCenter ? game.Moves.Single().Route.Points.Single() == start : bot.State == HuntState.Explore,
            "有中心时沿 A* 回中心，无中心时按自由打怪规则探索。");

        game.World = game.World with { Life = HuntLife.Ghost, Corpse = Position(Point3), Position = Position(Start) };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Moves.Last().Route.Points.Single() == Point3 &&
            game.Inputs.SequenceEqual([HuntInput.ReclaimCorpse]), "自由挂机仍需走到尸体并尝试复活。");

        game.World = game.World with { Life = HuntLife.Alive, Corpse = null };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Acquire && navigation.StartCalls == (hasCenter ? 2 : 1) && game.Moves.Count == 2,
            "自由挂机确认复活后不规划录制路线。");
        await bot.TickAsync(default);
        Check(game.Moves.Count == 3 && game.Moves[^1].Route.Points.All(point => point != patrol && point != revive),
            "自由挂机复活后跳过保存的巡逻和复活路径。");
        if (hasCenter)
        {
            Check(plannedStarts.Count == 3 && plannedStarts[^1] == Point3 &&
                game.Moves[^1].Route.Points.Single() == start && game.World.Position.Point == start,
                "复活后附近没怪时，从实际复活位置直接规划回中心。");
        }
        else
        {
            Check(bot.State == HuntState.Explore && navigation.StartCalls == 1 &&
                navigation.LocalCalls[^1].Position.Point == Point3, "无中心时从实际复活位置继续探索。");
        }
    }

    private static void ConfirmTarget(Fake game, NearbyMonster unit)
    {
        game.World = game.World with { Target = new(unit.Id, 100, true, false, unit.Position, unit.Level) };
        game.Combat = Frame(unit.Id);
    }

    private static void ClearTarget(Fake game)
    {
        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, []);
    }
}
