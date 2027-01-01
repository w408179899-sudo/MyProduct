using System.Collections.Immutable;
using System.Reflection;
using System.Buffers.Binary;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.Input;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static readonly SkillGameSession Scope = new(123, 0x10000, 0x20000, Guid.Parse("0e8f21ed-c79f-4e00-861e-7406100c0334"), 1);
    private static readonly ConfiguredSkill Opening = new(11, "起手");
    private static readonly ConfiguredSkill First = new(12, "优先");
    private static readonly ConfiguredSkill Second = new(13, "后续");
    private static readonly HuntRoutePoint Start = new(0, 0, 0);
    private static readonly HuntRoutePoint Point1 = new(2, 0, 0);
    private static readonly HuntRoutePoint Point2 = new(15, 5, 0);
    private static readonly HuntRoutePoint Point3 = new(28, 10, 0);
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private static readonly HuntTarget NoTarget = new(Guid.Empty, 0, false, false);
    private static readonly AccountAutomationSettings Settings = new()
    {
        AutoHuntEnabled = true,
        ReturnHomeWhenIdle = false,
        StationaryRadius = 40,
        PathReachDistance = 1,
        SmartTargeting = false,
        TargetAcquireDistance = 45,
        Skills = new() { Enabled = true, OpeningEnabled = true, Opening = [Opening], Priority = [First, Second] }
    };

    internal static async Task CountsConfirmedKillsWithoutLootAsync()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var game = new Fake();
        var logger = new InMemoryAppLogger();
        var publishedKills = 0;
        var bot = new HuntController(Settings with { EnableLoot = false }, game, logger, [], [], new Clock(),
            onKillConfirmed: () => publishedKills++);

        await Engage(first);
        Check(Kills().Length == 0, "锁定活怪不计击杀。");
        game.World = game.World with { Target = game.World.Target with { Health = 0, Eligible = false, Defending = false } };
        await bot.TickAsync(default);
        await bot.TickAsync(default);

        await Engage(second);
        game.World = game.World with { Target = NoTarget };
        game.Loot = LootFrame(second, Start, null) with { Selected = Guid.Empty, TargetAlive = true };
        await bot.TickAsync(default);
        Check(game.FullLootReads == 0, "丢锁核实生死不应读取拾取窗口。");
        Check(!Kills().Contains(second), "丢锁但没确认死亡时不计击杀。");
        game.Loot = LootFrame(second, Start, new(Point1, false, false)) with { Selected = Guid.Empty };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(Kills().SequenceEqual([first, second]) && publishedKills == 2 && game.LootActions.Count == 0,
            "零血和原目标尸体各确认一次，关闭拾取不影响击杀统计。");

        async Task Engage(Guid id)
        {
            game.World = game.World with { Target = new(id, 80, true, false, Point1, Defending: true) };
            game.Combat = Frame(id);
            await bot.TickAsync(default);
        }

        Guid[] Kills() => logger.Entries.Where(entry => entry.EventName == "hunt.kill.confirmed")
            .Select(entry => (Guid)entry.Fields["targetId"]!).ToArray();
    }

    internal static async Task PressureSurveyTimingAsync()
    {
        foreach (var enabled in new[] { false, true })
        {
            var clock = new Clock();
            var id = Guid.NewGuid();
            var game = new Fake { Combat = Frame(id) };
            game.World = game.World with { Target = new(id, 80, true, false, Point1, Defending: true) };
            var logger = new InMemoryAppLogger();
            var bot = new HuntController(Settings, game, logger, [], [], clock, supplementPressureSurvey: enabled);
            var reads = 0;
            game.CurrentMonsterRead = _ =>
            {
                clock.Advance(20);
                return Task.FromResult<HuntMonsters?>(new(Scope, []) { Publication = ++reads });
            };
            await bot.TickAsync(default);
            await bot.TickAsync(default);
            clock.Advance(1000);
            await bot.TickAsync(default);
            clock.Advance(250);
            await bot.TickAsync(default);
            var samples = logger.Entries.Where(e => e.EventName == "hunt.pressure.survey").ToArray();
            Check(samples.Length == (enabled ? 2 : 0) && samples.All(e =>
                Equals(e.Fields["elapsedMs"], 20d) && Equals(e.Fields["complete"], true)),
                "补采开关、间隔和耗时记录");
        }
    }

    internal static async Task AcquireFightAndLootAsync()
    {
        var clock = new Clock();
        var preferred = new NearbyMonster(Guid.NewGuid(), 111, "优先怪", new(20, 0, 0));
        var other = new NearbyMonster(Guid.NewGuid(), 112, "普通怪", new(6, 0, 0));
        var tapped = new NearbyMonster(Guid.NewGuid(), 113, "归属怪", new(3, 0, 0), Tapped: true);
        var excluded = new NearbyMonster(Guid.NewGuid(), 114, "排除怪", new(4, 0, 0));
        var game = FreeGame(tapped with { Level = 15 }, excluded with { Level = 15 }, other with { Level = 15 }, preferred with { Level = 15 });
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [excluded.Name], [preferred.Name], clock, new FakeHuntNavigation());

        await bot.TickAsync(default);
        Check(game.Faces == 1 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "转向后进入选怪");
        game.World = game.World with { Target = new(other.Id, 60, true, false, other.Position, Level: 15) };
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0, "拒绝错误 GUID");
        clock.Advance(380);
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(preferred.Id, 60, true, false, preferred.Position, Level: 15) };
        game.Combat = Frame(preferred.Id) with { Keys = ImmutableDictionary<uint, string?>.Empty, ApproachRange = 5 };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Approach && game.Moves.Single().Route.Points.Single() == preferred.Position &&
            game.Moves.Single().ReachDistance <= 5m && game.Spells.Count == 0,
            $"射程外先接近 {bot.State} {game.Moves.Count} {game.Moves.FirstOrDefault()?.ReachDistance} {game.Spells.Count}");

        var facesBeforeCombat = game.Faces;
        game.Combat = Frame(preferred.Id);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]) && game.Faces == facesBeforeCombat + 1, "确认锁定后复核朝向，再释放起手");
        game.Combat = Frame(preferred.Id, 200, Opening.SpellId);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId, First.SpellId]), "起手确认后执行常规优先顺序");
        game.Combat = Frame(preferred.Id, 300, First.SpellId);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId, First.SpellId, Second.SpellId]), "普通根技能本轮让位");

        game.World = game.World with { Target = new(preferred.Id, 0, false, true, preferred.Position) };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot]), "只提交一次拾取，等待尸体状态");
        game.World = game.World with { Target = game.World.Target with { Lootable = false } };
        game.Monsters = new(Scope, [tapped, excluded, other]);
        await bot.TickAsync(default);
        clock.Advance(650);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Inputs[^1] == HuntInput.SelectEnemy, "拾取结束继续选下一只");
    }

    internal static Task LootAndSkinSameCorpseAsync() => VerifyLootAndSkinSameCorpseAsync(HuntMode.Stationary);

    internal static Task FreeHuntLootAndSkinAsync() => VerifyLootAndSkinSameCorpseAsync(HuntMode.Free);

    internal static async Task LootAndSkinAtThreeMetersAsync()
    {
        foreach (var mode in new[] { HuntMode.Stationary, HuntMode.Path, HuntMode.Free })
        {
            var clock = new Clock();
            var unit = FreeMonster("三米处的尸体", 15, 3);
            var game = FreeGame(unit);
            game.Combat = Frame(unit.Id);
            var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = mode });
            await bot.TickAsync(default);
            game.World = game.World with { Target = new(unit.Id, 80, true, false, unit.Position, unit.Level) };
            await bot.TickAsync(default);

            game.World = game.World with { Target = game.World.Target with { Health = 0, Lootable = true } };
            var point = unit.Position!.Value;
            var loot = LootFrame(unit.Id, Start, new(point, true, true)) with { SoftInteract = unit.Id };
            game.Loot = loot;
            await bot.TickAsync(default);
            Check(game.Moves.Count == 0 && game.LootActions.SequenceEqual([HuntLootAction.Loot]),
                $"{mode} 与尸体正好相距 3 米且交互目标有效时直接拾取。");

            game.Loot = loot with { Corpse = new(point, false, true), Selected = Guid.Empty };
            game.World = game.World with { Target = NoTarget };
            await bot.TickAsync(default);
            clock.Advance(600);
            await bot.TickAsync(default);
            Check(game.Moves.Count == 0 && game.LootActions.SequenceEqual([HuntLootAction.Loot, HuntLootAction.Skin]),
                $"{mode} 与同一尸体正好相距 3 米时可以开始剥皮。");
        }
    }

    internal static async Task FreeLootApproachesWithinThreeMetersAsync(bool smooth = false)
    {
        var clock = new Clock();
        var unit = FreeMonster("尸体旁可走", 15, 8);
        var next = FreeMonster("下一只", 15, 12);
        var point = unit.Position!.Value;
        var landing = new HuntRoutePoint(6, 0, 0);
        var game = FreeGame(unit);
        game.Combat = Frame(unit.Id);
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, SmoothNavigation = smooth });
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(unit.Id, 80, true, false, point, unit.Level) };
        await bot.TickAsync(default);

        var localCalls = nav.LocalCalls.Count;
        var directCalls = nav.DirectCalls.Count;
        var startCalls = nav.StartCalls;
        nav.Near = (position, target, reach) =>
            target == point && reach == 3 ? GroundRoute(position, landing) with
                { SmoothGround = smooth ? SmoothExecutionTests.OpenFloor : null } : null;
        nav.Direct = (_, _) => false;
        game.World = game.World with
        {
            Position = Position(new(5.2m, 0, 1.2m)),
            Target = game.World.Target with { Health = 0, Lootable = true }
        };
        game.Monsters = new(Scope, [next]);
        game.MoveOutcome = HuntMove.Blocked;
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Moves[0] is { PreciseNavigation: true, RefreshRoute: null } walk &&
            walk.Route.Points.SequenceEqual([point]) && walk.JumpWaypoints.Count == 0 && game.LootActions.Count == 0,
            "超出三维 3 米时朝尸体本身直走，尚未发出交互。");

        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.LootActions.Count == 0,
            "接近短暂受阻时保留当前尸体，未切下一只怪。");
        clock.Advance(1000);
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            Check(await keepMoving(game.World, token), "水平距离已进 3 米且三维距离仍在范围外时继续接近。");
            game.World = game.World with { Position = Position(new(5, 0, 0)) };
            Check(!await keepMoving(game.World, token), "走进 3 米后立即停止本次接近。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.LootActions.SequenceEqual([HuntLootAction.Loot]),
            "保留原尸体并在进入 3 米后拾取。");
        Check(nav.StartCalls == startCalls + 1 && nav.NearObstacles.Count == 1 && nav.LocalCalls.Count == localCalls &&
            nav.DirectCalls.Count == directCalls && nav.RecoveryCalls == 0 &&
            game.Moves[0].SmoothPursuit == smooth && (game.Moves[1].TakeAvoidance != null) == smooth &&
            game.Moves[1].Route.Points.SequenceEqual([landing]), "直走卡住后通过地面寻路接近可交互落点。");
    }

    internal static async Task LootBehindWallAsync()
    {
        foreach (var distance in new[] { 2, 8 })
        foreach (var skin in new[] { false, true })
        {
            var unit = FreeMonster("墙后尸体", 15, distance);
            var corpse = unit.Position!.Value;
            var corner = new HuntRoutePoint(0, 4, 0);
            var landing = new HuntRoutePoint(distance, 1, 0);
            var game = FreeGame(unit);
            var clock = new Clock();
            var nav = new FakeHuntNavigation
            {
                ClearLoot = (from, _) => from.Point == landing,
                Near = (from, goal, _) => GroundRoute(from, goal) with { Waypoints = [corner, landing] }
            };
            var bot = FreeBot(game, clock, nav);
            await bot.TickAsync(default);
            ConfirmTarget(game, unit);
            await bot.TickAsync(default);
            game.World = game.World with { Target = game.World.Target with { Health = 0, Lootable = true } };
            game.Monsters = new(Scope, []);
            game.LootRead = (id, _) => Task.FromResult(LootFrame(id, game.World.Position.Point,
                new(corpse, !skin, true)) with { SoftInteract = id });
            await bot.TickAsync(default);
            if (skin)
            {
                clock.Advance(600);
                await bot.TickAsync(default);
            }
            Check(game.Moves.Count == 1 && game.Moves[0].Route.Points.SequenceEqual([corner, landing]) &&
                game.LootActions.Count == 0, $"隔墙 {distance} 码应绕行，途中不能穿墙交互");
            nav.ClearLoot = (_, _) => false;
            await bot.TickAsync(default);
            Check(game.LootActions.Count == 0 && game.Moves.Count == 1, "抵达后重新受阻时拒绝交互和无效落点");
            nav.ClearLoot = (_, _) => true;
            clock.Advance(500);
            await bot.TickAsync(default);
            Check(game.LootActions.SequenceEqual([skin ? HuntLootAction.Skin : HuntLootAction.Loot]),
                "抵达可交互位置后再拾取或剥皮");
        }
    }

    internal static async Task LootInputChecksThreeDimensionalDistanceAsync()
    {
        foreach (var action in new[] { HuntLootAction.Loot, HuntLootAction.Skin })
        {
            var id = Guid.NewGuid();
            var atReach = new HuntRoutePoint(3, 0, 0);
            var loot = LootFrame(id, Start, new(atReach, action == HuntLootAction.Loot, true)) with { SoftInteract = id };
            var reader = new FakeReader { Loot = new(loot, true) };
            var input = new RecordingInput();
            using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
            var game = new DmaHuntSession(provider, input, input);
            var published = await game.ReadLootAsync(id, default);
            Check(await game.TryLootAsync(published, action, default), $"{action} 可在 3 米边界发键。");

            reader.Loot = new(loot with { Position = Position(new(1, 0, 0)) }, true);
            Check(!await game.TryLootAsync(published, action, default, current => current.Position.Point == Start)
                && input.Keys.SequenceEqual(["F"]), $"{action} 发键前使用新位置复核遮挡。");
            reader.Loot = new(loot with { Position = Position(new(0, 0, 1)) }, true);
            Check(!await game.TryLootAsync(published, action, default) && input.Keys.SequenceEqual(["F"]),
                $"{action} 发键前发现三维距离超出 3 米时拦截交互。");
        }
    }

    internal static async Task LootAndSkinTimeoutsAsync()
    {
        foreach (var action in new[] { HuntLootAction.Loot, HuntLootAction.Skin })
        foreach (var canDispatch in new[] { false, true })
        {
            var isLoot = action == HuntLootAction.Loot;
            var timeoutMs = isLoot ? (canDispatch ? 2_000 : 20_000) : 10_000;
            var clock = new Clock();
            var monster = FreeMonster("待拾取", 15, 2);
            var next = FreeMonster("下一只", 15, 4);
            var game = FreeGame(monster);
            game.Combat = Frame(monster.Id);
            var bot = FreeBot(game, clock, new FakeHuntNavigation());
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "测试先锁定待拾取的怪物。");
            game.World = game.World with { Target = new(monster.Id, 80, true, false, monster.Position, 15) };
            await bot.TickAsync(default);

            game.World = game.World with { Target = game.World.Target with { Health = 0, Eligible = false, Lootable = true } };
            game.Monsters = new(Scope, [next]);
            game.Loot = LootFrame(monster.Id, Start, new(monster.Position!.Value, isLoot, true)) with
            {
                Busy = !canDispatch,
                SoftInteract = monster.Id
            };
            await bot.TickAsync(default);
            if (!isLoot && canDispatch)
            {
                clock.Advance(600);
                await bot.TickAsync(default);
                game.Loot = game.Loot with { Busy = true };
            }
            clock.Advance(timeoutMs - 1);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Loot && game.Inputs.Count == 1 &&
                game.LootActions.SequenceEqual(canDispatch ? [action] : []),
                $"{action} 未满当前阶段的 {timeoutMs / 1000} 秒前保留原尸体。");

            clock.Advance(1);
            await bot.TickAsync(default);
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemy]),
                $"{action} 满 {timeoutMs / 1000} 秒未确认时继续选怪。");
        }
    }

    private static async Task VerifyLootAndSkinSameCorpseAsync(HuntMode mode)
    {
        var clock = new Clock();
        var unit = new NearbyMonster(Guid.NewGuid(), 111, "可剥皮怪", Point2, Level: 15);
        var game = FreeGame(unit);
        game.Combat = Frame(unit.Id);
        var bot = new HuntController(Settings with { Mode = mode }, game, NoOpAppLogger.Instance, [], [], clock,
            new FakeHuntNavigation());
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(unit.Id, 80, true, false, unit.Position, unit.Level) };
        await bot.TickAsync(default);

        game.World = game.World with { Target = new(unit.Id, 0, false, true, unit.Position) };
        await bot.TickAsync(default);
        Check(game.Moves.Single() is { PreciseNavigation: true, RefreshRoute: null } walk &&
            walk.Route.Points.SequenceEqual([Point2]) && game.LootActions.Count == 0, "对准尸体直走，进入范围后再拾取");
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot]), "进入交互距离，先按一次 F 拾取");

        game.World = game.World with { Target = NoTarget };
        var skinnable = LootFrame(unit.Id, Point2, new(Point2, false, true)) with { Selected = Guid.Empty, SoftInteract = unit.Id };
        game.Loot = skinnable with { WindowOpen = true, OwnWindow = true };
        clock.Advance(1000);
        await bot.TickAsync(default);
        Check(game.LootActions.Count == 1 && game.Inputs.Count == 1, "掉落窗口仍打开时不剥皮、不切目标");
        game.Loot = skinnable with { SoftInteract = Guid.NewGuid() };
        await bot.TickAsync(default);
        clock.Advance(650);
        await bot.TickAsync(default);
        Check(game.LootActions.Count == 1, "清空硬目标后不向其他软目标按 F");
        game.Loot = skinnable;
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot, HuntLootAction.Skin]), "以同一具尸体的软交互目标按第二次 F");
        game.Loot = skinnable with { Skinning = true, Busy = true };
        clock.Advance(2600);
        await bot.TickAsync(default);
        Check(game.LootActions.Count == 2 && game.Inputs.Count == 1, "剥皮读条期间保留当前工作");

        game.Loot = skinnable with { Corpse = new(Point2, false, false) };
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1 && bot.State == HuntState.Loot, "读条已停但产物窗口尚未出现，继续等服务器结果");
        clock.Advance(90);
        game.Loot = skinnable with { WindowOpen = true, OwnWindow = true, Corpse = new(Point2, true, false) };
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1, "剥皮已结束时等待产物窗口关闭");
        clock.Advance(100);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1, "本尸体的产物窗口打开时继续等待");
        game.Loot = game.Loot with { WindowOpen = false, OwnWindow = false };
        game.Monsters = new(Scope, [new(Guid.NewGuid(), 112, "下一只", Point1, Level: 15)]);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 2 && game.LootActions.Count == 2, "产物窗口关闭后即可选怪，即使尸体拾取位仍在");
    }

    internal static async Task ApproachWithinBoundPathRadiusAsync()
    {
        var inside = FreeMonster("边界", 15, 30);
        var outside = FreeMonster("界外", 15, 30.1m);
        var route = new HuntRouteSettings { MapId = Scope.Map, Points = [Point3], BindStationaryRadius = true, StationaryRadius = 100 };
        var settings = Settings with { StationaryRadius = 30, ReviveRoute = route, HuntRoute = route };
        var game = FreeGame(outside, inside);
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [outside.Name], new Clock(), new FakeHuntNavigation());
        await bot.TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([inside.Position!.Value]) && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            "忽略路径半径和终点，边界可选，界外优先怪不可选");
        ConfirmTarget(game, inside);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]), "边界目标可攻击");
        game.World = game.World with { Target = game.World.Target with { Position = outside.Position } };
        game.Monsters = new(Scope, [inside with { Position = outside.Position }]);
        game.Combat = Frame(inside.Id, 200, Opening.SpellId);
        await bot.TickAsync(default);
        Check(game.Spells.Count == 1 && game.Inputs.Count == 1 && game.Moves.Count == 0, "越界停止攻击和追击");
        var lost = FreeGame(inside);
        lost.OnFace = () => lost.Monsters = new(Scope, []);
        await NewBot(lost, new Clock(), settings).TickAsync(default);
        Check(lost.Faces == 1 && lost.Inputs.Count == 0, "转向时目标消失不发键");
        var interrupted = FreeGame(inside);
        interrupted.FaceOutcome = HuntMove.Interrupted;
        await NewBot(interrupted, new Clock(), settings).TickAsync(default);
        Check(interrupted.Faces == 1 && interrupted.Inputs.Count == 0, "转向未完成时不发送选敌键");

        var candidate = FreeMonster("横移", 15, 24);
        var closing = FreeGame(candidate);
        var clock = new Clock();
        var latest = new HuntRoutePoint(24, 1, 0);
        bool? followed = null;
        closing.FollowMovement = async (request, keep, ct) =>
        {
            clock.Advance(180);
            closing.Monsters = new(Scope, [candidate with { Position = latest }]);
            followed = await keep(closing.World, ct);
            return HuntMove.Interrupted;
        };
        var directBot = new HuntController(settings with { TargetAcquireDistance = 10 }, closing,
            NoOpAppLogger.Instance, [], [], clock);
        await directBot.TickAsync(default);
        var chase = closing.Moves.Single();
        Check(followed == true && closing.Inputs.Count == 0 && chase.CombatApproach && chase.MovingTarget?.Invoke() == latest,
            $"prelock combat={chase.CombatApproach} valid={followed} point={chase.MovingTarget?.Invoke()}");
    }

    internal static async Task DeathAndGhostAsync()
    {
        var clock = new Clock();
        var corpse = Position(Point3);
        var route = new HuntRouteSettings { MapId = Scope.Map, Points = [Point1, Point2, Point3], Loop = true };
        var game = new Fake();
        var navigation = new FakeHuntNavigation { Start = (_, _) => null };
        var bot = new HuntController(Settings with { ReviveRoute = route }, game, NoOpAppLogger.Instance, [], [], clock, navigation);
        await bot.TickAsync(default);
        game.World = game.World with { Life = HuntLife.Dead };
        await bot.TickAsync(default);
        Check(game.Releases == 1 && game.Inputs.Count == 0 && bot.State == HuntState.ReleaseSpirit, "死亡优先并立即松键");
        clock.Advance(650);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.ReleaseSpirit]), "等快照确认释放灵魂");

        game.World = game.World with { Life = HuntLife.Ghost, Corpse = corpse };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReachCorpse && game.Moves.Count == 0 && game.Inputs.Count == 1,
            "地面寻路失败时等待下一次规划");
        navigation.Start = (position, destination) => new(position.MapId, position.Point, [Point2, destination], 50);
        clock.Advance(4100);
        await bot.TickAsync(default);
        Check(navigation.StartCalls == 2 && bot.State == HuntState.ReachCorpse &&
            game.Moves.Single() is { PreciseNavigation: true } move && move.Route.Points.SequenceEqual([Point2, Point3]) &&
            game.Inputs.Count == 1, "鬼魂按 A* 航点顺序跑向尸体");
        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReclaimCorpse && game.Inputs.Last() == HuntInput.ReclaimCorpse, "接近尸体后才请求复活");
        game.World = game.World with { Corpse = null };
        clock.Advance(4100);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReclaimCorpse && game.Moves.Count == 1 && game.Inputs.Count == 2,
            "尸体先消失时继续等存活确认，不重新移动或点击");

        game.World = game.World with { Life = HuntLife.Alive, Corpse = null };
        navigation.Start = (position, destination) => GroundRoute(position, destination);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Moves.Skip(1).Select(move => move.Route.Points.Single()).SequenceEqual([Start]) &&
            game.Moves.All(move => move.FromStart && !move.Route.Loop && move.PreciseNavigation), "复活确认后直接返回原中心");
        Check(bot.State == HuntState.Acquire, "终点恢复挂机");
    }

    internal static async Task RecoveryRunsInHuntLoopAsync(HuntMode mode)
    {
        var route = new HuntRouteSettings { MapId = Scope.Map, Points = [Point1, Point2] };
        IReadOnlyList<HuntRoutePoint> returnPoints = mode == HuntMode.Free ? [] : [Point2];
        var selectionPoint = returnPoints.Count == 0 ? Point3 : returnPoints[^1];
        var expectedMoves = 1 + returnPoints.Count;
        var game = new Fake { World = FrameWorld() with { Life = HuntLife.Dead, PlayerLevel = 15 } };
        var target = new NearbyMonster(Guid.NewGuid(), 1, "复活后的目标", selectionPoint, Level: 15);
        game.MonsterRead = _ => Task.FromResult(new HuntMonsters(Scope,
            game.World.Life == HuntLife.Alive && game.Moves.Count >= expectedMoves &&
            game.World.Position.Point == selectionPoint ? [target] : []));
        var navigation = new FakeHuntNavigation
        {
            Near = (start, goal, _) => game.World.Life == HuntLife.Ghost
                ? new(start.MapId, start.Point, [Point2, goal], 40) : GroundRoute(start, goal)
        };
        var bot = new HuntController(Settings with { Mode = mode, ReviveRoute = route, HuntRoute = route, StationaryCenter = new(Scope.Map, Point2), HuntAreas = [new(new(Scope.Map, Point2), 20)] },
            game, NoOpAppLogger.Instance, [], [], navigation: navigation);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        game.OnInput = action =>
        {
            switch (action)
            {
                case HuntInput.ReleaseSpirit:
                    game.World = game.World with { Life = HuntLife.Ghost, Corpse = Position(Point3) };
                    break;
                case HuntInput.ReclaimCorpse:
                    game.World = game.World with { Life = HuntLife.Alive, Corpse = null };
                    break;
                case HuntInput.SelectEnemy:
                    stop.Cancel();
                    break;
            }
        };

        await Cancelled(() => bot.RunAsync(() => true, stop.Token));
        Check(game.Releases == 1 && navigation.StartCalls == expectedMoves &&
            game.Inputs.SequenceEqual([HuntInput.ReleaseSpirit, HuntInput.ReclaimCorpse, HuntInput.SelectEnemy]) &&
            game.Moves.Count == expectedMoves && game.Moves.All(move => move.PreciseNavigation) &&
            game.Moves[0].Route.Points.SequenceEqual([Point2, Point3]) &&
            game.Moves.Skip(1).Select(move => move.Route.Points.Single()).SequenceEqual(returnPoints),
            "账号挂机循环完成释放、A* 跑尸，并在对应模式的复活落点恢复选怪");
    }

    internal static async Task AutomaticRevivalRestartsFromFirstPointAsync()
    {
        var route = new HuntRouteSettings { MapId = Scope.Map, Points = [Point1, Point2, Point3] };
        var clock = new Clock();
        var game = new Fake { World = FrameWorld() with { Life = HuntLife.Dead } };
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { ReviveRoute = route, StationaryCenter = new(Scope.Map, Start) });
        await bot.TickAsync(default);
        game.World = game.World with { Life = HuntLife.Alive, Position = Position(Point3) };
        await bot.TickAsync(default);
        game.World = game.World with { Life = HuntLife.Dead };
        await bot.TickAsync(default);
        // The next snapshot is already alive at a location closest to a later point.
        game.World = game.World with { Life = HuntLife.Alive, Position = Position(Point2) };
        await bot.TickAsync(default);
        Check(game.Moves.Select(move => move.Route.Points.Single()).SequenceEqual([Start, Start]) &&
            game.Releases == 2 && game.Inputs.Count == 0, "自动复活跳过点击并返回原中心");
    }

    internal static async Task PatrolAndStalledTargetAsync()
    {
        var clock = new Clock();
        var unit = new NearbyMonster(Guid.NewGuid(), 111, "区域怪", Point3, Level: 15);
        var game = new Fake { World = FrameWorld() with { Position = Position(Point1), PlayerLevel = 15 } };
        var route = new HuntRouteSettings { MapId = Scope.Map, Points = [Point1, Point2, Point3], Loop = true, ReverseAtEnd = true };
        var bot = new HuntController(Settings with { Mode = HuntMode.Path, HuntRoute = route, HuntAreas = [new(new(1, Point1), 5), new(new(1, Point2), 5), new(new(1, Point3), 5)] },
            game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation());
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Moves.Select(move => move.Route.Points.Single()).SequenceEqual([Point2, Point3]),
            "多点依次到达，不执行录制路线");
        game.Monsters = new(Scope, [unit]);
        await bot.TickAsync(default);
        Check(game.Inputs.Last() == HuntInput.SelectEnemy, "路径上发现候选停止巡逻");
        clock.Advance(62000);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1 && bot.State is HuntState.TravelToStart or HuntState.Acquire, "锁不到目标时按配置排除并恢复巡逻");

        game.World = game.World with { Session = Scope with { Player = Guid.NewGuid() } };
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1, "不能使用别的角色的候选怪物");

        var wrongMap = new Fake { World = FrameWorld() with
            { Session = Scope with { Map = 2 }, Position = Position(Point1) with { MapId = 2 } } };
        wrongMap.Monsters = new(wrongMap.World.Session, [unit]);
        await NewBot(wrongMap, clock, Settings with { Mode = HuntMode.Path, HuntRoute = route, HuntAreas = [new(new(1, Point1), 5), new(new(1, Point2), 5), new(new(1, Point3), 5)] }).TickAsync(default);
        Check(wrongMap.Moves.Count == 0 && wrongMap.Inputs.Count == 0, "跨地图未到配置区域时不放行挂机动作");
    }

    internal static async Task DeathBetweenWaypointsAsync()
    {
        var route = new HuntRouteSettings { MapId = Scope.Map, Points = [Point1, Point2, Point3] };
        var game = new Fake { World = FrameWorld() with { Life = HuntLife.Dead } };
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with { ReviveRoute = route, StationaryCenter = new(Scope.Map, Point2) });
        await bot.TickAsync(default);
        game.World = game.World with { Life = HuntLife.Alive, Position = Position(Start) };
        await bot.TickAsync(default);
        game.World = game.World with { Life = HuntLife.Dead };
        await bot.TickAsync(default);
        game.World = game.World with { Life = HuntLife.Alive, Position = Position(Start) };
        await bot.TickAsync(default);
        Check(game.Releases == 2 && game.Moves.Select(move => move.Route.Points.Single()).SequenceEqual([Point2, Point2]),
            "两次复活都返回同一打怪点");

        var defending = new Fake { World = FrameWorld() with { Life = HuntLife.Dead } };
        var duringDefense = NewBot(defending, new Clock(), Settings with { ReviveRoute = route });
        await duringDefense.TickAsync(default);
        defending.World = defending.World with { Life = HuntLife.Alive, Target = new(Guid.NewGuid(), 100, true, false, Defending: true) };
        await duringDefense.TickAsync(default);
        Check(defending.Moves.Count == 0, "复活后先处理威胁，返回路径尚未开始");
        defending.World = defending.World with { Life = HuntLife.Dead, Target = NoTarget };
        await duringDefense.TickAsync(default);
        Check(defending.Releases == 2 && duringDefense.State == HuntState.ReleaseSpirit,
            "复活后防守期间再次死亡时开启新一轮恢复");
    }

    internal static async Task ActionAdapterAsync()
    {
        Check(WowActionBindings.TryNormalize("TAB", out var tab) && tab == "Tab" && KmBoxNetKeyboardInput.SupportsKey(tab),
            "客户端选敌键可由 KMBox 发送");
        var reader = new FakeReader();
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);
        var alive = await game.ReadWorldAsync(default);
        Check(!await game.TryInputAsync(alive, HuntInput.ReleaseSpirit, default) && input.Keys.Count == 0,
            "角色活着时不可释放灵魂");
        reader.World = alive with { Target = new(Guid.NewGuid(), 100, true, false) };
        Check(!await game.TryInputAsync(alive, HuntInput.SelectEnemy, default) && input.Keys.Count == 0,
            "当前锁定目标已变化时拦截原请求");

        reader.World = alive with { Life = HuntLife.Dead };
        var dead = await game.ReadWorldAsync(default);
        Check(!await game.TryInputAsync(dead, HuntInput.ReleaseSpirit, default) && input.LeftButtons.Count == 0,
            "未出现释放灵魂弹窗时不点击");
        var button = new RecoveryButton(2, new(500, 220, 100, 40));
        reader.RecoveryUi = new(Scope, new(new(550, 240), new(0, 0, 1280, 720)), ReleaseSpirit: button);
        Check(await game.TryInputAsync(dead, HuntInput.ReleaseSpirit, default) &&
            input.LeftButtons.SequenceEqual(["down", "up"]) && input.Keys.Count == 0, "点击实际释放灵魂按钮");
        reader.World = dead with { Life = HuntLife.Ghost, Corpse = Position(Point3) };
        var ghost = await game.ReadWorldAsync(default);
        reader.RecoveryUi = reader.RecoveryUi with { ReleaseSpirit = null, ReclaimCorpse = null };
        Check(!await game.TryInputAsync(ghost, HuntInput.ReclaimCorpse, default) && input.LeftButtons.Count == 2, "复活按钮尚未出现时不点击");

        reader.World = ghost with { Position = Position(Point3) };
        reader.RecoveryUi = reader.RecoveryUi with { ReclaimCorpse = button };
        var near = await game.ReadWorldAsync(default);
        reader.Pose = new(new(Scope, new(Position(Point3), new(0, 10, Now), true)), true);
        Check(await game.FaceAsync(near, Point3 with { X = Point3.X + 20 }, (_, _) => Task.FromResult(true), default) == HuntMove.Arrived &&
            input.CameraButtons.Count == 0, "跑尸后已对准时不按右键");
        Check(await game.TryInputAsync(near, HuntInput.ReclaimCorpse, default) && input.Keys.Count == 0 &&
            input.CameraButtons.Count == 0 && input.LeftButtons.SequenceEqual(["down", "up", "down", "up"]),
            "无视角按键时直接点击已经定位的复活按钮");
        var captures = 0;
        reader.RecoveryUiRead = () => ++captures < 3 ? reader.RecoveryUi : reader.RecoveryUi with { ReclaimCorpse = null };
        Check(!await game.TryInputAsync(near, HuntInput.ReclaimCorpse, default) && input.LeftButtons.Count == 4,
            "发左键前弹窗消失时取消点击");
        await game.ReleaseAsync(default);
        Check(input.Releases == 1, "恢复分支确实调用键鼠释放");
    }

    internal static async Task ReleasesRightButtonAfterTurnsAsync()
    {
        var reader = new FakeReader
        {
            Pose = new(new(Scope, new(Position(Start), new(0, 10, Now), false)), true)
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);
        var world = await game.ReadWorldAsync(default);
        var goal = new HuntRoutePoint(20, 0, 0);
        Check(await game.FaceAsync(world, goal, KeepFacing, default) == HuntMove.Arrived &&
            input.CameraButtons.Count == 0, "已对准目标时不按右键");
        reader.PoseRead = () => new(new(Scope, new(Position(Start),
            new(input.CameraButtons.LastOrDefault() == "down" ? 0 : 90, 10, Now), false)), true);
        Check(await game.FaceAsync(world, goal, KeepFacing, default) == HuntMove.Arrived &&
            input.CameraButtons.SequenceEqual(["down", "up"]), "转向完成后立即松开右键");
        Check(await game.FaceAsync(world, goal, (_, _) => Task.FromResult(input.CameraButtons.Count == 2), default)
            == HuntMove.Interrupted && input.CameraButtons.SequenceEqual(["down", "up", "down", "up"]),
            "转向中目标改变时也松开右键");
        reader.PoseRead = null;
        var next = Scope with { Player = Guid.NewGuid() };
        reader.Scope = next;
        reader.World = world with { Session = next };
        reader.Pose = new(new(next, new(Position(Start), new(0, 10, Now), false)), true);
        var newWorld = await game.ReadWorldAsync(default);
        Check(input.CameraButtons.Count == 4, "切换会话无需重复释放");
        Check(await game.FaceAsync(newWorld, goal, KeepFacing, default) == HuntMove.Arrived &&
            input.CameraButtons.Count == 4, "新会话已对准时不按右键");
        await game.ReleaseAsync(default);
        Check(input.Releases == 1, "挂机释放输入时清理相机控制");

        static Task<bool> KeepFacing(HuntWorld _, CancellationToken __) => Task.FromResult(true);
    }

    internal static async Task SnapshotFaultsAsync()
    {
        var one = new NearbyMonster(Guid.NewGuid(), 1, "甲", Point1);
        var two = new NearbyMonster(Guid.NewGuid(), 2, "乙", Point2);
        var reader = new FakeReader
        {
            Monsters = new(new(Scope, [one, two]), true),
            Pose = new(new(Scope, new(Position(Point1), null, false)), false)
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var original = await provider.ReadMonstersAsync(default);
        var subsequent = await provider.ReadHuntWorldPublicationAsync(default);
        var initial = subsequent.Value;
        Check(ReferenceEquals(provider.SurveyFor(subsequent).Survey,original) &&
            provider.SurveyFor(subsequent with { Stamp=subsequent.Stamp with { Generation=Guid.NewGuid() } }).Survey==null &&
            provider.SurveyFor(subsequent with { Stamp=subsequent.Stamp with { Version=1 } }).Survey==null,
            "承压观测只能用同代且早于当前人物版本的怪物列表");
        var originalPosition = await provider.ReadPositionAsync(default);
        reader.Fail = true;
        Check(ReferenceEquals(initial, await provider.ReadWorldAsync(default)) &&
            ReferenceEquals(original, await provider.ReadMonstersAsync(default)) &&
            ReferenceEquals(originalPosition, await provider.ReadPositionAsync(default)), "同会话失败保留发布值");
        var sent = false;
        Check(!await provider.TryHuntInputAsync(initial, (_, _) => Task.FromResult(sent = true), default) && !sent,
            "动作前的快照屏障禁止沿用旧状态发键");
        reader.Fail = false;
        reader.Monsters = new(new(Scope, [one with { Position = Point3 }]), false);
        var merged = await provider.ReadMonstersAsync(default);
        Check(!original.Incomplete && merged.Incomplete, "合并的怪物列表不能用于确认脱战");
        Check(merged.Units.Count == 2 && merged.Units.Single(unit => unit.Id == one.Id).Position == Point3, "部分扫描合并位置并保留漏读成员");
        reader.Monsters = new(new(Scope, []), false) { Removed = [one.Id] };
        Check((await provider.ReadMonstersAsync(default)).Units.Single().Id == two.Id, "已证实不存在的成员立即移除");
        reader.Monsters = new(new(Scope, []), true);
        Check((await provider.ReadMonstersAsync(default)).Units.Count == 0, "完整空集合清除旧成员");

        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(130)))
            await Cancelled(() => provider.ReadPoseAsync(stop.Token));
        reader.Pose = new(new(Scope, new(Position(Point2), new(5, 1, Now), null)), false);
        var (_, pose) = await provider.ReadPoseAsync(default);
        Check(pose.Position.Point == Point2 && !pose.IsDead, "独立有效的相机和生死合并后首次发布");

        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.Fail = true;
        using (var reset = new CancellationTokenSource(TimeSpan.FromMilliseconds(130)))
            await Cancelled(() => provider.ReadWorldAsync(reset.Token));
        using (var reset = new CancellationTokenSource(TimeSpan.FromMilliseconds(130)))
            await Cancelled(() => provider.ReadPositionAsync(reset.Token));
        reader.Fail = false;
        reader.World = FrameWorld() with { Session = reader.Scope, Life = HuntLife.Ghost, Position = Position(Point2) };
        Check(!await provider.TryHuntInputAsync(initial, (_, _) => Task.FromResult(sent = true), default) && !sent,
            "切换角色后禁止上个角色的输入");
        Check((await provider.ReadWorldAsync(default)).Life == HuntLife.Ghost, "发布新角色状态");
        Check((await provider.ReadPositionAsync(default)).Point == Point2, "独立坐标通道发布新角色，不要求相机和技能读数");
    }

    internal static async Task LootSnapshotAndDispatchAsync()
    {
        var id = Guid.NewGuid();
        var loot = LootFrame(id, Point1, new(Point1, true, false));
        var reader = new FakeReader { Loot = new(loot, true) };
        var input = new RecordingInput();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, log);
        var game = new DmaHuntSession(provider, input, input);
        Check(ReferenceEquals(loot, await game.ReadLootAsync(id, default)), "首次发布同尸体数据");
        reader.Fail = true;
        Check(ReferenceEquals(loot, await game.ReadLootAsync(id, default)) &&
            !await game.TryLootAsync(loot, HuntLootAction.Loot, default), "掉读保留发布值并拦截发键");

        var otherId = Guid.NewGuid();
        using (var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
            await Cancelled(() => game.ReadLootAsync(otherId, stop.Token));
        reader.Fail = false;
        Check(!await game.TryLootAsync(loot, HuntLootAction.Loot, default), "切换尸体分区后拦截旧的请求");
        reader.Loot = new(loot with { Id = otherId, Corpse = null }, true);
        Check((await game.ReadLootAsync(otherId, default)).Corpse is null, "新分区允许正式发布尸体不存在");
        var living = loot with { Id = otherId, Corpse = null, TargetAlive = true };
        reader.Loot = new(living, true);
        Check((await game.ReadLootAsync(otherId, default)).TargetAlive, "按原目标 GUID 发布存活状态。");
        reader.Fail = true;
        Check((await game.ReadLootAsync(otherId, default)).TargetAlive, "同会话短读时保留该目标最近发布的存活状态。");
        reader.Fail = false;
        reader.Loot = new(loot, true);
        Check(!(await game.ReadLootAsync(id, default)).TargetAlive, "切换目标后使用新分区的生死状态。");

        foreach (var blocked in new[]
        {
            loot with { Position = Position(Point3) }, loot with { SoftInteract = otherId },
            loot with { Selected = otherId }, loot with { WindowOpen = true, OwnWindow = true },
            loot with { Busy = true }
        })
        {
            reader.Loot = new(blocked, true);
            Check(!await game.TryLootAsync(loot, HuntLootAction.Loot, default), "交互前复核窗口、忙碌状态、距离及目标");
        }
        reader.Loot = new(loot, true);
        Check(!await game.TryLootAsync(loot, HuntLootAction.Skin, default), "普通尸体还有掉落时拦截剥皮");
        var hardTargetOnly = loot with { Corpse = new(Point1, false, true) };
        reader.Loot = new(hardTargetOnly, true);
        Check(!await game.TryLootAsync(hardTargetOnly, HuntLootAction.Skin, default), "仅硬目标选中不足以触发剥皮");
        var skin = loot with { Selected = Guid.Empty, SoftInteract = id, Corpse = new(Point1, false, true) };
        reader.Loot = new(skin, true);
        Check(await game.TryLootAsync(skin, HuntLootAction.Skin, default) && input.Keys.SequenceEqual(["F"]),
            "正式软交互对象为原尸体时允许剥皮");
        var limited = loot with { WindowOpen = true, OwnWindow = true, Limit = new(247834, 1, 1) };
        foreach (var changed in new[] { loot, limited with { OwnWindow = false }, limited with { Busy = true },
            limited with { Limit = new(247834, 0, 1) }, limited with { Limit = new(6948, 1, 1) } })
        {
            reader.Loot = new(changed, true);
            Check(!await game.TryLootAsync(limited, HuntLootAction.StepAway, default), "发 W 前复核同尸体、物品及持有量。");
        }
        reader.Loot = new(limited, true);
        reader.Fail = true;
        Check(!await game.TryLootAsync(limited, HuntLootAction.StepAway, default), "短读不允许按 W。");
        reader.Fail = false;
        Check(await game.TryLootAsync(limited, HuntLootAction.StepAway, default) && input.Keys.SequenceEqual(["F", "W"]),
            "同一尸体仅剩持有到顶的物品时短按一次 W。");
        var events = log.Entries.Where(e => e.EventName == "hunt.loot.input").ToArray();
        var reasons = events.Where(e => e.Fields["result"] is "blocked").Select(e => e.Fields["reason"]).ToHashSet();
        Check(new[] { "partition_changed", "preflight_incomplete", "busy", "window_open", "out_of_reach",
                "interaction_target_changed", "limit_changed" }.All(reasons.Contains) &&
            events.Where(e => e.Fields["result"] is "acknowledged").Select(e => e.Fields["key"]).SequenceEqual(["F", "W"]),
            "必须能查明临发拦截原因并分别确认 F 和 W 的设备回执。");
    }

    internal static void LootWindowReadScope()
    {
        const uint sources = 0x11000, slots = 0x12000, sourceCount = 0x13000, slotCount = 0x13010;
        const uint heap = 0x14000;
        var layout = new WowLootLayout(0, sources, sourceCount, slots, slotCount, new(0, 0, 0, 0, 0, 0));
        var data = new byte[0x16000];
        var reads = new List<(ulong Address, int Size)>();
        var moveHeap = false;
        var memory = new WowSkillMemory(0, null!, (address, length) =>
        {
            reads.Add((address, length));
            if (moveHeap && address == heap) data[slots + 8]++;
            return data.AsSpan((int)address, length).ToArray();
        });
        var target = Guid.NewGuid();
        data[slotCount] = 1;
        Check(layout.ReadWindow(memory, target) == (true, false, 0u) && !reads.Any(x => x.Address == slots),
            "无来源时只核实槽数量，不取物品行。");
        data[sourceCount] = 1;
        Guid.NewGuid().TryWriteBytes(data.AsSpan((int)sources + 16));
        reads.Clear();
        Check(layout.ReadWindow(memory, target) == (true, false, 0u) &&
            reads.Contains((sources + 16, 16)) && reads.All(x => x.Address != slots && x.Address != slotCount),
            "其他尸体只读来源 GUID，跳过槽表。");
        target.TryWriteBytes(data.AsSpan((int)sources + 16));
        data[slots + 4] = 1;
        data[slots + 16] = 42;
        reads.Clear();
        Check(layout.ReadWindow(memory, target) == (true, true, 42u) && reads.Contains((slots, 20)),
            "单槽只读至物品编号。");
        reads.Clear();
        Check(layout.ReadWindow(memory, target, checkRemaining: false) == (true, true, 0u) &&
            reads.All(x => x.Address != slotCount && x.Address != slots), "无需离开尸体时不读剩余物品。");
        data[sourceCount] = 2;
        reads.Clear();
        Check(layout.ReadWindow(memory, target) == (true, true, 0u) && reads.All(x => x.Address != slots),
            "多来源不判断唯一剩余物品。");
        data[sourceCount] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan((int)slotCount), uint.MaxValue);
        data[slots] = 2;
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan((int)slots + 8), heap);
        data[heap + 0xC0 + 4] = 1;
        data[heap + 0xC0 + 16] = 17;
        reads.Clear();
        Check(layout.ReadWindow(memory, target) == (true, true, 17u) && reads.Contains((heap, 0xC0 + 20)) &&
            reads.Count(x => x.Address == slots) == 2, "堆槽保留首尾核验，不多读最后一行尾部。");
        moveHeap = true;
        try { layout.ReadWindow(memory, target); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("槽表指针变化时不能发布剩余物品。");
    }

    internal static void LootSignatures()
    {
        var rows = new byte[4 * 0xC0];
        var book = rows.AsSpan(2 * 0xC0);
        BinaryPrimitives.WriteUInt32LittleEndian(book[4..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(book[8..], 4);
        BinaryPrimitives.WriteUInt32LittleEndian(book[0x10..], 247834);
        Check(WowLootLayout.RemainingItem(rows) == 247834, "忽略三个已清空槽。");
        rows[0] = 1;
        Check(WowLootLayout.RemainingItem(rows) == 0, "存在其他类型的掉落时不离开。");
        rows[0] = 0;
        rows[4] = 1;
        rows[0x10] = 159;
        Check(WowLootLayout.RemainingItem(rows) == 0, "存在其他物品时不离开。");
        var code = new Dictionary<uint, string>
        {
            [0x2FAF890] = "488B0DD9201003488B05DA201003493BCC",
            [0x2B3FA92] = "488B05A78B87030FB6FA4C8BC983F8FF750F4C8B051D8487038B050F848703EB074C8D05068487038BC0486BC878",
            [0x2B40834] = "488B050D8A870383F8FF0F4405037E8703660F6EC8",
            [0x2795820] = "F781581E0000000000047418F781601E000000000200750CF68194000000407403B001C3"
        };
        var corpse = WowCorpseLayout.Resolve((rva, _) => rva == 0x2795820
            ? Convert.FromHexString(code[rva]) : throw new InvalidOperationException("接近尸体不应解析拾取窗口。"));
        var layout = WowLootLayout.Resolve((rva, _) => rva != 0x2795820
            ? Convert.FromHexString(code[rva]) : throw new InvalidOperationException("不应重复核实剥皮布局。"), corpse);
        Check(layout is { SoftInteract: 0x60B1970, Sources: 0x63B7EC0, SourceSelector: 0x63B8640,
            Slots: 0x63B8648, SlotSelector: 0x63B9248, Corpse: { UnitFlags: 0x1E58, UnitFlags3: 0x1E60,
            SkinFlag: 0x04000000, SkinBlockedFlag: 0x00020000, DynamicFlags: 0x94, SkinReadyFlag: 0x40 } },
            "解析 71542 的拾取来源、软交互和剥皮标志");
        code[0x2795820] = code[0x2795820].Replace("0000407403", "0000207403", StringComparison.Ordinal);
        try { WowLootLayout.Resolve((rva, _) => Convert.FromHexString(code[rva])); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("错版本的剥皮标志必须拒绝。");
    }

    internal static void TypedSnapshotBoundary()
    {
        Check(typeof(TaxiInteraction).GetProperties().Select(property => property.Name).Order(StringComparer.Ordinal)
            .SequenceEqual(["Alive", "OnTaxi", "Position", "Session"]),
            "登机角色快照只发布会话、存活、飞行状态和位置，不携带选中或软交互目标。");
        var channels = typeof(WowSkillSnapshotProvider).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(field => field.FieldType.Name == "Channel`1").OrderBy(field => field.Name, StringComparer.Ordinal).ToArray();
        var expectedChannels = new List<string> { "AccountCharacter", "AuctionBag", "AuctionClose", "AuctionDraftPrice", "AuctionInventory", "AuctionPostState", "AuctionSaleState", "AuctionSellTab", "AuctionWindow",
                "BagAccessFacts", "BagExpansion", "BagRoomProbe", "BagUi", "CampNpcs", "Care", "CareActivityFacts", "UsableBagItems", "UsableBagSlot", "CareFacts", "CareFeedback", "CareVitals", "CarriedArrows", "Catalog", "Categories", "Character", "CleanupNpc", "Combat", "CombatAmmo", "CombatFacts", "Defense", "DiscardList", "DiscardUi", "EquipmentItems", "GearPointer", "GearUi", "GoodsDialog", "HawkActivityFacts", "HearthstoneCd", "HearthstoneHome", "Inventory", "InventoryAccessFacts", "Knife", "KnifeShop", "Loot", "MailboxInteraction", "MailboxObjects", "MailboxWindow", "MaintenanceCheck", "MaintenanceSupplies", "MapUi", "Merchant", "MerchantCursor",
                "MerchantFriendlyTarget", "MerchantInteractionTarget", "MerchantJunk", "MerchantRepair", "MerchantShop", "MovementPanels", "Nearby", "Panels", "Players", "Pose", "Position", "PricedDiscardList", "QuiverArrows", "RadarMarkers", "RangedWeapon", "RecoveryCharacter", "RecoveryEquipment",
                "RecoveryUi", "ReloadSafety", "RepairItems", "RepairResult", "RevivalSurvey", "ScopedCare", "SelectionTracking", "ServiceWorld", "SkillNames", "Skinning", "SpiritHealer", "SpiritHealerFacts", "SpiritHealerUi", "StartupBindings", "StartupCatalog", "Status", "StatusFacts", "StatusFeedback", "TargetFacts", "TaxiClickTarget", "TaxiMap", "Trainer", "TransactionItem", "UiReload", "WakeBags", "WakeCharacter", "WakeMap", "WakeSpells", "Wallet", "World" };
#if WOW_LOCAL_AUCTION
        expectedChannels.AddRange(["Browse", "BrowseIds", "BrowseNames", "BrowseItems", "BrowseScroll", "Commodity", "PluginSales", "ScanListing"]);
#endif
        expectedChannels.AddRange(["Candidate", "CorpseApproach", "Engagement", "CityBuffs", "DeviceCharacterName", "QualityListing", "TurnCamera"]);
        Check(channels.Select(field => field.Name).SequenceEqual(expectedChannels.Order(StringComparer.Ordinal)),
            "挂机、技能、拾取、路径、整备和复活频道全注册在固定类型目录");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in channels)
        {
            var channel = field.GetValue(null);
            var type = field.FieldType;
            Check(field.IsInitOnly && type.IsNestedPrivate && type.IsSealed &&
                type.GetProperty("Name")?.GetValue(channel) is string name && name.Length > 0 && names.Add(name),
                $"快照通道 {field.Name} 必须是唯一的私有固定注册。");
            Check((bool)type.GetProperty("Partitioned")!.GetValue(channel)! ==
                (field.Name is "Candidate" or "CorpseApproach" or "Engagement" or "AuctionBag" or "CampNpcs" or "UsableBagSlot" or "Loot" or "RepairResult" or "SelectionTracking" or "TransactionItem"),
                $"快照通道 {field.Name} 分区配置错误。");
            var partialChannels = new[] { "AccountCharacter", "Candidate", "CampNpcs", "Care", "Catalog", "Character", "Combat", "Inventory", "MailboxObjects", "MaintenanceSupplies", "Nearby", "Players", "Pose", "RecoveryCharacter", "StartupCatalog", "World" };
            Check((type.GetProperty("Merge")!.GetValue(channel) is not null) == partialChannels.Contains(field.Name),
                $"快照通道 {field.Name} 的字段合并策略未声明。");
            Check((type.GetProperty("UiReloadFailure")!.GetValue(channel) is not null) == (field.Name == "TaxiMap"),
                $"快照通道 {field.Name} 的界面重载条件未登记。");
        }

        var sourceRoot = new DirectoryInfo(AppContext.BaseDirectory);
        while (sourceRoot is not null && !File.Exists(Path.Combine(sourceRoot.FullName, "WOWwow.sln")))
            sourceRoot = sourceRoot.Parent;
        if (sourceRoot is null) return;
        var lootSource = File.ReadAllText(Path.Combine(sourceRoot.FullName, "Wow", "Application", "Hunting", "HuntController.Loot.cs"));
        foreach (var method in new[] { "private async Task ConfirmKillsAfterDefenseAsync(", "private async Task<PendingLoot> TakeNearestLootAsync(" })
        {
            var start = lootSource.IndexOf(method, StringComparison.Ordinal);
            var body = lootSource[start..lootSource.IndexOf("\n    }", start, StringComparison.Ordinal)];
            Check(body.Contains("game.ReadEngagementAsync(") && !body.Contains("game.ReadLootAsync("),
                $"补确认和队列排序只需要原目标生死与位置 · {method}");
        }
        var rawReaders = new HashSet<string>(StringComparer.Ordinal)
        {
            "WowMonsterProbe.cs", "WowRoutePositionProbe.cs", "WowSkillReader.cs", "WowSkillReader.Login.cs", "WowLoginWindows.cs"
        };
        var collectors = new HashSet<string>(StringComparer.Ordinal)
        {
            "WowSkillReader.Hunt.cs", "WowSkillSnapshotProvider.Rounds.cs", "WowSkillSnapshotProvider.cs", "WowSkillSnapshotProvider.Merchant.cs", "WowSkillSnapshotProvider.Auction.cs",
            "WowSkillSnapshotProvider.Panels.cs", "WowSkillSnapshotProvider.CommonRecovery.cs", "WowSkillSnapshotProvider.RecoverySteps.cs", "WowSkillSnapshotProvider.Care.cs", "WowSkillSnapshotProvider.Equipment.cs", "WowSkillSnapshotProvider.BagExpansion.cs", "WowSkillSnapshotProvider.BagUse.cs",
            "WowSkillSnapshotProvider.Hearthstone.cs", "WowSkillSnapshotProvider.CampNpcs.cs", "WowSkillSnapshotProvider.Transactions.cs",
            "WowSkillSnapshotProvider.Mailbox.cs", "WowSkillReader.Mailbox.cs", "WowSkillSnapshotProvider.Discard.cs",
            "WowSkillSnapshotProvider.Skinning.cs", "WowSkillSnapshotProvider.SpiritHealer.cs", "WowSkillSnapshotProvider.Status.cs", "WowSkillSnapshotProvider.Taxi.cs",
            "WowSkillReader.UiRecovery.cs", "WowSkillSnapshotProvider.UiRecovery.cs",
            "WowLoginSnapshotProvider.cs", "WowExitSnapshotProvider.cs"
        };
        // Discover new typed collectors automatically, including default interface methods.
        var readerType = typeof(WowSkillReader);
        var captureNames = readerType.GetInterfaces().Append(readerType)
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(method => !method.IsPrivate && (method.Name.StartsWith("Observe", StringComparison.Ordinal) ||
                method.ReturnType.IsGenericType && method.ReturnType.GetGenericTypeDefinition() == typeof(SkillObservation<>)))
            .Select(method => method.Name)
            .Concat(new[] { "GetSession", "ReadGameProcesses", "ReadForeground", "ReadLauncherForegroundWindow",
                "ReadLauncherHeader", "ReadWindows", "ReadCursor", "ObserveGameExit", "ObserveLoginScreen" })
            .Distinct(StringComparer.Ordinal).Select(System.Text.RegularExpressions.Regex.Escape);
        var captureCall = new System.Text.RegularExpressions.Regex(
            @"\.\s*(?:" + string.Join("|", captureNames) + @")\s*\(");
        var compositions = new[] { "DmaSkillWorker.cs", "DmaScheduledGame.cs", "WowSkillProbe.cs", "WowSkillSnapshotProvider.cs" };
        var projects = new[] { "Wow", "Wow.Runtime", "Wow.Cloud.Server", "Wow.Cloud.Contracts", "Wow.Updater", "Wow.Tools",
            "Hardware.Dma", "Hardware.KmBox", "SkillScheduling" };
        foreach (var project in projects)
        foreach (var file in Directory.EnumerateFiles(Path.Combine(sourceRoot.FullName, project), "*.cs", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(sourceRoot.FullName, file).Replace('\\', '/');
            if (path.Split('/').Any(segment => segment is "obj" or "bin")) continue;
            var content = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            var providerDirectory = path.StartsWith("Wow/Infrastructure/Vmm/", StringComparison.Ordinal);
            if (!providerDirectory || name.StartsWith("Dma", StringComparison.Ordinal))
                Check(!new[] { "ObjectRowLookup", "LocalPlayerSlot", "TablePages.", "WowSkillSignatures.Resolve(" }
                    .Any(term => content.Contains(term, StringComparison.Ordinal)), $"按需读取只能留在采集层 · {path}");
            if (!providerDirectory || name is not ("WowSkillReader.UiRecovery.cs" or "WowSkillSnapshotProvider.UiRecovery.cs"))
                Check(!content.Contains("ObserveHuntReloadSafety(", StringComparison.Ordinal) &&
                    !content.Contains("ReadReloadSafety(", StringComparison.Ordinal),
                    $"挂机重载安全检查只能经 Provider 发布 · {path}");
            if (!providerDirectory || name != "DmaHuntSession.UiRecovery.cs")
                Check(!content.Contains("\"/reload\"", StringComparison.Ordinal), $"重载命令必须共用会话输入入口 · {path}");
            if (!providerDirectory || name is not ("DmaHuntSession.Taxi.cs" or "DmaHuntSession.Maintenance.cs" or
                "DmaHuntSession.UiRecovery.cs"))
                Check(!content.Contains("ReloadGameUiAsync", StringComparison.Ordinal),
                    $"只有局部角色恢复、飞行和拍卖窗口可以调用重载输入入口 · {path}");
            if (!providerDirectory || name is not ("WowSkillSnapshotProvider.Taxi.cs" or "WowSkillSnapshotProvider.UiRecovery.cs"))
                Check(!content.Contains("TryRecoverUiAsync", StringComparison.Ordinal),
                    $"普通快照和发键核验不能触发界面重载 · {path}");
            if (!providerDirectory || name is not ("DmaHuntSession.UiRecovery.cs" or "WowSkillSnapshotProvider.UiRecovery.cs"))
                Check(!content.Contains("RecoverHuntReadAsync(", StringComparison.Ordinal),
                    $"挂机重载只能由局部恢复经快照提供层核验 · {path}");
            if (!providerDirectory || !rawReaders.Contains(name))
                Check(!System.Text.RegularExpressions.Regex.IsMatch(content,
                    @"\b(?:MemRead\w*|ReadProcessMemory|GetModuleBase)\b"), $"客户端原始读取越界 · {path}");
            // VendorDialog.cs also contains an adapter. Exempt only the provider channel registration.
            if (providerDirectory && name == "VendorDialog.cs")
                content = content.Replace("((IVendorDialogSource)source).ObserveVendorDialog(session, token)", "", StringComparison.Ordinal);
            if (providerDirectory && name == "WowSkillSnapshotProvider.Players.cs")
                content = content.Replace("((IWowPlayerSource)source).ObservePlayers(session, token)", "", StringComparison.Ordinal);
            if (providerDirectory && name == "WowSkillSnapshotProvider.Tracking.cs")
                content = content.Replace("((IWowSelectionTrackingSource)source).ObserveSelectionTracking(session, candidate, token)", "", StringComparison.Ordinal);
            if (providerDirectory && name == "WowRecoveryUi.AuctionBrowse.cs")
                content = content
                    .Replace("(source, session, _, _) => ((IAuctionBrowseSource)source).ObservePluginReport(session)", "", StringComparison.Ordinal)
                    .Replace("(source, session, _, _) => ((IAuctionBrowseSource)source).ObserveAuctionScroll(session)", "", StringComparison.Ordinal)
                    .Replace("(source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, BrowseMode.Controls)", "", StringComparison.Ordinal)
                    .Replace("(source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, BrowseMode.Ids)", "", StringComparison.Ordinal)
                    .Replace("(source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, BrowseMode.Names)", "", StringComparison.Ordinal)
                    .Replace("(source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, BrowseMode.Catalog)", "", StringComparison.Ordinal);
            if (providerDirectory && name == "WowRecoveryUi.Commodity.cs")
                content = content.Replace("(source, session, _, _) => ((ICommoditySource)source).ObserveCommodity(session)", "", StringComparison.Ordinal);
            if (!providerDirectory || !collectors.Contains(name))
                Check(!captureCall.IsMatch(content), $"必须由快照提供层调用原始采集和实时会话核验 · {path}");
            if (!providerDirectory || !compositions.Contains(name))
                Check(!content.Contains("new WowSkillReader(", StringComparison.Ordinal), $"必须在快照组合入口创建采集器 · {path}");
            var parts = path.Split('/');
            if (parts[1] is "Application" or "Core" or "Desktop" ||
                providerDirectory && (name.StartsWith("DmaHuntSession", StringComparison.Ordinal) || name is "DmaAuctionListing.cs" or "DmaAuctionListing.Scan.cs" or "DmaAuctionScan.cs" ||
                    name != "DmaMerchantSale.cs" && name.StartsWith("DmaMerchantSale.", StringComparison.Ordinal)))
                Check(!new[] { "Vmmsharp", "WowSkillReader", "ObservationSource", "RequireFresh", "requireCurrent", "SkillObservation<",
                        "UnobservedMonsterFactions", "UnobservedMonsterTargets", "UnobservedBagDetails", "UnobservedBagPrices",
                        "BindingReadIncomplete", "UnobservedSkillKeys",
                        "MaintenanceSupplyFields", "ReadHuntSuppliesAsync", "CaptureComplete(", "UnverifiedIds",
                        "SnapshotRound", "ActionRequest<", "ActionRead<", "SupplyParts", "MerchantSlotSample",
                        "RevivalCoverageComplete", "LastReadAt", "SessionAvailable",
                        "ReadRecoveryChannel(", "CaptureAndPublish(" }
                    .Any(token => content.Contains(token, StringComparison.Ordinal)), $"业务层只能读取已发布快照 · {path}");
        }
    }

    internal static void DecisionsRequirePublishedSnapshots()
    {
        var providerMethods = typeof(WowSkillSnapshotProvider).GetMethods(BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        var radar = providerMethods.Single(method => method.Name == "CacheRadarUnits");
        Check(radar.GetParameters().Select(p => p.ParameterType).SequenceEqual(
            new[] { typeof(SkillGameSession), typeof(PublishedWowSnapshot<RadarUnits>) }),
            "雷达缓存只能接收正式标记快照");
        var violations = providerMethods.Where(method => method.GetParameters().Any(parameter =>
        {
            var type = parameter.ParameterType;
            if (!type.IsGenericType || !typeof(Delegate).IsAssignableFrom(type)) return false;
            return type.GetGenericArguments().Any(argument => argument.IsGenericType &&
                argument.GetGenericTypeDefinition() == typeof(SkillObservation<>));
        })).Select(method => method.Name).Distinct().ToList();
        foreach (var owner in new[] { typeof(IWowSkillObservationSource), typeof(WowSkillBook), typeof(WowSkillRanges) })
        foreach (var accept in owner.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(method => method.Name.StartsWith("Accept", StringComparison.Ordinal)))
        {
            var input = accept.GetParameters().Single().ParameterType;
            if (!input.IsGenericType || input.GetGenericTypeDefinition() != typeof(PublishedWowSnapshot<>))
                violations.Add($"{owner.Name}.{accept.Name}");
        }
        Check(violations.Count == 0, "业务判断回调和启动绑定入口不能接收采集对象。" + string.Join(", ", violations));
    }

    internal static void CorpseSignatureAndCoordinates()
    {
        var code = new Dictionary<uint, string>
        {
            [0x1E3D364] = "F6848E90172205407438F680D826000010742F400FB6C7",
            [0x1E0AAFB] = "4885C07412F780581E0000000008007406400FB6C7",
            [0x1E482DB] = "4885C0740FF68094000000107406400FB6C7",
            [0x276074D] = "F68194000000047406B801000000C3",
            [0x10F4C53] = "488D0D06A1D504F30F7F45E7E81C377F01F30F106D97",
            [0x28E8686] = "F20F104340F20F11078B4348894708E9"
        };
        var life = WowHuntLayout.Resolve((rva, _) => rva == 0x1E3D364
            ? Convert.FromHexString(code[rva]) : throw new InvalidOperationException("判断鬼魂不需要尸体坐标或拾取标志。"));
        Check(life.GhostOffset == 0x26D8, "鬼魂字段独立解析");
        var layout = WowHuntLayout.Resolve((rva, _) => Convert.FromHexString(code[rva]));
        Check(layout is { GhostOffset: 0x26D8, GhostMask: 0x10, CorpseRva: 0x5E4ED60, CorpseX: 0x40, CorpseZ: 0x48 },
            "相对寻址解析出鬼魂与尸体记录");
        var record = new byte[0x4C];
        BinaryPrimitives.WriteUInt32LittleEndian(record, Scope.Map);
        BinaryPrimitives.WriteSingleLittleEndian(record.AsSpan(0x40), 17.5f);
        BinaryPrimitives.WriteSingleLittleEndian(record.AsSpan(0x44), -26f);
        BinaryPrimitives.WriteSingleLittleEndian(record.AsSpan(0x48), 3f);
        Check(layout.ReadCorpse((rva, size) => rva == layout.CorpseRva && size == record.Length ? record : []) is
            { MapId: 1, Point: { X: 17.5m, Y: -26, Z: 3 } }, "尸体 XYZ 使用世界坐标");
        record[0x28] = 1;
        Check(layout.ReadCorpse((_, _) => record) is null, "载具相对坐标不会交给世界寻路");

        code[0x1E3D364] = code[0x1E3D364].Replace("10", "20", StringComparison.Ordinal);
        try { WowHuntLayout.Resolve((rva, _) => Convert.FromHexString(code[rva])); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("错版本字段必须拒绝。");
    }

    internal static void CorpsePopupMemory()
    {
        const ulong listAddress = 0x11000;
        const ulong arrayAddress = 0x12000;
        const ulong activeDialog = 0x13000;
        const ulong fontAddress = 0x14000;
        const ulong textAddress = 0x15000;
        var list = new byte[0x48];
        BinaryPrimitives.WriteUInt64LittleEndian(list.AsSpan(0x20), arrayAddress);
        BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(0x40), 2);
        var values = new byte[2 * 0x18];
        BinaryPrimitives.WriteUInt64LittleEndian(values, activeDialog);
        values[8] = 5;
        var font = new byte[12];
        BinaryPrimitives.WriteUInt16LittleEndian(font.AsSpan(2), 8);
        BinaryPrimitives.WriteUInt64LittleEndian(font.AsSpan(4), textAddress);
        var text = new byte[96];
        "接受"u8.CopyTo(text);
        text[7] = 0x81;
        (ulong Address, byte[] Bytes)[] regions =
            [(listAddress, list), (arrayAddress, values), (fontAddress + 0x1E4, font), (textAddress, text)];
        var memory = new WowSkillMemory(0, null!, (address, length) =>
        {
            var region = regions.Single(region => address >= region.Address && address + (uint)length <= region.Address + (uint)region.Bytes.Length);
            return region.Bytes.AsSpan((int)(address - region.Address), length).ToArray();
        });

        Check(WowRecoveryUi.ReadShownDialogArray(memory, listAddress).SequenceEqual([activeDialog]),
            "活动弹窗从数组指针读取，允许空元表和未使用数组项");
        Check(WowRecoveryUi.ReadLabel(memory, fontAddress) == "接受", "按钮文字在首个空字符处结束");
    }

    internal static async Task SkillRetryUsesOriginalAttemptAsync()
    {
        var target = Guid.NewGuid();
        var game = new Fake { Combat = Frame(target) };
        var clock = new Clock();
        var rotation = new SkillRotation(Settings.Skills with { OpeningEnabled = false }, game, NoOpAppLogger.Instance, clock);
        await rotation.TickAsync(default);
        Check(rotation.NextPollDelay().TotalMilliseconds is >= 70 and <= 90, "poll stays responsive");
        clock.Advance(114);
        await rotation.TickAsync(default);
        Check(game.Spells.SequenceEqual([First.SpellId]), "未到重试节拍时不让位且不重按");
        clock.Advance(235 - 114);
        game.Combat = Frame(target, 180);
        await rotation.TickAsync(default);
        clock.Advance(235);
        game.Combat = Frame(target, 260);
        await rotation.TickAsync(default);
        clock.Advance(235);
        game.Combat = Frame(target, 340);
        await rotation.TickAsync(default);
        Check(game.Spells.Count == 4 && game.Spells.All(id => id == First.SpellId), "待确认的远程普通技能继续按节拍补按");
        game.Combat = Frame(target, 180, First.SpellId) with { GameTick = 420 };
        await rotation.TickAsync(default);
        await rotation.TickAsync(default);
        Check(game.Spells.Count == 5 && game.Spells[^1] == Second.SpellId, "迟到的冷却仍以首次发键作为确认依据");
    }

    private static HuntController NewBot(Fake game, Clock clock, AccountAutomationSettings settings) =>
        new(settings, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation());
    private static HuntWorld FrameWorld() => new(Scope, Position(Start), HuntLife.Alive, NoTarget, null)
    {
        PlayerMana = new(500, 500), PetKeys = new("OemPlus", "D0")
    };
    private static RoutePosition Position(HuntRoutePoint point) => new(Scope.Map, point, Now);
    private static HuntLoot LootFrame(Guid id, HuntRoutePoint player, HuntLootCorpse? corpse) =>
        new(Scope, Position(player), HuntLife.Alive, id, id, Guid.Empty, corpse, false, false, false, false);
    private static SkillCombatFrame Frame(Guid target, uint time = 100, uint spell = 0) =>
        new(Scope, target, true, time, 0, 0, 0, 0, 0, 0, false,
            spell == 0 ? [] : [new(spell, 0, 0, 0, 0, 0, 133, time, 1500)],
            ImmutableDictionary<uint, string?>.Empty.Add(Opening.SpellId, "D1").Add(First.SpellId, "D2").Add(Second.SpellId, "D3"));

    private static SkillCombatFrame FrameWithOpening(Guid target) => Frame(target) with
    {
        OpeningSkills = ImmutableDictionary<uint, OpeningSkillStatus>.Empty.Add(Opening.SpellId, new("D1", SkillReadiness.Ready))
    };

    private static void Check(bool result, string detail)
    {
        if (!result) throw new InvalidOperationException(detail);
    }

    private static async Task Cancelled(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("预期等待在快照层取消。");
    }

    private sealed class Clock : TimeProvider
    {
        private long _elapsed;
        public override DateTimeOffset GetUtcNow() => Now.AddMilliseconds(_elapsed);
        public override long GetTimestamp() => _elapsed;
        public override long TimestampFrequency => 1000;
        internal void Advance(long milliseconds) => _elapsed += milliseconds;
    }

    private sealed partial class Fake : IHuntSession, IHuntCareSession, ISpiritHealerRecoverySession
    {
        internal MonsterView? SelectionView { get; set; }
        public Task<MonsterView?> ReadMonsterViewAsync(SkillGameSession session, CancellationToken token) =>
            Task.FromResult(SelectionView);
        internal HuntWorld World = FrameWorld();
        internal bool? RecoveryEquipmentBroken = false;
        internal HuntSpiritHealer? Healer;
        internal Func<SpiritHealerProgress, SpiritHealerProgress>? AdvanceHealer;
        internal int HealerInteractions;
        internal HuntMonsters Monsters = new(Scope, []);
        internal bool PairSurvey=true;
        public HuntMonsters? CombatSurvey => PairSurvey?Monsters:null;
        public CombatPressure? CurrentPressure { get; set; }
        internal HuntTrainingRecorder? ClearanceRecorder;
        public ClearanceChoice? CaptureClearance(HuntWorld world,long survey,long observed,TargetChoice pick,Guid[] candidates)=>
            ClearanceRecorder?.CaptureClearance(world,WorldGeneration,survey,observed,pick,candidates);
        public PackSignal? CurrentPack { get; set; }
        public ChainSignal? CurrentChain { get; set; }
        public Guid WorldGeneration { get; set; }
        internal bool EnforceShotGuard;
        internal SkillCombatFrame Combat = Frame(Guid.Empty);
        internal HuntLoot? Loot;
        internal readonly Dictionary<Guid, HuntLootCorpse> Corpses = [];
        internal readonly List<HuntInput> Inputs = [];
        internal readonly List<string> PetSummonKeys = [];
        internal readonly List<HuntLootAction> LootActions = [];
        internal HuntLootAction? RejectedLootAction;
        internal readonly List<Guid> LootTargets = [];
        internal readonly List<RouteExecutionRequest> Moves = [];
        internal readonly List<HuntRoutePoint> FacedPoints = [];
        internal readonly List<HuntRoutePoint> PreciselyFacedPoints = [];
        internal readonly List<uint> Spells = [];
        internal Func<CancellationToken, Task<HuntWorld>>? WorldRead;
        internal Func<CancellationToken, Task<HuntMonsters>>? MonsterRead;
        internal Func<CancellationToken, Task<HuntMonsters?>>? CurrentMonsterRead;
        internal Func<Guid, CancellationToken, Task<HuntLoot>>? LootRead;
        internal Func<CancellationToken, Task>? ReleaseInput;
        internal Action<SkillGameSession>? CharacterRecovery;
        public Task RecoverCharacterAsync(SkillGameSession expected, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            CharacterRecovery?.Invoke(expected);
            return Task.CompletedTask;
        }
        internal HuntMove MoveOutcome = HuntMove.Arrived;
        internal HuntMove FaceOutcome = HuntMove.Arrived;
        internal bool? LastFaceAllowed;
        internal bool DirectMovementClear = true;
        internal Func<RouteExecutionRequest, Func<HuntWorld, CancellationToken, Task<bool>>, CancellationToken, Task<HuntMove>>? FollowMovement;
        internal Action? OnMove;
        internal Action? OnFace;
        internal Action<uint>? OnCast;
        internal Action? OnRevive;
        internal Action<HuntInput>? OnInput;
        internal int Faces;
        internal int Releases;
        internal HuntCareSnapshot Care = null!;
        internal readonly List<CareRule> CareActions = [];
        internal bool CareAccepted=true;

        internal int CareReads;
        public Task<HuntCareSnapshot> ReadCareAsync(CancellationToken token)
        {
            CareReads++;
            return Task.FromResult(Care);
        }
        public Task<bool> TryCarePostureAsync(HuntCareSnapshot expected, CareRestSettings rest, bool sit, CancellationToken token)
        {
            CarePosture.Add(sit);
            return Task.FromResult(true);
        }

        internal readonly List<bool> CarePosture = [];

        public Task<bool> TryCareActionAsync(HuntCareSnapshot expected, CareRule rule, CancellationToken token)
        {
            CareActions.Add(rule);
            return Task.FromResult(CareAccepted);
        }
        internal int SafetyReads;
        public Task<HuntWorld> ReadSafetyWorldAsync(CancellationToken token)
        {
            SafetyReads++;
            return ReadWorldAsync(token);
        }
        public Task<HuntWorld> ReadWorldAsync(CancellationToken token) => WorldRead?.Invoke(token) ?? Task.FromResult(World);
        public Task<bool?> TryReadBrokenEquipmentForRecoveryAsync(HuntWorld expected, CancellationToken token) =>
            Task.FromResult(RecoveryEquipmentBroken);
        public Task<HuntSpiritHealer?> TryReadSpiritHealerAsync(HuntWorld expected, CancellationToken token) =>
            Task.FromResult(Healer);
        public Task<bool> TryInteractWithSpiritHealerAsync(HuntWorld expected, HuntSpiritHealer healer, CancellationToken token)
        {
            HealerInteractions++;
            return Task.FromResult(true);
        }
        public Task<SpiritHealerProgress> TryAdvanceSpiritHealerAsync(HuntWorld expected, HuntSpiritHealer healer,
            SpiritHealerProgress previous, CancellationToken token) => Task.FromResult(AdvanceHealer?.Invoke(previous) ?? SpiritHealerProgress.None);
        public Task<bool?> ReadReclaimButtonAsync(HuntWorld expected, CancellationToken token) =>
            Task.FromResult<bool?>(World.MatchesGhostCorpse(expected) &&
                PathRecordingBuffer.Distance(World.Position.Point, World.Corpse!.Point) <= 5);
        public bool IsDirectMovementClear(RoutePosition position, HuntRoutePoint target) => DirectMovementClear;
        public Task<HuntMonsters> ReadMonstersAsync(CancellationToken token) => MonsterRead?.Invoke(token) ?? Task.FromResult(Monsters);
        public async Task<HuntMonsters?> ReadMonstersInSessionAsync(SkillGameSession session, CancellationToken token)
        {
            var value = CurrentMonsterRead is { } read ? await read(token) : await ReadMonstersAsync(token);
            return value?.Session == session ? value : null;
        }
        public async Task<HuntRevivalSurvey?> ReadRevivalSurveyAsync(SkillGameSession session, CancellationToken token)
        {
            var value = await ReadMonstersInSessionAsync(session, token);
            return value is null ? null : new(value.Session, value.Units, value.Contacts);
        }
        public int FullLootReads;
        public Task<HuntLoot> ReadLootAsync(Guid id, CancellationToken token)
        {
            FullLootReads++;
            return ReadTargetFixtureAsync(id, token);
        }

        public async Task<HuntCorpseApproach?> ReadCorpseApproachAsync(SkillGameSession session, Guid id, CancellationToken token)
        {
            var value = await ReadTargetFixtureAsync(id, token);
            return new(value.Session, value.Position, value.Life, value.Id, value.Selected, value.Corpse);
        }

        public async Task<HuntEngagement?> ReadEngagementAsync(SkillGameSession session, Guid id, CancellationToken token)
        {
            var value = await ReadTargetFixtureAsync(id, token);
            return new(value.Session, value.Id, value.Selected, value.TargetAlive, value.Corpse?.Position);
        }

        private Task<HuntLoot> ReadTargetFixtureAsync(Guid id, CancellationToken token)
        {
            if (LootRead is { } read) return read(id, token);
            if (Loot is { } snapshot && snapshot.Id == id) return Task.FromResult(snapshot);
            var corpse = Corpses.GetValueOrDefault(id) ?? (World.Target is { Health: 0, Position: { } point } target && target.Id == id
                ? new HuntLootCorpse(point, World.Target.Lootable, false) : null);
            return Task.FromResult(LootFrame(id, World.Position.Point, corpse) with
            {
                Session = World.Session, Life = World.Life, Selected = World.Target.Id,
                SoftInteract = Corpses.ContainsKey(id) && World.Target.Id == Guid.Empty ? id : Guid.Empty
            });
        }
        public Task<bool> TryLootAsync(HuntLoot expected, HuntLootAction action, CancellationToken token, Func<HuntLoot, bool>? canInteract = null)
        {
            if (canInteract?.Invoke(expected) == false) return Task.FromResult(false);
            LootActions.Add(action);
            LootTargets.Add(expected.Id);
            return Task.FromResult(action != RejectedLootAction);
        }
        internal Action? OnCombatRead;
        public Task<SkillCombatFrame> ReadAsync(CancellationToken token)
        {
            OnCombatRead?.Invoke();
            return Task.FromResult(Combat);
        }
        public Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected, uint spellId, CancellationToken token,
            bool opening = false, bool melee = false, CombatPreferences style = default,
            Func<SkillCombatFrame, bool>? confirmCast = null)
        {
            if (confirmCast?.Invoke(Combat) == false) return Task.FromResult<SkillCombatFrame?>(null);
            Spells.Add(spellId);
            OnCast?.Invoke(spellId);
            return Task.FromResult<SkillCombatFrame?>(Combat);
        }
        internal Func<Guid, CancellationToken, Task<bool>>? AuthorizeCandidate;
        internal bool AmbiguousSelection;
        internal bool SimulateMouseMiss;
        internal decimal? LastSelectionReach;
        public async Task<bool> TryInputAsync(HuntWorld expected, HuntInput action, CancellationToken token, Guid petEnemy = default,
            Guid candidate = default, decimal? selectionReach = null, bool requireAttacker = false, ShotGuard? shotGuard = null,
            Action? onSelectionOutOfRange = null, Action? onMouseMiss = null, Action<HuntSelectionVeto>? onSelectionBlocked = null)
        {
            LastSelectionReach = selectionReach;
            if (EnforceShotGuard && shotGuard!=null &&
                (Monsters.Units.FirstOrDefault(u=>u.Id==candidate)?.Position is not { } point ||
                 !shotGuard(World,SelectionView,point,token))) return false;
            if (SimulateMouseMiss && action == HuntInput.SelectEnemy)
            {
                onMouseMiss?.Invoke();
                return false;
            }
            if (petEnemy != Guid.Empty && !World.IsPetAttacking(petEnemy)) return false;
            if (requireAttacker && !Monsters.Units.Any(unit => unit.Id == candidate && World.IsDefenseTarget(unit))) return false;
            if (candidate != Guid.Empty && AuthorizeCandidate is { } authorize &&
                !await authorize(candidate, token).ConfigureAwait(false))
            {
                if (!AmbiguousSelection) onSelectionBlocked?.Invoke(new(
                    Monsters.CarriedUnits.Contains(candidate) ? Monsters.Units.FirstOrDefault(u => u.Id == candidate) : null));
                return false;
            }
            Inputs.Add(action);
            OnInput?.Invoke(action);
            return true;
        }
        public Task<bool> TrySummonPetAsync(HuntWorld expected, string key, CancellationToken token)
        {
            PetSummonKeys.Add(key);
            return Task.FromResult(true);
        }
        public Task<bool> TryRevivePetAsync(HuntWorld expected, string key, CancellationToken token)
        {
            OnRevive?.Invoke();
            return World.CanRevivePet ? TrySummonPetAsync(expected, key, token) : Task.FromResult(false);
        }
        public async Task<HuntMove> MoveAsync(HuntWorld expected, RouteExecutionRequest request,
            Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token)
        {
            Moves.Add(request);
            if (FollowMovement is { } follow) return await follow(request, keepMoving, token);
            var outcome = MoveOutcome;
            MoveOutcome = HuntMove.Arrived;
            if (outcome != HuntMove.Arrived) return outcome;
            OnMove?.Invoke();
            if (!await keepMoving(World, token)) return HuntMove.Interrupted;
            World = World with { Position = World.Position with { Point = request.Route.Points[^1] } };
            return HuntMove.Arrived;
        }
        internal double? LastCombatYawTolerance;
        public async Task<HuntMove> FaceAsync(HuntWorld expected, HuntRoutePoint target,
            Func<HuntWorld, CancellationToken, Task<bool>> keepFacing, CancellationToken token, bool precise = false,
            double? combatYawTolerance = null, Func<HuntRoutePoint>? currentAim = null)
        {
            Faces++;
            LastCombatYawTolerance = combatYawTolerance;
            FacedPoints.Add(target);
            if (precise) PreciselyFacedPoints.Add(target);
            OnFace?.Invoke();
            LastFaceAllowed = await keepFacing(World, token);
            if (LastFaceAllowed.Value && currentAim != null) FacedPoints[^1] = currentAim();
            return LastFaceAllowed.Value ? FaceOutcome : HuntMove.Interrupted;
        }
        public Task ReleaseAsync(CancellationToken token)
        {
            Releases++;
            return ReleaseInput?.Invoke(token) ?? Task.CompletedTask;
        }
    }

    private sealed partial class FakeReader : IWowSkillObservationSource, IWowHuntObservationSource, IWowHuntCareObservationSource,
        IWowCharacterObservationSource, IWowSpiritHealerObservationSource, IWowSelectionTrackingSource
    {
        internal Func<Guid>? TrackingSelection;
        public SkillObservation<SelectionTrackingFrame> ObserveSelectionTracking(SkillGameSession session, Guid candidate, CancellationToken token)
        {
            var ui=RecoveryUiRead?.Invoke()??RecoveryUi;
            var pose=PoseRead?.Invoke()??Pose;
            var monsters=MonsterRead?.Invoke()??Monsters;
            var unit=monsters.Value.Units.FirstOrDefault(m=>m.Id==candidate);
            return Observe(new SkillObservation<SelectionTrackingFrame>(new(session,candidate,TrackingSelection?.Invoke() ?? World.Target.Id,World.Life,
                World.OnTaxi??false,World.Position.Point,unit?.Position,unit is not null,
                pose.Value.Fields.Camera?.Projection,ui.Cursor),
                pose.Complete&&RecoveryUiComplete&&monsters.Complete));
        }
        internal bool Fail;
        internal bool SessionMissing;
        internal Func<SkillGameSession?>? SessionRead;
        internal Action? PrepareRead;
        public void PrepareSession(SkillGameSession session) => PrepareRead?.Invoke();
        internal bool WorldComplete = true;
        internal SkillGameSession Scope = HuntTests.Scope;
        internal HuntWorld World = FrameWorld();
        internal SkillObservation<HuntLoot> Loot = null!;
        internal Func<Guid, CancellationToken, SkillObservation<HuntCorpseApproach>>? ApproachRead;
        internal Func<Guid, CancellationToken, SkillObservation<HuntEngagement>>? EngagementRead;
        internal Func<Guid, CancellationToken, SkillObservation<HuntLoot>>? LootRead;
        internal SkillObservation<HuntMonsters> Monsters = new(new(HuntTests.Scope, []), true);
        internal SkillObservation<HuntPoseObservation> Pose = null!;
        internal Func<SkillObservation<HuntPoseObservation>>? PoseRead;
        internal HuntRecoveryUi RecoveryUi = new(HuntTests.Scope, new(new(0, 0), new(0, 0, 1280, 720)));
        internal bool RecoveryUiComplete = true;
        internal Func<HuntRecoveryUi>? RecoveryUiRead;
        internal HuntSpiritHealer? Healer;
        internal SpiritHealerReadings? HealerCandidates;
        internal Func<SkillObservation<HuntWorld>>? WorldRead;
        internal Func<SkillObservation<SkillCombatFrame>>? CombatRead;
        internal Func<uint, SkillObservation<SkillCombatFrame>>? CombatInputRead;
        internal Func<SkillObservation<HuntMonsters>>? MonsterRead;
        internal Func<SkillObservation<HuntCareSnapshot>>? CareRead;
        internal Func<CareAction, SkillObservation<HuntCareSnapshot>>? CareInputRead;
        internal Func<SkillObservation<CharacterIdentity>>? CharacterRead;
        internal Func<SkillObservation<CharacterIdentity>>? DeviceNameRead;
        public SkillObservation<CharacterIdentity> ObserveDeviceCharacterName(SkillGameSession session, CancellationToken token) =>
            Observe(DeviceNameRead?.Invoke() ?? throw new NotSupportedException());
        internal int PositionReads;
        internal Action<CharacterIdentity?>? CharacterRequested;
        internal bool RequireFreshCharacter;
        public SkillObservation<CharacterIdentity> ObserveCharacter(SkillGameSession session, CancellationToken token,
            CharacterIdentity? known = null, bool freshLookup = false)
        {
            Check(!RequireFreshCharacter || freshLookup, "局部恢复必须重新遍历角色表。");
            CharacterRequested?.Invoke(known);
            return Observe(CharacterRead?.Invoke() ?? throw new NotSupportedException());
        }
        public SkillObservation<HuntCareSnapshot> ObserveCare(SkillGameSession session, CancellationToken token) =>
            Observe(CareRead?.Invoke() ?? throw new NotSupportedException());
        public SkillObservation<HuntCareSnapshot> ObserveCareInput(SkillGameSession session, CareAction action, CancellationToken token) =>
            CareInputRead is { } read ? Observe(read(action)) : ObserveCare(session, token);
        public SkillGameSession? GetSession() => SessionRead is { } read ? read() : SessionMissing ? null : Scope;
        public bool UsesPetBindings { get; set; }
        internal int StartupReads;
        internal SkillObservation<SkillCatalog>? FirstStartup;
        internal SkillObservation<SkillCatalog> Startup = new(new(1, [], [
            new(1, false, SkillBarActionKind.Spell, 883, ["OemPlus"]),
            new(2, false, SkillBarActionKind.Spell, 982, ["D0"])]), true);
        public SkillObservation<SkillCatalog> ObserveStartupCatalog(SkillGameSession session, CancellationToken token)
        {
            StartupReads++;
            return StartupReads == 1 && FirstStartup is { } first ? first : Startup;
        }
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) =>
            CombatRead is { } read ? Observe(read()) : throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombatInput(SkillGameSession session, uint spellId, CancellationToken token) =>
            CombatInputRead is { } read ? Observe(read(spellId)) : ObserveCombat(session, token);
        internal Func<SkillObservation<HuntWorld>>? ServiceWorldRead;
        public SkillObservation<HuntWorld> ObserveServiceWorld(SkillGameSession session, CancellationToken token) =>
            ServiceWorldRead?.Invoke() ?? ObserveHuntWorld(session, token);
        public SkillObservation<HuntWorld> ObserveHuntWorld(SkillGameSession session, CancellationToken token) =>
            Observe(WorldRead?.Invoke() ?? new SkillObservation<HuntWorld>(World, WorldComplete));
        public SkillObservation<HuntCorpseApproach> ObserveCorpseApproach(SkillGameSession session, Guid id, CancellationToken token) =>
            Observe(ApproachRead!(id, token));

        public SkillObservation<HuntEngagement> ObserveEngagement(SkillGameSession session, Guid id, CancellationToken token) =>
            Observe(EngagementRead!(id, token));

        public SkillObservation<HuntLoot> ObserveHuntLoot(SkillGameSession session, Guid id, CancellationToken token) =>
            Observe(LootRead?.Invoke(id, token) ?? Loot);
        internal Func<Guid, SkillObservation<HuntMonsters>>? CandidateRead;
        public SkillObservation<HuntMonsters> ObserveCandidate(SkillGameSession session, Guid id, CancellationToken token) =>
            CandidateRead is { } read ? Observe(read(id)) : ObserveHuntMonsters(session, token);
        public SkillObservation<HuntMonsters> ObserveHuntMonsters(SkillGameSession session, CancellationToken token) =>
            Observe(MonsterRead?.Invoke() ?? Monsters);
        public SkillObservation<HuntPoseObservation> ObserveHuntPose(SkillGameSession session, CancellationToken token) =>
            Observe(PoseRead?.Invoke() ?? Pose);
        internal Func<RouteCamera>? TurnCameraRead;
        public SkillObservation<HuntCameraObservation> ObserveHuntCamera(SkillGameSession session, CancellationToken token)
        {
            var camera = TurnCameraRead?.Invoke() ?? (PoseRead?.Invoke() ?? Pose).Value.Fields.Camera;
            return Observe(new SkillObservation<HuntCameraObservation>(
                new(session, camera ?? throw new IOException("镜头短读")), true));
        }
        public SkillObservation<HuntRecoveryUi> ObserveRecoveryUi(SkillGameSession session, CancellationToken token) =>
            Observe(new SkillObservation<HuntRecoveryUi>(RecoveryUiRead?.Invoke() ?? RecoveryUi, RecoveryUiComplete));
        public SkillObservation<RecoveryEquipmentObservation> ObserveRecoveryEquipment(SkillGameSession session, CancellationToken token)
        {
            if (CheckSupplies is null) return Observe(new SkillObservation<RecoveryEquipmentObservation>(new(session, false, false), true));
            var sample = CheckSupplies(SupplyParts.Durability).Value;
            if (!sample.DurabilityObserved) throw new IOException("耐久短读");
            return new(new(session, sample.HasBrokenEquipment!.Value, sample.NeedsRepair!.Value), true);
        }
        public SkillObservation<SpiritHealerObservation> ObserveSpiritHealer(SkillGameSession session, CancellationToken token) =>
            Observe(new SkillObservation<SpiritHealerObservation>(new(session, Healer), true) { SpiritHealers = HealerCandidates });
        public SkillObservation<HuntRecoveryUi> ObserveSpiritHealerUi(SkillGameSession session, CancellationToken token) =>
            ObserveRecoveryUi(session, token);
        public SkillObservation<RoutePosition> ObservePosition(SkillGameSession session, CancellationToken token)
        {
            PositionReads++;
            return Observe(new SkillObservation<RoutePosition>(World.Position, true));
        }
        private T Observe<T>(T value) => !Fail ? value : throw new IOException("simulated DMA short read");
    }

    internal sealed class RecordingInput : IKeyboardInput, IInputStateReset, ITextInput, Wow.Core.Input.IMouseMotionSource
    {
        public Wow.Core.Input.MouseMotionSettings Motion { get; set; } = Wow.Core.Input.MouseMotionSettings.Default;
        internal readonly List<string> Keys = [];
        internal readonly List<string> CameraButtons = [];
        internal readonly List<string> LeftButtons = [];
        internal readonly List<string> SubmittedText = [];
        private string? _typedText;
        internal Action? OnLeftDown;
        internal Action? OnRightDown;
        internal Action? OnForwardDown;
        internal Action<string>? OnKeyPress;
        internal bool FailLeftDown;
        internal bool FailLeftUp;
        internal bool FailKeyPress;
        internal bool FailTextInput;
        internal Action? OnRightUp;
        internal Action<int, int>? OnMouseMove;
        internal int Releases;
        internal int ForwardUps;
        internal int ForwardDowns;
        internal bool ControlDown;

        public Task<OperationResult> PressKeyAsync(string key, TimeSpan holdDuration, CancellationToken cancellationToken)
        {
            Keys.Add(key);
            OnKeyPress?.Invoke(key);
            if (key == "Enter" && _typedText is { } text)
            {
                SubmittedText.Add(text);
                _typedText = null;
            }
            return Task.FromResult(FailKeyPress ? OperationResult.Fail("Simulated lost key acknowledgement.") : OperationResult.Ok());
        }
        public Task<OperationResult> TypeTextAsync(string text, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailTextInput) return Task.FromResult(OperationResult.Fail("Simulated text input failure."));
            _typedText = text;
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> ReleaseAllAsync(CancellationToken cancellationToken)
        {
            Releases++;
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> KeyDownAsync(string key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key == "ControlKey") ControlDown = true;
            if (key == "W") { ForwardDowns++; OnForwardDown?.Invoke(); }
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> KeyUpAsync(string key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (key == "ControlKey") ControlDown = false;
            if (key == "W") ForwardUps++;
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> MouseDownAsync(InputMouseButton button, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (button == InputMouseButton.Middle)
            {
                CameraButtons.Add("middle-down");
                OnForwardDown?.Invoke();
                return Task.FromResult(OperationResult.Ok());
            }
            (button == InputMouseButton.Left ? LeftButtons : CameraButtons).Add("down");
            if (button == InputMouseButton.Left) OnLeftDown?.Invoke();
            if (button == InputMouseButton.Right) OnRightDown?.Invoke();
            return Task.FromResult(button == InputMouseButton.Left && FailLeftDown
                ? OperationResult.Fail("Simulated lost mouse-down acknowledgement.") : OperationResult.Ok());
        }
        public Task<OperationResult> MouseUpAsync(InputMouseButton button, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (button == InputMouseButton.Left ? LeftButtons : CameraButtons).Add(button == InputMouseButton.Middle ? "middle-up" : "up");
            if (button == InputMouseButton.Right) OnRightUp?.Invoke();
            return Task.FromResult(button == InputMouseButton.Left && FailLeftUp
                ? OperationResult.Fail("Simulated lost mouse-up acknowledgement.") : OperationResult.Ok());
        }
        public Task<OperationResult> MoveMouseRelativeAsync(int deltaX, int deltaY, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (OnMouseMove is not { } move) throw new NotSupportedException();
            move(deltaX, deltaY);
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> ScrollMouseAsync(int wheelDelta, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
