using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void EliteObstacleBoundaries()
    {
        var center = new HuntRoutePoint(60, 0, 0);
        foreach (var rank in new[] { MonsterRank.Elite, MonsterRank.RareElite, MonsterRank.WorldBoss })
        {
            var elite = EliteAt(center, rank);
            var obstacle = HuntMonsterObstacles.From([elite]);
            Check(obstacle.Contains(elite.Id) && Covers(39.9m, 0) && Covers(40m, 3) &&
                !Covers(40.1m, 0) && !Covers(20m, 3.01m), $"{rank} 单只也占同层 40 码，边界算障碍。");
            Check(!obstacle.Blocks(new(25, 0, 0), new(19, 0, 0)) && obstacle.Blocks(new(25, 0, 0), center),
                "被精英罩进圈时可以朝外退出。");

            bool Covers(decimal distance, decimal height)
            {
                var point = new HuntRoutePoint(center.X - distance, center.Y, height);
                return obstacle.Blocks(point, point);
            }
        }
        foreach (var rank in new[] { MonsterRank.Normal, MonsterRank.Rare })
            Check(!HuntMonsterObstacles.From([EliteAt(center, rank)]).Blocks(Start, center), $"{rank} 单只不构成精英障碍。");
    }

    internal static void EliteRankRequiresVerifiedInstructions()
    {
        var signatures = new Dictionary<uint, byte[]>
        {
            [0x2652CCF] = Convert.FromHexString("488B8120010000488BD94885C00F842701000083B9AC1E0000000F851A010000"),
            [0x2652DEB] = Convert.FromHexString("488B83200100000FB68080000000")
        };
        var layout = WowMonsterRankLayout.Resolve((rva, size) => signatures[rva].AsSpan(0, size).ToArray());
        const ulong unit = 0x10000;
        const ulong template = 0x30000;
        var fields = new Dictionary<ulong, byte[]>
        {
            [unit + 0x120] = BitConverter.GetBytes(template), [unit + 0x1EAC] = new byte[4], [template + 0x80] = [2]
        };
        MonsterRank? Read() => layout.Read(unit, template, (addr, length) => fields[addr].AsSpan(0, length).ToArray());
        Check(Read() == MonsterRank.RareElite, "实机模板 2 解析为稀有精英。");
        fields[unit + 0x1EAC][0] = 1;
        Check(Read() == MonsterRank.Normal, "客户端返回普通怪的覆盖分支优先。");
        fields[unit + 0x1EAC][0] = 0;
        fields[template + 0x80][0] = 240;
        Check(Read() is null, "未知分类不应猜测为普通怪或精英。");

        signatures[0x2652DEB][10] = 0x88;
        try { WowMonsterRankLayout.Resolve((rva, size) => signatures[rva].AsSpan(0, size).ToArray()); }
        catch (InvalidDataException) { return; }
        Check(false, "拒绝不匹配的分类指令。");
    }

    internal static void EliteCampDetoursOnGroundMesh()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 180, 0, 150, 7)], (directory, cache) =>
        {
            var origin = new HuntRoutePoint(-22, -72, 7);
            var goal = new HuntRoutePoint(-148, -72, 7);
            // The spacing of the four centers matches the camp sampled in build 71139.
            HuntRoutePoint[] camp = [new(-74, -72, 7), new(-71.105m, -71.215m, 7), new(-76.128m, -69.886m, 7),
                new(-73.233m, -69.1m, 7)];
            var obstacles = HuntMonsterObstacles.From(camp.Select(point => EliteAt(point, MonsterRank.RareElite)).ToArray());
            using var navigation = GroupNavigation(directory, cache);
            var route = navigation.PlanLocal(new(34, origin, DateTimeOffset.UnixEpoch), [goal], false, default, obstacles)[0];
            Check(route is { Waypoints.Count: > 1 } && !obstacles.Blocks(route) && CornersClear(origin, route.Waypoints, camp),
                "绕行后的每一段都必须在四个 40 码圈外。");
        });
    }

    internal static async Task DangerReplansRemainingChaseAsync(bool higherAggressive)
    {
        var target = GroupMonster("圈外目标", new(25, 0, 0)) with { Aggressive = false };
        var game = FreeGame(target);
        var clock = new Clock();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, clock, nav);
        await bot.TickAsync(default);
        ConfirmTarget(game, target);
        game.Combat = Frame(target.Id);
        await bot.TickAsync(default);

        target = target with { Position = new(155, 0, 0) };
        ConfirmTarget(game, target);
        game.Monsters = new(Scope, [target]);
        var stopped = new HuntRoutePoint(10, 0, 0);
        var danger = DangerAt(new(65, 0, 0), higherAggressive);
        bool? continued = null;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(stopped) };
            game.Monsters = new(Scope, [target, danger]);
            clock.Advance(750);
            continued = await keepMoving(game.World, token);
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(continued == false, "危险怪挡住剩余路段时先停，锁定目标无需再移动。");

        game.FollowMovement = null;
        nav.Local = (position, goal, _) => new(position.MapId, position.Point,
            [new(25, 54, 0), new(115, 54, 0), goal], 190);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.Moves[1].Route.Points[^1] == target.Position &&
            CornersClear(stopped, game.Moves[1].Route.Points, [danger.Position!.Value]), "从停步位置绕开危险怪，继续接近同一目标。");
    }

    internal static async Task DangerSkipsUnsafeTargetsAsync(bool higherAggressive)
    {
        var danger = DangerAt(new(45, 0, 0), higherAggressive);
        var inside = GroupMonster("圈内普通怪", new(25, 0, 0)) with { Aggressive = false };
        var safe = GroupMonster("圈外普通怪", new(0, -30, 0)) with { Aggressive = false };
        foreach (var mode in new[] { HuntMode.Free, HuntMode.Path })
        {
            var game = FreeGame(danger, inside, safe);
            ConfirmTarget(game, danger);
            var clock = new Clock();
            var bot = new HuntController(Settings with { Mode = mode },
                game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation());
            await bot.TickAsync(default);
            Check(game.FacedPoints.SequenceEqual([safe.Position!.Value]) && game.Spells.Count == 0,
                $"{mode} 跳过锁定危险怪和圈内普通怪，选择圈外同侧目标。");
        }

        var assisting = FreeGame(danger, inside, safe);
        ConfirmTarget(assisting, inside);
        assisting.World = assisting.World with { LocalPets = [new(Guid.NewGuid(), inside.Id)] };
        assisting.Combat = Frame(inside.Id);
        await FreeBot(assisting, new Clock(), new FakeHuntNavigation()).TickAsync(default);
        Check(assisting.Spells.Count == 0, "宝宝主动打圈内怪时不能当作受到攻击而绕过避障。");
    }

    internal static async Task LowerLevelAggressiveTargetInDangerCircleIsAbandonedAsync(bool appearsWhileFacing, bool hunter = false)
    {
        var target = GroupMonster("32 级主动怪", new(25, 0, 0)) with { Level = 32, Rank = MonsterRank.Normal };
        var safe = GroupMonster("圈外目标", new(0, -35, 0)) with { Level = 33, Aggressive = false };
        var center = new HuntRoutePoint(65, 0, 0);
        var elite = EliteAt(center) with { Level = 32 };
        var higherAggressive = GroupMonster("36 级主动怪", center) with { Level = 36, Rank = MonsterRank.Normal };
        foreach (var danger in new[] { elite, higherAggressive })
        {
            var game = FreeGame(target, safe);
            game.World = game.World with { PlayerLevel = 33, HasActivePet = hunter };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), hunter ? HunterMeleeSettings(HuntMode.Free) : null);
            await bot.TickAsync(default);
            Check(game.FacedPoints.SequenceEqual([target.Position!.Value]) &&
                game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "33 级角色原本可以选择这只 32 级主动怪。");

            ConfirmTarget(game, target);
            game.Combat = Frame(target.Id);
            var dangerousSurvey = new HuntMonsters(Scope, [target, safe, danger]);
            if (appearsWhileFacing) game.OnFace = () => game.Monsters = dangerousSurvey;
            else game.Monsters = dangerousSurvey;
            await bot.TickAsync(default);

            Check(game.Spells.Count == 0, $"发现 {danger.Name} 距 32 级主动怪正好 40 码时，不应发出攻击技能。");
            if (appearsWhileFacing)
            {
                game.OnFace = null;
                await bot.TickAsync(default);
            }
            Check(game.FacedPoints.Last() == safe.Position,
                $"发现 {danger.Name} 后应放弃 32 级主动怪并转向圈外目标。");
        }
    }

    internal static async Task EliteRankSurvivesPartialSnapshotAsync()
    {
        var point = new HuntRoutePoint(62, 0, 0);
        var elite = EliteAt(point);
        var reader = new FakeReader { Monsters = new(new(Scope, [elite]), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var first = await provider.ReadMonstersAsync(default);
        Check(HuntMonsterObstacles.From(first.Units).Contains(elite.Id), "完整快照发布精英圈。");

        reader.Monsters = new(new(Scope, [GroupMonster(elite.Name, point) with { Id = elite.Id, EntryId = elite.EntryId }]), false);
        var partial = await provider.ReadMonstersAsync(default);
        Check(HuntMonsterObstacles.From(partial.Units).Contains(elite.Id), "分类短读保留同一实例上次确认的圈。");

        reader.Monsters = new(new(Scope, []), true);
        var gone = await provider.ReadMonstersAsync(default);
        Check(gone.Units.Count == 0, "完整快照确认消失后解除障碍。");
    }

    internal static async Task EliteBlocksMandatoryTripUntilClearAsync()
    {
        foreach (var terrainTurns in new[] { false, true })
        {
            var elite = EliteAt(new(60, terrainTurns ? -50 : 0, 0));
            var game = FreeGame(elite);
            var clock = new Clock();
            var vendor = Merchant(3488, 125);
            var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
            var nav = new FakeHuntNavigation();
            nav.Near = (origin, goal, _) => nav.NearObstacles.Last()?.CoversDanger(elite.Position!.Value) == true
                ? null : terrainTurns ? new(origin.MapId, origin.Point, [elite.Position!.Value, goal], 170) : GroundRoute(origin, goal);
            var bot = new HuntController(Settings with { Mode = HuntMode.Path, Maintenance = new() { CleanupNpc = vendor } },
                game, NoOpAppLogger.Instance, [], [], clock, nav, service);
            for (var retry = 0; retry < 5; retry++)
            {
                await bot.TickAsync(default);
                clock.Advance(2200);
            }
            Check(game.Moves.Count == 0 && service.Events.Count == 0 &&
                nav.NearObstacles.Any(obstacles => obstacles?.CoversDanger(elite.Position!.Value) == true),
                "精英堵住实际地形路线时停在安全位置等候，即使精英不在直线上。");
            game.Monsters = new(Scope, []);
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Moves[0].Route.Points.Last() == vendor.Position,
                "精英离开后继续前往原商人。");
        }
    }

    internal static async Task DangerDefenseResumesSafeTravelAsync(bool higherAggressive)
    {
        foreach (var attacksPet in new[] { false, true })
        {
            var pet = Guid.NewGuid();
            var danger = DangerAt(new(23, 0, 0), higherAggressive) with { Target = attacksPet ? pet : Scope.Player };
            var game = FreeGame(danger);
            ConfirmTarget(game, danger);
            game.World = game.World with { LocalPets = attacksPet ? [new(pet, Guid.Empty)] : [] };
            game.Combat = Frame(danger.Id);
            var clock = new Clock();
            var destination = new HuntRoutePoint(-100, 0, 0);
            var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
            {
                Mode = HuntMode.Free, EnableLoot = false, FreeHunt = new() { Start = new(Scope.Map, destination) }
            });
            await bot.TickAsync(default);
            Check(game.Spells.Count == 1 && game.Moves.Count == 0, "角色或宝宝遭危险怪攻击时仍然反击。");
            game.World = game.World with { Target = game.World.Target with { Health = 0 } };
            game.Monsters = new(Scope, []);
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Moves[0].Route.Points.Last() == destination, "解除威胁后继续去原目的地。");
        }
    }

    internal static async Task EliteCircleEscapePrecedesFixedRouteAsync()
    {
        var elite = EliteAt(new(35, 0, 0));
        var exit = new HuntRoutePoint(-7, 0, 0);
        var destination = new HuntRoutePoint(-85, 0, 0);
        var game = FreeGame(elite);
        var nav = new FakeHuntNavigation { Recover = (origin, _, _) => GroundRoute(origin, exit) };
        var clock = new Clock();
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, destination) }
        });
        await bot.TickAsync(default);
        Check(nav.RecoveryCalls == 1 && game.Moves.Single().Route.Points.Last() == exit, "圈内先走一小段安全退路。");
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.Moves.Last().Route.Points.Last() == destination, "出圈后继续前往原目的地。");
    }

    private static NearbyMonster EliteAt(HuntRoutePoint point, MonsterRank rank = MonsterRank.Elite) =>
        GroupMonster("精英", point) with { Aggressive = false, Rank = rank };

    private static NearbyMonster DangerAt(HuntRoutePoint point, bool higherAggressive) => higherAggressive
        ? GroupMonster("高三级主动怪", point) with { Level = 18, Rank = MonsterRank.Normal }
        : EliteAt(point);

    private static bool CornersClear(HuntRoutePoint start, IReadOnlyList<HuntRoutePoint> points, HuntRoutePoint[] centers)
    {
        foreach (var point in points)
        {
            var dx = point.X - start.X;
            var dy = point.Y - start.Y;
            var length = dx * dx + dy * dy;
            foreach (var center in centers)
            {
                var t = length == 0 ? 0 : Math.Clamp(((center.X - start.X) * dx + (center.Y - start.Y) * dy) / length, 0, 1);
                var x = start.X + t * dx - center.X;
                var y = start.Y + t * dy - center.Y;
                if (x * x + y * y <= 40 * 40) return false;
            }
            start = point;
        }
        return true;
    }
}
