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
        ClearTarget(game);
        await bot.TickAsync(default);
        Check(nav.StartCalls == 1 && bot.State == HuntState.Explore, "自由挂机在途中开打后，以当前位置继续探索。");
    }

    internal static async Task ReviveReturnSearchesBeforeAndDuringTravelAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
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
