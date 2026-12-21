using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task StartupDiagnosticsLocateStatusWaitAsync()
    {
        var release = new TaskCompletionSource<StatusSkillFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var game = new Fake
        {
            Status = new() { Read = token => release.Task.WaitAsync(token) },
            Monsters = new(Scope, [FreeMonster("近怪", 15, 8)])
        };
        var settings = Settings with { Mode = HuntMode.Stationary, Skills = Settings.Skills with { Status = [Hawk] } };
        var logger = new InMemoryAppLogger();
        var clock = new Clock();
        var hunt = new HuntController(settings, game, logger, [], [], clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var tick = hunt.TickAsync(stop.Token);
        Check(!tick.IsCompleted && game.Inputs.Count == 0, "状态技能快照未发布时选怪还未开始。");
        var latest = logger.Entries.LastOrDefault();
        Check(latest?.EventName == "hunt.startup.stage" && Equals(latest.Fields["stage"], "status_skills") &&
              Equals(latest.Fields["processId"], Scope.ProcessId),
            "等待返回之前就记录当前启动步骤及正式游戏进程。");

        clock.Advance(2300);
        release.SetResult(StatusFrame() with { Auras = [Hawk.SpellId] });
        await tick;
        var ready = logger.Entries.Single(entry => entry.EventName == "hunt.startup.ready");
        Check(Equals(ready.Fields["elapsedMs"], 2300L) && Equals(ready.Fields["nearbyCount"], 1) &&
              Equals(ready.Fields.GetValueOrDefault("nextAction"), "target_candidate") &&
              game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "发布后照常选怪，并记录开始选怪前的总耗时和附近单位数。");
        var logged = logger.Entries.Count(entry => entry.EventName.StartsWith("hunt.startup.", StringComparison.Ordinal));
        await hunt.TickAsync(stop.Token);
        Check(logger.Entries.Count(entry => entry.EventName.StartsWith("hunt.startup.", StringComparison.Ordinal)) == logged,
            "进入正常选怪后不再输出启动诊断。");
    }

    internal static async Task StartupDiagnosticsRecordStopAndIdleAsync()
    {
        var game = new Fake();
        var settings = Settings with { Mode = HuntMode.Stationary, ReturnHomeWhenIdle = false };
        var logger = new InMemoryAppLogger();
        var hunt = new HuntController(settings, game, logger, [], [], new Clock());
        await hunt.TickAsync(default);
        var ready = logger.Entries.Single(entry => entry.EventName == "hunt.startup.ready");
        Check(Equals(ready.Fields.GetValueOrDefault("nextAction"), "wait_for_target") && game.Inputs.Count == 0,
            "按配置正常原地等怪时要能从启动日志识别。");

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var unfinishedWorld = new TaskCompletionSource<HuntWorld>();
        game.WorldRead = token => unfinishedWorld.Task.WaitAsync(token);
        var stopped = new HuntController(settings, game, logger, [], [], new Clock());
        var run = stopped.RunAsync(() => true, stop.Token);
        stop.Cancel();
        await Cancelled(() => run);
        var stoppedEntry = logger.Entries.Single(entry => entry.EventName == "hunt.startup.stopped");
        Check(Equals(stoppedEntry.Fields["stage"], "world"), "主动关闭时保留未完成的启动步骤。");
    }

    internal static async Task StartupDiagnosticsThrottleRouteWaitAsync()
    {
        var game = new Fake();
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var route = new HuntRouteSettings { MapId = Scope.Map + 1, Points = [Start] };
        var hunt = new HuntController(Settings with { Mode = HuntMode.Path, HuntAreas = [new(new(Scope.Map + 1, Start), 30)] }, game, logger, [], [], clock);
        await hunt.TickAsync(default);
        clock.Advance(80);
        await hunt.TickAsync(default);
        var pending = logger.Entries.Single(entry => entry.EventName == "hunt.startup.pending");
        Check(Equals(pending.Fields["stage"], "area_map_mismatch") && Equals(pending.Fields["mapId"], Scope.Map) &&
              Equals(pending.Fields["routeMapId"], route.MapId) && game.Inputs.Count == 0,
            "打怪点地图不对时记录当前和配置的地图，每轮重复检查不刷日志。");
        clock.Advance(10000);
        await hunt.TickAsync(default);
        Check(logger.Entries.Count(entry => entry.EventName == "hunt.startup.pending") == 2,
            "持续的等待在间隔后留下进度记录。");
        Check(!logger.Entries.Any(e => e.EventName == "hunt.step.completed"), "普通轮次不能逐轮刷日志。");
        clock.Advance(20000);
        await hunt.TickAsync(default);
        await hunt.TickAsync(default);
        var heartbeat = logger.Entries.Single(e => e.EventName == "hunt.step.completed");
        Check(heartbeat.Fields["stepId"] is 4L && heartbeat.Fields["stage"] is "area_map_mismatch" &&
            Equals(heartbeat.Fields["mapId"], Scope.Map), "持续等待时每三十秒记录一次轮次和阶段。");
        game.WorldRead = _ => { clock.Advance(3100); return Task.FromResult(game.World); };
        await hunt.TickAsync(default);
        Check(logger.Entries.Last(e => e.EventName == "hunt.step.completed").Fields["elapsedMs"] is 3100d,
            "慢轮次不等下一次定时记录。");
    }
}
