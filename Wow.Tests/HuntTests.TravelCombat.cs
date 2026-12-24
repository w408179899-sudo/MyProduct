using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FreeHuntFindsTargetDuringCenterTravelAsync(bool afterCombat, bool smooth = false)
    {
        var clock = new Clock();
        var first = FreeMonster("回中心前的怪", 15, 6);
        var game = afterCombat ? FreeGame(first) : FreeGame();
        var badLevel = FreeMonster("等级过高", 19, 25);
        var blocked = FreeMonster("到不了的近怪", 15, 27);
        var target = FreeMonster("回中心途中出现的合格远怪", 15, 20) with
        {
            Position = new(20, afterCombat ? 150 : 60, 0)
        };
        var start = new FreeHuntStart(Scope.Map, new(90, 0, 0));
        var nav = new FakeHuntNavigation
        {
            Direct = (_, destination) => destination != blocked.Position,
            Local = (from, destination, _) => destination == blocked.Position ? null : GroundRoute(from, destination)
        };
        if (smooth)
            nav.Start = (from, to) => GroundRoute(from, to) with
            {
                SmoothGround = new(() => (_, point) => point == blocked.Position ? null : new(point, 2),
                    HuntMonsterObstacles.Empty)
            };
        var bot = FreeBot(game, clock, nav, Settings with
        {
            SmoothNavigation = smooth,
            Mode = HuntMode.Free, EnableLoot = false, TargetAcquireDistance = 45, FreeHunt = new() { Start = start }
        });
        if (afterCombat)
        {
            await bot.TickAsync(default);
            ConfirmTarget(game, first);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.Count == 1, "先完成一次锁怪并进入战斗。");
            game.World = game.World with { Target = game.World.Target with { Health = 0 } };
            game.Monsters = new(Scope, []);
        }

        var previousSelections = game.Inputs.Count;
        var previousCasts = game.Spells.Count;
        var startedCenterRoute = false;
        var continuedPastIneligible = false;
        var stoppedForDistantTarget = false;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var before = (nav.DirectCalls.Count, nav.LocalCalls.Count);
            startedCenterRoute = request.PreciseNavigation && request.Route.Points[^1] == start.Point &&
                await keepMoving(game.World, token);
            if (!startedCenterRoute) return HuntMove.Interrupted;
            game.World = game.World with { Position = Position(new(20, 0, 0)) };
            game.Monsters = new(Scope, [badLevel, blocked]);
            clock.Advance(750);
            continuedPastIneligible = await keepMoving(game.World, token);
            if (!continuedPastIneligible) return HuntMove.Interrupted;
            game.Monsters = new(Scope, [badLevel, blocked, target]);
            clock.Advance(750);
            stoppedForDistantTarget = !await keepMoving(game.World, token);
            if (smooth)
                Check(request.SmoothGround is not null && before == (nav.DirectCalls.Count, nav.LocalCalls.Count),
                    "流畅移动途中筛选可达目标只查询已准备好的地面。");
            if (stoppedForDistantTarget) return HuntMove.Interrupted;
            game.World = game.World with { Position = Position(start.Point) };
            return HuntMove.Arrived;
        };

        await bot.TickAsync(default);
        Check(startedCenterRoute && continuedPastIneligible, "没有可打目标时继续朝中心走。");
        Check(stoppedForDistantTarget, "扫描发现锁距外的可打目标，立即中断回中心路线。");
        Check(game.World.Position.Point != start.Point && game.Inputs.Count == previousSelections,
            "先结束回中心的移动。");
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.Moves[^1].Route.Points[^1].Y > 0 && nav.StartCalls == 1 &&
            game.Inputs.Count == previousSelections, "从当前位置改走朝向远怪的路线。");
        await bot.TickAsync(default);
        Check(game.Inputs.Count == previousSelections + 1 && game.Inputs[^1] == HuntInput.SelectEnemy &&
            game.FacedPoints[^1] == target.Position, "到锁距后锁定回中心途中发现的怪。");
        ConfirmTarget(game, target);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && game.Spells.Count == previousCasts + 1,
            "确认目标后接近到技能射程并施法。");
        game.World = game.World with { Target = game.World.Target with { Health = 0 } };
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        Check(nav.StartCalls == 2 && game.Moves[^1].PreciseNavigation &&
            game.Moves[^1].Route.Points[^1] == start.Point && game.World.Position.Point == start.Point,
            "途中打完且附近没有其他可打的怪时，从交战位置继续回同一个配置中心。");
    }

    internal static async Task FreeHuntDangerRadiusKeepsMovingAsync(bool travelingToStart)
    {
        var game = FreeGame();
        game.World = game.World with { PlayerLevel = 17 };
        var clock = new Clock();
        var candidate = FreeMonster("途中发现的圈内候选", 19, 9) with { Position = new(9, -12, 0) };
        var danger = FreeMonster("途中发现的危险主动怪", 21, 9, aggressive: true) with { Position = new(9, -42, 0) };
        var otherDanger = FreeMonster("一个无关的危险主动怪", 20, -80, aggressive: true);
        var settings = Settings with
        {
            Mode = HuntMode.Free,
            FreeHunt = new() { Start = travelingToStart ? new(Scope.Map, new(90, 0, 0)) : null }
        };
        var keepMovingWithinDanger = false;
        var keepMovingAfterDangerLeaves = true;
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), settings);
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.Monsters = new(Scope, [candidate, otherDanger, danger]);
            clock.Advance(750);
            keepMovingWithinDanger = await keepMoving(game.World, token);
            game.Monsters = new(Scope, [candidate, otherDanger]);
            clock.Advance(750);
            keepMovingAfterDangerLeaves = await keepMoving(game.World, token);
            return HuntMove.Interrupted;
        };

        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && keepMovingWithinDanger && !keepMovingAfterDangerLeaves && game.Inputs.Count == 0,
            "途中只发现圈内目标时继续移动，附近危险怪离开后才为同一目标停步。");
    }

    internal static async Task PetTargetMissingDuringTravelAsync(bool selectsPetTarget, string[]? excluded = null)
    {
        var game = FreeGame();
        var clock = new Clock();
        var pet = Guid.NewGuid();
        var target = FreeMonster("宝宝的目标", 15, 9);
        var unrelated = FreeMonster("没有被宝宝攻击的怪", 15, 7);
        var start = new FreeHuntStart(Scope.Map, new(90, 0, 0));
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, EnableLoot = false, FreeHunt = new() { Start = start }
        }, excluded);
        var walkedWhileIdle = false;
        var walkedWhilePetFought = true;
        var inputsBeforeStop = -1;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            walkedWhileIdle = await keepMoving(game.World, token);
            game.World = game.World with { LocalPets = [new(pet, target.Id)] };
            walkedWhilePetFought = await keepMoving(game.World, token);
            inputsBeforeStop = game.Inputs.Count;
            return walkedWhilePetFought ? HuntMove.Arrived : HuntMove.Interrupted;
        };

        await bot.TickAsync(default);
        Check(walkedWhileIdle && !walkedWhilePetFought && inputsBeforeStop == 0,
            "宝宝确定攻击目标后，即使附近列表没有这只怪，也要先停步再发键。");
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Moves.Count == 1,
            "无附近候选时用选怪键尝试一次，等待角色锁定。");

        ConfirmTarget(game, unrelated);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0 && game.Moves.Count == 1, "确认窗口内，选中另一只怪不能接战或恢复赶路。");
        clock.Advance(4000);
        if (selectsPetTarget) game.MoveOutcome = HuntMove.Interrupted;
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0 && game.Inputs.Count == 1 && game.Moves.Count == 2 &&
            game.Moves[^1].Route.Points[^1] == start.Point, "未选到同一只怪时不重复发键，继续原路线。");

        if (!selectsPetTarget) return;
        ConfirmTarget(game, target);
        await bot.TickAsync(default);
        if (excluded?.Contains(target.Name) == true)
        {
            Check(game.Spells.Count == 0 && game.Inputs.Count == 1,
                "角色锁到宝宝的目标后仍要遵守共享怪物过滤名单。");
            return;
        }
        Check(bot.State == HuntState.Fight && game.Spells.SequenceEqual([Opening.SpellId]) && game.Inputs.Count == 1,
            "稍后确认角色已锁定宝宝攻击的同一只活怪时，附近列表漏怪仍可接战。");
    }

    internal static async Task PetDefenseUsesLateLockAfterNearbyCandidateDisappearsAsync()
    {
        var game = FreeGame();
        var clock = new Clock();
        var pet = Guid.NewGuid();
        var target = FreeMonster("合格的宝宝目标", 15, 9);
        game.Monsters = new(Scope, [target]);
        game.World = game.World with { LocalPets = [new(pet, target.Id)] };
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, EnableLoot = false
        });

        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Single() == target.Position,
            "先从附近列表确认同一只合格怪，再正常转向发键。");
        game.Monsters = new(Scope, []);
        clock.Advance(4000);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0, "只有发键记录时仍在等待确认。");
        ConfirmTarget(game, target);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && game.Spells.SequenceEqual([Opening.SpellId]) && game.Inputs.Count == 1,
            "发键后即使附近列表漏怪、正常确认已超时，角色锁定原候选仍可接战。");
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
                StationaryRadius = 40, StationaryCenter = new(1, first), HuntAreas = [new(new(1, first), 40)]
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
                    Check(await keepMoving(game.World, token), $"{mode} 回程途中忽略普通怪。");
                    return HuntMove.Interrupted;
                };
                await bot.TickAsync(default);
                Check(game.Inputs.Count == 0 && bot.State == HuntState.TravelToStart, "移动结束后再执行选怪。");
                game.FollowMovement = null;
            }

            await bot.TickAsync(default);
            Check(game.Inputs.Count == 0 && game.World.Position.Point == first && plannedStarts.Last() ==
                (appearsWhileMoving ? new HuntRoutePoint(3, 0, 0) : Start), $"{mode} 途中不选怪，中断后继续返回当前点。");
            var local = FreeMonster("区域内怪", 15, 75);
            game.Monsters = new(Scope, [foreign, target, local]);
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Single() == local.Position,
                $"{mode} 到达后只选区域内怪物。");
            ConfirmTarget(game, local);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.Count == 1, $"{mode} 到达后开始战斗。");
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
        game.World = game.World with
        {
            Target = new(unit.Id, 100, true, false, unit.Position, unit.Level) { Name = unit.Name }
        };
        game.Combat = Frame(unit.Id);
    }

    private static void ClearTarget(Fake game)
    {
        game.World = game.World with { Target = NoTarget };
        game.Monsters = new(Scope, []);
    }
}
