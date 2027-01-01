using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task CheckLearnedExitAsync(HuntLossModel model)
    {
        foreach (var enabled in new[]{false,true})
        {
            // Keep the current opponent out of the neutral aggro cost. Both straight
            // and bent exits must reach the model for this comparison.
            var enemy = FreeMonster("current",15,2) with { Target=Scope.Player };
            var game = FreeGame(enemy,EliteAt(new(25,0,0)));
            ConfirmTarget(game,enemy);
            game.World = game.World with { PlayerInCombat=true, Target=game.World.Target with { Defending=true } };
            var nav = new FakeHuntNavigation
            {
                Local = (start,end,_) => Math.Abs(end.Y) < .01m ? GroundRoute(start,end) :
                    new CoordinateRoute(start.MapId,start.Point,[new(-8,end.Y/2,0),end],
                        RouteFollower.Distance(start.Point,end)+.5)
            };
            var bot = new HuntController(Settings with { Mode=HuntMode.Free },game,NoOpAppLogger.Instance,
                [],[],new Clock(),nav,combatReposition:true,exitModel:model,applyExitModel:enabled);
            await bot.TickAsync(default);
            var exit = bot.TrainingContext().Exit!;
            Check(exit.Model == model.Revision && exit.Suggested > 0 && exit.Selected == (enabled ? exit.Suggested : 0) &&
                exit.Options[exit.Selected].Y == (float)game.Moves.Single().Route.Points[^1].Y &&
                exit.Options[exit.Selected].Turns == (enabled ? 1 : 0),
                $"shadow vs active learned exit {enabled} {System.Text.Json.JsonSerializer.Serialize(exit)}");
            game.World = game.World with { Position=Position(game.Moves.Single().Route.Points[^1]),
                Target=game.World.Target with { Position=new(18,0,0) } };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && bot.TrainingContext().Engaged == enemy.Id,"do not immediately chase back into danger");
        }
    }

    internal static async Task CombatRepositionAsync()
    {
        foreach (var scenario in new[] { "elite", "ordinary", "attacking", "new", "death", "session", "off", "blocked", "patrolBlocked", "preview", "previewTimeout" })
        {
            var enemy = FreeMonster("current",15,2,true) with { Target=Scope.Player };
            var patrol = scenario is "ordinary" or "attacking" or "patrolBlocked" or "preview" or "previewTimeout" ? FreeMonster("patrol",15,30,true) : EliteAt(new(25,0,0));
            var game = FreeGame(enemy,patrol);
            ConfirmTarget(game,enemy);
            game.World = game.World with { Target=game.World.Target with { Defending=true } };
            var nav = new FakeHuntNavigation();
            if (scenario is "blocked" or "patrolBlocked") nav.Local = (_,_,_) => null;
            bool preview=scenario is "preview" or "previewTimeout" or "patrolBlocked";
            if (scenario=="previewTimeout")
            {
                var original=nav.Local;
                bool delay=true;
                nav.Local=(start,point,ground)=>
                {
                    if (delay) {delay=false;Thread.Sleep(60);}
                    return original(start,point,ground);
                };
            }
            var clock = new Clock();
            var bot = new HuntController(Settings with { Mode=HuntMode.Free },game,NoOpAppLogger.Instance,
                [],[],clock,nav,combatReposition:scenario != "off",collectTargets:true,
                escapeEnabled:preview,previewRetreat:preview);
            game.WorldGeneration=Guid.NewGuid();
            game.LastWorldVersion=1;
            game.World=game.World with {PlayerHealth=new(90,100),PlayerInCombat=true};
            bool? continued = null;
            game.FollowMovement = async (request,keep,token) =>
            {
                var context = bot.TrainingContext();
                Check(context is { LeavingDanger:true, Exit.InCombat:true, Exit.Result:"moving" } &&
                    context.Exit.Options.Length is >= 1 and <= 6 && context.Exit.Viable >= context.Exit.Options.Length,
                    "selected route and alternatives");
                var end = request.Route.Points[^1];
                var option = context.Exit!.Options[0];
                Check(option.X == (float)end.X && option.Y == (float)end.Y, "first candidate is the executed exit");
                clock.Advance(750);
                Check(await keep(game.World,token),"original pursuer should not cancel the exit");
                if (scenario == "new") game.Monsters = new(Scope,[enemy,patrol,
                    FreeMonster("add",15,3) with { Target=Scope.Player }]);
                if (scenario == "death") game.World = game.World with { Target=game.World.Target with { Health=0 } };
                if (scenario == "session") game.World = game.World with { Session=Scope with { Player=Guid.NewGuid() } };
                clock.Advance(750);
                continued = await keep(game.World,token);
                return continued.Value ? HuntMove.Arrived : HuntMove.Interrupted;
            };
            if (scenario is "ordinary" or "attacking" or "patrolBlocked" or "preview" or "previewTimeout")
            {
                if (scenario is "ordinary" or "preview" or "previewTimeout") game.Combat = game.Combat with { GlobalCooldown = true };
                foreach (var x in new[] { 30,27,24 })
                {
                    game.Combat = game.Combat with { GameTick = game.Combat.GameTick + 750 };
                    game.Monsters = new(Scope,[enemy with {Rank=MonsterRank.Normal},patrol with { Position=new(x,0,0),Rank=MonsterRank.Normal }]){Publication=32-x};
                    await bot.TickAsync(default);
                    clock.Advance(750);
                }
            }
            else await bot.TickAsync(default);
            if (scenario is "ordinary" or "patrolBlocked" or "preview" or "previewTimeout")
            {
                var evidence=bot.TrainingContext().Patrol;
                Check(evidence?.Decision.Decision==(scenario=="patrolBlocked"?"blocked":"route") &&
                    evidence.Decision.Survey==8 && evidence.Decision.Health==90,"published patrol alternatives "+scenario);
                var frames=new List<HuntTrainingFrame>();
                var recorder=new HuntTrainingRecorder(Scope.Player,4,"Collect",frames.Add,bot.TrainingContext,clock,
                    MonsterAvoidanceSettings.Default,bot.TrainingPolicy(null));
                recorder.Observe(game.World,game.WorldGeneration,10,false);
                recorder.Observe(game.World,game.WorldGeneration,11,false);
                var recorded=HuntTrainingFrame.Unpack(frames[0].Pack());
                var decision=recorded.PatrolDecision!;
                Check(scenario switch
                {
                    "preview"=>decision.EscapePreview is {Planned:16,Viable:>0,Complete:true},
                    "patrolBlocked"=>decision.EscapePreview is {Planned:16,Viable:0,Complete:true},
                    "previewTimeout"=>decision is {PreviewMs:>=50,EscapePreview:null},
                    _=>decision.PreviewMs==null
                },"retreat preview "+scenario+" "+decision);
                Check(recorded.PatrolDecision is {Enemy:>0,Approaching:1} &&
                    frames.Count(x=>x.PatrolDecision!=null)==1,"record patrol decision once");
            }
            if (scenario is "blocked" or "patrolBlocked")
            {
                Check(game.Moves.Count == 0 && bot.TrainingContext().Exit == null,"no blind movement");
                continue;
            }
            var completed = scenario is "off" or "new" or "death" or "elite" or "ordinary" or "attacking" or "preview" or "previewTimeout";
            Check(game.Moves.Count == 1 && continued == completed &&
                bot.TrainingContext().Exit?.Result == (completed ? "Arrived" : "Interrupted") &&
                !bot.TrainingContext().LeavingDanger, $"combat reposition {scenario}, moves {game.Moves.Count}");
        }
    }

    internal static async Task ElitePatrolAsync()
    {
        var elite = EliteAt(new(50, 0, 0));
        var game = FreeGame(elite);
        var clock = new Clock();
        var nav = new FakeHuntNavigation { Local = (_, _, _) => null };
        var bot = FreeBot(game, clock, nav);
        foreach (var x in new[] { 50, 48, 46 })
        {
            game.Monsters = new(Scope, [elite with { Position = new(x, 0, 0) }]);
            if (x == 46) nav.Local = (position, point, _) => GroundRoute(position, point);
            await bot.TickAsync(default);
            clock.Advance(700);
        }
        Check(game.Moves.Count == 1 && Math.Abs(game.Moves[0].Route.Points[^1].Y) > 35,
            "迎面巡逻精英尚在圈外也要提前侧向撤离。");

        game = FreeGame(elite);
        clock = new Clock();
        nav.Local = (_, _, _) => null;
        bot = FreeBot(game, clock, nav);
        foreach (var x in new[] { -4, -2, 0 })
        {
            NearbyMonster moving = elite with { Position = new(x, 55, 0) };
            game.Monsters = new(Scope, x == 0 ? [moving, FreeMonster("狼", 15, 7), FreeMonster("狼", 15, -12)] : [moving]);
            await bot.TickAsync(default);
            clock.Advance(700);
        }
        Check(game.FacedPoints.LastOrDefault().X == -12, "同优先级优先逆巡逻方向找怪。");

        var tracker = new ElitePatrol();
        var frame = FrameWorld();
        HuntMonsterObstacles Observe(int ms, int x)
        {
            NearbyMonster[] units = [elite with { Position = new(x, 0, 0) }];
            return tracker.Observe(frame, units, HuntMonsterObstacles.From(units), MonsterAvoidanceSettings.Default, Now.AddMilliseconds(ms));
        }
        Observe(0, 50);
        Observe(700, 48);
        Check(Observe(1400, 46).CoversDanger(Start), "预计经过角色。");
        Check(!Observe(1600, 47).CoversDanger(Start), "掉头立即撤销预测。");
        Check(Observe(2300, 49).Patrols.Single().X > 0, "掉头后预测新方向。");
        Check(Observe(3600, 49).Patrols.Count == 0, "停步后只保留实际圈。");
        Observe(4300, 47);
        Observe(5000, 45);
        frame = frame with { Session = Scope with { World = Scope.World + 1 } };
        Check(!Observe(5700, 43).CoversDanger(Start), "换会话丢弃旧方向。");
        var actual = HuntMonsterObstacles.From([EliteAt(new(30, 0, 0))]);
        var surrounded = actual.WithPatrols([new(new(-20, 50, 0), 0, -1, 30, 40, 3),
            new(new(-20, -50, 0), 0, 1, 30, 40, 3)]);
        var limits = new DangerExit(Start, surrounded).Limits(surrounded);
        Check(limits.Circles.Single(c => !c.Predicted).Radius == 40, "预测包围不能放宽真实精英距离。");
    }

    internal static void ReplayElitePatrol(string directory)
    {
        using var nav = GroupNavigation(directory, new(Path.Combine(AppContext.BaseDirectory, "patrol-cache")));
        var start = new HuntRoutePoint(-1408.83m, -2433, 95.99m);
        var danger = HuntMonsterObstacles.From([EliteAt(start with { X = start.X - 39 })]);
        var retreat = new DangerExit(start, danger);
        var choices = nav.PlanLocal(new(1, start, Now), retreat.Destinations, true, default, danger);
        var slope = retreat.Choose(1, choices, danger);
        Check(slope is { AtFootOfSlope: true } && !danger.Blocks(slope) &&
            DangerExit.SafeEnd(slope.Waypoints[^1], danger), "实际地形能选中安全山脚。");
        Console.WriteLine($"map=1 slope={slope!.Waypoints[^1]} length={slope.Length:F2}");
        foreach (var origin in new HuntRoutePoint[] { new(-1408.83m, -2433, 95.99m), new(-2759.171m, -2186.006m, 95.89912m) })
        foreach (var count in new[] { 1, 2 })
        {
            var position = new RoutePosition(1, origin, Now);
            var frame = FrameWorld() with { Position = position, Session = Scope with { Map = 1 } };
            var tracker = new ElitePatrol();
            var units = Enumerable.Range(0, count).Select(_ => EliteAt(origin)).ToArray();
            var obstacles = HuntMonsterObstacles.Empty;
            for (var i = 0; i < 3; i++)
            {
                var offset = 50 - i * 2;
                units[0] = units[0] with { Position = origin with { X = origin.X + offset } };
                if (count == 2) units[1] = units[1] with { Position = origin with { Y = origin.Y + offset } };
                obstacles = tracker.Observe(frame, units, HuntMonsterObstacles.From(units), MonsterAvoidanceSettings.Default, Now.AddMilliseconds(i * 700));
            }
            var exit = new DangerExit(origin, obstacles);
            var routes = nav.PlanLocal(position, exit.Destinations, true, default, exit.Limits(obstacles));
            var best = exit.Choose(1, routes, obstacles);
            Check(obstacles.Patrols.Count == count && best != null && !obstacles.Blocks(best) &&
                DangerExit.SafeEnd(best.Waypoints[^1], obstacles), $"地图1 {origin} {count}只精英撤离失败。");
            // Move the simulated player at 7 yd/s while the patrols continue for ten seconds.
            var minimum = double.PositiveInfinity;
            for (var tick = 0; tick <= 100; tick++)
            {
                var remaining = tick * .7;
                var player = origin;
                foreach (var next in best!.Waypoints)
                {
                    var length = PathRecordingBuffer.Distance(player, next);
                    if (remaining < length)
                    {
                        var t = (decimal)(remaining / length);
                        player = new(player.X + t * (next.X - player.X), player.Y + t * (next.Y - player.Y), player.Z);
                        break;
                    }
                    player = next;
                    remaining -= length;
                }
                foreach (var patrol in obstacles.Patrols)
                {
                    var distance = tick * 2d / 7;
                    var dx = (double)(player.X - patrol.Origin.X) - patrol.X * distance;
                    var dy = (double)(player.Y - patrol.Origin.Y) - patrol.Y * distance;
                    minimum = Math.Min(minimum, Math.Sqrt(dx * dx + dy * dy));
                }
            }
            Check(minimum > 40, $"移动中进入精英圈 {minimum:F2}");
            Console.WriteLine($"map=1 start={origin} patrols={count} end={best!.Waypoints[^1]} length={best.Length:F2} clearance={obstacles.Clearance(best.Waypoints[^1]):F2} minimum={minimum:F2}");
        }
    }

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
            [0x276F93F] = Convert.FromHexString("488B8120010000488BD94885C00F842701000083B9AC1E0000000F851A010000"),
            [0x276FA5B] = Convert.FromHexString("488B83200100000FB68080000000")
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

        signatures[0x276FA5B][10] = 0x88;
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

    internal static async Task MaintenanceUsesMandatoryRouteThroughEliteCircleAsync()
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
            await bot.TickAsync(default);
            Check(nav.NearObstacles.Count > 0 && nav.NearObstacles.All(obstacles => obstacles?.Circles.Any(circle => circle.IsDanger) != true),
                "精英的危险圈不参与整备去程的地形规划。");
            var expected = terrainTurns ? new[] { elite.Position!.Value, vendor.Position!.Value } : [vendor.Position!.Value];
            Check(game.Moves.Count == 1 && game.Moves[0].Route.Points.SequenceEqual(expected),
                "地形需要转弯时沿完整航点通过精英圈。");
        }
    }

    internal static async Task CombatAvoidanceRadiusAsync()
    {
        var settings = Settings with { Mode = HuntMode.Free, MonsterAvoidance = new() { CombatAvoidanceRadius = 12.5m } };
        foreach (var distance in new[] { 12.5m, 12.6m })
        {
            var enemy = FreeMonster("近身攻击者", 15, 2, true) with { Target = Scope.Player };
            var game = FreeGame(enemy, EliteAt(new(distance, 0, 0)));
            ConfirmTarget(game, enemy);
            game.World = game.World with { Target = game.World.Target with { Defending = true }, PlayerInCombat = true };
            game.Combat = Frame(enemy.Id);
            var clock = new Clock();
            var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock,
                new FakeHuntNavigation(), combatReposition: true);
            await bot.TickAsync(default);
            if (distance == 12.5m)
                Check(game.Moves.Count == 1, "战斗避让半径边界应撤离。");
            else
            {
                clock.Advance(750);
                await bot.TickAsync(default);
                Check(game.Moves.Count == 0 && game.Spells.Count > 0, "战斗避让半径外应继续反击。");
            }
        }
        var idle = FreeGame(EliteAt(new(25, 0, 0)));
        await FreeBot(idle, new Clock(), new FakeHuntNavigation(), settings).TickAsync(default);
        Check(idle.Moves.Count == 1, "非战斗仍使用危险怪半径。");
    }

    internal static async Task CombatAvoidanceDisabledAsync()
    {
        var enemy = FreeMonster("近身攻击者", 15, 2, true) with { Target = Scope.Player };
        var game = FreeGame(enemy, EliteAt(new(25, 0, 0)));
        ConfirmTarget(game, enemy);
        game.World = game.World with { Target = game.World.Target with { Defending = true }, PlayerInCombat = true };
        game.Combat = Frame(enemy.Id);
        var nav = new FakeHuntNavigation();
        var clock = new Clock();
        var bot = new HuntController(Settings with { Mode = HuntMode.Free, MonsterAvoidance = new() { CombatAvoidance = false } },
            game, NoOpAppLogger.Instance, [], [], clock, nav, combatReposition: true);
        await bot.TickAsync(default);
        clock.Advance(750);
        await bot.TickAsync(default);
        Check(game.Spells.Count > 0 && game.Moves.Count == 0 && nav.LocalCalls.Count == 0, "关闭战斗避让时在圈内继续反击。");

        var idle = FreeGame(EliteAt(new(25, 0, 0)));
        var idleBot = FreeBot(idle, new Clock(), new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, MonsterAvoidance = new() { CombatAvoidance = false }
        });
        await idleBot.TickAsync(default);
        Check(idle.Moves.Count == 1, "关闭战斗避让后，非战斗时仍应离开危险圈。");
    }

    internal static async Task DangerInterruptsActiveDefenseAsync()
    {
        var enemy = FreeMonster("近身攻击者", 15, 2, true) with { Target = Scope.Player };
        var game = FreeGame(enemy);
        ConfirmTarget(game, enemy);
        game.World = game.World with { Target = game.World.Target with { Defending = true }, PlayerInCombat = true };
        game.Combat = Frame(enemy.Id);
        var nav = new FakeHuntNavigation();
        var clock = new Clock();
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Free, MonsterAvoidance = new() { DangerRadius = 80, FloorTolerance = 20 }
        });
        await bot.TickAsync(default);
        Check(game.Spells.Count == 1 && game.Moves.Count == 0, "安全区正常自卫。");

        var elite = EliteAt(new(50, 0, 12)) with { Target = Scope.Player };
        game.Monsters = new(Scope, [enemy, elite]);
        var plan = nav.Local;
        nav.Local = (_, _, _) => null;
        clock.Advance(750);
        await bot.TickAsync(default);
        Check(nav.LocalCalls.Count > 0 && game.Spells.Count == 1, "无出口时也不能回到反击。");
        nav.Local = plan;
        clock.Advance(750);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.Count == 1 &&
            RouteFollower.Distance(game.Moves[0].Route.Points[^1], elite.Position!.Value) >= 85,
            "重新规划并跑到危险圈外。");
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
            Check(game.Spells.Count == 0 && game.Moves.Count == 1, "角色或宝宝遭危险怪攻击时优先撤离。");
            game.World = game.World with { Target = game.World.Target with { Health = 0 } };
            game.Monsters = new(Scope, []);
            await bot.TickAsync(default);
            Check(game.Moves.Count == 2 && game.Moves[1].Route.Points.Last() == destination, "解除威胁后继续去原目的地。");
        }
    }

    internal static void DangerExitOnMesh()
    {
        var small = HuntMonsterObstacles.From([EliteAt(new(10, 0, 0)), EliteAt(new(-15, 0, 8))],
            settings: new() { DangerRadius = 20 });
        var plan = new DangerExit(Start, small);
        var position = Position(Start);
        var unsafeTurn = new CoordinateRoute(position.MapId, Start, [new(5, 0, 0), new(-16, 0, 0)], 26);
        Check(plan.Choose(position.MapId, [unsafeTurn], small) is null, "终点安全也不能先转向危险怪。");
        Check(plan.Destinations.Any(p => p.X < -15 && p.X > -16 && Math.Abs(p.Y) < .01m),
            "按自定义半径撤离，不受其他楼层影响。");
        var trapped = HuntMonsterObstacles.From([EliteAt(new(-25,0,0)), EliteAt(new(12,22,0)), EliteAt(new(12,-22,0))]);
        var between = new DangerExit(Start, trapped);
        Check(between.Choose(position.MapId, [GroundRoute(position, new(-80,0,0))], trapped) is null,
            "被包围时也不能穿过怪物中心。");
        Check(trapped.Blocks(Start, new(50,0,0)), "撤离特例不改变普通寻路。");
        NavigationBundleTests.WithHuntPlatforms([(0, 180, 0, 150, 7)], (directory, cache) =>
        {
            var origin = new HuntRoutePoint(-80,-72,7);
            var obstacles = HuntMonsterObstacles.From([EliteAt(new(-55,-72,7))]);
            var exit = new DangerExit(origin, obstacles);
            using var nav = GroupNavigation(directory, cache);
            var routes = nav.PlanLocal(new(34, origin, DateTimeOffset.UnixEpoch), exit.Destinations, true, default, obstacles);
            var route = exit.Choose(34, routes, obstacles);
            Check(route is { Length: > 20 and < 22 } && route.Waypoints[^1].X <= -100 &&
                !obstacles.Blocks(route), "真实网格从圈内直达缓冲区。");
        });
    }

    internal static async Task ExitRiskAsync(int distance)
    {
        var elite = EliteAt(new(10, 0, 0));
        var lone = GroupMonster("散怪", new(-distance, 0, 0));
        foreach (var unit in new[] { lone, lone with { Aggressive = false }, lone with { Position = new(-distance, 0, 10) } })
        {
            var game = FreeGame(elite, unit);
            var nav = new FakeHuntNavigation
            {
                Local = (p, end, _) => Math.Abs(end.Y) < .01m || end.X == 0 && end.Y > 0 ? GroundRoute(p, end) : null
            };
            await FreeBot(game, new Clock(), nav).TickAsync(default);
            var landing = game.Moves.Single().Route.Points.Last();
            Check((landing.Y > 40) == (unit == lone), $"同层主动散怪影响撤离，异层怪和被动怪不影响。{unit} => {landing}");
        }
        var trapped = FreeGame(elite, lone);
        await FreeBot(trapped, new Clock(), new FakeHuntNavigation
        {
            Local = (p, end, _) => Math.Abs(end.Y) < .01m ? GroundRoute(p, end) : null
        }).TickAsync(default);
        Check(trapped.Moves.Single().Route.Points.Last().X < -35, "唯一出口有散怪时仍应撤离。");
    }

    internal static async Task ExitWideCircleAsync()
    {
        var settings = new MonsterAvoidanceSettings
        {
            DangerRadius = 80, FloorTolerance = 20, GroupDistance = 10, GroupRadius = 30
        };
        var elite = EliteAt(new(32, 0, 0));
        var units = new[] { elite, GroupMonster("甲", new(-25, 0, 0)), GroupMonster("乙", new(-40, 0, 0)),
            GroupMonster("丙", new(-55, 0, 0)) };
        var obstacles = HuntMonsterObstacles.From(units, 15, settings: settings);
        Check(obstacles.Circles.Count == 1 && !obstacles.Blocks(Start, new HuntRoutePoint(-54, 0, 0)),
            "散怪不改变普通寻路的硬障碍。");
        var game = FreeGame(units);
        await FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, MonsterAvoidance = settings
        }).TickAsync(default);
        var end = game.Moves.Single().Route.Points.Last();
        Check(RouteFollower.Distance(end, elite.Position!.Value) >= 85 && Math.Abs(end.Y) > 40 &&
            DangerExit.Risk(Start, [end], 0, obstacles) == (0, 0), "80 码圈有空路时不直穿三只散怪。");
        Check(DangerExit.Risk(Start, [new(-23, 0, 0), new(-54, 0, 0)], 0, obstacles) == (3, 2),
            "多段路线按怪计数，跨段不重复。");
    }

    internal static async Task ExitContinuityAsync()
    {
        var elite = EliteAt(new(10, 0, 0));
        var game = FreeGame(elite);
        var northOnly = true;
        var nav = new FakeHuntNavigation
        {
            Local = (p, end, _) => end.X == 0 && (!northOnly || end.Y > 0)
                ? GroundRoute(p, end, end.Y > 0 ? 46 : 45) : null
        };
        game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Interrupted);
        var clock = new Clock();
        var bot = FreeBot(game, clock, nav);
        await bot.TickAsync(default);
        northOnly = false;
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.Moves.Last().Route.Points.Last().Y > 0, "仅短一码时不掉头。");
        game.Monsters = new(Scope, [elite, GroupMonster("散怪", new(0, 28, 0))]);
        await bot.TickAsync(default);
        Check(game.Moves.Last().Route.Points.Last().Y < 0, "原方向新增散怪应换向。");
        northOnly = true;
        game.Monsters = new(Scope, [elite]);
        await bot.TickAsync(default);
        northOnly = false;
        clock.Advance(4000);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 5 && game.Moves.Last().Route.Points.Last().Y < 0, "过期后重新按最短安全路线选点。");
    }

    internal static async Task DangerExitRescansAsync()
    {
        foreach (var reason in new[] { "new", "buffer", "attack", "session", "ordinary" })
        {
            var elite = EliteAt(new(25,0,0));
            var game = FreeGame(elite);
            var clock = new Clock();
            var nav = new FakeHuntNavigation();
            var stealth = reason == "ordinary";
            if (stealth) game.World = game.World with
            {
                OtherPlayers = game.World.OtherPlayers.Add(Guid.NewGuid(), Start), StealthKey = "F8"
            };
            var bot = FreeBot(game, clock, nav, stealth ? Settings with { Mode = HuntMode.Free,
                PlayerStrategy = NearbyPlayerStrategy.RogueStealth, PlayerRadius = 60 } : null);
            bool? continued = null;
            game.FollowMovement = async (request, keep, token) =>
            {
                Check(request.EscapeTurn && request.EscapeArcClear is { } clear &&
                    clear(Start, new(-2,0,0)) && !clear(Start, new(2,0,0)),
                    "撤离起步弧线只允许远离已覆盖角色的精英。");
                game.World = game.World with { Position = Position(new(-4,0,0)), OtherPlayers = game.World.OtherPlayers.Clear() };
                clock.Advance(750);
                Check(await keep(game.World, token), "原路线安全时持续行走。");
                game.Monsters = reason switch
                {
                    "new" => new(Scope, [elite, EliteAt(new(-50,0,0))]),
                    "ordinary" => new(Scope, [elite, GroupMonster("散怪", new(-27,0,0))]),
                    "buffer" => new(Scope, [elite with { Position = new(22,0,0) }]),
                    "attack" => new(Scope, [elite with { Target = Scope.Player }]),
                    _ => new(Scope with { Player = Guid.NewGuid() }, [elite])
                };
                clock.Advance(750);
                continued = await keep(game.World, token);
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            if (stealth) Check(game.StealthKeys.SequenceEqual(["F8"]), "撤离期间未查玩家不等于玩家已经离开");
            Check(game.SafetyReads > 0, "危险圈起步复核不能等待附近玩家列表");
            Check(continued == (reason == "attack") && nav.RecoveryCalls == 0, $"{reason} 受击继续撤离，路线失效才中断。");
            if (reason != "new") continue;
            game.FollowMovement = null;
            await bot.TickAsync(default);
            Check(game.Moves.Count == 2 && Math.Abs(game.Moves.Last().Route.Points.Last().Y) > 12,
                "新怪挡路后从当前位置重算斜向出口。");
        }
    }

    internal static async Task DangerExitDirectionsAsync()
    {
        foreach (var scenario in new[] { "single", "pair", "opposite", "wall", "surrounded" })
        {
            var threats = scenario switch
            {
                "pair" => new[] { EliteAt(new(-15,-20,0)), EliteAt(new(15,-20,0)) },
                "opposite" => new[] { EliteAt(new(-25,0,0)), EliteAt(new(25,0,0)) },
                "surrounded" => new[] { EliteAt(new(-25,0,0)), EliteAt(new(12,22,0)), EliteAt(new(12,-22,0)) },
                _ => new[] { EliteAt(new(25,0,0)) }
            };
            var world = FreeGame(threats);
            var planner = new FakeHuntNavigation
            {
                Local = (start, end, _) => scenario == "wall" && Math.Abs(end.Y) < 8 ? null : GroundRoute(start, end)
            };
            await FreeBot(world, new Clock(), planner).TickAsync(default);
            Check(world.Moves.Count == 1 && planner.RecoveryCalls == 0, $"{scenario} 应一次走到危险圈外。");
            var landing = world.Moves.Single().Route.Points.Last();
            Check(threats.All(t => RouteFollower.Distance(t.Position!.Value, landing) >= 44.99), "终点留足五码缓冲。");
            if (scenario == "single") Check(Math.Abs(landing.X + 20.9m) < .1m && Math.Abs(landing.Y) < .1m, "直接背离单怪并补偿到达误差。");
            if (scenario == "pair") Check(Math.Abs(landing.X) < 2 && landing.Y > 20, "沿两怪中线撤离。");
            if (scenario == "opposite") Check(landing.X == 0, "两侧夹击时垂直撤离。");
            if (scenario == "wall") Check(Math.Abs(landing.Y) >= 8 && landing.X < 0, "正后方有墙时斜向退出。");
        }
    }

    internal static async Task EliteCircleEscapePrecedesFixedRouteAsync()
    {
        var elite = EliteAt(new(35, 0, 0));
        var exit = new HuntRoutePoint(-7, 0, 0);
        var destination = new HuntRoutePoint(-85, 0, 0);
        var game = FreeGame(elite);
        var nav = new FakeHuntNavigation { Local = (_, _, _) => null, Recover = (origin, _, _) => GroundRoute(origin, exit) };
        var clock = new Clock();
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, destination) }
        });
        await bot.TickAsync(default);
        Check(nav.RecoveryCalls == 1 && game.Moves.Single().Route.Points.Last() == exit, "圈内先走一小段安全退路。");
        Check(game.SafetyReads == 3 && game.Moves.Single() is { IsEscape: true, EscapeTurn: false },
            "无完整出口时起点、出发和落点复核都不读玩家，保留原有小步转向");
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
