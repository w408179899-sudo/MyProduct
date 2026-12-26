using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task AggressiveGroupDistanceBoundaryAsync()
    {
        foreach (var (distance, grouped) in new[] { (9.99m, true), (10m, false), (10.01m, false), (35.99m, false) })
        {
            var first = GroupMonster("第一只", new(24, 0, 0));
            var second = GroupMonster("第二只", new(24 + distance, 0, 0));
            var game = FreeGame(first, second);
            var nav = new FakeHuntNavigation
            {
                Direct = (_, point) => point != first.Position,
                Local = (start, point, _) => point == first.Position ? null : GroundRoute(start, point)
            };
            // This assertion uses the configured acquisition radius. Smart targeting
            // first approaches to attack range, which is tested separately below.
            var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 100, SmartTargeting = false };

            await FreeBot(game, new Clock(), nav, settings).TickAsync(default);

            Check(grouped ? game.Inputs.Count == 0 && nav.DirectCalls.Count == 0 :
                game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) &&
                nav.LocalCalls.Single().Destinations.SequenceEqual([first.Position!.Value]) &&
                game.FacedPoints.Single() == second.Position,
                $"相距 {distance} 码时，只有严格小于 10 码才同时过滤两只主动怪。");

            var smart = FreeGame(first, second);
            var smartNav = new FakeHuntNavigation { Direct = nav.Direct, Local = nav.Local };
            var bot = FreeBot(smart, new Clock(), smartNav, settings with { SmartTargeting = true });
            await bot.TickAsync(default);
            Check(smart.Inputs.Count == 0 && (grouped
                    ? bot.State == HuntState.Explore && smartNav.DirectCalls.Count == 0
                    : bot.State != HuntState.Explore && smart.Moves.Count == 1 && smart.Moves[0].Route.Points[^1].X > 0),
                $"智能选怪同样应过滤小于 10 码的怪群，未成群时先接近可达目标，间距 {distance}，状态 {bot.State}。");
        }
    }

    internal static async Task AggressiveGroupChainAsync()
    {
        var left = GroupMonster("左", new(25, -9, 0));
        var middle = GroupMonster("中", new(25, 0, 0));
        var right = GroupMonster("右", new(25, 9, 0));
        var safe = GroupMonster("圈外", new(-30, 0, 0));
        var game = FreeGame(left, middle, right, safe);
        var nav = new FakeHuntNavigation();

        await FreeBot(game, new Clock(), nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 100 }).TickAsync(default);

        Check(nav.DirectCalls.Single().Destinations.SequenceEqual([safe.Position!.Value]) &&
            game.FacedPoints.SequenceEqual([safe.Position.Value]), "左中和中右各距 9 码，首尾相距 18 码时三只都参与。");
    }

    internal static async Task AggressiveGroupHeightBoundaryAsync()
    {
        var active = GroupMonster("主动", new(22, 0, 0));
        var passive = GroupMonster("被动", new(26, 0, 0)) with { Aggressive = false };
        var atLimit = GroupMonster("高差 10 码的主动怪", new(24, 0, 10));
        var beyondLimit = atLimit with { Position = new(24, 0, 10.01m) };
        var game = FreeGame(active, atLimit);
        await FreeBot(game, new Clock(), new FakeHuntNavigation()).TickAsync(default);
        Check(game.Inputs.Count == 0 && game.FacedPoints.Count == 0, "高差正好 10 码时，两只主动怪联动并跳过锁定。");

        game = FreeGame(active, passive, beyondLimit);
        var nav = new FakeHuntNavigation();
        await FreeBot(game, new Clock(), nav).TickAsync(default);

        Check(game.FacedPoints.SequenceEqual([active.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            "被动怪和高差超过 10 码的主动怪都不触发联动。");
    }

    internal static void AggressiveGroupDetoursOnGroundMesh()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 150, 0, 100, 7)], (directory, cache) =>
        {
            var origin = new HuntRoutePoint(-10, -48, 7);
            var goal = GroupMonster("圈外可打怪", new(-130, -48, 7)) with { Aggressive = false };
            HuntRoutePoint[] centers = [new(-54, -48, 7), new(-73, -48, 7)];
            var monsters = centers.Select((point, index) => GroupMonster($"主动{index}", point)).ToArray();
            var game = GroupGame(origin, [goal, .. monsters]);
            using var navigation = GroupNavigation(directory, cache);
            var settings = Settings with { MonsterAvoidance = new() { GroupDistance = 30 }, Mode = HuntMode.Free, TargetAcquireDistance = 140 };
            var excluded = monsters.Select(monster => monster.Name).ToArray();

            FreeBot(game, new Clock(), navigation, settings, excluded).TickAsync(default).GetAwaiter().GetResult();

            Check(game.Inputs.Count == 0 && game.Moves.Single().Route.Points.Count > 1,
                "圈外目标虽在锁怪距离内，但应绕行后才选怪。");
            CheckGroupRoute(origin, game.Moves[0].Route.Points, centers);

            game = GroupGame(origin, monsters);
            settings = settings with { FreeHunt = new() { Start = new(34, goal.Position!.Value) } };
            FreeBot(game, new Clock(), navigation, settings, excluded).TickAsync(default).GetAwaiter().GetResult();
            Check(game.Inputs.Count == 0 && game.Moves.Single().Route.Points.Count > 1, "前往自由挂机起点也按怪圈绕行。");
            CheckGroupRoute(origin, game.Moves[0].Route.Points, centers);

            var nearGoal = new HuntRoutePoint(-110, -48, 7);
            game = GroupGame(nearGoal, [goal]);
            settings = settings with { FreeHunt = new() };
            var bot = FreeBot(game, new Clock(), navigation, settings, excluded);
            bot.TickAsync(default).GetAwaiter().GetResult();
            ConfirmTarget(game, goal);
            game.Combat = game.Combat with { Session = game.World.Session };
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(bot.State == HuntState.Fight && game.Moves.Count == 0, "目标在射程内时先确认锁怪和开打。");

            game.World = game.World with { Position = game.World.Position with { Point = origin } };
            game.Monsters = new(game.World.Session, [goal, .. monsters]);
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(game.Moves.Single().Route.Points.Count > 1, "已锁怪时接近同一个目标也按怪圈绕行。");
            CheckGroupRoute(origin, game.Moves[0].Route.Points, centers);
        });
    }

    internal static void AggressiveGroupBlockedRouteUsesAnotherTarget()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 30, 0, 100, 7), (30, 150, 42, 54, 7)], (directory, cache) =>
        {
            var origin = new HuntRoutePoint(-15, -48, 7);
            var blocked = GroupMonster("堵住的目标", new(-94, -48, 7)) with { Aggressive = false };
            var safe = GroupMonster("有路的备选", new(-15, -93, 7)) with { Aggressive = false };
            var group = new[] { GroupMonster("堵路一", new(-55, -48, 7)), GroupMonster("堵路二", new(-72, -48, 7)) };
            var game = GroupGame(origin, [blocked, safe, .. group]);
            using var navigation = GroupNavigation(directory, cache);
            var settings = Settings with { MonsterAvoidance = new() { GroupDistance = 30 }, Mode = HuntMode.Free, TargetAcquireDistance = 100, SmartTargeting = false };

            // Make the blocked target the first and only candidate for one tick.
            game.Monsters = new(game.World.Session, [blocked, .. group]);
            var bot = FreeBot(game, new Clock(), navigation, settings, group.Select(monster => monster.Name).ToArray());
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(game.Inputs.Count == 0 && game.FacedPoints.All(point => point != blocked.Position), "唯一通道被挡时不能直走或直接锁怪。");

            game.Monsters = new(game.World.Session, [blocked, safe, .. group]);
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(game.FacedPoints.Last() == safe.Position && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                "无路目标被跳过，选择起点同侧可达的备选。");
        });
    }

    internal static async Task AggressiveGroupRechecksSelectionAsync()
    {
        foreach (var afterInput in new[] { false, true })
        {
            var target = GroupMonster("原候选", new(25, 0, 0));
            var neighbor = GroupMonster("后来靠近", new(33, 0, 0));
            var game = FreeGame(target);
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation());
            if (!afterInput) game.OnFace = () => game.Monsters = new(Scope, [target, neighbor]);

            await bot.TickAsync(default);
            if (afterInput)
            {
                Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "靠近前已经发了选怪键。");
                ConfirmTarget(game, target);
                game.Monsters = new(Scope, [target, neighbor]);
                await bot.TickAsync(default);
                Check(game.Spells.Count == 0, "确认锁定时发现重叠，不能释放起手技能。");
            }
            else
                Check(game.Faces == 1 && game.Inputs.Count == 0, "转向时形成怪群，不能发选怪键。");
        }
    }

    internal static async Task AggressiveGroupRechecksMovingRouteAsync()
    {
        var target = GroupMonster("远处目标", new(95, 0, 0)) with { Aggressive = false };
        var first = GroupMonster("移动怪一", new(50, 0, 0));
        var second = GroupMonster("移动怪二", new(58, 0, 0));
        var group = new[] { first, second };
        var game = FreeGame(target);
        var clock = new Clock();
        var nav = new FakeHuntNavigation { Direct = (_, _) => false };
        var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 30 };
        var bot = FreeBot(game, clock, nav, settings, [first.Name, second.Name]);
        var keptMoving = true;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(10, 0, 0)) };
            game.Monsters = new(Scope, [target, .. group]);
            clock.Advance(750);
            keptMoving = await keepMoving(game.World, token);
            return HuntMove.Interrupted;
        };

        await bot.TickAsync(default);
        Check(!keptMoving, "怪群进入正在走的路线时松开移动。");

        game.FollowMovement = null;
        nav.Local = (position, destination, _) => new(position.MapId, position.Point,
            [new(34, 29, 0), new(85, 29, 0), destination], 125);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2, "在新位置重新规划绕行路径。");
        CheckGroupRoute(new(10, 0, 0), game.Moves[^1].Route.Points, [first.Position!.Value, second.Position!.Value]);

        game.World = game.World with { Position = Position(new(10, 0, 0)) };
        game.Monsters = new(Scope, [target, first, second with { Position = new(60, 0, 0) }]);
        nav.Local = (position, destination, _) => destination == target.Position ? GroundRoute(position, destination) : null;
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Approach && game.Moves.Count == 3 && game.Moves[^1].Route.Points.Count == 1,
            "怪分开到正好 10 码，恢复直线接近同一个目标。");
    }

    internal static async Task AggressiveGroupRetainsObstacleAcrossPartialReadAsync()
    {
        var first = GroupMonster("短读仍出现", new(45, 0, 0));
        var second = GroupMonster("短读时缺失", new(53, 0, 0));
        var reader = new FakeReader { Monsters = new(new(Scope, [first, second]), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        await provider.ReadWorldAsync(default);
        var destination = new HuntRoutePoint(100, 0, 0);
        var initial = await provider.ReadMonstersAsync(default);
        Check(HuntMonsterObstacles.From(initial.Units).Blocks(Start, destination), "完整快照里的怪群挡住直线。");

        reader.Monsters = new(new(Scope, [first]), false);
        var partial = await provider.ReadMonstersAsync(default);
        Check(partial.Units.Count == 2 && HuntMonsterObstacles.From(partial.Units).Blocks(Start, destination),
            "同会话短读漏掉一只怪时，正式快照保留障碍。");

        reader.Monsters = new(new(Scope, [first]), true);
        var complete = await provider.ReadMonstersAsync(default);
        Check(complete.Units.Single().Id == first.Id && !HuntMonsterObstacles.From(complete.Units).Blocks(Start, destination),
            "完整快照确认只剩一只后解除障碍。");
    }

    internal static async Task AggressiveGroupBehindDoesNotStopTravelAsync()
    {
        var game = FreeGame();
        var clock = new Clock();
        var destination = new HuntRoutePoint(120, 0, 0);
        var first = GroupMonster("身后主动一", new(30, 0, 0));
        var second = GroupMonster("身后主动二", new(38, 0, 0));
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, destination) }
        });
        bool? continued = null;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(80, 0, 0)) };
            game.Monsters = new(Scope, [first, second]);
            clock.Advance(750);
            continued = await keepMoving(game.World, token);
            if (continued != true) return HuntMove.Interrupted;
            game.World = game.World with { Position = Position(destination) };
            return HuntMove.Arrived;
        };

        await bot.TickAsync(default);

        Check(continued == true && game.World.Position.Point == destination, "只在身后已走过的地方形成怪群时继续走。");
    }

    internal static void AggressiveGroupCanLeaveFromInside()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 110, 0, 100, 7)], (directory, cache) =>
        {
            var origin = new HuntRoutePoint(-50, -50, 7);
            var destination = new HuntRoutePoint(-15, -50, 7);
            HuntRoutePoint[] centers = [new(-50, -46, 7), new(-50, -54, 7)];
            var units = centers.Select((center, index) => GroupMonster($"贴近的主动怪 {index}", center)).ToArray();
            var obstacles = HuntMonsterObstacles.From(units);
            var game = GroupGame(origin, units);
            using var navigation = GroupNavigation(directory, cache);
            var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(34, destination) } };

            FreeBot(game, new Clock(), navigation, settings).TickAsync(default).GetAwaiter().GetResult();

            Check(game.Moves.Count == 1 && RouteFollower.Distance(game.World.Position.Point, destination) <= 2.25 &&
                !obstacles.Blocks(origin, game.Moves[0].Route.Points), "被两个怪圈罩住后，沿同时远离圆心的地面路线离开。");
            Check(obstacles.Blocks(origin, centers[0]), "离开时禁止向任一圆心越走越近。");
        });
    }

    internal static async Task AggressiveGroupExplorationDetoursAsync()
    {
        var first = GroupMonster("途中主动一", new(34, 0, 0));
        var second = GroupMonster("途中主动二", new(42, 0, 0));
        var game = FreeGame(first, second);
        var nav = new FakeHuntNavigation
        {
            Local = (position, destination, _) => destination == new HuntRoutePoint(36, 12, 0)
                ? GroundRoute(position, destination, 38)
                : destination == new HuntRoutePoint(84, 12, 0)
                    ? new(position.MapId, position.Point, [new(17, 26, 0), new(74, 26, 0), destination], 120) : null
        };
        var bot = FreeBot(game, new Clock(), nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 100 });

        await bot.TickAsync(default);

        Check(game.Moves.Count == 1 && game.Moves[0].Route.Points.Count > 1, "探索时选择圆外路线。");
        CheckGroupRoute(Start, game.Moves[0].Route.Points, [first.Position!.Value, second.Position!.Value]);
    }

    internal static async Task AggressiveGroupLootDetoursAsync()
    {
        var target = FreeMonster("同一具尸体", 15, 90);
        var game = FreeGame(target);
        var clock = new Clock();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 100 });
        game.World = game.World with { Position = Position(new(70, 0, 0)) };
        await bot.TickAsync(default);
        ConfirmTarget(game, target);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight, "先进入与该目标的战斗。");

        game.World = game.World with
        {
            Position = Position(new(40, 0, 0)), Target = game.World.Target with { Health = 0, Lootable = true }
        };
        game.Monsters = new(Scope, [GroupMonster("途中主动一", new(63, 0, 0)), GroupMonster("途中主动二", new(67, 0, 0))]);
        nav.Near = (position, destination, _) =>
            new(position.MapId, position.Point, [new(48, 24, 0), new(82, 24, 0), destination], 85);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Loot && game.Moves.Count == 1 && nav.NearObstacles.Count == 1 &&
            game.Moves[0].Route.Points.Count == 3, "怪群挡住直线时绕开怪群接近尸体。");
        CheckGroupRoute(new(40, 0, 0), game.Moves[0].Route.Points, [new(63, 0, 0), new(67, 0, 0)]);

        game.Monsters = new(Scope, []);
        clock.Advance(1000);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Moves.Single().Route.Points[^1] == target.Position && game.LootTargets.SequenceEqual([target.Id]),
            "绕行后拾取原尸体。");
    }

    internal static async Task AggressiveGroupMaintenanceDetoursRoundTripAsync()
    {
        var first = GroupMonster("去回程主动一", new(40, 0, 0));
        var second = GroupMonster("去回程主动二", new(48, 0, 0));
        var game = FreeGame(first, second);
        var vendor = Merchant(3488, 100);
        var clock = new Clock();
        var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
        service.OnService = (_, _, _) =>
        {
            service.Supplies = Supplies(free: 5, arrows: 2000);
            return Task.FromResult(new MerchantSaleResult(0, [], [], null));
        };
        var near = new FakeHuntNavigation();
        near.Near = (position, goal, _) => near.NearObstacles[^1]?.Blocks(position.Point,goal)==true
            ? new(position.MapId, position.Point,
                goal == Start ? [new(80, 26, 0), new(18, 26, 0), goal] : [new(18, 26, 0), new(80, 26, 0), goal], 130)
            : GroundRoute(position,goal);
        var bot = new HuntController(Settings with { Mode = HuntMode.Free, Maintenance = new() { CleanupNpc = vendor } },
            game, NoOpAppLogger.Instance, [], [], clock, near, service);

        await TickUntilAsync(bot, clock, () => service.Events.Contains("close:3488") && game.World.Position.Point == Start);

        Check(game.Moves.Count == 2 && service.Events.SequenceEqual(["open:3488", "service:3488", "close:3488"]),
            "去商人和返回各走一次，交易只执行一次。");
        HuntRoutePoint[] centers = [first.Position!.Value, second.Position!.Value];
        CheckGroupRoute(Start, game.Moves[0].Route.Points, centers);
        Check(near.NearObstacles.Count == 2 &&
            near.NearObstacles[0]?.Blocks(Start, vendor.Position!.Value) == true &&
            near.NearObstacles[1]?.Blocks(vendor.Position.Value, Start) == false &&
            game.Moves[1].Route.Points.SequenceEqual([Start]),
            "去程按怪圈绕路，返程未受攻击时直接回到挂机点。");
    }

    internal static void AggressiveGroupDefenseResumesTravel(bool attacksPet)
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 150, 0, 100, 7)], (directory, cache) =>
        {
            var origin = new HuntRoutePoint(-10, -48, 7);
            var stoppedAt = new HuntRoutePoint(-22, -48, 7);
            var destination = new HuntRoutePoint(-130, -48, 7);
            var first = GroupMonster("前方主动一", new(-59, -48, 7));
            var second = GroupMonster("前方主动二", new(-76, -48, 7));
            var game = GroupGame(origin, []);
            var pet = Guid.NewGuid();
            var attacker = GroupMonster("怪群里的攻击者", new(-37, -48, 7)) with { Target = attacksPet ? pet : Scope.Player };
            var clock = new Clock();
            using var navigation = GroupNavigation(directory, cache);
            var bot = FreeBot(game, clock, navigation, Settings with
            {
                MonsterAvoidance = new() { GroupDistance = 30 }, Mode = HuntMode.Free, EnableLoot = false, FreeHunt = new() { Start = new(34, destination) }
            });
            bool? continued = null;
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                game.World = game.World with
                {
                    Position = game.World.Position with { Point = stoppedAt },
                    LocalPets = attacksPet ? [new(pet, Guid.Empty)] : []
                };
                game.Monsters = new(game.World.Session, [attacker, first, second]);
                clock.Advance(750);
                continued = await keepMoving(game.World, token);
                return HuntMove.Interrupted;
            };
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(continued == false && game.Moves.Count == 1, "去起点途中发现怪群里的攻击者，先停步。");

            game.FollowMovement = null;
            game.World = game.World with { Target = new(attacker.Id, 80, true, false, attacker.Position, attacker.Level) };
            game.Combat = Frame(attacker.Id) with { Session = game.World.Session };
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(bot.State == HuntState.Fight && game.Spells.Count == 1 && game.Moves.Count == 1,
                "实际攻击角色或宝宝的怪触发防守，不因参与怪群跳过。");

            game.World = game.World with { Target = NoTarget };
            game.Monsters = new(game.World.Session, [first, second]);
            clock.Advance(3100);
            bot.TickAsync(default).GetAwaiter().GetResult();
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(game.Moves.Count >= 2 && RouteFollower.Distance(game.Moves[1].Route.Points[^1], destination) <= 2.25,
                $"战斗结束后继续前往原来的起点。当前状态 {bot.State}，移动次数 {game.Moves.Count}。");
            CheckGroupRoute(stoppedAt, game.Moves[1].Route.Points, [first.Position!.Value, second.Position!.Value]);
        });
    }

    internal static void AggressiveGroupLeavesSafePassage()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 140, 0, 100, 7)], (directory, cache) =>
        {
            var origin = new HuntRoutePoint(-15, -45, 7);
            var goal = GroupMonster("窄路另一端", new(-115, -45, 7)) with { Aggressive = false };
            var group = new[] { GroupMonster("上左", new(-52, -25, 7)), GroupMonster("上右", new(-73, -25, 7)),
                GroupMonster("下左", new(-52, -65, 7)), GroupMonster("下右", new(-73, -65, 7)) };
            var game = GroupGame(origin, [goal, .. group]);
            using var navigation = GroupNavigation(directory, cache);
            var settings = Settings with { MonsterAvoidance = new() { GroupDistance = 30 }, Mode = HuntMode.Free, TargetAcquireDistance = 120, SmartTargeting = false };

            FreeBot(game, new Clock(), navigation, settings, group.Select(monster => monster.Name).ToArray())
                .TickAsync(default).GetAwaiter().GetResult();

            Check(game.Moves.Count == 0 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) &&
                game.FacedPoints.SequenceEqual([goal.Position!.Value]), "两组怪之间的 4 米圆外通道仍可直达。");
        });
    }

    private static NearbyMonster GroupMonster(string name, HuntRoutePoint point) =>
        FreeMonster(name, 15, point.X, aggressive: true) with { Position = point };

    private static Fake GroupGame(HuntRoutePoint origin, NearbyMonster[] units)
    {
        var game = FreeGame(units);
        var session = Scope with { Map = 34 };
        game.World = game.World with { Session = session, Position = new(34, origin, DateTimeOffset.UnixEpoch) };
        game.Monsters = new(session, units);
        return game;
    }

    private static DmaHuntNavigation GroupNavigation(string directory, NavigationMeshCache cache) =>
        new(() => directory, new CloudNavigationRadarStore(71139, []), new(), cache, NoOpAppLogger.Instance);

    private static void CheckGroupRoute(HuntRoutePoint origin, IReadOnlyList<HuntRoutePoint> route, HuntRoutePoint[] centers)
    {
        foreach (var point in route)
        {
            // Check the whole leg, not just its endpoints.
            var dx = point.X - origin.X;
            var dy = point.Y - origin.Y;
            var lengthSquared = dx * dx + dy * dy;
            foreach (var center in centers)
            {
                var t = lengthSquared == 0 ? 0 : Math.Clamp(((center.X - origin.X) * dx + (center.Y - origin.Y) * dy) / lengthSquared, 0, 1);
                var x = origin.X + t * dx - center.X;
                var y = origin.Y + t * dy - center.Y;
                Check(x * x + y * y >= 18 * 18, $"路线从 {origin} 到 {point} 穿过圆心 {center} 的 18 米圆。");
            }
            origin = point;
        }
    }
}
