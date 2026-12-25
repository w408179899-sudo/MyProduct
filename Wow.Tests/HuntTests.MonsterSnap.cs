using System.Drawing;
using System.Numerics;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task MonsterSnapStraightOpeningAsync()
    {
        var geometry = new TriangleGeometry();
        geometry.AddVertex(new(4, 0, -2));
        geometry.AddVertex(new(4, 0, 2));
        geometry.AddVertex(new(4, 4, 0));
        geometry.AddTriangle(0, 1, 2);
        var probe = new RadarSurfaceProbe(geometry);
        var start = new Vector3(0, 1, 0);
        var end = new Vector3(10, 1, 0);
        var high = new Vector3(0, 9, 0);
        Check(!probe.ClearShot(start, high, end) && !probe.ClearShot(high, start, end) &&
            probe.ClearShot(high, high, end), "镜头或角色射线被墙阻挡都不能直锁，高于墙时可以");
        Check(probe.ClearShot(high, null, end) && !probe.ClearShot(start, null, end),
            "Tab 仅核对角色射线，角色与目标之间有墙仍然阻挡");
        await VerifyDirectSelectionAsync(mouse: true);
    }

    internal static Task TabStraightOpeningAsync() => VerifyDirectSelectionAsync(mouse: false);

    private static async Task VerifyDirectSelectionAsync(bool mouse)
    {
        var settings = Settings with
        {
            Mode = HuntMode.Free, TargetAcquireDistance = 45, AttackDistance = 30,
            MonsterSnap = new() { UseLeftClick = mouse }
        };
        var view = new MonsterView(new(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 1.22f), new(0, 0, 1280, 720));
        foreach (var scenario in mouse ? new[] { "blocked", "behind", "no_view", "outside" } : new[] { "blocked", "outside" })
        {
            var enemy = FreeMonster("普通接近", 15, scenario == "outside" ? 46 : scenario == "behind" ? -44 : 44);
            var game = FreeGame(enemy);
            game.SelectionView = scenario == "no_view" ? null : view;
            var nav = new FakeHuntNavigation { ClearShot = scenario != "blocked", Direct = (_, _) => false };
            var bot = FreeBot(game, new Clock(), nav, settings);
            await bot.TickAsync(default);
            Check(nav.LocalCalls.Count > 0 && game.Inputs.Count == 0, $"未满足直锁条件时保留原接近流程：{scenario}");
        }
        foreach (var (smart, horizontal, height, shouldSelect) in new[]
        {
            (false, 36, 27m, true), (false, 36, 27.1m, false), // 常规按 45 码锁距。
            (true, 24, 18m, true), (true, 24, 18.1m, false)    // 智能按更小的 30 码攻击距离。
        })
        {
            var enemy = FreeMonster("坡上的目标", 15, horizontal) with { Position = new(horizontal, 0, height) };
            var game = FreeGame(enemy);
            var nav = new FakeHuntNavigation { ClearShot = true, Direct = (_, _) => false };
            var bot = FreeBot(game, new Clock(), nav, settings with { SmartTargeting = smart });
            if (mouse) game.SelectionView = view with
            {
                Camera = view.Camera with { Forward = new(.8f, 0, .6f), Up = new(-.6f, 0, .8f) }
            };
            await bot.TickAsync(default);
            Check(shouldSelect ? game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) : game.Inputs.Count == 0,
                $"三维距离恰好到边界可起选，超出时不选。智能选怪 {smart}，水平 {horizontal}，高度 {height}，状态 {bot.State}");
        }
        foreach (var limit in new[] { 40, 45 })
        {
            var enemy = FreeMonster("缓冲目标", 15, limit);
            var game = FreeGame(enemy);
            game.SelectionView = mouse ? view : null;
            var nav = new FakeHuntNavigation { ClearShot = true, Direct = (_, _) => false };
            var bot = FreeBot(game, new Clock(), nav, settings with { TargetAcquireDistance = limit });
            game.AuthorizeCandidate = (_, _) => Task.FromResult(false);
            await bot.TickAsync(default);
            Check(game.LastSelectionReach == limit + 5, "开始选怪时就允许五码缓冲");
            game.AuthorizeCandidate = null;
            game.Monsters = new(Scope, [enemy with { Position = new(limit + 5, 0, 0) }]);
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && nav.LocalCalls.Count == 0,
                "同一只怪退到缓冲上限仍然直锁");
        }
        foreach (var switchTarget in new[] { false, true })
        {
            var enemy = FreeMonster("原目标", 15, 45);
            var game = FreeGame(enemy);
            game.SelectionView = mouse ? view : null;
            var nav = new FakeHuntNavigation { ClearShot = true, Direct = (_, _) => false };
            var bot = FreeBot(game, new Clock(), nav, settings);
            game.AuthorizeCandidate = (_, _) => Task.FromResult(false);
            await bot.TickAsync(default);
            game.AuthorizeCandidate = null;
            game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Interrupted);
            if (switchTarget) enemy = enemy with { Id = Guid.NewGuid() };
            else
            {
                game.Monsters = new(Scope, [enemy with { Position = new(50.01m, 0, 0) }]);
                await bot.TickAsync(default);
            }
            game.Monsters = new(Scope, [enemy with { Position = new(48, 0, 0) }]);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 0 && nav.LocalCalls.Count > 0, "换怪或越过缓冲上限后，48 码不能开始选怪");
        }
        foreach (var mode in new[] { HuntMode.Stationary, HuntMode.Path })
        {
            var game = FreeGame(FreeMonster("原地直锁", 15, 18));
            game.SelectionView = mouse ? view : null;
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation { ClearShot = true },
                settings with { Mode = mode, PathRadius = 40, HuntRoute = new() { Points = [Start, Point1] } });
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Moves.Count == 0 && game.Faces == (mouse ? 0 : 1),
                $"原地与路径模式也优先直锁：{mode}");
        }
        if (!mouse)
        {
            var enemy = FreeMonster("指定目标", 15, 32);
            var game = FreeGame(enemy);
            var clock = new Clock();
            var bot = FreeBot(game, clock, new FakeHuntNavigation { ClearShot = true }, settings);
            await bot.TickAsync(default);
            game.World = game.World with { Target = new(Guid.NewGuid(), 80, true, false, enemy.Position, 15) };
            game.Combat = FrameWithOpening(game.World.Target.Id);
            await bot.TickAsync(default);
            Check(game.Spells.Count == 0 && game.Inputs.Count == 1 && game.Moves.Count == 0,
                "Tab 选错目标不能直接起手或追击");
            clock.Advance(350);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 2 && game.Spells.Count == 0 && game.Moves.Count == 0,
                "Tab 选错目标等待确认后重试");
        }
        if (!mouse)
        {
            var enemy = FreeMonster("移动中进入锁距", 15, 55);
            var game = FreeGame(enemy);
            var nav = new FakeHuntNavigation { ClearShot = true, Direct = (_, _) => false };
            var bot = FreeBot(game, new Clock(), nav, settings);
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                game.World = game.World with { Position = Position(new(10, 0, 0)) };
                Check(!await keepMoving(game.World, token), "走到 45 码且射线畅通时中断原路线");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            game.Monsters = new(Scope, [enemy with { Position = new(60, 0, 0) }]);
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Moves.Count == 1 && game.Faces == 1,
                "移动中开始锁定后保持五码缓冲，转向并按 Tab");
        }
        foreach (var distance in new[] { 22, 30, 34, 45 })
        {
            var enemy = FreeMonster("能看见的怪", 15, distance);
            var game = FreeGame(enemy);
            game.SelectionView = mouse ? view : null;
            var nav = new FakeHuntNavigation
            {
                ClearShot = true, Direct = (_, _) => throw new Exception("射线畅通不要求地面直达"),
                Local = (_, _, _) => throw new Exception("直锁不应规划 A*")
            };
            var bot = FreeBot(game, new Clock(), nav, settings);
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Faces == (mouse ? 0 : 1) && game.Moves.Count == 0 &&
                game.Spells.Count == 0, "先选怪，确认前不移动不攻击");
            game.World = game.World with { Target = new(enemy.Id, 80, true, false, enemy.Position, 15) };
            game.Combat = FrameWithOpening(enemy.Id);
            if (distance > 30)
            {
                game.FollowMovement = async (request, keepMoving, token) =>
                {
                    Check(request.Route.Points.Count == 1 && request.Route.Points[0] == enemy.Position,
                        "直走且仅以怪物为目标");
                    game.World = game.World with { Position = Position(new(distance - 30, 0, 0)) };
                    Check(!await keepMoving(game.World, token), "起手可用立即停止直走");
                    return HuntMove.Interrupted;
                };
                await bot.TickAsync(default);
                Check(game.Moves.Count == 1, "超出射程才直走");
            }
            await bot.TickAsync(default);
            Check(game.Spells.Count == 1 && game.Moves.Count == (distance > 30 ? 1 : 0), "进入射程立即起手");
        }
    }

    internal static async Task MixedSelectionAsync()
    {
        var mixed = new MonsterSnapSettings { Hybrid = true }.Normalize();
        Check(Enumerable.Range(0, 100).Count(mixed.ChooseMouse) == 65, "混合默认鼠标首选概率为 65%");
        foreach (var scenario in new[] { "tab", "offscreen", "miss", "success", "wrong", "empty" })
        {
            var enemy = FreeMonster("混合目标", 15, 30);
            var game = FreeGame(enemy);
            if (scenario != "offscreen")
                game.SelectionView = new(new(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 1.22f), new(0, 0, 1280, 720));
            var clock = new Clock();
            var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45,
                MonsterSnap = mixed with { MousePercent = scenario == "tab" ? 0 : 100 } };
            var bot = FreeBot(game, clock, new FakeHuntNavigation { ClearShot = true }, settings);
            game.SimulateMouseMiss = scenario == "miss";
            await bot.TickAsync(default);
            if (scenario == "miss")
            {
                Check(game.Inputs.Count == 0, "鼠标未到位不提交点击");
                await bot.TickAsync(default);
            }
            if (scenario is "tab" or "offscreen" or "miss")
            {
                Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemyTab]) && game.Faces == 1 &&
                    game.LastSelectionReach == 50 && game.Moves.Count == 0, $"混合选怪转向后用 Tab {scenario}");
                continue;
            }
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Faces == 0, "先用鼠标");
            if (scenario == "success")
            {
                ConfirmTarget(game, enemy);
                await bot.TickAsync(default);
                Check(game.Inputs.Count == 1 && bot.State == HuntState.Fight, "已点中不补按 Tab");
                continue;
            }
            if (scenario == "wrong")
                game.World = game.World with { Target = new(Guid.NewGuid(), 80, true, false, enemy.Position, 15) };
            clock.Advance(349);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 1, "确认期间不得重复输入");
            clock.Advance(1);
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemyTab]) &&
                game.Spells.Count == 0, "确认未选中指定怪后再用 Tab");
            game.Monsters = new(Scope, [enemy with { Id = Guid.NewGuid() }]);
            clock.Advance(351);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 3 && game.Inputs[^1] == HuntInput.SelectEnemy, "新目标不能继承上一只的 Tab 补选");
        }
    }

    internal static async Task MonsterSnapSelectionAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        var adapter = File.ReadAllText(Path.Combine(root!.FullName, "Wow", "Infrastructure", "Vmm", "DmaHuntSession.MonsterSnap.cs"));
        Check(adapter.Contains("snapshots.TryHuntInputAsync(") &&
            !new[] { "verifyGame", "MemRead", "WowSkillReader", "ReadForeground(", "ObserveHunt", "SkillObservation", "WowRoutePositionProbe" }
                .Any(adapter.Contains), "吸附操作只能通过 Provider 核验和发布的快照定位");
        var settings = new MonsterSnapSettings { UseLeftClick = true };
        var camera = new CameraProjection(new(3618.2888f, -4380.8267f, 124.40146f),
            new(.9546418f, .015061628f, -.2973754f), new(-.015775293f, .99987555f, 0),
            new(.2973384f, .0046911845f, .9547606f), 1.2217305f);
        var bounds = new Rectangle(0, 0, 1280, 720);
        Check(camera.Project(new(3664.021m, -4390.448m, 113.0555m), bounds, settings) == new Point(843, 285),
            "复现实机飞行师投影");
        camera = new(Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, 1.2217305f);
        Check(camera.Project(new(-5,0,0), bounds, settings) is null &&
            camera.Project(new(10,7,0), bounds, settings) is null, "身后和屏幕边缘不点击");
        var activity = new HuntRoutePoint(10, -6.5m, 2.57m);
        Check(camera.Project(activity, bounds, settings) is null &&
            camera.Project(new(10, -4.21m, -.12m), bounds, settings) is null &&
            camera.Project(activity, new Rectangle(120, 60, 1920, 1080), settings) is null,
            "右上角活动按钮、小地图左下角和带偏移的大窗口均禁止选怪");
        var besideMap = new HuntRoutePoint(10, -3.68m, 1.695m);
        Check(camera.Project(besideMap, bounds, settings) == new Point(976, 100) &&
            camera.Project(new(10, -6.5m, -1.15m), bounds, settings) is not null,
            "禁区左侧和下方仍可选怪");
        var unit = new NearbyMonster(Guid.NewGuid(), 1, "目标", new(10, 0, -1.15m));
        var reader = new FakeReader
        {
            Monsters = new(new(Scope, [unit]), true),
            Pose = new(new(Scope, new(Position(Start), new RouteCamera(0, 0, Now) { Projection = camera }, false)), true)
        };
        var input = new RecordingInput();
        var motionLog = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, motionLog, input);
        var game = new DmaHuntSession(provider, input, input, monsterSnap: settings);
        Task<bool> Select() => game.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id);
        var moves = 0;
        input.OnMouseMove = (dx, dy) =>
        {
            moves++;
            reader.RecoveryUi = new(Scope, new(new(dx, dy), bounds));
        };
        Check(await Select() && moves == 1 && input.LeftButtons.SequenceEqual(["down", "up"]) && input.Keys.Count == 0,
            "只在选怪时吸附并单击");
        input.LeftButtons.Clear();
        reader.Monsters = new(new(Scope, [unit with { Position = activity }]), true);
        reader.RecoveryUi = new(Scope, new(new(1234, 20), bounds));
        Check(!await Select() && moves == 1 && input.LeftButtons.Count == 0, "活动按钮上已有光标时也禁止选怪");
        reader.Monsters = new(new(Scope, [unit with { Position = besideMap }]), true);
        reader.RecoveryUi = new(Scope, new(new(977, 100), bounds));
        Check(!await Select() && input.LeftButtons.Count == 0, "误差仅一像素但实际光标在小地图禁区也不能按下左键");
        reader.Monsters = new(new(Scope, [unit]), true);
        reader.RecoveryUi = new(Scope, new(new(640, 360), bounds));
        Check(!await game.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id,
            shotGuard: (_, _, _, _) => false) && input.LeftButtons.Count == 0, "点击前射线被挡则不发送");

        reader.BagsShown = true;
        Check(!await Select() && input.Keys.Count > 0 && input.Keys.All(key => key == "Escape") &&
            input.LeftButtons.Count == 0, "背包关不上时只尝试关窗，不点击怪物。");
        input.Keys.Clear();
        reader.BagsShown = false;
        reader.Pose = reader.Pose with { Complete = false };
        Check(!await Select(), "旧镜头不能授权点击");
        reader.Pose = reader.Pose with { Complete = true };
        reader.RecoveryUi = new(Scope, new(new(10, 20), bounds));
        moves = 0;
        var outside = false;
        var retreat = 49m;
        input.OnMouseMove = (_, _) =>
        {
            moves++;
            reader.RecoveryUi = new(Scope, new(new(640, 360), bounds));
            reader.Monsters = new(new(Scope, [unit with { Position = new(retreat, 0, -1.15m) }]), true);
        };
        Task<bool> SelectBuffered() => game.TryInputAsync(reader.World, HuntInput.SelectEnemy, default,
            candidate: unit.Id, selectionReach: 50, onSelectionOutOfRange: () => outside = true);
        Check(await SelectBuffered() && !outside && moves == 1 && input.LeftButtons.SequenceEqual(["down", "up"]),
            "吸附中退到 49 码，复核通过且只点击一次");
        input.LeftButtons.Clear();
        moves = 0;
        retreat = 50.01m;
        reader.Monsters = new(new(Scope, [unit]), true);
        reader.RecoveryUi = new(Scope, new(new(10, 20), bounds));
        Check(!await SelectBuffered() && outside && moves == 1 && input.LeftButtons.Count == 0,
            "吸附后超过缓冲上限，取消点击并清除缓冲");
        reader.Monsters = new(new(Scope, [unit]), true);
        reader.RecoveryUi = new(Scope, new(new(10, 20), bounds));
        input.OnMouseMove = (_, _) => reader.Monsters = new(new(Scope, []), true);
        Check(!await Select() && input.LeftButtons.Count == 0 && input.Keys.Count == 0, "移动后怪物消失不点也不按键");
        reader.Monsters = new(new(Scope, [unit]), true);
        input.OnMouseMove = (_, _) => moves++;
        moves = 0;
        Check(!await Select() && moves == 1 && input.LeftButtons.Count == 0, "光标没有反馈时不得重复推送相同位移");
        foreach (var limit in new[] { 1, 4, 8, 20 })
        {
            var limited = new DmaHuntSession(provider, input, input, monsterSnap: settings with { MaxMoves = limit });
            reader.RecoveryUi = new(Scope, new(new(480, 300), bounds));
            moves = 0;
            input.OnMouseMove = (_, _) => reader.RecoveryUi = new(Scope, new(new(480 + ++moves, 300), bounds));
            Check(!await limited.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id) &&
                moves == limit && input.LeftButtons.Count == 0, $"未对准时最多吸附 {limit} 次且不点击");
        }
        foreach (var gain in new[] { 2d, 1d, .5d })
        {
            moves = 0;
            reader.RecoveryUi = new(Scope, new(new(480, 300), bounds));
            input.OnMouseMove = (dx, dy) =>
            {
                moves++;
                var pos = reader.RecoveryUi.Cursor.Position;
                reader.RecoveryUi = new(Scope, new(new(pos.X + (int)Math.Round(gain * dx), pos.Y + (int)Math.Round(gain * dy)), bounds));
                if (gain == 1)
                    reader.Monsters = new(new(Scope, [unit with { Position = new(10, -.11m * moves, -1.15m) }]), true);
            };
            Check(await Select() && moves <= (gain == .5 ? 3 : 4) && input.LeftButtons.SequenceEqual(["down", "up"]),
                gain == 2 ? "光标实际位移翻倍后修正，不来回振荡" : "跟上每轮横移约十像素的怪物");
            input.LeftButtons.Clear();
        }
        reader.Monsters = new(new(Scope, [unit]), true);
        reader.RecoveryUi = new(Scope, new(new(480, 300), bounds));
        input.OnMouseMove = (_, _) => moves++;
        moves = 0;
        Check(!await Select() && !await Select() && !await Select() && moves == 2 &&
            input.LeftButtons.Count == 0, "同一目标连续两次无法定位时暂停重试");
        var updatedPosition=new HuntRoutePoint(10,-.5m,-1.15m);
        var updatedCursor=camera.Project(updatedPosition,bounds,settings)!.Value;
        reader.Monsters=new(new(Scope,[unit]),true);
        reader.RecoveryUi=new(Scope,new(updatedCursor,bounds));
        var rosterReads=0;
        reader.MonsterRead=()=>{rosterReads++;return reader.Monsters;};
        reader.RecoveryUiRead=()=>
        {
            if(rosterReads>0)reader.Monsters=new(new(Scope,[unit with {Position=updatedPosition}]),true);
            return reader.RecoveryUi;
        };
        input.LeftButtons.Clear();
        moves=0;
        input.OnMouseMove=(_,_)=>moves++;
        var latestAim=new DmaHuntSession(provider,input,input,monsterSnap:settings);
        Check(await latestAim.TryInputAsync(reader.World,HuntInput.SelectEnemy,default,candidate:unit.Id) &&
            moves==0 && input.LeftButtons.SequenceEqual(["down","up"]),"读取镜头和界面后重新核验目标位置，不能点击旧投影");
        reader.MonsterRead=null;
        reader.RecoveryUiRead=null;
        reader.Monsters=new(new(Scope,[unit]),true);
        reader.RecoveryUi=new(Scope,new(new(480,300),bounds));
        input.LeftButtons.Clear();
        var natural = new DmaHuntSession(provider, input, input, logger: motionLog, monsterSnap: settings,
            pointMouseMovement: Wow.Core.Input.PointMouseMovementMode.Natural);
        var steps = new List<Point>();
        Guid SelectedAfterClick() => input.LeftButtons.Count == 2 ? unit.Id : reader.World.Target.Id;
        reader.TrackingSelection = SelectedAfterClick;
        input.OnMouseMove = (dx, dy) =>
        {
            steps.Add(new(dx, dy));
            var current = reader.RecoveryUi.Cursor.Position;
            reader.RecoveryUi = new(Scope, new(new(current.X + dx, current.Y + dy), bounds));
        };
        Check(await natural.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id) &&
            steps.Count > 1 && steps.All(step=>Math.Abs(step.X)<=8&&Math.Abs(step.Y)<=8) &&
            input.LeftButtons.SequenceEqual(["down", "up"]), "自然模式选怪复用清包自然微步并重新核验目标后只点一次");
        Check(motionLog.Entries.Last(e => e.EventName == "hunt.select.input").Fields!["aimTrace"]?.ToString() is { } aimTrace &&
            aimTrace.Contains("mode=Natural") && aimTrace.Contains("tracking"),
            "吸附日志保留鼠标模式和跟随样本计数");
        reader.RecoveryUi = new(Scope, new(new(480,300),bounds));
        input.LeftButtons.Clear();
        var followMoves=0;
        input.OnMouseMove=(dx,dy)=>
        {
            followMoves++;
            var cursor=reader.RecoveryUi.Cursor.Position;
            reader.RecoveryUi=new(Scope,new(new(cursor.X+dx,cursor.Y+dy),bounds));
        };
        var targetUpdates=0;
        reader.RecoveryUiRead=()=>
        {
            reader.Monsters=new(new(Scope,[unit with {Position=new(10,-.11m*Math.Min(6,++targetUpdates),-1.15m)}]),true);
            return reader.RecoveryUi;
        };
        var fastNatural = new DmaHuntSession(provider,input,input,logger:motionLog,
            monsterSnap:settings with {MaxMoves=3},pointMouseMovement:Wow.Core.Input.PointMouseMovementMode.Natural);
        Check(await fastNatural.TryInputAsync(reader.World,HuntInput.SelectEnemy,default,candidate:unit.Id) &&
            followMoves>1 && targetUpdates>=6 && input.LeftButtons.SequenceEqual(["down","up"]),"同一条自然轨迹跟随横移目标，不重启整段移动");
        reader.RecoveryUiRead=null;
        reader.Monsters=new(new(Scope,[unit]),true);
        input.OnMouseMove=(dx,dy)=>
        {
            steps.Add(new(dx,dy));
            var cursor=reader.RecoveryUi.Cursor.Position;
            reader.RecoveryUi=new(Scope,new(new(cursor.X+dx,cursor.Y+dy),bounds));
        };
        foreach (var mode in new[] { Wow.Core.Input.PointMouseMovementMode.Standard, Wow.Core.Input.PointMouseMovementMode.Natural })
        foreach (var tolerance in new[] { 2, 9 })
        {
            var custom = new DmaHuntSession(provider, input, input, logger: motionLog,
                monsterSnap: settings with { TolerancePixels = tolerance }, pointMouseMovement: mode);
            foreach (var offset in new[] { tolerance, tolerance + 1 })
            {
                input.LeftButtons.Clear();
                steps.Clear();
                reader.RecoveryUi = new(Scope, new(new(640 + offset, 360 - tolerance), bounds));
                Check(await custom.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id) &&
                    (steps.Count > 0) == (offset > tolerance) && input.LeftButtons.SequenceEqual(["down", "up"]),
                    $"{mode} 点击误差 {tolerance} 像素，偏差 {offset} 像素");
            }
        }
        foreach (var (x, y, correct) in new[] { (5, -5, false), (-5, 5, false), (6, 0, true), (0, -6, true) })
        {
            input.LeftButtons.Clear();
            steps.Clear();
            reader.RecoveryUi = new(Scope, new(new(640 + x, 360 + y), bounds));
            Check(await natural.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id) &&
                (steps.Count > 0) == correct && input.LeftButtons.SequenceEqual(["down", "up"]),
                $"每轴偏差不超过 5 像素直接点击，超出先修正 ({x},{y})");
        }
        input.LeftButtons.Clear();
        reader.RecoveryUi = new(Scope, new(new(480, 300), bounds));
        var updateCursor = input.OnMouseMove;
        var naturalHybrid = new DmaHuntSession(provider, input, input, logger:motionLog, monsterSnap: settings with { Hybrid = true },
            pointMouseMovement: Wow.Core.Input.PointMouseMovementMode.Natural);
        var shiftedPoint = new HuntRoutePoint(10, -.65m, -1.15m);
        var shifted = unit with { Position = shiftedPoint };
        reader.RecoveryUi = new(Scope, new(new(640, 360), bounds));
        var postReads = 0;
        steps.Clear();
        reader.TrackingSelection = () =>
        {
            if (input.LeftButtons.Count != 2) return reader.World.Target.Id;
            if (++postReads == 2) reader.Monsters = new(new(Scope, [shifted]), true);
            return reader.RecoveryUi.Cursor.Position.X > 660 ? unit.Id : reader.World.Target.Id;
        };
        input.FailLeftDown = true;
        Check(await naturalHybrid.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id) &&
            postReads > 2 && steps.Count > 0 && input.LeftButtons.SequenceEqual(["down", "up"]) &&
            motionLog.Entries.Last(e => e.EventName == "hunt.select.input").Fields!["result"]?.ToString() == "confirmed",
            "左键回执不确定时也要跟随横移目标直到新快照确认，不能重发点击");
        input.FailLeftDown = false;
        input.LeftButtons.Clear();
        reader.Monsters = new(new(Scope, [unit]), true);
        reader.RecoveryUi = new(Scope, new(new(640, 360), bounds));
        reader.TrackingSelection = null;
        var postMiss = false;
        Check(await naturalHybrid.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id,
                onMouseMiss: () => postMiss = true) && !postMiss && input.LeftButtons.SequenceEqual(["down", "up"]) &&
            motionLog.Entries.Last(e => e.EventName == "hunt.select.input").Fields!["result"]?.ToString() == "pending",
            "选中反馈超时仍保留已提交状态，不能触发混合模式补选");
        reader.TrackingSelection = SelectedAfterClick;
        input.LeftButtons.Clear();
        reader.RecoveryUi = new(Scope, new(new(480, 300), bounds));
        steps.Clear();
        input.OnMouseMove = (dx, dy) =>
        {
            updateCursor!(dx, dy);
            if (steps.Count == 1) reader.Monsters = new(new(Scope, [shifted]), true);
        };
        var hybridSelected=await naturalHybrid.TryInputAsync(reader.World,HuntInput.SelectEnemy,default,candidate:unit.Id);
        Check(hybridSelected &&
            camera.Project(shiftedPoint, bounds, settings) is { } updated &&
            Math.Abs(reader.RecoveryUi.Cursor.Position.X - updated.X) <= settings.TolerancePixels &&
            Math.Abs(reader.RecoveryUi.Cursor.Position.Y - updated.Y) <= settings.TolerancePixels &&
            steps.Count > 1 && steps.All(step=>Math.Abs(step.X)<=8&&Math.Abs(step.Y)<=8) &&
            input.LeftButtons.SequenceEqual(["down", "up"]) && input.Keys.Count == 0,
            $"混合选怪自然跟随 selected={hybridSelected} steps={steps.Count} cursor={reader.RecoveryUi.Cursor.Position} buttons={string.Join(",",input.LeftButtons)} track={System.Text.Json.JsonSerializer.Serialize(motionLog.Entries.LastOrDefault(e=>e.EventName=="mouse.track")?.Fields)}");
        input.LeftButtons.Clear();
        reader.Monsters = new(new(Scope, [unit]), true);
        reader.RecoveryUi = new(Scope, new(new(480, 300), bounds));
        input.OnMouseMove = (dx, dy) =>
        {
            updateCursor!(dx, dy);
            reader.Monsters = new(new(Scope, []), true);
        };
        Check(!await natural.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id) &&
            input.LeftButtons.Count == 0, "自然移动期间目标消失不能点击");
        reader.Monsters = new(new(Scope, [unit]), true);
        reader.RecoveryUi = new(Scope, new(new(480, 300), bounds));
        input.OnMouseMove = (_, _) => moves++;
        var hybrid = new DmaHuntSession(provider, input, input, monsterSnap: settings with { Hybrid = true });
        var missed = false;
        Check(!await hybrid.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id,
            onMouseMiss: () => missed = true) && missed && input.Keys.Count == 0, "鼠标停滞通知下一轮补选");
        Task<bool> MixedTab() => hybrid.TryInputAsync(reader.World, HuntInput.SelectEnemyTab, default, candidate: unit.Id);
        reader.BagsShown = true;
        Check(!await MixedTab() && input.Keys.Count == 0, "背包打开时不补选");
        reader.BagsShown = false;
        Check(await MixedTab() && input.Keys.SequenceEqual(["Tab"]), "混合模式可以单独补按 Tab");
        input.Keys.Clear();
        reader.PoseRead = () => throw new Exception("Tab 不得读取投影");
        var tab = new DmaHuntSession(provider, input, input);
        outside = false;
        reader.Monsters = new(new(Scope, [unit with { Position = new(50.01m, 0, 0) }]), true);
        Check(!await tab.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id,
            selectionReach: 50, shotGuard: (_, _, _, _) => true, onSelectionOutOfRange: () => outside = true)
            && outside && input.Keys.Count == 0, "发 Tab 前超过 50 码，撤销缓冲且不按键");
        reader.Monsters = new(new(Scope, [unit]), true);
        Check(!await tab.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id,
            selectionReach: 50, shotGuard: (_, _, _, _) => false) && input.Keys.Count == 0,
            "发 Tab 前重新核验射线，被挡时不按键");
        Check(await tab.TryInputAsync(reader.World, HuntInput.SelectEnemy, default, candidate: unit.Id,
            selectionReach: 50, shotGuard: (_, view, position, _) => view is null && position == unit.Position)
            && input.Keys.SequenceEqual(["Tab"]), "默认沿用 Tab");
    }
}
