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
    internal static async Task SharedSurveyAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var attacker = FreeMonster("野狼", 15, 8) with { Target = Scope.Player };
        var other = FreeMonster("冬狼", 12, 10);
        var scans = 0;
        var checks = 0;
        var retarget = false;
        var camera = new CameraProjection(System.Numerics.Vector3.Zero, System.Numerics.Vector3.UnitX,
            System.Numerics.Vector3.UnitY, System.Numerics.Vector3.UnitZ, 1.22f);
        var reader = new FakeReader
        {
            Pose = new(new(Scope, new(Position(Start), new RouteCamera(0, 0, Now) { Projection = camera }, false)), true),
            RecoveryUi = new(Scope, new(new(640, 360), new(0, 0, 1280, 720))),
            MonsterRead = () => { scans++; return new(new(Scope, [attacker, other]), true); },
            CandidateRead = id =>
            {
                Check(id == attacker.Id, "只复核选中的 GUID");
                checks++;
                return new(new(Scope, [retarget && checks % 2 == 0 ? attacker with { Target = other.Id } : attacker]), true);
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, new RecordingInput(), new RecordingInput());
        for (var round = 1; round <= 20; round++)
        {
            await provider.RunHuntStepAsync(async token =>
            {
                var survey = await game.ReadMonstersAsync(token);
                for (var i = 0; i < 5; i++)
                    Check((await game.ReadMonstersAsync(token)).Publication == survey.Publication,
                        "同轮规划读取共享正式发布");
                var world = await provider.ReadWorldAsync(token);
                Check(await provider.TryHuntInputAsync(world, (_, _) => Task.FromResult(true), token,
                    action: HuntInput.SelectEnemy, selection: attacker.Id, selectionReach: 45, requireAttacker: true,
                    aim: (_, _, _) => Task.FromResult(true)),
                    "定向复核后可选怪");
                var frame = await provider.ReadHuntWorldPublicationAsync(token);
                Check(provider.SurveyFor(frame).Survey?.Units.Count == 2 && scans == round && checks == round * 2,
                    "定向发布不能覆盖附近怪物或触发整表重扫");
            }, stop.Token);
        }
        retarget = true;
        var clicked = false;
        Check(!await provider.TryHuntInputAsync(await provider.ReadWorldAsync(stop.Token),
            (_, _) => Task.FromResult(true), stop.Token, action: HuntInput.SelectEnemy,
            selection: attacker.Id, requireAttacker: true, aim: (_, _, _) => Task.FromResult(clicked = true))
            && !clicked && checks == 42 && scans == 20, "瞄准后怪物转移攻击目标必须取消点击");

        var session = new MonsterSession(new(1, 2), 3, 4, Scope.Player, Scope.Map);
        var slots = new WowMonsterProbe.Capture.SlotIndex(session, 4096, new Dictionary<Guid, int> { [attacker.Id] = 64 });
        Check(slots.Locate(session, 4096, 96, 32, attacker.Id) == 4160, "定位单个候选槽位");
        foreach (var locate in new Func<ulong>[] {
            () => slots.Locate(session with { Manager = 5 }, 4096, 96, 32, attacker.Id),
            () => slots.Locate(session, 8192, 96, 32, attacker.Id),
            () => slots.Locate(session, 4096, 64, 32, attacker.Id),
            () => slots.Locate(session, 4096, 96, 32, other.Id) })
        {
            try { locate(); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException("失效的候选槽位必须拒绝");
        }
    }

    internal static async Task EmptyTravelSurveyAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var world = FrameWorld() with { OnTaxi = false };
        var input = new RecordingInput { OnMouseMove = (_, _) => { } };
        var reads = 0;
        var verified = true;
        var reader = new FakeReader
        {
            World = world,
            MonsterRead = () =>
            {
                Interlocked.Increment(ref reads);
                return new(new(Scope, []), false)
                {
                    Issue = "怪物实体尚未激活。", TraversalVerified = verified, RevivalCoverageVerified = verified
                };
            },
            PoseRead = () => new(new(Scope, new(Position(input.ForwardDowns == 0 ? Start : new(30, 0, 0)),
                new(0, 10, DateTimeOffset.UtcNow), false)), true)
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance)
            { HuntReadTimeout = TimeSpan.FromMilliseconds(450) };
        var game = new DmaHuntSession(provider, input, input);
        var initial = await game.ReadMonstersAsync(stop.Token);
        var route = new CoordinateRoute(Scope.Map, Start, [new(30, 0, 0)], 30).ToWalkRequest();
        var result = await game.MoveAsync(world, route, async (frame, ct) =>
        {
            var (pending, survey) = await game.PollTravelSurveyAsync(frame, ct);
            return pending || survey is { Units.Count: 0 } && survey.Publication == initial.Publication;
        }, stop.Token);
        Check(result == HuntMove.Arrived && reads == 1 && input.ForwardDowns == 1 && input.ForwardUps == 1,
            $"空表经复核后应一次起步 result={result} reads={reads} downs={input.ForwardDowns}");
        var fresh = await provider.ReadTravelSurveyAsync(Scope, stop.Token);
        Check(fresh?.Stamp.Version > initial.Publication && reads == 2, "主动复核必须推进空表版本");
        verified = false;
        try { await provider.ReadTravelSurveyAsync(Scope, stop.Token); }
        catch (HuntSnapshotTimeoutException) { return; }
        throw new InvalidOperationException("无法复核的空表不能充当新路况。");
    }

    internal static void BoundedMonsterReads()
    {
        var locks = 0;
        var device = new ScanDevice(action => { locks++; action(); });
        var read = device.Bounded((address, size, flags) =>
        {
            Check(size <= 65536 && flags == 1, "每块单独持锁并保留原始读取标志。");
            return Enumerable.Repeat((byte)(address / 65536), (int)size).ToArray();
        });
        var result = read(65536, 131168, 1)!;
        Check(locks == 3 && result.Length == 131168 && result[65535] == 1 && result[65536] == 2 && result[^1] == 3,
            "怪物表应顺序读取两整块和尾部。");
        var partial = device.Bounded((address, size, _) => address == 65536 ? [0] : new byte[size]);
        try { partial(0, 131168, 0); }
        catch (WowDmaShortReadException e) when (e.Address == 65536 && e.CachedBytes == 1 && locks == 5) { return; }
        throw new InvalidOperationException("中段短读不能当作完整结果。");
    }

    internal static async Task DiscardLateSurveyAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var old = FreeMonster("旧角色附近", 15, 5);
        var other = Scope with { Player = Guid.NewGuid() };
        var reader = new FakeReader
        {
            MonsterRead = () =>
            {
                entered.TrySetResult();
                release.Wait(stop.Token);
                return new(new(Scope, [old]), true);
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var pending = provider.ReadTravelSurveyAsync(Scope, stop.Token);
        try
        {
            await entered.Task.WaitAsync(stop.Token);
            reader.Scope = other;
            reader.World = FrameWorld() with { Session = other };
            var next = await provider.ReadHuntWorldPublicationAsync(stop.Token);
            Check(next.Value.Session == other && !pending.IsCompleted, "会话更新不得等待旧角色扫描。");
        }
        finally { release.Set(); }
        Check(await pending is null, "旧角色迟到的结果不能发布给新角色。");
    }

    internal static async Task ParallelTravelSurveyAsync(bool timeoutAtDeparture = false)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wolf = FreeMonster("冬狼", 15, 14);
        var world = FrameWorld() with { OnTaxi = false };
        var input = new RecordingInput { OnMouseMove = (_, _) => { } };
        var scans = 0;
        var poses = 0;
        var traces = 0;
        var reader = new FakeReader
        {
            World = world,
            MonsterRead = () =>
            {
                var attempt = Interlocked.Increment(ref scans);
                if (attempt == 1 && !timeoutAtDeparture) return new(new(Scope, []), true);
                entered.TrySetResult();
                release.Wait(stop.Token);
                if (timeoutAtDeparture && attempt == 1) return new(new(Scope, []), true);
                return new(new(Scope, [wolf]), true);
            },
            TurnCameraRead = () => new(0, 10, DateTimeOffset.UtcNow),
            PoseRead = () =>
            {
                var x = input.ForwardDowns == 0 ? 0 : Interlocked.Increment(ref poses) * .15m;
                return new(new(Scope, new(new(Scope.Map, new(x, 0, 0), DateTimeOffset.UtcNow),
                    new(0, 10, DateTimeOffset.UtcNow), false)), true);
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var baseline = (await provider.ReadHuntPosePublicationAsync(null, 500, stop.Token))!.Value;
        var game = new DmaHuntSession(provider, input, input, cameraCalibration: new() { PrecisionTurning = true });
        var progress = new HuntController.HuntRouteProgress(static obstacles => obstacles);
        var route = new CoordinateRoute(Scope.Map, Start, [new(60, 0, 0)], 60)
        {
            SmoothGround = new(() => (_, end) => { Interlocked.Increment(ref traces); return new(end, 2); },
                HuntMonsterObstacles.Empty)
        };
        var found = false;
        var walk = game.MoveAsync(world, progress.Track(route.ToWalkRequest()), async (frame, ct) =>
        {
            if (scans > 0 && input.ForwardDowns == 0) return true;
            var (pending, survey) = await game.PollTravelSurveyAsync(frame, ct);
            if (pending) return true;
            Check(survey?.Session == Scope, "必须收到正式的同角色扫描。");
            progress.Blocks(frame, HuntMonsterObstacles.Empty);
            found = survey!.Units.Any(unit => unit.Id == wolf.Id);
            return !found;
        }, stop.Token);
        try
        {
            await entered.Task.WaitAsync(stop.Token);
            var before = (poses, traces);
            var angle = await provider.ReadHuntCameraAsync(Scope, new(baseline.Stamp, Now), 450, stop.Token);
            await Task.Delay(timeoutAtDeparture ? 2250 : 820, stop.Token);
            Check(angle.HasValue && poses > before.poses + 2 && traces > before.traces &&
                input.ForwardDowns == 1 && input.ForwardUps == 0 && scans == (timeoutAtDeparture ? 1 : 2) && !walk.IsCompleted,
                $"慢扫怪期间角度和探照仍须前进 poses={poses} traces={traces} ups={input.ForwardUps} scans={scans}");
        }
        finally { release.Set(); }
        Check(await walk == HuntMove.Interrupted && found && scans >= 2 && input.ForwardDowns == 1 && input.ForwardUps == 1,
            "发现可打怪物后应结束同一段连续行走并松键。");
    }

    internal static async Task FightOnWayToCenterAsync()
    {
        foreach (var smooth in new[] { false, true })
        {
            var game = FreeGame();
            var clock = new Clock();
            var wolf = FreeMonster("冬狼", 15, 26);
            var center = new FreeHuntStart(Scope.Map, new(353, 0, 0));
            var nav = new FakeHuntNavigation();
            if (smooth)
                nav.Start = (from, to) => GroundRoute(from, to) with
                {
                    SmoothGround = new(() => (_, point) => new(point, 2), HuntMonsterObstacles.Empty)
                };
            var bot = FreeBot(game, clock, nav, Settings with
            {
                SmoothNavigation = smooth, Mode = HuntMode.Free, EnableLoot = false,
                TargetAcquireDistance = 45, FreeHunt = new() { Start = center }
            });
            var encountered = false;
            game.FollowMovement = async (request, keepMoving, ct) =>
            {
                Check(request.Route.Points[^1] == center.Point && await keepMoving(game.World, ct),
                    "没有可打目标时应前往挂机点。");
                game.World = game.World with { Position = Position(new(20, 0, 0)) };
                game.Monsters = new(Scope, [wolf]);
                clock.Advance(750);
                Check(!await keepMoving(game.World, ct), "距挂机点还有333码，发现可打的冬狼也应停步。");
                encountered = true;
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            game.FollowMovement = null;
            await bot.TickAsync(default);
            Check(encountered && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Last() == wolf.Position,
                "停步后应面对并选中冬狼。");
            ConfirmTarget(game, wolf);
            await bot.TickAsync(default);
            Check(game.Spells.Count > 0, "未到挂机点也应主动攻击可打目标。");
            game.World = game.World with { Target = game.World.Target with { Health = 0 } };
            game.Monsters = new(Scope, []);
            clock.Advance(3100);
            await bot.TickAsync(default);
            Check(game.World.Position.Point == center.Point, "清空附近目标后应继续前往配置的挂机点。");
        }
    }

    internal static async Task MovementPlayersYieldToSurveyAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var players = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = new FakeReader
        {
            MonsterRead = () =>
            {
                entered.TrySetResult();
                release.Wait(stop.Token);
                return new(new(Scope, []), true);
            },
            PlayerRead = () =>
            {
                players.TrySetResult();
                return new(new NearbyPlayers(Scope, ImmutableDictionary<Guid, float>.Empty), true);
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        await provider.ReadHuntWorldPublicationAsync(stop.Token);
        var survey = provider.ReadTravelSurveyAsync(Scope, stop.Token);
        await entered.Task.WaitAsync(stop.Token);
        var refresh = provider.RefreshMovementPlayersAsync(Scope, stop.Token);
        try
        {
            await Task.Delay(500, stop.Token);
            Check(!players.Task.IsCompleted, "后台玩家刷新应等待正在执行的怪物扫描。");
            release.Set();
            Check(await survey is not null, "怪物扫描应完成发布。");
            await players.Task.WaitAsync(stop.Token);
        }
        finally
        {
            release.Set();
            stop.Cancel();
            await Task.WhenAll(refresh, survey).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal static async Task PlayerScanYieldsToMovementAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cameras = 0;
        var reader = new FakeReader
        {
            Pose = new(new(Scope, new(Position(Start), new(30, 10, Now), false)), true),
            TurnCameraRead = () => { cameras++; return new(90, 10, Now.AddSeconds(1)); },
            PlayerRead = () =>
            {
                entered.TrySetResult();
                release.Wait(stop.Token);
                return new(new NearbyPlayers(Scope, ImmutableDictionary<Guid, float>.Empty), true);
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var pose = (await provider.ReadHuntPosePublicationAsync(null, 500, stop.Token))!.Value;
        var scan = provider.ReadHuntWorldPublicationAsync(stop.Token, true);
        try
        {
            await entered.Task.WaitAsync(stop.Token);
            var turn = await provider.ReadHuntCameraAsync(Scope, new(pose.Stamp, Now), 900, stop.Token);
            Check(turn?.Camera.Yaw == 90 && cameras == 1 && !scan.IsCompleted,
                "玩家遍历没有完成时，应能取得正式新角度。");
            var next = await provider.ReadHuntPosePublicationAsync(null, 500, stop.Token);
            Check(next?.Session == Scope && !scan.IsCompleted, "行走姿态不能等待整份玩家列表。");
        }
        finally { release.Set(); await scan; }
    }

    internal static async Task KeepRightOnRetargetAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var world = FrameWorld() with { OnTaxi = false, PlayerInCombat = true };
        var reader = new FakeReader
        {
            World = world,
            PoseRead = () => new(new(Scope, new(Position(Start), new(0, 10, DateTimeOffset.UtcNow), false)), true)
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input, keepRightMouseDown: true);
        var frame = await game.ReadWorldAsync(stop.Token);
        var target = new HuntRoutePoint(20, 0, 0);
        Task<bool> Continue(HuntWorld _, CancellationToken ct) => Task.FromResult(true);
        Check(await game.FaceAsync(frame, target, Continue, stop.Token) == HuntMove.Arrived, "开始持有右键");
        Check(await game.FaceAsync(frame, target, (_, _) => Task.FromResult(false), stop.Token) == HuntMove.Interrupted,
            "换目标时结束旧转向");
        Check(await game.FaceAsync(frame, target, Continue, stop.Token) == HuntMove.Arrived &&
            input.CameraButtons.SequenceEqual(["down"]), "换目标时应持续按住右键，实际 " + string.Join(",", input.CameraButtons));
    }

    internal static async Task InterruptDragAsync()
    {
        await InterruptBeforeFirstDragAsync();
        foreach (var death in new[]{ false, true })
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var sampled = new ManualResetEventSlim();
            var world = FrameWorld() with { OnTaxi = false };
            var moves = 0;
            var reader = new FakeReader
            {
                WorldRead = () =>
                {
                    if (Volatile.Read(ref moves) == 0) return new(world, true);
                    sampled.Set();
                    return new(death ? world with { Life = HuntLife.Dead } : world with { OnTaxi = true }, true);
                },
                PoseRead = () => new(new(Scope,new(Position(Start),new(0,10,DateTimeOffset.UtcNow),false)), true),
                TurnCameraRead = () => new(90, 10, DateTimeOffset.UtcNow)
            };
            var input = new RecordingInput { OnMouseMove = (_, _) =>
            {
                if (Interlocked.Increment(ref moves) != 1) return;
                sampled.Wait(stop.Token);
                Thread.Sleep(30);
            }};
            using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
            var game = new DmaHuntSession(provider, input, input, cameraCalibration: new() { PrecisionTurning = true },
                keepRightMouseDown: true);
            var result = await game.FaceAsync(world, new(0,50,0), (frame, _) => Task.FromResult(frame.OnTaxi != true), stop.Token);
            Check(result == (death ? HuntMove.Died : HuntMove.Interrupted) && moves == 1 &&
                input.CameraButtons.LastOrDefault() == "up", $"危险发布后禁止下一步拖动并松手，death={death} moves={moves} result={result}");
        }
    }

    private static async Task InterruptBeforeFirstDragAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var queued = new ManualResetEventSlim();
        var world = FrameWorld() with { OnTaxi = false };
        var phase = 0;
        var unavailable = 1;
        var moves = 0;
        var input = new RecordingInput
        {
            OnRightDown = () =>
            {
                Volatile.Write(ref phase, 1);
                queued.Wait(stop.Token);
                Volatile.Write(ref phase, 2);
            },
            OnMouseMove = (_, _) => Interlocked.Increment(ref moves)
        };
        var reader = new FakeReader
        {
            WorldRead = () =>
            {
                var sampled = Volatile.Read(ref phase);
                if (sampled == 1) queued.Set();
                if (sampled == 2 && Interlocked.Exchange(ref unavailable, 0) == 1)
                    throw new IOException("按下后首份世界短读，不能用按下前的安全状态放行。");
                return new(world with { OnTaxi = sampled == 2 }, true);
            },
            PoseRead = () => new(new(Scope, new(Position(Start), new(0, 10, DateTimeOffset.UtcNow), false)), true),
            TurnCameraRead = () => new(90, 10, DateTimeOffset.UtcNow)
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input, keepRightMouseDown: true);
        var result = await game.FaceAsync(world, new(0, 50, 0), (frame, _) => Task.FromResult(frame.OnTaxi != true), stop.Token);
        Check(result == HuntMove.Interrupted && moves == 0 && input.CameraButtons.SequenceEqual(["down", "up"]),
            $"按下前的安全状态不能放行第一步拖动，moves={moves} result={result}");
    }

    internal static async Task MovementPlayersAndSessionAsync()
    {
        foreach (var (change, escape) in new[] { (true, true), (false, false), (true, false) })
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var release = new ManualResetEventSlim();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var world = FrameWorld() with { OnTaxi = false };
            var other = Scope with { Player = Guid.NewGuid() };
            var changed = 0;
            var scans = 0;
            var roster = new NearbyPlayers(Scope, ImmutableDictionary<Guid, float>.Empty);
            var reader = new FakeReader
            {
                World = world,
                SessionRead = () => Volatile.Read(ref changed) == 0 ? Scope : other,
                WorldRead = () => new(Volatile.Read(ref changed) == 0 ? world : world with { Session = other }, true),
                PlayerRead = () =>
                {
                    if (Interlocked.Increment(ref scans) == 1) return new(roster,true);
                    started.TrySetResult();
                    release.Wait(stop.Token);
                    return new(roster,true);
                },
                PoseRead = () => new(new(Scope,new(Position(Start),new(0,20,DateTimeOffset.UtcNow),false)), true),
                TurnCameraRead = () => new(0, 20, DateTimeOffset.UtcNow)
            };
            var input = new RecordingInput { OnMouseMove = (_, _) => { } };
            using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance)
                { HuntReadTimeout = TimeSpan.FromMilliseconds(350) };
            var session = new DmaHuntSession(provider, input, input, includePlayers: true);
            await session.ReadWorldAsync(stop.Token);
            var route = new CoordinateRoute(Scope.Map,Start,[new(50,0,0)],50).ToWalkRequest();
            var exit = 0;
            var walk = session.MoveAsync(world, route with { EscapeTurn = escape },
                (_,_) => Task.FromResult(Volatile.Read(ref exit) == 0),stop.Token);
            try
            {
                if (escape)
                {
                    await Task.WhenAny(started.Task, Task.Delay(950, stop.Token));
                    Volatile.Write(ref changed, 1);
                    Check(await walk.WaitAsync(TimeSpan.FromMilliseconds(900), stop.Token) == HuntMove.Interrupted &&
                        input.ForwardUps == 1 && scans == 1, "撤离不启动额外玩家扫描，换角仍立即松键");
                    continue;
                }
                if (await Task.WhenAny(started.Task, walk).WaitAsync(stop.Token) == walk)
                    throw new InvalidOperationException($"扫描开始前已退出 result={await walk} scans={scans} forward={input.ForwardUps}");
                if (change) Volatile.Write(ref changed,1);
                else
                {
                    await Task.Delay(550,stop.Token);
                    Volatile.Write(ref exit,1);
                }
                var result = await walk.WaitAsync(TimeSpan.FromMilliseconds(800),stop.Token);
                Check(result == HuntMove.Interrupted && input.ForwardUps == 1 && scans == 2,
                    "慢扫描不得堵住换角色中断或覆盖正常移动结果，也不得重叠扫描。");
            }
            finally { release.Set(); }
        }
    }

    internal static async Task MovingCastRechecksYawAsync()
    {
        foreach (var scenario in new[] { "turned", "stale", "switched", "ineligible", "casting", "taxi", "aligned" })
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var id = Guid.NewGuid();
            var world = FrameWorld() with { OnTaxi = false, Target = new(id, 100, true, false, new(30,0,0)) };
            var input = new RecordingInput { OnMouseMove = (_,_)=>{} };
            var combat = Frame(id);
            var reader = new FakeReader
            {
                World = world, CombatInputRead = _ => new(combat,true),
                PoseRead = () => new(new(Scope,new(Position(Start),new(0,20,DateTimeOffset.UtcNow),false)), true),
                TurnCameraRead = () => new(scenario == "turned" ? 90 : 0, 20,
                    scenario == "stale" ? DateTimeOffset.UnixEpoch : DateTimeOffset.UtcNow)
            };
            using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
            var game = new DmaHuntSession(provider, input, input);
            var route = new CoordinateRoute(Scope.Map,Start,[new(50,0,0)],50).ToWalkRequest();
            var tried = false;
            await game.MoveAsync(world,route,async (current,ct) =>
            {
                if(current.ForwardYaw is null) return true;
                tried = true;
                reader.World = scenario switch
                {
                    "switched" => world with { Target = world.Target with { Id = Guid.NewGuid() } },
                    "ineligible" => world with { Target = world.Target with { Eligible = false } },
                    "casting" => world with { PlayerCastingOrChanneling = true },
                    "taxi" => world with { OnTaxi = true },
                    _ => world
                };
                await game.TryCastAsync(combat,First.SpellId,ct);
                return false;
            },stop.Token);
            Check(tried && input.Keys.Contains("D2") == (scenario == "aligned"),
                $"行进施法必须以发键时的正式新朝向和目标状态为准 scenario={scenario} tried={tried}");
        }
    }
}
