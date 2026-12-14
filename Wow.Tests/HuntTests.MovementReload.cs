using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task MovementWithoutReloadAsync(bool ghost, bool responsive = false, bool partial = false)
    {
        var clock = new Clock();
        var input = new RecordingInput { OnMouseMove = (_, _) => { } };
        var logger = new InMemoryAppLogger();
        var requests = 0;
        var stall = new HuntStallTracker(() => requests++, clock);
        var world = FrameWorld() with
        {
            Life = ghost ? HuntLife.Ghost : HuntLife.Alive, OnTaxi = false,
            Corpse = ghost ? Position(Point3) : null
        };
        var reads = 0;
        var reader = new FakeReader
        {
            World = world,
            PoseRead = () =>
            {
                if (responsive) clock.Advance(15);
                if (++reads > 1 && !responsive)
                {
                    if (partial) return new(new(Scope, new(Position(Start), null, ghost)), false);
                    throw new IOException("模拟路径姿态读取中断");
                }
                return new(new(Scope, new(Position(ghost ? Point3 : Start),
                    new(0, 10, clock.GetUtcNow()), ghost)), true);
            },
            UiReloadRead = () => new(Scope, input.SubmittedText.Count == 0 ? (1UL, 2UL) : (3UL, 4UL),
                true, false, input.Keys.Count(key => key == "Enter") % 2 == 0 ? 0UL : 1UL)
        };
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        var game = new DmaHuntSession(provider, input, input, logger: logger, stall: stall);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var walk = new CoordinateRoute(Scope.Map, Start, [new(0, 50, 0)], 50).ToWalkRequest() with
        {
            PreciseProgressTimeout = TimeSpan.FromSeconds(1)
        };
        await game.ReadWorldAsync(limit.Token);
        clock.Advance(29000);
        if (responsive)
        {
            limit.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                while (!limit.IsCancellationRequested && input.SubmittedText.Count == 0)
                {
                    clock.Advance(1000);
                    try { await Walk(); } catch (RouteWalkBlockedException) { }
                }
            }
            catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
            Check(stall.Progress.Poll(false) == HuntRecoveryAction.None && requests == 0 && input.SubmittedText.Count == 0 &&
                logger.Entries.Any(e => e.EventName == "route.camera.reset") &&
                !logger.Entries.Any(e => e.EventName == "game.ui_reload.requested"), "正常发布的原地转向只复位，不重载或重启");
            return;
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            clock.Advance(1000);
            Check(await Walk() == HuntMove.Interrupted, "旧镜头不能确认转向成功。");
        }
        Check(stall.Progress.Poll(false) == HuntRecoveryAction.Local && input.SubmittedText.Count == 0 &&
            !input.Keys.Contains("Enter") && requests == 0 && logger.Entries.Any(e => e.EventName == "route.camera.read_timeout") &&
            !logger.Entries.Any(e => e.EventName is "game.ui_reload.requested" or "route.camera.reset"),
            "旧镜头只能让出本轮，不能发聊天或当作鼠标无响应。");
        clock.Advance(89000);
        Check(stall.Progress.Poll(false) == HuntRecoveryAction.RestartWorker,
            "持续两分钟没有新姿态，须由全局监控接管。");

        Task<HuntMove> Walk() => game.MoveAsync(world, walk, (_, _) => Task.FromResult(true), limit.Token);
    }
}
