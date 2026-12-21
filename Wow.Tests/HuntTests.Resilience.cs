using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task SnapshotReadDiagnosticIdentifiesShortReadAsync()
    {
        const ulong address = 0x10030;
        var logger = new InMemoryAppLogger();
        var memory = new WowMonsterProbe.MonsterMemory((_, _, _) => new byte[7]);
        var reader = new FakeReader
        {
            WorldRead = () =>
            {
                memory.Read(address, 20, fresh: true);
                return new(FrameWorld(), true);
            },
            MonsterRead = () => new(new(Scope, []), false)
            {
                Issue = "怪物对象表部分槽位未读完整。",
                SlotReadIssue = new("verify", 2, 4096, 4096, 128, 0x21000)
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        try { await provider.ReadWorldAsync(stop.Token, forHunt: true); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(await provider.ReadRevivalSurveyAsync(Scope, default) is null, "未发布的怪物表不能用来核实动作。");

        var world = logger.Entries.Single(entry => entry.EventName == "skill.snapshot.read" &&
            Equals(entry.Fields["channel"], "hunt.world"));
        Check(Equals(world.Fields.GetValueOrDefault("readStage"), "observe") &&
              Equals(world.Fields.GetValueOrDefault("readAddress"), "0x10030") &&
              Equals(world.Fields.GetValueOrDefault("requestedBytes"), 20) &&
              Equals(world.Fields.GetValueOrDefault("freshBytes"), 7),
            "短读日志要保留阶段、地址、请求长度和实读长度。");
        var monsters = logger.Entries.Single(entry => entry.EventName == "skill.snapshot.read" &&
            Equals(entry.Fields["channel"], "hunt.monsters"));
        Check(Equals(monsters.Fields.GetValueOrDefault("slotReadPass"), "verify") &&
              Equals(monsters.Fields.GetValueOrDefault("slotByteOffset"), 4096) &&
              Equals(monsters.Fields.GetValueOrDefault("slotReadAddress"), "0x21000") &&
              Equals(monsters.Fields.GetValueOrDefault("slotReturnedBytes"), 128),
            "角色通道限流不能吞掉怪物通道的首条诊断，日志保留首次失败的槽位块。");
        reader.MonsterRead = () => new(new(Scope, []), true);
        Check(await provider.ReadRevivalSurveyAsync(Scope, default) is not null, "完整空表可以发布复活范围。");
        reader.MonsterRead = () => throw new MonsterSlotReadException("怪物对象表读取期间发生变化。",
            new("capture", 1, 0, 4096, 0, 0x20000));
        Check(await provider.ReadRevivalSurveyAsync(Scope, default) is null, "丢失整表读取后没有可用于动作的发布值。");
        var failure = logger.Entries.Last();
        Check(Equals(failure.Fields.GetValueOrDefault("slotReadAddress"), "0x20000") &&
              Equals(failure.Fields.GetValueOrDefault("slotReadPass"), "capture"),
            "整份怪物快照未能发布时，地址和扫描阶段仍写入日志。");
    }

    internal static async Task HuntReadTimesOutAndRecoversAsync()
    {
        var reader = new FakeReader();
        var input = new RecordingInput();
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger, input);
        var session = new DmaHuntSession(provider, input, input);
        var bot = new HuntController(Settings, session, logger, [], []);
        Check((await session.ReadWorldAsync(default)).Session == Scope, "先发布有效角色快照。");
        reader.SessionMissing = true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await bot.TickAsync(deadline.Token);
        Check(!deadline.IsCancellationRequested && input.Releases == 1 && input.Keys.Count == 0 &&
              logger.Entries.Any(entry => entry.EventName == "hunt.operation.deferred" && Equals(entry.Fields["channel"], "hunt.world")) &&
              logger.Entries.Any(entry => entry.EventName == "skill.snapshot.wait_timeout" && Equals(entry.Fields["channel"], "hunt.world") &&
                  Equals(entry.Fields["sessionAvailable"], false) && entry.Fields["lastReadAt"] is DateTimeOffset),
            "丢失角色会话时，在调用者超时前结束该轮，释放输入并记录等待通道。");

        var timeout = logger.Entries.Single(e => e.EventName == "skill.snapshot.wait_timeout").Fields;
        Check(timeout.GetValueOrDefault("readId") is long id &&
              logger.Entries.Any(e => e.EventName == "hunt.operation.deferred" && Equals(e.Fields.GetValueOrDefault("readId"), id)) &&
              logger.Entries.Any(e => e.EventName == "skill.snapshot.read" && Equals(e.Fields.GetValueOrDefault("readId"), id)),
            "读取异常、等待超时和本轮延后必须可按同一编号追踪。");
        reader.SessionMissing = false;
        await bot.TickAsync(default);
        Check(logger.Entries.Any(entry => entry.EventName == "hunt.snapshot.resumed"), "原 Worker 读到正式快照后恢复运行。");
        var resumed = logger.Entries.Single(e => e.EventName == "hunt.snapshot.resumed").Fields;
        Check(Equals(resumed.GetValueOrDefault("failureCount"), 1) && resumed["elapsedMs"] is double and > 0 &&
              Equals(resumed["failedStage"], "world") && resumed["processId"] is not null,
            "恢复日志必须包含故障阶段、次数、进程和完整停顿时长。");
    }

    internal static async Task PendingReadFileDiagnosticAsync()
    {
        var root = Directory.CreateTempSubdirectory("WowWaitLog-");
        try
        {
            using var log = new FileAppLogger(root.FullName);
            using var deadline = new CancellationTokenSource(9000);
            using var release = new ManualResetEventSlim();
            var reader = new FakeReader { WorldRead = () =>
            {
                release.Wait(deadline.Token);
                return new(FrameWorld(), true);
            }};
            using var provider = new WowSkillSnapshotProvider(reader, log);
            var pending = provider.ReadWorldAsync(deadline.Token);
            var path = Path.Combine(root.FullName, "latest.log");
            try
            {
                for (var i = 0; i < 65 && (!File.Exists(path) || new FileInfo(path).Length == 0); i++)
                    await Task.Delay(100, deadline.Token);
                Check(!pending.IsCompleted && File.Exists(path) && new FileInfo(path).Length > 0,
                    "设备仍阻塞时等待记录必须已写到磁盘。");
            }
            finally { release.Set(); await pending; }
            var rows = File.ReadAllLines(path).Select(FileLogCodec.Parse).ToArray();
            var waiting = rows.Single(e => e.EventName == "skill.snapshot.waiting").Fields;
            var completed = rows.Single(e => e.EventName == "skill.snapshot.read_completed").Fields;
            Check(waiting["waitStage"]?.ToString() == "capture" && waiting["readId"]?.ToString() == waiting["deviceReadId"]?.ToString()
                && waiting["readId"]?.ToString() == completed["readId"]?.ToString(),
                "落盘等待记录和返回记录须关联实际设备读取。");
        }
        finally { root.Delete(true); }
    }

    internal static async Task InterruptedStepDiagnosticAsync()
    {
        var log = new InMemoryAppLogger();
        using var stop = new CancellationTokenSource();
        var failure = new InvalidOperationException("轮次异常");
        var game = new Fake { WorldRead = _ => Task.FromException<HuntWorld>(failure) };
        var bot = new HuntController(Settings, game, log, [], []);
        try { await bot.TickAsync(default); }
        catch (InvalidOperationException e) when (ReferenceEquals(e, failure)) { }
        game.WorldRead = ct => { stop.Cancel(); return Task.FromCanceled<HuntWorld>(ct); };
        await Cancelled(() => bot.TickAsync(stop.Token));
        Check(log.Entries.Any(e => e.EventName == "hunt.step.interrupted" && e.Fields["stepId"] is 1L &&
            e.Fields["stage"] is "world" && e.Fields["errorType"] is "InvalidOperationException") &&
            log.Entries.Any(e => e.EventName == "hunt.step.cancelled" && e.Fields["stepId"] is 2L &&
            e.Fields["stage"] is "world") && !log.Entries.Any(e => e.EventName == "hunt.step.completed"),
            "异常退出和取消必须分别保留轮次与阶段，不能记作成功。");
    }

    internal static async Task BlockedStepDiagnosticAsync()
    {
        var log = new InMemoryAppLogger();
        var release = new TaskCompletionSource<HuntWorld>(TaskCreationOptions.RunContinuationsAsynchronously);
        var game = new Fake { WorldRead = ct => release.Task.WaitAsync(ct) };
        var bot = new HuntController(Settings, game, log, [], []);
        using var deadline = new CancellationTokenSource(8000);
        var tick = bot.TickAsync(deadline.Token);
        try
        {
            for (var i = 0; i < 60 && !log.Entries.Any(e => e.EventName == "hunt.step.waiting"); i++)
                await Task.Delay(100, deadline.Token);
            Check(!tick.IsCompleted && log.Entries.Any(e => e.EventName == "hunt.step.waiting" &&
                e.Fields["stepId"] is 1L && e.Fields["stage"] is "world"), "轮次仍阻塞时必须能查到当前阶段。");
        }
        finally { release.TrySetResult(game.World); await tick; }
        Check(log.Entries.Count(e => e.EventName == "hunt.step.waiting") == 1 &&
            log.Entries.Any(e => e.EventName == "hunt.step.completed" && e.Fields["stepId"] is 1L),
            "慢轮次返回时以相同轮次编号收尾。");
    }

    internal static async Task FailedInputReleaseDefersHuntAsync()
    {
        var game = FreeGame(FreeMonster("近怪", 15, 8));
        var reads = 0;
        game.WorldRead = _ => ++reads == 1
            ? Task.FromException<HuntWorld>(new TimeoutException("模拟暂时读取超时"))
            : Task.FromResult(game.World);
        game.ReleaseInput = _ => game.Releases < 2
            ? Task.FromException(new InvalidOperationException("模拟设备未确认松键"))
            : Task.CompletedTask;
        var clock = new Clock();
        var log = new InMemoryAppLogger();
        var bot = new HuntController(Settings, game, log, [], [], clock, new FakeHuntNavigation());
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 0 && game.Releases == 1, "松键未确认时不发下一条输入。");
        clock.Advance(1000);
        await bot.TickAsync(default);
        Check(game.Releases == 2 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "确认松键后恢复原挂机模式。");
        Check(log.Entries.Single(e => e.EventName == "hunt.input.release_recovered").Fields["failureCount"] is 1,
            "松键重新确认时记录失败次数。");
    }

    internal static async Task CombatSnapshotTimeoutKeepsWorkerAsync()
    {
        var target = FreeMonster("进攻中的怪", 15, 8);
        var reader = new FakeReader
        {
            World = FrameWorld() with { Target = new(target.Id, 90, true, false, target.Position, Defending: true) },
            Pose = new(new(Scope, new(Position(Start), new(0, 10, Now), false)), true),
            CombatRead = () => throw new IOException("模拟战斗通道断读")
        };
        var logger = new InMemoryAppLogger();
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, logger, input);
        var bot = new HuntController(Settings, new DmaHuntSession(provider, input, input), logger, [], [], navigation: new FakeHuntNavigation());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await bot.TickAsync(stop.Token);
        Check(input.Releases == 1 && input.Keys.Count == 0 && logger.Entries.Any(entry =>
            entry.EventName == "hunt.operation.deferred" && Equals(entry.Fields["channel"], "combat") &&
            Equals(entry.Fields["targetId"], target.Id)), "日志定位到战斗快照与当前锁定目标，期间先松键。");

        reader.CombatRead = () => new(FrameWithOpening(target.Id), true);
        await bot.TickAsync(stop.Token);
        Check(input.Keys.SequenceEqual(["D1"]) && bot.State == HuntState.Fight, "同一 Worker 用新战斗快照恢复原锁定。");
    }

    internal static async Task MovementReleasesOnLostSnapshotAsync()
    {
        var reader = new FakeReader { Pose = new(new(Scope, new(Position(Start), new(0, 10, Now), false)), true) };
        var input = new RecordingInput { OnForwardDown = () => reader.SessionMissing = true };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var session = new DmaHuntSession(provider, input, input, keepRightMouseDown: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var expected = await session.ReadWorldAsync(deadline.Token);
        var route = GroundRoute(expected.Position, new(20, 0, 0)).ToWalkRequest();
        try
        {
            await session.MoveAsync(expected, route, (_, _) => Task.FromResult(true), deadline.Token);
            Check(false, "移动中的角色会话丢失应报告快照超时。");
        }
        catch (TimeoutException)
        {
            Check(!deadline.IsCancellationRequested && input.ForwardUps == 1 && input.CameraButtons.SequenceEqual(["down", "up"]),
                "行走中的快照失效由真实移动入口释放 W 和右键。");
        }
    }

    internal static async Task HuntRebuildsHomeOnMapChangeAsync()
    {
        var game = new Fake();
        var bot = NewBot(game, new Clock(), Settings with { Mode = HuntMode.Stationary });
        await bot.TickAsync(default);
        var nextMap = Scope with { Map = 2 };
        var entry = new HuntRoutePoint(100, 100, 0);
        var monster = new NearbyMonster(Guid.NewGuid(), 111, "新图近怪", entry with { X = 105 }, Level: 15);
        game.World = game.World with { Session = nextMap, PlayerLevel = 15, Position = new(2, entry, Now) };
        game.Monsters = new(nextMap, [monster]);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "同一角色换图后，以新图当前位置为中心继续选怪。");
    }
}
