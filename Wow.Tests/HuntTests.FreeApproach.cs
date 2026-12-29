using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FreeHuntPrefersShorterWalkOverCloserDetourAsync()
    {
        var near = FreeMonster("近处需要绕墙的怪", 15, 24);
        var far = FreeMonster("远处可以直走的怪", 15, 35);
        var corner = new HuntRoutePoint(12, 27.5m, 0);
        var game = FreeGame(far, near);
        var nav = new FakeHuntNavigation
        {
            Direct = (_, goal) => goal != near.Position,
            Local = (start, goal, _) => goal == near.Position
                ? GroundRoute(start, goal, 60) with { Waypoints = [corner, goal] }
                : GroundRoute(start, goal)
        };
        var bot = FreeBot(game, new Clock(), nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 15 });

        await bot.TickAsync(default);
        Check(game.Moves.Single().Route.Points.SequenceEqual([far.Position!.Value]) && game.Inputs.Count == 0,
            "直走到较远的怪只要 35 码，短于近怪的 60 码绕路，应先直走。");
        Check(nav.LocalCalls.SelectMany(call => call.Destinations).SequenceEqual([near.Position!.Value]),
            "只为无法直达的候选算 A*。");

        var high = FreeMonster("平面上更近但高度差大的怪", 15, 10) with { Position = new(10, 0, 25) };
        var level = FreeMonster("实际三维距离更近的怪", 15, 20);
        game = FreeGame(high, level);
        bot = FreeBot(game, new Clock(), new FakeHuntNavigation());
        await bot.TickAsync(default);
        Check(game.FacedPoints.SequenceEqual([level.Position!.Value]), "选怪距离计入高度差。");
    }

    internal static async Task FreeHuntComparesDetoursAcrossBatchesAsync()
    {
        var near = Enumerable.Range(12, 4).Select(x => FreeMonster("绕行较长的近怪", 15, x)).ToArray();
        var shortDetour = FreeMonster("第二批绕行较短的怪", 15, 22);
        var far = FreeMonster("超出路线比较范围的怪", 15, 80);
        var corner = new HuntRoutePoint(10, 8, 0);
        var game = FreeGame([far, shortDetour, .. near]);
        var nav = new FakeHuntNavigation
        {
            Direct = (_, _) => false,
            Local = (start, goal, _) => goal == shortDetour.Position
                ? GroundRoute(start, goal, 28) with { Waypoints = [corner, goal] }
                : GroundRoute(start, goal, 60)
        };
        var bot = FreeBot(game, new Clock(), nav);

        await bot.TickAsync(default);
        Check(game.Moves.Single().Route.Points.SequenceEqual([corner, shortDetour.Position!.Value]),
            "首批已有可走路线时，仍比较下一批有机会更短的绕行路线。");
        Check(nav.LocalCalls.Count == 2 && nav.LocalCalls[0].Destinations.Count == 4 &&
            nav.LocalCalls[1].Destinations.SequenceEqual([shortDetour.Position.Value]),
            "保留分批寻路，直线距离下界已超过当前路线时停止比较。");
    }

    internal static async Task FreeHuntAllowsProjectedEndpointToWinAsync()
    {
        var direct = FreeMonster("直线较近的怪", 15, 20) with
        {
            Id = new Guid("00000000-0000-0000-0000-000000000002")
        };
        var projected = FreeMonster("地面落脚点较近的怪", 15, 21) with
        {
            Id = new Guid("00000000-0000-0000-0000-000000000001"), Position = new(21, 0, 2)
        };
        var landing = new HuntRoutePoint(20, 0, 0);
        var game = FreeGame(direct, projected);
        var nav = new FakeHuntNavigation
        {
            Direct = (_, goal) => goal == direct.Position,
            Local = (start, goal, _) => goal == projected.Position
                ? GroundRoute(start, landing, 20) with { Waypoints = [new(19.75m, 0, 0), landing] }
                : throw new InvalidOperationException("直达候选无需算 A*。")
        };
        // This case ranks full ground routes, independently of attack-range scoring.
        var bot = FreeBot(game, new Clock(), nav, Settings with { Mode = HuntMode.Free, SmartTargeting = false });

        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Moves[0].Route.Points[^1] == landing && game.FacedPoints.Count == 0,
            "保留地面投影有机会缩短路线的候选，等长时用目标 GUID 打破平局。");
    }

    internal static async Task FreeHuntUpdatesWalkAimWhileKeepingForwardAsync(bool smooth = false)
    {
        var candidate = FreeMonster("前方横移的怪", 15, 85);
        var game = FreeGame(candidate);
        var clock = new Clock();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45, SmoothNavigation = smooth });
        var refreshed = false;
        var turnsBeforeRetarget = 0;
        var input = new RouteExecutionTests.SimulatedInput(0, 10);
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var refresh = request.RefreshRoute;
            var targetMoved = false;
            var interrupted = false;
            using var motion = CancellationTokenSource.CreateLinkedTokenSource(token);
            var follower = new RouteFollower(async cancellation =>
            {
                if (input.Walking && !targetMoved)
                {
                    targetMoved = true;
                    turnsBeforeRetarget = input.Moves.Count;
                    game.World = game.World with { Position = Position(new(5, 0, 0)) };
                    candidate = candidate with { Position = new(85, 12, 0) };
                    game.Monsters = new(Scope, [candidate]);
                    clock.Advance(750);
                }
                if (!await keepMoving(game.World with { ForwardYaw = input.Walking ? input.Yaw : null }, cancellation) ||
                    refreshed && input.Moves.Count > turnsBeforeRetarget)
                {
                    interrupted = true;
                    motion.Cancel();
                    motion.Token.ThrowIfCancellationRequested();
                }
                return new(game.World.Position, new(input.Yaw, input.Pitch, clock.GetUtcNow()), false);
            }, input);
            try
            {
                await follower.ExecuteAsync(request with { RefreshRoute = OnRefresh }, motion.Token);
                return HuntMove.Arrived;
            }
            catch (OperationCanceledException) when (interrupted) { return HuntMove.Interrupted; }

            CoordinateRoute? OnRefresh(RoutePosition position, bool atEnd, CancellationToken cancellation)
            {
                var route = refresh?.Invoke(position, atEnd, cancellation);
                refreshed |= route?.Waypoints.SequenceEqual([candidate.Position!.Value]) == true;
                return route;
            }
        };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await bot.TickAsync(deadline.Token);
        Check(game.Moves.Single().SmoothPursuit == smooth && refreshed && input.Moves.Count > turnsBeforeRetarget &&
            input.Events.Where(item => item is "w-down" or "w-up").SequenceEqual(["w-down", "w-up"]) &&
            game.Moves.Count == 1 && nav.LocalCalls.Count == 0,
            "目标横移后更新瞄准点并微调，期间只按下一次 W。");
    }

    internal static async Task FreeHuntWalksThroughTabUntilSkillIsInRangeAsync()
    {
        var candidate = FreeMonster("移动中锁到的怪", 15, 60);
        var wrong = FreeMonster("Tab 临时误锁的怪", 15, 59);
        var game = FreeGame(candidate);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 });
        var walking = false;
        var reachedSkillRange = false;
        var inputs = new List<string>();
        game.OnInput = action =>
        {
            if (action == HuntInput.SelectEnemy) inputs.Add(walking ? "walking_tab" : "standing_tab");
        };
        game.OnCast = _ => inputs.Add(walking ? "walking_cast" : "standing_cast");
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            walking = true;
            inputs.Add("w_down");
            try
            {
                if (!await AtDistance(45.1m) || game.Inputs.Count != 0) return HuntMove.Interrupted;
                if (!await AtDistance(45) || game.Inputs.Count != 1) return HuntMove.Interrupted;
                ConfirmTarget(game, wrong);
                if (!await AtDistance(42, 100) || game.Inputs.Count != 1 || game.Spells.Count != 0) return HuntMove.Interrupted;
                if (!await AtDistance(40, 300) || game.Inputs.Count != 2) return HuntMove.Interrupted;
                ConfirmTarget(game, candidate);
                game.Combat = Frame(candidate.Id) with { Keys = Frame(candidate.Id).Keys.Clear(), ApproachRange = 28 };
                if (!await AtDistance(30, 100) || game.Spells.Count != 0) return HuntMove.Interrupted;
                game.Combat = Frame(candidate.Id);
                reachedSkillRange = !await AtDistance(28, 100) && game.Spells.Count == 1;
                return HuntMove.Interrupted;
            }
            finally
            {
                walking = false;
                inputs.Add("w_up");
            }

            Task<bool> AtDistance(decimal distance, int milliseconds = 750)
            {
                clock.Advance(milliseconds);
                game.World = game.World with { Position = Position(new(60 - distance, 0, 0)) };
                return keepMoving(game.World with { ForwardYaw = 0 }, token);
            }
        };

        await bot.TickAsync(default);
        Check(reachedSkillRange && game.Moves.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId]) &&
            inputs.SequenceEqual(["w_down", "walking_tab", "walking_tab", "walking_cast", "w_up"]),
            "进入三维锁距时边走边按 Tab，继续接近原怪到技能射程，先出手再松 W。");
    }

    internal static async Task MeleeTabApproachAsync()
    {
        foreach (var strike in new[] { false, true })
        foreach (var smart in new[] { false, true })
        foreach (var confirm in new[] { false, true })
        {
            var unit = FreeMonster("近战目标", 15, 20);
            var game = FreeGame(unit);
            var clock = new Clock();
            var bot = FreeBot(game, clock, new FakeHuntNavigation { ClearShot = true }, Settings with
            {
                Mode = HuntMode.Free, SmartTargeting = smart, AttackDistance = 5, TargetAcquireDistance = 20,
                Skills = strike ? new() { Enabled = true, Rogue = new() { Enabled = true },
                    Priority = [new(1752, "邪恶攻击")] } : Settings.Skills,
                MonsterSnap = new() { Melee = true, Hybrid = true, UseLeftClick = true, MousePercent = 100 }
            });
            var stopped = false;
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                Task<bool> Step(decimal x, int ms, double? yaw = 0)
                {
                    clock.Advance(ms);
                    game.World = game.World with { Position = Position(new(x, 0, 0)), ForwardYaw = yaw };
                    return keepMoving(game.World, token);
                }
                Check(await Step(1, 50, null) && game.Inputs.Count == 0, "朝向未就绪时继续接近");
                Check(await Step(2, 50) && game.Inputs.Count == 1, "在锁怪距离内边走边选");
                game.World = game.World with { Target = new(Guid.NewGuid(), 100, true, false, unit.Position, 15) };
                Check(await Step(4, 200) && game.Inputs.Count == 1, "等待反馈时保持移动");
                Check(await Step(6, 200) && game.Inputs.Count == 2, "选错后继续移动并重试");
                if (confirm) game.World = game.World with { Target = new(unit.Id, 100, true, false, unit.Position, 15) };
                Check(await Step(8, 100) && await Step(16, 100), "近战距离外不因选怪停车");
                if (strike) game.Combat = Frame(unit.Id) with
                {
                    Keys = Frame(unit.Id).Keys.SetItem(1752, "D2"), TargetDistance = 3.5f,
                    Rogue = new(105, 105, 0, 100, 100, false)
                };
                stopped = !await Step(16.5m, 100);
                if (strike) Check(confirm ? game.Spells.SequenceEqual([1752u]) : game.Spells.Count == 0,
                    "自由挂机只对已确认的近战目标在移动中按邪恶攻击");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            Check(stopped && game.Moves.Count == 1 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemy]),
                $"近战到位停车，智能={smart}，确认={confirm}");
        }
    }

    internal static async Task FreeHuntMovingTabUsesTheSameForwardPressAsync(bool melee = false)
    {
        var candidate = FreeMonster("正常移动入口的锁怪目标", 15, 60);
        var reader = new FakeReader { World = FrameWorld() with { PlayerLevel = 15 }, Monsters = new(new(Scope, [candidate]), true) };
        var forwardDowns = 0;
        int? releasesAtTab = null;
        var confirmedReads = 0;
        var input = new RecordingInput
        {
            OnForwardDown = () =>
            {
                forwardDowns++;
                ObservePosition(15);
            }
        };
        reader.WorldRead = () =>
        {
            if (input.Keys.Contains(HuntWorld.SelectEnemyKey))
            {
                releasesAtTab ??= input.ForwardUps;
                reader.World = reader.World with { Target = new(candidate.Id, 100, true, false, candidate.Position, candidate.Level) };
                ObservePosition(++confirmedReads < 3 ? 19 : melee ? 58 : 32);
            }
            return new(reader.World, true);
        };
        reader.CombatRead = () => new(FrameWithOpening(reader.World.Target.Id), true);
        reader.TurnCameraRead = () => new(0, 10, Now.AddMilliseconds(1));
        ObservePosition(0);
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var snap = new MonsterSnapSettings { Melee = melee, Hybrid = melee, UseLeftClick = melee, MousePercent = 100 };
        var game = new DmaHuntSession(provider, input, input, monsterSnap: snap);
        var bot = new HuntController(Settings with { Mode = HuntMode.Free, MonsterSnap = snap }, game, NoOpAppLogger.Instance, [], [],
            navigation: new FakeHuntNavigation { ClearShot = melee });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await bot.TickAsync(deadline.Token);
        Check(forwardDowns == 1 && releasesAtTab == 0 && input.ForwardUps == 1 &&
            input.Keys.SequenceEqual([HuntWorld.SelectEnemyKey, "D1"]) && confirmedReads >= 3 &&
            (!melee || reader.World.TargetDistance <= HunterCombatDistance.DefaultMeleeReach),
            "正式移动入口保持同一次 W 发 Tab，接近到技能距离后出手并松开 W。");

        void ObservePosition(decimal x)
        {
            var position = Position(new(x, 0, 0));
            reader.World = reader.World with { Position = position };
            reader.Pose = new(new(Scope, new(position, new(0, 10, Now), false)), true);
        }
    }

    internal static async Task FreeHuntWalksDirectlyBeforeTabAsync()
    {
        var aim = new HuntRoutePoint(60, 0, 27);
        var candidate = FreeMonster("能沿坡直走接近的怪", 15, 60) with { Position = aim };
        var game = FreeGame(candidate);
        var clock = new Clock();
        var nav = new FakeHuntNavigation
        {
            Local = (start, goal, _) => GroundRoute(start, goal) with { Waypoints = [new(10, 8, 0), goal] }
        };
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 });
        var beforeLock = false;
        var lockWhileMoving = false;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            Check(request.PreciseNavigation && request.Route.Points.SequenceEqual([aim]), "无障碍时只朝怪物坐标按 W。");
            game.World = game.World with { Position = Position(new(23.9m, 0, 0)) };
            clock.Advance(750);
            beforeLock = await keepMoving(game.World with { ForwardYaw = 0 }, token) && game.Inputs.Count == 0;
            game.World = game.World with { Position = Position(new(24, 0, 0)) };
            lockWhileMoving = await keepMoving(game.World with { ForwardYaw = 0 }, token) && game.Inputs.Count == 1;
            return HuntMove.Interrupted;
        };

        await bot.TickAsync(default);
        Check(beforeLock && lockWhileMoving && game.Moves.Count == 1 && nav.LocalCalls.Count == 0 &&
            game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "直走到三维锁怪距离时边走边发 Tab。");
    }

    internal static async Task FreeHuntLeavesDetourWhenTargetBecomesDirectAsync()
    {
        var candidate = FreeMonster("墙拐角另一边的怪", 15, 80);
        var aim = candidate.Position!.Value;
        var corner = new HuntRoutePoint(8, 10, 0);
        var game = FreeGame(candidate);
        var clock = new Clock();
        var nav = new FakeHuntNavigation
        {
            Direct = (start, _) => start.Point.Y >= corner.Y,
            Local = (start, goal, _) => GroundRoute(start, goal) with { Waypoints = [corner, new(24, 9, 0), goal] }
        };
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 });
        CoordinateRoute? direct = null;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            Check(request.Route.Points[0] == corner, "直走隔墙时先绕到拐角。");
            game.World = game.World with { Position = Position(corner) };
            clock.Advance(750);
            if (await keepMoving(game.World, token)) direct = request.RefreshRoute?.Invoke(game.World.Position, false, token);
            return HuntMove.Interrupted;
        };

        await bot.TickAsync(default);
        Check(nav.LocalCalls.Count == 1 && game.Moves.Count == 1 && direct?.Waypoints.SequenceEqual([aim]) == true,
            "出了拐角后直接更新当前路线，继续朝同一只怪走。");
    }

    internal static async Task FreeHuntFallsBackToDetourAfterBlockedDirectWalkAsync()
    {
        var candidate = FreeMonster("直达检测通过但实际挡路的怪", 15, 70);
        var aim = candidate.Position!.Value;
        var blockedAt = Position(new(5, 0, 0));
        var corner = new HuntRoutePoint(9, 8, 0);
        var game = FreeGame(candidate);
        var clock = new Clock();
        var nav = new FakeHuntNavigation
        {
            Local = (start, goal, _) => GroundRoute(start, goal) with { Waypoints = [corner, goal], ThroughDoor = true }
        };
        var bot = FreeBot(game, clock, nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 });
        CoordinateRoute? direct = null;
        var stayedOnDetour = false;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            if (game.Moves.Count == 1)
            {
                Check(request.Route.Points.SequenceEqual([aim]), "先朝目标直走。");
                game.World = game.World with { Position = blockedAt };
                return HuntMove.Blocked;
            }

            clock.Advance(750);
            stayedOnDetour = request.Route.Points.SequenceEqual([corner, aim]) && await keepMoving(game.World, token) &&
                request.RefreshRoute?.Invoke(game.World.Position, false, token) is null;
            game.World = game.World with { Position = Position(corner) };
            request.WaypointChanged?.Invoke(request.Route.Points, 1);
            clock.Advance(750);
            if (await keepMoving(game.World, token)) direct = request.RefreshRoute?.Invoke(game.World.Position, false, token);
            return HuntMove.Interrupted;
        };

        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && nav.LocalCalls.Single().Position == blockedAt && game.Inputs.Count == 0 && stayedOnDetour,
            "使用直走受阻后发布的当前位置为同一只怪算绕路。");
        Check(direct?.Waypoints.SequenceEqual([aim]) == true, "绕出挡路位置后在同一段移动里朝原怪直走。");
    }

    internal static async Task FreeHuntThreeDimensionalTabBoundaryAsync()
    {
        foreach (var height in new[] { 27m, 27.1m })
        {
            var aim = new HuntRoutePoint(36, 0, height);
            var candidate = FreeMonster("坡上的锁怪目标", 15, 36) with { Position = aim };
            var game = FreeGame(candidate);
            var nav = new FakeHuntNavigation();
            var bot = FreeBot(game, new Clock(), nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 });
            await bot.TickAsync(default);

            if (height == 27)
                Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Moves.Count == 0 && nav.LocalCalls.Count == 0,
                    "三维直线恰好 45 码且地面直达时，转向后直接 Tab。");
            else
                Check(game.Inputs.Count == 0 && game.Moves.Single().Route.Points.SequenceEqual([aim]) && nav.LocalCalls.Count == 0,
                    "水平只有 36 码但三维距离刚超过 45 码，先直走接近。");
        }
    }

    internal static async Task FreeHuntDetourKeepsSlopedEndpointUntilLockAsync()
    {
        var aim = new HuntRoutePoint(72, 0, 54);
        var corner = new HuntRoutePoint(8, 6, 0);
        var candidate = FreeMonster("绕行路线坡顶的怪", 15, 72) with { Position = aim };
        var game = FreeGame(candidate);
        var nav = new FakeHuntNavigation
        {
            Direct = (_, _) => false,
            Local = (start, goal, _) => GroundRoute(start, goal) with { Waypoints = [corner, goal] }
        };
        var bot = FreeBot(game, new Clock(), nav, Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 });
        await bot.TickAsync(default);

        var points = game.Moves.Single().Route.Points;
        Check(points.SequenceEqual([corner, aim]), "绕行保留坡道末点，锁怪距离由移动中的位置单独判断。");
    }

    internal static async Task FreeHuntRechecksRangeBeforeTabAsync()
    {
        var candidate = FreeMonster("转向期间走出锁距的怪", 15, 45);
        var farther = candidate with { Position = new(50.01m, 0, 0) };
        var game = FreeGame(candidate);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 });
        game.OnFace = () => game.Monsters = new(Scope, [farther]);
        await bot.TickAsync(default);
        Check(game.FacedPoints.Single() == candidate.Position && game.Inputs.Count == 0,
            "转向期间目标退到 50.01 码时不发 Tab。");

        game.OnFace = () => game.Monsters = new(Scope, [candidate with { Position = new(47, 0, 0) }]);
        game.Monsters = new(Scope, [candidate]);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "45 码开始转向，退到 47 码仍发 Tab。");
        game.OnFace = null;

        game.Monsters = new(Scope, [farther]);
        clock.Advance(349);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1 && game.Moves.Count == 0, "仍等待已提交的选怪回执。");
        clock.Advance(1);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1 && game.Moves.Single().Route.Points.SequenceEqual([farther.Position!.Value]),
            "选怪确认期结束后，先追近走出锁距的原候选。");
    }

    internal static async Task FreeHuntSelectionPreflightRechecksRangeAsync()
    {
        var candidate = FreeMonster("坡上的选怪目标", 15, 36) with { Position = new(36, 0, 27) };
        var reader = new FakeReader { Monsters = new(new(Scope, [candidate]), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var input = new RecordingInput();
        var game = new DmaHuntSession(provider, input, input);
        var world = await provider.ReadWorldAsync(default);
        await provider.ReadMonstersAsync(default);

        reader.Monsters = new(new(Scope, [candidate with { Position = new(36, 0, 27.1m) }]), true);
        Check(!await TrySelectAsync() && input.Keys.Count == 0, "发键前候选刚走出三维锁距，拦截 Tab。");
        reader.Monsters = new(new(Scope, [candidate]), true);
        reader.World = reader.World with { Position = Position(new(0, 0, -.1m)) };
        Check(!await TrySelectAsync() && input.Keys.Count == 0, "发键前角色移动令三维距离超界，同样拦截 Tab。");
        reader.World = world;
        Check(await TrySelectAsync() && input.Keys.SequenceEqual([HuntWorld.SelectEnemyKey]), "三维距离正好 45 码时允许 Tab。");

        Task<bool> TrySelectAsync() => game.TryInputAsync(world, HuntInput.SelectEnemy, default,
            candidate: candidate.Id, selectionReach: 45);
    }
}
