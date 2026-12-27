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
    internal static async Task BrokenEquipmentUsesSpiritHealerInsteadOfRunningToCorpseAsync(bool broken, bool alreadyGhost = false)
    {
        var clock = new Clock();
        var graveyard = new HuntRoutePoint(0, 0, 0);
        var corpse = Position(new HuntRoutePoint(300, 0, 0));
        var healerPoint = new HuntRoutePoint(alreadyGhost ? 9 : 2, 0, 0);
        var game = new Fake
        {
            World = FrameWorld() with { Life = alreadyGhost ? HuntLife.Ghost : HuntLife.Dead,
                Position = alreadyGhost ? Position(graveyard) : corpse, Corpse = alreadyGhost ? corpse : null },
            RecoveryEquipmentBroken = broken,
            Healer = new(Scope, Guid.NewGuid(), 6491, "灵魂医者", healerPoint, IsInteractionTarget: true)
        };
        var nav = new FakeHuntNavigation();
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], clock, nav);
        game.OnInput = action =>
        {
            if (action != HuntInput.ReleaseSpirit) return;
            game.World = game.World with { Life = HuntLife.Ghost, Position = Position(graveyard), Corpse = corpse };
            game.RecoveryEquipmentBroken = null;
        };

        await bot.TickAsync(default);
        clock.Advance(650);
        await bot.TickAsync(default);
        await bot.TickAsync(default);

        Check(game.Inputs.SequenceEqual(alreadyGhost ? [] : [HuntInput.ReleaseSpirit]),
            "死亡时先读取装备并释放灵魂，已释放时直接核对装备。");
        if (!broken)
        {
            Check(nav.StartCalls == 1 && game.Moves.Count == 1 && game.World.Position.Point == corpse.Point,
                "装备未归零时，释放灵魂后仍走原 A* 跑尸流程。");
            return;
        }
        HuntRoutePoint[] expectedMoves = alreadyGhost ? [healerPoint] : [];
        var expectedPosition = alreadyGhost ? healerPoint : graveyard;
        Check(game.Moves.Select(move => move.Route.Points[^1]).SequenceEqual(expectedMoves) &&
            game.World.Position.Point == expectedPosition && game.HealerInteractions == 1,
            "零耐久时只向墓地的灵魂医者寻路，在交互范围内才打开对话。");
        var options = 0;
        var confirms = 0;
        game.AdvanceHealer = previous =>
        {
            if (previous == SpiritHealerProgress.None)
            {
                options++;
                return SpiritHealerProgress.OptionSelected;
            }
            confirms++;
            return SpiritHealerProgress.ResurrectionRequested;
        };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        clock.Advance(3500);
        await bot.TickAsync(default);
        Check(options == 1 && confirms == 1 && game.HealerInteractions == 1 && game.Moves.Count == expectedMoves.Length,
            "先选择对话选项，后接受确认，各点一次。等待新存活快照期间保持在墓地。");
        game.World = game.World with { Life = HuntLife.Alive, Corpse = null };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Acquire && game.World.Position.Point == expectedPosition,
            "灵魂医者复活后从墓地恢复正常流程。");
    }

    internal static async Task SpiritHealerWaitsForDurabilityAndFacesUnselectedHealerAsync()
    {
        var clock = new Clock();
        var corpse = Position(new HuntRoutePoint(300, 0, 0));
        var healer = new HuntSpiritHealer(Scope, Guid.NewGuid(), 6491, "灵魂医者", new(3, 0, 0));
        var game = new Fake
        {
            World = FrameWorld() with { Life = HuntLife.Dead, Position = corpse },
            RecoveryEquipmentBroken = null,
            Healer = healer
        };
        game.OnInput = action =>
        {
            if (action == HuntInput.ReleaseSpirit)
                game.World = game.World with { Life = HuntLife.Ghost, Position = Position(new(0, 0, 0)), Corpse = corpse };
        };
        game.OnFace = () => game.Healer = healer with { IsInteractionTarget = true };
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation());

        await bot.TickAsync(default);
        clock.Advance(650);
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 0, "耐久尚未核实时，等待有效快照再释放灵魂。");
        game.RecoveryEquipmentBroken = true;
        clock.Advance(2000);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.ReleaseSpirit]) && game.FacedPoints.SequenceEqual([healer.Position]) &&
            game.HealerInteractions == 0, "未确认交互目标时先转向医者，再等待游戏发布交互目标。");
        await bot.TickAsync(default);
        Check(game.HealerInteractions == 1 && game.Moves.Count == 0, "确认医者为交互目标后才按 F。");
    }

    internal static async Task SpiritHealerWaitsForSecondAcceptanceAsync()
    {
        var game = new Fake
        {
            World = GhostAtCorpse() with { Position = Position(Start), Corpse = null },
            RecoveryEquipmentBroken = true,
            Healer = new(Scope, Guid.NewGuid(), 6491, "灵魂医者", new(3, 0, 0), IsInteractionTarget: true)
        };
        var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], new Clock());
        var next = SpiritHealerProgress.WarningAccepted;
        var clicks = new List<SpiritHealerProgress>();
        game.AdvanceHealer = previous =>
        {
            if (next == SpiritHealerProgress.ResurrectionRequested)
                Check(previous == SpiritHealerProgress.WarningAccepted, "二次确认使用已记录的第一次接受状态。");
            if (next != SpiritHealerProgress.None) clicks.Add(next);
            return next;
        };

        await bot.TickAsync(default);
        next = SpiritHealerProgress.None;
        await bot.TickAsync(default);
        Check(clicks.SequenceEqual([SpiritHealerProgress.WarningAccepted]) && bot.State == HuntState.SpiritHealer,
            "第一次接受后仍是鬼魂，等待出现二次确认。");
        next = SpiritHealerProgress.ResurrectionRequested;
        await bot.TickAsync(default);
        Check(clicks.SequenceEqual([SpiritHealerProgress.WarningAccepted, SpiritHealerProgress.ResurrectionRequested]),
            "同一窗口切到第二次接受后，才提交复活。");
        await bot.TickAsync(default);
        Check(clicks.Count == 2 && game.HealerInteractions == 0, "等待存活快照期间不会重按或重开对话。");
    }

    internal static async Task SpiritHealerVerifiesInteractionGossipAndPopupAsync()
    {
        var healer = new HuntSpiritHealer(Scope, Guid.NewGuid(), 6491, "灵魂医者", new(3, 0, 0), IsInteractionTarget: true);
        var world = GhostAtCorpse() with { Position = Position(Start), Corpse = null };
        var reader = new FakeReader { World = world, Healer = healer with { Id = Guid.NewGuid() } };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        Check(!await game.TryInteractWithSpiritHealerAsync(world, healer, limit.Token) && input.Keys.Count == 0,
            "当前可交互 NPC 与计划的灵魂医者不同时不发送 F。");
        reader.Healer = healer with { IsInteractionTarget = false };
        Check(!await game.TryInteractWithSpiritHealerAsync(world, healer, limit.Token) && input.Keys.Count == 0,
            "同一医者没有成为当前交互目标时不发送 F。");
        reader.Healer = healer;
        Check(await game.TryInteractWithSpiritHealerAsync(world, healer, limit.Token) && input.Keys.SequenceEqual(["F"]),
            "核实灵魂医者、交互距离及当前交互目标后用 F 打开对话。");
        var ready = RecoveryUiWithAccept();
        reader.RecoveryUi = ready;
        Check(await game.TryAdvanceSpiritHealerAsync(world, healer, SpiritHealerProgress.None, limit.Token) == SpiritHealerProgress.None &&
            input.LeftButtons.Count == 0,
            "跑尸弹窗不能当作灵魂医者的确认按钮。");
        reader.RecoveryUi = ready with { SpiritHealerOption = ready.ReclaimCorpse, ReclaimCorpse = null, GossipOpen = true };
        Check(await game.TryAdvanceSpiritHealerAsync(world, healer, SpiritHealerProgress.None, limit.Token) == SpiritHealerProgress.OptionSelected &&
            input.LeftButtons.SequenceEqual(["down", "up"]), "复核并点击灵魂医者的复活对话选项。");
        Check(await game.TryAdvanceSpiritHealerAsync(world, healer, SpiritHealerProgress.OptionSelected, limit.Token) == SpiritHealerProgress.None &&
            input.LeftButtons.SequenceEqual(["down", "up"]), "等待最后确认窗时不重复选择对话选项。");

        var warning = ready with { SpiritHealerWarning = ready.ReclaimCorpse, ReclaimCorpse = null, PopupOpen = true };
        var final = warning with { SpiritHealerWarning = null, SpiritHealer = warning.SpiritHealerWarning };
        var reads = 0;
        reader.RecoveryUiRead = () => ++reads < 4 ? warning : final;
        Check(await game.TryAdvanceSpiritHealerAsync(world, healer, SpiritHealerProgress.OptionSelected, limit.Token) == SpiritHealerProgress.None &&
            input.LeftButtons.Count == 2, "鼠标下发前切换到同位置的二次确认时，取消第一次点击。");
        reader.RecoveryUiRead = null;
        reader.RecoveryUi = warning;
        Check(await game.TryAdvanceSpiritHealerAsync(world, healer, SpiritHealerProgress.OptionSelected, limit.Token) == SpiritHealerProgress.WarningAccepted &&
            input.LeftButtons.Count == 4, "第一次接受只记录已确认警告。");
        Check(await game.TryAdvanceSpiritHealerAsync(world, healer, SpiritHealerProgress.WarningAccepted, limit.Token) == SpiritHealerProgress.None &&
            input.LeftButtons.Count == 4, "窗口没有切换时不会重按第一次接受。");
        reader.RecoveryUi = final;
        Check(await game.TryAdvanceSpiritHealerAsync(world, healer, SpiritHealerProgress.WarningAccepted, limit.Token) == SpiritHealerProgress.ResurrectionRequested &&
            input.LeftButtons.SequenceEqual(["down", "up", "down", "up", "down", "up"]), "同一按钮切换到最终确认后重新复核并点击。");
    }

    internal static void SmoothCorpseApproach()
    {
        NavigationBundleTests.WithHuntPlatforms([(0,360,0,40,7)], (directory,cache) =>
        {
            var start=new RoutePosition(34,new(-342,-20,7),DateTimeOffset.UnixEpoch);
            var corpse=start with {Point=new(-10,-20,7)};
            foreach(var enabled in new[]{false,true})
            {
                using var nav=new DmaHuntNavigation(()=>directory,null,new(),cache,NoOpAppLogger.Instance)
                    {SmoothNavigation=enabled};
                var game=new Fake { World=GhostAtCorpse() with {Position=start,Corpse=corpse} };
                var interrupted=false;
                game.FollowMovement=async (walk,keep,ct)=>
                {
                    Check((walk.SmoothGround!=null)==enabled,"corpse probe must respect smooth navigation");
                    Check(await keep(game.World,ct),"continue toward corpse");
                    game.World=game.World with {Position=corpse with {Point=new(-14,-20,7)}};
                    interrupted=!await keep(game.World,ct);
                    return HuntMove.Interrupted;
                };
                var bot=new HuntController(Settings with {SmoothNavigation=enabled},game,
                    NoOpAppLogger.Instance,[],[],new Clock(),nav);
                bot.TickAsync(default).GetAwaiter().GetResult();
                Check(game.Moves.Count==1 && interrupted,"reclaim button interrupts corpse walk");
                if(!enabled) continue;
                var route=nav.PlanCorpseApproach(start,corpse.Point,2,8,[],default)!;
                Check((route with {JumpWaypoints=[0]}).ToWalkRequest().SmoothGround==null,
                    "jump must not use ordinary probe");
                // Insert intermediate points on the same verified mesh for the input simulation.
                var request=(route with {Waypoints=[new(-334,-20,7),new(-326,-20,7),new(-318,-20,7)]}).ToWalkRequest();
                var input=new RouteExecutionTests.SimulatedInput(0,10);
                var x=start.Point.X;
                using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                new RouteFollower(_=>
                {
                    if(input.Walking) x+=.4m;
                    var now=DateTimeOffset.UtcNow;
                    return Task.FromResult(new RouteFollowPose(new(34,new(x,-20,7),now),
                        new(input.Yaw,input.Pitch,now),false));
                },input,dragOptions:new(PathPollMs:1)).ExecuteAsync(request,limit.Token).GetAwaiter().GetResult();
                Check(input.Starts==1 && !input.Walking && !input.Right && Math.Abs(x+318)<1,
                    "corpse walk crosses ordinary waypoints without releasing W");
            }
        });
    }

    internal static void CorpseSearchWidensToReachableGround()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 62, 0, 26, 7)], (directory, cache) =>
        {
            var start = new RoutePosition(34, new(-6, -13, 7), DateTimeOffset.UnixEpoch);
            var corpse = new RoutePosition(34, new(-67, -13, -1), DateTimeOffset.UnixEpoch);
            var game = new Fake { World = GhostAtCorpse() with { Position = start, Corpse = corpse } };
            using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, NoOpAppLogger.Instance);
            var clock = new Clock();
            var bot = new HuntController(Settings, game, NoOpAppLogger.Instance, [], [], clock, nav);
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(game.Moves.Count == 1 && game.Moves[0].Route.Points[^1] is { X: < -59m, Z: > 6m } &&
                PathRecordingBuffer.Distance(game.Moves[0].Route.Points[^1], corpse.Point) < 12 && game.Inputs.Count == 0,
                "跑尸应扩搜到高于尸体的可达地面，按钮未出现时不发送复活。");
            clock.Advance(4100);
            bot.TickAsync(default).GetAwaiter().GetResult();
            Check(game.Moves.Count == 2 && PathRecordingBuffer.Distance(game.Moves[0].Route.Points[^1],
                game.Moves[1].Route.Points[^1]) > 1.5 && game.Inputs.Count == 0,
                "落脚点没有按钮时，下一轮换一个可行点。");
        });
    }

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
