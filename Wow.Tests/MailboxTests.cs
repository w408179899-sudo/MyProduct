using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    #if WOW_LOCAL_AUCTION
    internal static async Task ScanMailboxTravelAsync()
    {
        var box = new MailboxObject(Guid.NewGuid(), 179896, Point2);
        var frame = FrameWorld() with { OnTaxi = false };
        var source = new FakeReader { World = frame, ScanBoxes = [box] };
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, log);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var input = new RecordingInput();
        var game = new DmaHuntSession(provider, input, input, logger: log);
        var planned = false;
        var premature = false;
        var navigation = new FakeHuntNavigation
        {
            MaintenanceLeg = (_, destination, _) =>
            {
                planned = destination == Point2;
                var near = new HuntRoutePoint(13, 5, 0);
                source.World = frame with { Position = Position(near) };
                source.MailTarget = new(Scope, near, true);
                source.PoseRead = () => new(new(Scope, new(new(Scope.Map, near, DateTimeOffset.UtcNow),
                    new(0, 10, DateTimeOffset.UtcNow), false)), true);
                return null; // next observation places the player within reach
            }
        };
        source.ReadMailWindow = () =>
        {
            if (input.Keys.Count == 0) premature = true;
            else stop.Cancel();
            throw new IOException("隐藏 MailFrame 反复短读");
        };
        try
        {
            await game.DrainScanMailboxAsync(frame, new(Scope.Map, box.EntryId, box.Position),
                navigation, new Progress<string>(), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(planned && !premature && input.Keys.SequenceEqual([HuntWorld.InteractionKey]) && input.LeftButtons.Count == 0,
            $"必须先寻路、到达并核对邮箱后只发一次交互，未确认窗口不能点击。planned={planned} premature={premature} keys={string.Join(",", input.Keys)}");
    }

    internal static async Task ScanDrainAsync()
    {
        var ready = new MailboxWindow(Scope, new(new Point(10, 10), new Rectangle(0, 0, 1280, 720)),
            23, new(1, 1, 300, 300), false, false, false, new(2, 2, 25, 25), default) { InboxEmpty = false };
        var active = ready with { Collecting = true };
        var empty = ready with { InboxEmpty = true };
        var initial = new ScanMailCollection();
        Check(initial.Step(empty, 0).Click && initial.Step(empty, 4000) is (true, false),
            "首帧看似为空也要点全部获取，未成功提交前不能关窗");
        Check(new ScanMailCollection().Step(ready with { InboxEmpty = null }, 0).Click,
            "收件按钮就绪时，未知的空箱标记不能阻止首次点击");
        var state = new ScanMailCollection();
        Check(!state.Step(active, 0).Click && state.Step(ready, 61000).Click, "中断超过一分钟后仍可继续领取");
        state.Submitted(ready);
        Check(!state.Step(ready, 61200).Click && !state.Step(active, 65000).Click, "领取期间不可重复点击");
        Check(!state.Step(empty, 66000).Done && !state.Step(ready with { Loading = true }, 67000).Done &&
            !state.Step(empty, 70000).Done && state.Step(empty, 74000).Done, "加载中不能误判清空");
        var source = new FakeReader { World = FrameWorld() with { OnTaxi = false }, MailWindow = active };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var input = new RecordingInput();
        var game = new DmaHuntSession(provider, input, input);
        try
        {
            await game.DrainScanMailboxAsync(source.World, new(Scope.Map, 179896, source.World.Position.Point),
                new FakeHuntNavigation(), new Progress<string>(), stop.Token);
            throw new Exception("领取中不能提前结束");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        var buttons = ready with { OpenAll = new(2, 2, 16, 16), Close = new(32, 2, 16, 16) };
        source.MailWindow = buttons with { InboxEmpty = true };
        var clicks = 0;
        input.OnMouseMove = (dx, dy) =>
        {
            var p = source.MailWindow.Cursor.Position;
            source.MailWindow = source.MailWindow with { Cursor = new(new Point(p.X + dx, p.Y + dy), ready.Cursor.Bounds) };
        };
        input.OnLeftDown = () =>
        {
            clicks++;
            if (clicks <= 2) Check(source.MailWindow.OpenAll.Contains(source.MailWindow.Cursor.Position),
                "先点全部获取，再根据最新状态决定是否重试");
            if (clicks == 1)
            {
                source.MailWindow = buttons; // first row appears after initial empty indication
                return;
            }
            if (clicks == 2) source.MailWindow = buttons with { InboxEmpty = true };
            else
            {
                Check(source.MailWindow.Close.Contains(source.MailWindow.Cursor.Position), "清空后只能关窗");
                source.MailWindow = buttons with { Bounds = default };
            }
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await game.DrainScanMailboxAsync(source.World, new(Scope.Map, 179896, source.World.Position.Point),
            new FakeHuntNavigation(), new Progress<string>(), deadline.Token);
        Check(clicks == 3 && !source.MailWindow.Open, "中断后重试，确认清空再关闭邮箱");
    }

    internal static async Task ScanMailboxBindingAsync()
    {
        var source = new FakeReader();
        source.WorldRead = () => throw new InvalidOperationException("绑定邮箱不依赖目标、宠物或战斗状态。");
        source.CharacterRead = () => throw new InvalidOperationException("只核对姓名时不应读取等级和职业。");
        source.DeviceNameRead = () => new(new(source.World.Session, "测试角色"), true);
        var here = source.World.Position.Point;
        source.ScanBoxes = [new(Guid.NewGuid(), 1, here with { X = here.X + 3 }), new(Guid.NewGuid(), 179896, here)];
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var binding = await DmaAuctionScan.ReadMailboxBindingAsync(provider, "测试角色", deadline.Token);
        Check(binding == new AuctionMailboxBinding(source.World.Session.Map, 179896, here), "绑定最近的真实邮箱坐标");
        source.World = source.World with { Position = source.World.Position with { Point = here with { X = here.X + 10 } } };
        try
        {
            await DmaAuctionScan.ReadMailboxBindingAsync(provider, null, deadline.Token);
            throw new Exception("不应绑定远处邮箱");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("4 码")) { }
    }
#endif

    internal static void MailboxCollectionLimits()
    {
        Check(DmaHuntSession.MailVisitLimit == TimeSpan.FromSeconds(50), "邮箱行程总时限应为 50 秒。");
        Check(DmaHuntSession.MailCollectionLimit(submittedOrCollecting: false) == TimeSpan.FromSeconds(5),
            "等待全部打开按钮仍限时 5 秒。");
        Check(DmaHuntSession.MailCollectionLimit(submittedOrCollecting: true) == TimeSpan.FromSeconds(10),
            "提交全部打开或已在收件时应给 10 秒确认。");
    }

    internal static void RegistersMailboxChannels()
    {
        var provider = typeof(WowSkillSnapshotProvider);
        foreach (var channel in new[] { "MailboxObjects", "MailboxInteraction", "MailboxWindow" })
        {
            if (provider.GetField(channel, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic) is null)
                throw new InvalidOperationException($"邮箱数据必须由正式快照通道发布。缺少 {channel}。");
        }
    }

    internal static async Task MailboxReadDiagnosticsAsync()
    {
        var log = new InMemoryAppLogger();
        var cursor = new CursorSnapshot(new Point(40, 40), new Rectangle(0, 0, 800, 600));
        var closed = new MailboxWindow(Scope, cursor, 23, default, false, false, false, default, default);
        var source = new FakeReader { MailWindow = closed, MailTarget = new(Scope, Start, true) };
        using var provider = new WowSkillSnapshotProvider(source, log);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await provider.ReadMailboxWindowAsync(Scope, token);
        await provider.ReadMailboxWindowAsync(Scope, token);
        var boundary = await provider.TryOpenMailboxAsync(Scope, new(Guid.NewGuid(), 179896, Point1),
            _ => Task.CompletedTask, token);
        var reads = 0;
        source.ReadMailWindow = () => ++reads switch
        {
            1 => throw new MailboxWindowReadException("MailFrame.visible", false, null,
                new WowDmaShortReadException("短读", 0x12345, 1, 0, 0, "FrameShown")),
            2 => throw new MailboxWindowReadException("InboxFrame.visible", true, true,
                new WowDmaShortReadException("短读", 0x12345, 1, 0, 0, "FrameShown")),
            3 => closed,
            _ => closed with { Bounds = new Rectangle(0, 0, 200, 300) }
        };
        var stillClosed = await provider.ReadMailboxWindowAsync(Scope, token, boundary);
        var result = await provider.ReadMailboxWindowAsync(Scope, token, boundary);
        var failures = log.Entries.Where(e => e.EventName == "skill.snapshot.read").ToArray();
        var states = log.Entries.Where(e => e.EventName == "skill.snapshot.mail_window_state").ToArray();
        Check(failures.Length == 2 && failures[0].Fields["mailReadStep"] is "MailFrame.visible" &&
            failures[1].Fields["mailReadStep"] is "InboxFrame.visible" && failures[1].Fields["mailReadPass"] is "verify" &&
            failures[1].Fields["observedMailFrameVisible"] is true && failures[1].Fields["readAddress"] is "0x12345" &&
            failures[1].Fields["freshBytes"] is 0, "同地址不同控件短读应分别记录并保留原始诊断。");
        Check(boundary is not null && stillClosed is { Open: false } && result is { Open: true } && states.Length == 3 &&
            states[0].Fields["open"] is false && states[1].Fields["open"] is false && states[2].Fields["open"] is true &&
            states[1].Fields["snapshotVersion"] is long version && version > boundary.Value.Version,
            "重复状态应合并，短读后等待新发布确认开窗。");
    }

    internal static async Task MailboxActionsUseCurrentTargetsAndControlsAsync()
    {
        var id = Guid.NewGuid();
        var box = new MailboxObject(id, 179896, Point1);
        var boxButton = new Rectangle(20, 30, 100, 25);
        var closeButton = new Rectangle(120, 15, 20, 20);
        var cursor = new CursorSnapshot(new Point(40, 40), new Rectangle(0, 0, 800, 600));
        var closed = new MailboxWindow(Scope, cursor, 23, default, false, false, false, default, default);
        var opened = closed with { Bounds = new Rectangle(0, 0, 200, 300), OpenAll = boxButton, Close = closeButton };
        var source = new FakeReader
        {
            MailTarget = new(Scope, Point3, true),
            MailWindow = closed
        };
        var sent = 0;
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        Task Send(CancellationToken _) { sent++; return Task.CompletedTask; }

        Check(await provider.TryOpenMailboxAsync(Scope, box, Send, token) is null && sent == 0,
            "距离超出邮箱范围时禁止按 F。");
        source.MailTarget = source.MailTarget with { Position = Start };
        source.ReadMailWindow = () => throw new IOException("尚未打开的邮箱页读不到。");
        Check(await provider.TryOpenMailboxAsync(Scope, box, Send, token) is not null && sent == 1,
            "正式角色位置在目标邮箱范围内时直接按 F，随后确认界面。");
        source.ReadMailWindow = null;

        source.MailWindow = opened with { Collecting = true };
        Check(await provider.TryClickMailboxAsync(opened, MailboxControl.OpenAll, Send, token) is null && sent == 1,
            "批量领取中禁止重发。");
        source.MailWindow = opened with { Cursor = cursor with { Position = new Point(1, 1) } };
        Check(await provider.TryClickMailboxAsync(opened, MailboxControl.OpenAll, Send, token) is null && sent == 1,
            "鼠标离开本次已核验按钮后禁止点击。");
        source.MailWindow = opened;
        var submitted = await provider.TryClickMailboxAsync(opened, MailboxControl.OpenAll, Send, token);
        Check(submitted is not null && sent == 2, "同一邮箱的可用按钮通过复核后允许一次点击。");
        source.MailWindow = opened with { Collecting = true };
        Check(await provider.ReadMailboxWindowAsync(Scope, token, submitted) is { Collecting: true }, "提交后读取新发布的领取状态。");
    }

    internal static async Task MailboxFailureLeavesAuctionFreeToContinueAsync(bool fail)
    {
        var frame = FrameWorld() with { OnTaxi = false };
        var source = new FakeReader { World = frame };
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, log);
        var input = new RecordingInput();
        var game = new DmaHuntSession(provider, input, input, logger: log);
        var auctioneer = new CleanupNpcBinding(8673, "拍卖师萨苏恩", Scope.Map) { CanAuction = true, Position = Point2 };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        await game.VisitMailboxAsync(frame, auctioneer, new FakeHuntNavigation(), _ => fail
            ? Task.FromException<bool>(new IOException("模拟邮箱绕行前的状态变化。"))
            : Task.FromResult(true), deadline.Token);
        var outcome = log.Entries.Single(entry => entry.EventName == "mailbox.finished");
        Check(outcome.Fields["result"] is string result && result == (fail ? "visit_failed" : "mailbox_unavailable") &&
            outcome.Fields["continueAuction"] is true && input.Keys.Count == 0,
            "邮箱找不到或遇到操作异常，应记录原因并把控制权还给拍卖，不发送无目标输入。");
    }

    internal static async Task AuctionApproachStepsAroundObstructionAsync()
    {
        var game = new Fake { World = FrameWorld() with { OnTaxi = false } };
        var auctioneer = new CleanupNpcBinding(8673, "拍卖师萨苏恩", Scope.Map) { CanAuction = true, Position = Point3 };
        var blockedAt = new HuntRoutePoint(4, 0, 0);
        var side = new HuntRoutePoint(4, 1, 0);
        var replanned = false;
        var navigation = new FakeHuntNavigation
        {
            RecoverSide = (origin, blocked, _) =>
            {
                Check(origin.Point == blockedAt && blocked == Point3, "侧移使用受阻后的角色和航点坐标。");
                return GroundRoute(origin, side);
            },
            MaintenanceLeg = (origin, destination, _) =>
            {
                if (game.Moves.Count > 0) replanned = origin.Point == side;
                return GroundRoute(origin, destination);
            }
        };
        game.FollowMovement = (request, _, _) =>
        {
            if (game.Moves.Count == 1)
            {
                game.World = game.World with { Position = Position(blockedAt) };
                throw new RouteWalkBlockedException("模拟邮箱边缘挡路。") { BlockedWaypoint = Point3 };
            }
            game.World = game.World with { Position = Position(request.Route.Points[^1]) };
            return Task.FromResult(HuntMove.Arrived);
        };
        var arrived = await DmaMerchantSale.ApproachAuctioneerAfterMailboxAsync(auctioneer, game, navigation,
            game.World, 800, NoOpAppLogger.Instance, default);
        Check(replanned && arrived.Position.Point == Point3 && game.Moves.Count == 3,
            "前往拍卖师受阻后，从侧移到达的位置重算并继续。");
    }

    private sealed partial class FakeReader : IWowMailboxObservationSource
    {
        internal MailboxObject[] ScanBoxes = [];
        internal MailboxTarget MailTarget = new(HuntTests.Scope, Start, true);
        internal MailboxWindow MailWindow = null!;
        internal Func<MailboxWindow>? ReadMailWindow;

        public SkillObservation<MailboxSurvey> ObserveMailboxes(SkillGameSession session, CancellationToken token) =>
            new(new(session, ScanBoxes), true);

        public SkillObservation<MailboxTarget> ObserveMailboxTarget(SkillGameSession session, CancellationToken token) =>
            new(MailTarget, true);

        public SkillObservation<MailboxWindow> ObserveMailboxWindow(SkillGameSession session) =>
            new(ReadMailWindow?.Invoke() ?? MailWindow, true);
    }
}
