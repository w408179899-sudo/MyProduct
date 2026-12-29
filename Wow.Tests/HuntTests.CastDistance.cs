using System.Collections.Immutable;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void AttackSightGeometry()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 40, 0, 40, 7), (17, 23, 13, 27, 8.325f)], (directory, cache) =>
        {
            using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance);
            var origin = new RoutePosition(34, new(-8, -20, 7), DateTimeOffset.UnixEpoch);
            var aim = new HuntRoutePoint(-32, -20, 7);
            Check(nav.CheckAttackSight(origin, aim, default) == AttackSight.Blocked,
                "角色高 1.5 到目标高 1.15 的连线应被中途凸台挡住。");
            Check(nav.CheckAttackSight(origin with { Point = new(-25, -20, 7) }, aim, default) == AttackSight.Clear,
                "经过凸台后应按新角色位置重新检测。");
        });
    }

    internal static async Task AttackSightDetourAsync()
    {
        var enemy = FreeMonster("高台目标", 15, 20);
        var game = FreeGame(enemy);
        var nav = new FakeHuntNavigation { ClearShot = true, Direct = (_, _) => false };
        var bot = FreeBot(game, new Clock(), nav);
        await bot.TickAsync(default);
        ConfirmTarget(game, enemy);
        nav.Local = (from, target, project) => project ? GroundRoute(from, target) : null;
        nav.VisibleFrom = origin => origin.Point.Y >= 4;
        await bot.TickAsync(default);
        Check(game.World.Position.Point.Y == 4 && game.Spells.Count == 0, "走不到怪物脚下时寻找可见侧点。");
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]) && game.Inputs.Count == 1, "到侧点后对原怪起手。");
    }

    internal static async Task AttackSightStallAsync()
    {
        var enemy = FreeMonster("隔墙目标", 15, 20);
        var game = FreeGame(enemy);
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var nav = new FakeHuntNavigation { ClearShot = true, Direct = (_, _) => false };
        var bot = new HuntController(Settings with { Mode = HuntMode.Free }, game, log, [], [], clock, nav);
        await bot.TickAsync(default);
        ConfirmTarget(game, enemy);
        nav.AttackVisible = false;
        nav.Local = (_, _, _) => null;
        await bot.TickAsync(default);
        for (var i = 0; i < 2; i++)
        {
            clock.Advance(12000);
            game.World = game.World with { Target = game.World.Target with { Health = 60 - i } };
            await bot.TickAsync(default);
        }
        Check(game.Spells.Count == 0 && log.Entries.Any(entry => entry.EventName == "hunt.combat.stall_released"),
            "隔墙原地不动时宝宝造成的伤害不能重置脱困计时。");
    }

    internal static async Task AttackSightRecoveryAsync()
    {
        var enemy = FreeMonster("墙后移动", 15, 28);
        var game = FreeGame(enemy);
        var clock = new Clock();
        var nav = new FakeHuntNavigation { ClearShot = true, Direct = (_, _) => false };
        var bot = FreeBot(game, clock, nav);
        await bot.TickAsync(default);
        ConfirmTarget(game, enemy);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]), "直锁后先起手。");
        game.Combat = Frame(enemy.Id, 150, Opening.SpellId) with { Keys = Frame(enemy.Id).Keys.Remove(Opening.SpellId) };
        game.World = game.World with { Target = game.World.Target with { Position = new(33, 0, 0) } };
        clock.Advance(1500);
        nav.AttackVisible = false;
        nav.LocalCalls.Clear();
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            Check(await keepMoving(game.World, token), "续打范围内丢失视线要继续绕行。");
            nav.AttackVisible = true;
            Check(!await keepMoving(game.World, token), "33 码重新看见原怪时立即停止绕行。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(nav.LocalCalls.Count > 0 && game.Moves.Count == 1 && game.Spells.Count == 1,
            "旧直锁失效后必须规划绕行，不能隔墙续打。");
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 1 && game.Spells.Contains(First.SpellId), "恢复视线后对原目标续打。");
    }

    internal static async Task AttackSightPreflightAsync()
    {
        foreach (var hunter in new[] { false, true })
        {
            var enemy = FreeMonster("转身遮挡", 15, 25);
            var game = FreeGame(enemy);
            game.World = game.World with { HasActivePet = true };
            var nav = new FakeHuntNavigation();
            var bot = FreeBot(game, new Clock(), nav, hunter ? HunterMeleeSettings(HuntMode.Stationary) : Settings);
            await bot.TickAsync(default);
            ConfirmTarget(game, enemy);
            game.OnFace = () => nav.AttackVisible = false;
            await bot.TickAsync(default);
            Check(!nav.AttackVisible && game.Spells.Count == 0, "转身时出现遮挡必须拦截起手。");
            nav.MissingGeometry = true;
            await bot.TickAsync(default);
            Check(game.Moves.Count == 0 && game.Spells.Count == 0, "缺地图时不能强行发键或者顶墙前进。");
            nav.MissingGeometry = false;
            nav.Local = (_, _, _) => null;
            await bot.TickAsync(default);
            Check(nav.LocalCalls.Count > 0 && game.Moves.Count == 0 && game.Spells.Count == 0, "隔墙无路不能退回盲走。");
        }
    }

    internal static async Task LockedTargetApproachesBeforeCastingAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        foreach (var hunterMelee in new[] { false, true })
        {
            var enemy = FreeMonster("锁怪射程", 15, 36);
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
                game.World = game.World with { Position = Position(new(1, 0, 0)) };
                Check(await keepMoving(game.World, token) && game.Spells.Count == 0, $"{mode} 正好 35 码时继续走，技能不发键。");
                game.World = game.World with { Position = Position(new(5.9m, 0, 0)) };
                Check(await keepMoving(game.World, token), $"{mode} 30.1 码仍继续走。");
                game.World = game.World with { Position = Position(new(6, 0, 0)) };
                nav.AttackVisible = false;
                Check(await keepMoving(game.World, token), $"{mode} 正好 30 码但隔墙时继续接近。");
                nav.AttackVisible = true;
                Check(!await keepMoving(game.World, token), $"{mode} 正好 30 码且无遮挡时停步。");
                return HuntMove.Interrupted;
            };

            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.World.Position.Point.X == 6 && game.Spells.Count == 0,
                $"{mode} 到 30 码停步，缺少移动中的朝向数据时等停稳再发键。");
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId]),
                $"{mode} 停在 30 码即可按已就绪的起手技能。");
        }
    }

    internal static async Task LockedTargetRechecksDistanceAfterTurningAsync()
    {
        foreach (var hunterMelee in new[] { false, true })
        foreach (var (x, z, allowed) in new[] { (30.2m, 0m, true), (35m, 0m, true), (35m, 1m, false) })
        {
            var enemy = FreeMonster("转向时移动的怪", 15, 30m);
            var game = FreeGame(enemy);
            game.World = game.World with { HasActivePet = true };
            var settings = hunterMelee ? HunterMeleeSettings(HuntMode.Stationary) : Settings;
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), settings);
            await bot.TickAsync(default);
            ConfirmTarget(game, enemy);
            game.OnFace = () => game.World = game.World with
            {
                Target = game.World.Target with { Position = new HuntRoutePoint(x, 0, z) }
            };

            await bot.TickAsync(default);
            if (x == 35m)
            {
                Check(game.Spells.Count == 0 && game.Moves.Count == 0, "转向时位移 5 码，先取消旧朝向。");
                game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Interrupted);
                await bot.TickAsync(default);
            }
            Check(game.Spells.Count == (allowed ? 1 : 0) && game.Moves.Count == (allowed ? 0 : 1),
                $"首次转向后按三维 35 码复核，猎人={hunterMelee}，X={x}，Z={z}，允许发键={allowed}。");
        }
    }

    internal static async Task LockedTargetStaysStoppedInsideFiringRangeAsync()
    {
        var enemy = FreeMonster("缓冲区目标", 15, 34);
        var game = FreeGame(enemy);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation());
        await bot.TickAsync(default);
        ConfirmTarget(game, enemy);
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            Check(await keepMoving(game.World with { ForwardYaw = 0 }, token) && game.Spells.Count == 0,
                "首次进入 34 码不边走边打。");
            game.World = game.World with { Position = Position(new(4, 0, 0)) };
            Check(!await keepMoving(game.World, token), "到 30 码停步。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.Count == 0, "首次锁定在缓冲区仍要追到 30 码。");
        game.World = game.World with { Target = game.World.Target with { Position = new(34.3m, 0, 0) } };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId]),
            "停步后目标退到 30.3 码，直接起手，不再次前进。");

        game.World = game.World with { Target = game.World.Target with { Position = new(39, 0, 0) } };
        game.Combat = Frame(enemy.Id, 150, Opening.SpellId) with { Keys = Frame(enemy.Id).Keys.Remove(Opening.SpellId) };
        clock.Advance(1500);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId, First.SpellId]), "正好 35 码原地续打。");

        game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Interrupted);
        game.World = game.World with { Target = game.World.Target with { Position = new(39.01m, 0, 0) } };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2, "超过 35 码重新追击。");
        game.World = game.World with { Target = game.World.Target with { Position = new(38, 0, 0) } };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 3 && game.Spells.Count == 2, "追击中断后回到 34 码仍需继续接近。");
    }

    internal static async Task MovingCastYawAsync()
    {
        foreach (var (tolerance, yaw, cast) in new[] { (5m, 5d, true), (5m, 8d, false), (3.5m, 4d, false), (8m, -8d, true) })
        {
            var enemy = FreeMonster("移动施法朝向", 15, 36);
            var game = FreeGame(enemy);
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(),
                Settings with { Mode = HuntMode.Free, CombatYawTolerance = tolerance });
            await bot.TickAsync(default);
            ConfirmTarget(game, enemy);
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                game.World = game.World with { Position = Position(new(6, 0, 0)) };
                Check(!await keepMoving(game.World with { ForwardYaw = yaw }, token), "进入射程停止接近");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.Count == (cast ? 1 : 0),
                $"移动中误差 {yaw}° 容差 {tolerance}° 发键={cast}");
            if (!cast)
            {
                await bot.TickAsync(default);
                Check(game.Spells.Count == 1 && game.Moves.Count == 1 && game.LastCombatYawTolerance == (double)tolerance,
                    "射程内按战斗容差修正朝向后直接出手");
            }
        }
    }

    internal static async Task CustomAttackRangeAsync()
    {
        foreach (var buffer in new[] { 0, 3, 10 })
        {
            var enemy = FreeMonster("自定义射程", 15, 26);
            var game = FreeGame(enemy);
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(),
                Settings with { Mode = HuntMode.Free, AttackDistance = 24, AttackBuffer = buffer });
            await bot.TickAsync(default);
            ConfirmTarget(game, enemy);
            game.Combat = FrameWithOpening(enemy.Id) with { Keys = ImmutableDictionary<uint, string?>.Empty, ApproachRange = 15 };
            game.FollowMovement = async (_, keepMoving, token) =>
            {
                Check(await keepMoving(game.World with { ForwardYaw = 0 }, token) && game.Spells.Count == 0,
                    "首次接近不能提前使用缓冲");
                game.World = game.World with { Position = Position(new(2, 0, 0)) };
                Check(!await keepMoving(game.World with { ForwardYaw = 0 }, token) && game.Spells.Count == 1,
                    "到自定义攻击距离直接发键");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Interrupted);
            game.World = game.World with { Target = game.World.Target with { Position = new(26 + buffer, 0, 0) } };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.Count == 1, "缓冲边界不追击，不重复起手");
            game.World = game.World with { Target = game.World.Target with { Position = new(26.1m + buffer, 0, 0) } };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 2, "超出自定义缓冲后恢复追击");
        }
    }

    internal static async Task CombatRightButtonAsync()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.SetPetCombat(true);
        memory.SetPlayerCombat(false);
        Check(memory.ObserveWorld(readPlayerCombat: true).Value.PlayerInCombat == false, "宠物战斗不代表人物进战");
        memory.SetPlayerCombat(true);
        Check(memory.ObserveWorld(readPlayerCombat: true).Value.PlayerInCombat == true &&
            memory.ObserveWorld().Value.PlayerInCombat is null, "只在需要时读取人物战斗标记");
        memory.ShortPlayerCombat = true;
        var partial = memory.ObserveWorld(readPlayerCombat: true);
        Check(!partial.Complete && !partial.PlayerCombatObserved && memory.ObserveWorld().PlayerCombatObserved,
            "人物战斗字段短读只影响战斗右键模式");
        var reader = new FakeReader
        {
            World = FrameWorld() with { PlayerInCombat = false },
            Pose = new(new(Scope, new(Position(Start), new(0, 10, Now), false)), true)
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input, keepRightMouseDown: true, releaseRightInCombat: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var attempts = 0;
        reader.WorldRead = () => ++attempts == 1 ? partial : new(reader.World, true);
        Check(await game.ReadWorldAsync(token) is { PlayerInCombat:false, PeaceConfirmed:true } && attempts >= 2, "首次短读等到战斗标记发布");
        reader.WorldRead = () => partial with { Value = reader.World with { PlayerInCombat = null } };
        Check(await game.ReadWorldAsync(token) is { PlayerInCombat:false, PeaceConfirmed:false },
            "沿用上个战斗值不构成新的脱战确认");
        reader.WorldRead = null;
        async Task Face()
        {
            var world = await game.ReadWorldAsync(token);
            Check(await game.FaceAsync(world, new(20, 0, 0), (_, _) => Task.FromResult(true), token) == HuntMove.Arrived, "朝向确认");
        }
        await Face();
        Check(input.CameraButtons.SequenceEqual(["down"]), "非战斗保持右键");
        reader.World = reader.World with { PlayerInCombat = true };
        await game.ReadWorldAsync(token);
        Check(input.CameraButtons.SequenceEqual(["down", "up"]), "站定进战立即释放");
        reader.WorldRead = () => partial with { Value = reader.World with { PlayerInCombat = null, Position = Position(new(1, 0, 0)) } };
        var merged = await game.ReadWorldAsync(token);
        Check(merged.PlayerInCombat == true && merged.Position.Point.X == 1, "短读沿用同会话战斗状态并更新位置");
        reader.WorldRead = null;
        for (var i = 0; i < 3; i++) await Face();
        Check(input.CameraButtons.Count == 2, "连续检查朝向不重复按右键");
        reader.PoseRead = () => new(new(Scope, new(Position(Start),
            new(input.CameraButtons.Last() == "down" ? 0 : 90, 10, Now), false)), true);
        await Face();
        Check(input.CameraButtons.SequenceEqual(["down", "up", "down", "up"]), "转向只按放一次");
        reader.PoseRead = null;
        reader.World = reader.World with { PlayerInCombat = false };
        await Face();
        Check(input.CameraButtons.SequenceEqual(["down", "up", "down", "up", "down"]), "脱战恢复常按");
    }

    internal static async Task LockedTargetCastsThroughMovementSessionAsync(bool keepRight, bool hybrid = false, bool smooth = false, bool middle = false)
    {
        var enemy = FreeMonster("真实移动入口的模拟目标", 15, 36);
        var reader = new FakeReader
        {
            World = FrameWorld() with { Target = new(enemy.Id, 100, true, false, enemy.Position, Defending: true) },
            TurnCameraRead = () => new(0, 10, Now.AddMilliseconds(1)),
            CombatRead = () => new(FrameWithOpening(enemy.Id), true)
        };
        var input = new RecordingInput { OnForwardDown = () => ObservePosition(6) };
        int? releasesAtCast = null;
        input.OnKeyPress = _ => releasesAtCast = input.ForwardUps;
        ObservePosition(0);
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var session = new DmaHuntSession(provider, input, input, keepRightMouseDown: keepRight, releaseRightInCombat: hybrid, useMiddleMouse: middle);
        var bot = new HuntController(Settings with { KeepRightMouseDown = keepRight, SmoothNavigation = smooth }, session, NoOpAppLogger.Instance, [], [], navigation: new FakeHuntNavigation());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await bot.TickAsync(deadline.Token);
        if (middle)
        {
            Check(input.Keys.Count == 1 && input.ForwardDowns == 0 && input.ForwardUps == 0 &&
                input.CameraButtons.SequenceEqual(["middle-down", "middle-up"]), "直线追击只按放中键一次");
            return;
        }
        Check(input.Keys.Count == 1 && releasesAtCast == 0 && input.ForwardUps == 1 &&
            input.CameraButtons.SequenceEqual(keepRight && !hybrid ? new[] { "down" } : ["down", "up"]),
            "到 30 码先起手再松开 W，并按账号设置处理右键。");
        if (keepRight && !hybrid)
        {
            var world = await session.ReadWorldAsync(deadline.Token);
            Check(await session.FaceAsync(world, enemy.Position!.Value, (_, _) => Task.FromResult(true), deadline.Token)
                == HuntMove.Arrived && input.CameraButtons.SequenceEqual(["down"]), "站定后继续复用已按下的右键");
            var next = Scope with { Player = Guid.NewGuid() };
            reader.Scope = next;
            reader.World = world with { Session = next };
            await session.ReadWorldAsync(deadline.Token);
            Check(input.CameraButtons.SequenceEqual(["down", "up"]), "切换角色时释放持续持有的右键");
        }

        void ObservePosition(decimal x)
        {
            var position = Position(new(x, 0, 0));
            reader.World = reader.World with { Position = position, PlayerInCombat = hybrid && x > 0 };
            reader.Pose = new(new(Scope, new(position, new(0, 10, Now), false)), true);
        }
    }

    internal static async Task FreeHuntLockedTargetTriesStraightFirstAsync(bool blockedDuringWalk)
    {
        var target = FreeMonster("锁定后可以直达的怪", 15, 43);
        var aim = target.Position!.Value;
        var detour = new HuntRoutePoint(10, 6, 0);
        var afterBlocked = Position(new(3, 0, 0));
        var game = FreeGame(target);
        var navigation = new FakeHuntNavigation
        {
            Local = (start, goal, _) => GroundRoute(start, goal) with { Waypoints = [detour, goal] }
        };
        var bot = FreeBot(game, new Clock(), navigation);
        await bot.TickAsync(default);
        var directChecksBeforeLock = navigation.DirectCalls.Count;
        ConfirmTarget(game, target);
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            if (blockedDuringWalk && request.Route.Points.SequenceEqual([aim]))
            {
                game.World = game.World with { Position = afterBlocked };
                return HuntMove.Blocked;
            }

            Check(await keepMoving(game.World, token), "锁定的目标还在射程外时继续接近。");
            game.World = game.World with { Position = Position(new(13, 0, 0)) };
            Check(!await keepMoving(game.World, token), "达到出手距离时结束接近。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);

        Check(game.Moves.First().Route.Points.SequenceEqual([aim]) && navigation.DirectCalls.Count == directChecksBeforeLock + 1 &&
            navigation.DirectCalls[^1].Destinations.SequenceEqual([aim]),
            "锁定后重新确认地面直达，先朝原目标走单点路线。");
        if (blockedDuringWalk)
            Check(game.Moves.Count == 2 && game.Moves[1].Route.Points.SequenceEqual([detour, aim]) &&
                navigation.LocalCalls.Single().Position == afterBlocked,
                "获准直走但实际受阻时，从受阻后的最新位置规划 A* 绕路。");
        else
            Check(game.Moves.Count == 1 && navigation.LocalCalls.Count == 0, "直走已满足射程时无需计算 A*。");
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.World.Target.Id == target.Id,
            "接近期间沿用已核实的原目标。");
    }

    internal static async Task LockedTargetUsesStraightApproachWhenRouteIsBlockedAsync(bool blockedDuringWalk)
    {
        var original = FreeMonster("正在打的怪", 15, 28);
        var other = FreeMonster("旁边更近的怪", 15, 6);
        var targetPoint = new HuntRoutePoint(34.9m, 0, 3);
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
        navigation.Direct = (_, _) => false;
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            if (request.Route.Points.Contains(detour)) return HuntMove.Blocked;

            Check(await keepMoving(game.World, token), "原怪活着且超出三维施法距离时，继续接近。");
            game.World = game.World with { Position = Position(new(6, 0, 0)) };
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

    internal static async Task BlockedApproachRecoversFromStallAsync()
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

        clock.Advance(12_000);
        await bot.TickAsync(default);
        clock.Advance(12_000);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy, HuntInput.SelectEnemy]) &&
            game.FacedPoints.LastOrDefault() == other.Position,
            "非威胁的活怪持续无法接近时，尝试恢复后应让出锁定并选下一只怪。");
    }

    internal static async Task LockedTargetReplansWhenMovingOverTwentyMetersAsync()
    {
        var enemy = FreeMonster("移动中的锁定怪", 15, 39);
        var original = enemy.Position!.Value;
        var projectedEnd = new HuntRoutePoint(20, 0, 0);
        var game = FreeGame(enemy);
        var clock = new Clock();
        var navigation = new FakeHuntNavigation { Local = (start, _, _) => GroundRoute(start, projectedEnd) };
        var bot = FreeBot(game, clock, navigation);
        await bot.TickAsync(default);
        ConfirmTarget(game, enemy);
        navigation.Direct = (_, _) => false;

        var drifts = new[] { 3m, 19.9m, 20m };
        var replacements = new List<CoordinateRoute?>();
        var continuedApproach = true;
        var current = Position(new(3, 0, 0));
        var latest = original with { X = original.X + 20.1m };
        var endpointAim = latest with { X = latest.X + .5m };
        game.FollowMovement = async (request, keepMoving, token) =>
        {
            var refresh = request.RefreshRoute ?? throw new InvalidOperationException("锁怪后 A* 应支持更新路线。");
            game.World = game.World with { Position = current };
            foreach (var drift in drifts)
            {
                await ObserveAsync(original with { X = original.X + drift });
                replacements.Add(refresh(current, false, token));
            }

            await ObserveAsync(latest);
            replacements.Add(refresh(current, false, token));

            var atEnd = Position(projectedEnd);
            game.World = game.World with { Position = atEnd };
            await ObserveAsync(endpointAim);
            replacements.Add(refresh(atEnd, true, token));
            return HuntMove.Interrupted;

            async Task ObserveAsync(HuntRoutePoint target)
            {
                game.World = game.World with { Target = game.World.Target with { Position = target } };
                clock.Advance(750);
                continuedApproach &= await keepMoving(game.World, token);
            }
        };
        await bot.TickAsync(default);
        Check(continuedApproach && game.Moves.Count == 1 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            "更新路线沿用本次移动和已锁定的目标。");
        Check(replacements.Count == 5, "已观察途中四个移动距离及路线末端的重算结果。");
        for (var index = 0; index < drifts.Length; index++)
            Check(replacements[index] is null, $"途中目标移动 {drifts[index]} 米时应继续使用原路线。");
        Check(replacements[3]?.Start == current.Point && navigation.LocalCalls.Count == 3 &&
            navigation.LocalCalls[1].Destinations.SequenceEqual([latest]),
            "途中目标移动 20.1 米时，从角色当前位置规划到原怪的最新位置。");
        Check(replacements[4] is not null && navigation.LocalCalls[2].Destinations.SequenceEqual([endpointAim]),
            "到达旧路线末端时仍按原有的 0.5 米条件重算。");
    }

    internal static async Task LockedTargetUsesLatestPositionWhenReplanFailsAsync()
    {
        var original = FreeMonster("移动中的锁定怪", 15, 28);
        var firstAim = new HuntRoutePoint(40, 0, 0);
        var latestAim = new HuntRoutePoint(61, 3, 0);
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
        navigation.Direct = (_, _) => false;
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
            game.World = game.World with { Position = Position(new(32, 0, 0)) };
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
