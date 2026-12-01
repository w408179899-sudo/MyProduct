using Wow.Application.Hunting;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task CorpseRouteRespectsMapAndHeightAsync()
    {
        var corpse = Position(Point3);
        var ghost = GhostAtCorpse() with { Position = Position(Point3 with { Z = Point3.Z + 10 }) };
        var game = new Fake { World = ghost with { Corpse = corpse with { MapId = Scope.Map + 1 } } };
        var nav = new FakeHuntNavigation();
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], new Clock(), nav);

        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReachCorpse && nav.StartCalls == 0 && game.Moves.Count == 0 && game.Inputs.Count == 0,
            "尸体在另一张地图时既不规划也不尝试复活");

        game.World = ghost;
        await bot.TickAsync(default);
        Check(nav.StartCalls == 1 && game.Moves is [{ PreciseNavigation: true }] && game.Inputs.Count == 0,
            "XY 重合时仍需走到尸体所在高度");
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.ReclaimCorpse]), "实际到达尸体所在高度后才尝试复活");
    }

    internal static async Task CorpseRouteReplansAfterTargetChangesAsync()
    {
        var clock = new Clock();
        var game = new Fake { World = GhostAtCorpse() with { Position = Position(Start) } };
        var nextCorpse = Position(Point2);
        var nav = new FakeHuntNavigation();
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], clock, nav);
        var shiftedStart = Start with { Z = Start.Z + 10 };
        nav.Start = (start, corpse) =>
        {
            game.World = game.World with { Position = Position(shiftedStart) };
            return GroundRoute(start, corpse);
        };
        await bot.TickAsync(default);
        Check(nav.StartCalls == 1 && game.Moves.Count == 0 && game.Inputs.Count == 0,
            "规划期间角色高度变化时丢弃旧起点的路线");

        nav.Start = (start, corpse) => GroundRoute(start, corpse);
        game.OnMove = () => game.World = game.World with { Corpse = nextCorpse };

        clock.Advance(4100);
        await bot.TickAsync(default);
        Check(game.Moves.Single().Route.Points.SequenceEqual([Point3]) && game.World.Position.Point == shiftedStart && game.Inputs.Count == 0,
            "行进时尸体位置变化会中断旧路线");

        game.OnMove = null;
        clock.Advance(4100);
        await bot.TickAsync(default);
        Check(nav.StartCalls == 3 && game.Moves.Count == 2 && game.Moves[1].Route.Points.SequenceEqual([Point2]) &&
            game.World.Position.Point == Point2 && game.Inputs.Count == 0, "下一次规划以当前尸体为终点");
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.ReclaimCorpse]), "到达新终点后进入确认阶段");
    }

    internal static async Task RecoveryUiSnapshotFaultsAsync()
    {
        var ready = RecoveryUiWithAccept();
        var expected = GhostAtCorpse();
        var reader = new FakeReader { World = expected, RecoveryUi = ready };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var attempts = 0;
        reader.RecoveryUiRead = () => ++attempts == 1 ? throw new IOException("Simulated first UI short read.") : ready;

        Check(ReferenceEquals(await provider.ReadRecoveryUiAsync(limit.Token), ready) && attempts == 2,
            "首次短读后继续等待，首个有效弹窗即时发布");
        reader.RecoveryUiRead = () => throw new IOException("Simulated persistent UI short read.");
        Check(ReferenceEquals(await provider.ReadRecoveryUiAsync(limit.Token), ready), "同会话短读保留已发布弹窗");
        var clicked = false;
        Check(!await provider.TryRecoveryClickAsync(expected, HuntInput.ReclaimCorpse, ready.ReclaimCorpse!,
            (_, _) => Task.FromResult(clicked = true), limit.Token) && !clicked, "点击前短读时不能沿用旧弹窗发键");

        reader.RecoveryUiRead = null;
        reader.RecoveryUi = ready with { ReclaimCorpse = null };
        Check((await provider.ReadRecoveryUiAsync(limit.Token)).ReclaimCorpse is null, "弹窗关闭立即发布空按钮");
        reader.RecoveryUi = ready;
        await provider.ReadRecoveryUiAsync(limit.Token);

        var next = Scope with { Player = Guid.NewGuid() };
        reader.Scope = next;
        reader.World = expected with { Session = next };
        reader.RecoveryUiRead = () => throw new IOException("Simulated new actor UI short read.");
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var pending = provider.ReadRecoveryUiAsync(cancelRead.Token);
        Check(!pending.IsCompleted, "切换角色后不能借用上个角色的弹窗");
        cancelRead.Cancel();
        await Cancelled(() => pending);

        reader.RecoveryUiRead = null;
        reader.RecoveryUi = ready with { Session = next };
        Check((await provider.ReadRecoveryUiAsync(limit.Token)).Session == next &&
            !await provider.TryRecoveryClickAsync(expected, HuntInput.ReclaimCorpse, ready.ReclaimCorpse!,
                (_, _) => Task.FromResult(clicked = true), limit.Token) && !clicked,
            "新角色碰巧出现相同位置的弹窗也不允许旧请求点击");
    }

    internal static async Task RecoveryClickChecksCurrentWorldAndUiAsync()
    {
        var ready = RecoveryUiWithAccept();
        var expected = GhostAtCorpse();
        var reader = new FakeReader { World = expected, RecoveryUi = ready };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await CheckWorldChange(expected with { Life = HuntLife.Alive, Corpse = null }, "角色已自动复活时不重复按接受");
        await CheckWorldChange(expected with { Corpse = Position(Point3 with { X = Point3.X + 1 }) }, "尸体换位置时拦截旧请求");
        await CheckWorldChange(expected with { Position = Position(Point3 with { Z = Point3.Z + 10 }) }, "离开尸体所在高度时不点击");
        await CheckUiChange(ready with { Cursor = ready.Cursor with { Position = new(700, 240) } }, "光标移出按钮时不点击");
        await CheckUiChange(ready with { ReclaimCorpse = ready.ReclaimCorpse! with { Slot = 3 } }, "弹窗换槽时不点击原按钮");

        async Task CheckWorldChange(HuntWorld changed, string message)
        {
            reader.World = expected;
            var reads = 0;
            reader.RecoveryUiRead = () =>
            {
                if (++reads == 2) reader.World = changed;
                return ready;
            };
            Check(!await game.TryInputAsync(expected, HuntInput.ReclaimCorpse, limit.Token) && input.LeftButtons.Count == 0, message);
        }

        async Task CheckUiChange(HuntRecoveryUi changed, string message)
        {
            reader.World = expected;
            var reads = 0;
            reader.RecoveryUiRead = () => ++reads < 3 ? ready : changed;
            Check(!await game.TryInputAsync(expected, HuntInput.ReclaimCorpse, limit.Token) && input.LeftButtons.Count == 0, message);
        }
    }

    internal static async Task RecoveryClickReleasesInputAsync()
    {
        var expected = GhostAtCorpse();
        var reader = new FakeReader { World = expected, RecoveryUi = RecoveryUiWithAccept() };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var input = new RecordingInput { OnLeftDown = stop.Cancel };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);

        await Cancelled(() => game.TryInputAsync(expected, HuntInput.ReclaimCorpse, stop.Token));
        Check(input.LeftButtons.SequenceEqual(["down", "up"]) && input.Releases == 0,
            "取消发生在鼠标按下后仍会完成松键");

        input.OnLeftDown = null;
        input.FailLeftUp = true;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Check(await game.TryInputAsync(expected, HuntInput.ReclaimCorpse, limit.Token) &&
            input.LeftButtons.SequenceEqual(["down", "up", "down", "up"]) && input.Releases == 1,
            "松键未获确认时主动释放全部键鼠，后续点击仍可执行");
    }

    private static HuntWorld GhostAtCorpse() => FrameWorld() with
        { Life = HuntLife.Ghost, Position = Position(Point3), Corpse = Position(Point3) };

    private static HuntRecoveryUi RecoveryUiWithAccept() =>
        new(Scope, new(new(550, 240), new(0, 0, 1280, 720)), ReclaimCorpse: new(2, new(500, 220, 100, 40)));
}
