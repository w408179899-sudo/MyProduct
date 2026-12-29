using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

#if WOW_LOCAL_AUCTION
internal sealed class ScanMailCollection
{
    private long? emptySince;
    private long? clickedAt;
    private MailboxWindow? submitted;

    internal void Submitted(MailboxWindow window)
    {
        submitted = window;
        emptySince = null;
    }

    internal (bool Click, bool Done) Step(MailboxWindow ui, long now)
    {
        if (submitted is not null && !WowSkillSnapshotProvider.SameMailbox(submitted, ui))
        {
            submitted = null;
            clickedAt = null;
            emptySince = null;
        }
        var ready = ui.Open && !ui.Blocked && !ui.Button(MailboxControl.OpenAll).IsEmpty;
        if (!ready || ui.InboxEmpty != true) emptySince = null;
        if (!ready) return default;
        if (submitted is not null && ui.InboxEmpty == true)
            return (false, now - (emptySince ??= now) >= 3000);
        if ((submitted is not null && ui.InboxEmpty is null) || (clickedAt is long last && now - last < 3000)) return default;
        clickedAt = now;
        return (true, false);
    }
}
#endif

internal sealed partial class DmaHuntSession : IAuctionMailboxSession
{
    internal static TimeSpan MailCollectionLimit(bool submittedOrCollecting) =>
        TimeSpan.FromSeconds(submittedOrCollecting ? 10 : 5);
    internal static readonly TimeSpan MailVisitLimit = TimeSpan.FromSeconds(50);
    internal static RouteExecutionRequest MailboxWalk(CoordinateRoute route) =>
        route.ToWalkRequest() with { ReachDistance = 1.15m, SmoothGround = null };

    public Task VisitMailboxAsync(HuntWorld expected, CleanupNpcBinding auctioneer, IHuntNavigation navigation,
        Func<CancellationToken, Task<bool>> keepGoing, CancellationToken cancellationToken, uint? fixedEntry = null) =>
        VisitMailboxCoreAsync(expected, auctioneer, navigation, keepGoing, cancellationToken, fixedEntry, null, null);

#if WOW_LOCAL_AUCTION
    internal Task DrainScanMailboxAsync(HuntWorld expected, AuctionMailboxBinding binding, IHuntNavigation navigation,
        IProgress<string> progress, CancellationToken token)
    {
        if (binding.MapId != expected.Session.Map || binding.EntryId == 0)
            throw new InvalidOperationException("请绑定当前地图的邮箱。");
        return VisitMailboxCoreAsync(expected, null, navigation, _ => Task.FromResult(true), token,
            binding.EntryId, binding.Position, progress);
    }
#endif

    private async Task VisitMailboxCoreAsync(HuntWorld expected, CleanupNpcBinding? auctioneer, IHuntNavigation navigation,
        Func<CancellationToken, Task<bool>> keepGoing, CancellationToken cancellationToken, uint? fixedEntry,
        HuntRoutePoint? boundPosition, IProgress<string>? progress)
    {
        if (boundPosition is null) await ClosePanelAsync(cancellationToken).ConfigureAwait(false);
        var fixedBox = fixedEntry switch
        {
            StormwindMaintenance.MailEntry => StormwindMaintenance.Mail,
            OrgrimmarMaintenance.MailEntry => OrgrimmarMaintenance.Mail,
            IronforgeMaintenance.MailEntry => IronforgeMaintenance.Mail,
            _ => (HuntRoutePoint?)null
        };
        if ((boundPosition ?? auctioneer?.Position) is not { } anchor ||
            auctioneer is not null && auctioneer.MapId != expected.Session.Map) return;
        using var visit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = Environment.TickCount64;
        var phase = "scan";
        if (boundPosition is null) visit.CancelAfter(MailVisitLimit);
        var token = visit.Token;
        MailboxObject? chosen = null;
        MailboxWindow? opened = null;
        var openDispatched = false;
        var result = "mailbox_unavailable";
#if WOW_LOCAL_AUCTION
        if (boundPosition is not null)
        {
            var state = new ScanMailCollection();
            var attempts = 0;
            var submissions = 0;
            var approaching = false;
            string? last = null;
            async Task OpenBoundAsync()
            {
                Report("正在查找绑定邮箱");
                var survey = await snapshots.ReadMailboxesAsync(expected.Session, token).ConfigureAwait(false);
                chosen = survey?.Objects.Where(box => box.EntryId == fixedEntry &&
                    PathRecordingBuffer.Distance(box.Position, anchor) <= 2)
                    .MinBy(box => PathRecordingBuffer.Distance(box.Position, anchor));
                if (chosen is null) Report("等待绑定的邮箱出现");
                else
                {
                    var current = await ReadWorldAsync(token).ConfigureAwait(false);
                    if (CanContinue(current) && await ApproachAsync(current, chosen.Position).ConfigureAwait(false))
                    {
                        Report("正在打开绑定邮箱，等待收件箱显示");
                        await OpenAsync(chosen, ++attempts).ConfigureAwait(false);
                        if (openDispatched) approaching = false;
                    }
                }
                await Task.Delay(750, token).ConfigureAwait(false);
            }

            void Report(string message)
            {
                if (message == last) return;
                progress?.Report(message);
                last = message;
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var frame = await ReadWorldAsync(token).ConfigureAwait(false);
                    if (frame.Session != expected.Session || frame.Life != HuntLife.Alive)
                        throw new InvalidOperationException("角色状态或会话已变化，停止收件。");
                    if (!CanContinue(frame))
                    {
                        state = new ScanMailCollection();
                        Report("等待角色脱离战斗或结束飞行后继续收件");
                        await Task.Delay(1000, token).ConfigureAwait(false);
                        continue;
                    }
                    // A distant mailbox does not need a loaded MailFrame to start travel.
                    if (PathRecordingBuffer.Distance(frame.Position.Point, anchor) > MailboxObject.Reach)
                    {
                        approaching = true;
                        state = new ScanMailCollection();
                        Report("正在前往绑定邮箱");
                        if (!await ApproachAsync(frame, anchor, face: false).ConfigureAwait(false))
                        {
                            Report("尚未到达绑定邮箱，正在重新寻路");
                            await Task.Delay(1500, token).ConfigureAwait(false);
                            continue;
                        }
                    }
                    if (approaching)
                    {
                        await OpenBoundAsync().ConfigureAwait(false);
                        continue;
                    }
                    if (last is null) Report("正在核对当前邮箱窗口");
                    var ui = await snapshots.ReadMailboxWindowAsync(expected.Session, token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("收件期间会话已变化。");
                    var action = state.Step(ui, Environment.TickCount64);
                    if (ui.Blocked) Report("邮箱被遮挡，等待处理弹窗后继续收件");
                    else if (!ui.Open)
                    {
                        await OpenBoundAsync().ConfigureAwait(false);
                        continue;
                    }
                    else if (action.Done)
                    {
                        Log("mailbox.scan_empty", ("submissions", submissions));
                        if (await CloseAsync(ui, token).ConfigureAwait(false)) return;
                        var current = await snapshots.ReadMailboxWindowAsync(expected.Session, token).ConfigureAwait(false);
                        if (current is { Open: false }) return;
                    }
                    else if (action.Click)
                    {
                        Report(submissions == 0 ? "正在点击全部获取" : $"仍有邮件，正在重试收件（第 {submissions + 1} 次）");
                        if (await ClickAsync(ui, MailboxControl.OpenAll, token).ConfigureAwait(false) is not null)
                        {
                            state.Submitted(ui);
                            Log("mailbox.collect_submitted", ("attempt", ++submissions));
                        }
                        else Report("全部获取未点击成功，正在重试");
                    }
                    else if (ui.Collecting) Report("正在收件，等待全部领完");
                    else if (ui.InboxEmpty == true && submissions > 0) Report("正在确认邮箱已清空");
                    else if (ui.Loading) Report("等待加载邮件");
                    else if (ui.InboxEmpty is null) Report("等待收件箱就绪，请确认处于收件箱页面");
                    await Task.Delay(300, token).ConfigureAwait(false);
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is TimeoutException or IOException or OperationCanceledException or RouteWalkBlockedException)
                {
                    state = new ScanMailCollection();
                    Report("收件中断，正在重新核对邮箱");
                    Log("mailbox.scan_retry", ("reason", error.Message));
                    await Task.Delay(1500, token).ConfigureAwait(false);
                }
            }
        }
#endif
        try
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                phase = "scan";
                token.ThrowIfCancellationRequested();
                var frame = await ReadWorldAsync(token).ConfigureAwait(false);
                if (!CanContinue(frame) || !await keepGoing(token).ConfigureAwait(false))
                    throw new InvalidOperationException("角色状态已变化，邮箱操作停止。");
                using var scan = CancellationTokenSource.CreateLinkedTokenSource(token);
                scan.CancelAfter(TimeSpan.FromSeconds(3));
                MailboxSurvey? survey = null;
                try { survey = await snapshots.ReadMailboxesAsync(frame.Session, scan.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && scan.IsCancellationRequested) { }
                var candidates = survey?.Objects.Where(box => fixedEntry.HasValue
                    ? box.EntryId == fixedEntry && fixedBox is { } location && PathRecordingBuffer.Distance(box.Position, location) <= 2
                    : PathRecordingBuffer.Distance(box.Position, anchor) <= 75)
                    .OrderBy(box => PathRecordingBuffer.Distance(box.Position, anchor)).Take(5).ToArray() ?? [];
                Log("mailbox.scan", ("attempt", attempt), ("candidates", candidates.Length));
                foreach (var box in candidates)
                {
                    chosen = box;
                    phase = "approach";
                    frame = await ReadWorldAsync(token).ConfigureAwait(false);
                    if (!CanContinue(frame)) throw new InvalidOperationException("邮箱行程期间角色状态已变化。");
                    if (!await ApproachAsync(frame, box.Position).ConfigureAwait(false)) continue;
                    opened = await OpenAsync(box, attempt).ConfigureAwait(false);
                    if (opened is not null) break;
                }
                if (opened is not null) break;
                await Task.Delay(350, token).ConfigureAwait(false);
            }
            if (opened is null) return;
            phase = "collect";
            result = await CollectAsync(opened).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && visit.IsCancellationRequested)
        {
            result = "visit_timeout";
            Log("mailbox.visit_timeout", ("seconds", (int)MailVisitLimit.TotalSeconds),
                ("phase", phase), ("elapsedMs", Environment.TickCount64 - started));
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is InvalidOperationException or IOException or InvalidDataException or TimeoutException)
        {
            result = "visit_failed";
            Log("mailbox.visit_failed", ("reason", error.Message));
        }
        finally
        {
            var closed = opened is null && !openDispatched;
            try
            {
                if (!closed && !cancellationToken.IsCancellationRequested)
                    closed = await CloseAsync(opened, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                error is InvalidOperationException or IOException or InvalidDataException or TimeoutException)
            {
                Log("mailbox.close_failed", ("reason", error.Message));
            }
            Log("mailbox.finished", ("result", result), ("closed", closed),
                ("continueAuction", !cancellationToken.IsCancellationRequested));
        }

        bool CanContinue(HuntWorld current) => current.Session == expected.Session &&
            current.Life == HuntLife.Alive && current.OnTaxi == false &&
            current.Target is not { Defending: true, Health: > 0 };

        async Task<bool> ApproachAsync(HuntWorld frame, HuntRoutePoint destination, bool face = true)
        {
            var distance = PathRecordingBuffer.Distance(frame.Position.Point, destination);
            if (distance > 3)
            {
                var route = navigation.PlanTravelLeg(frame.Position, destination, 2.8, token);
                if (route is not { Waypoints.Count: > 0 } ||
                    PathRecordingBuffer.Distance(route.Waypoints[^1], destination) > 2.8)
                {
                    Log("mailbox.route_unavailable", ("distance", distance));
                    return false;
                }
                Log("mailbox.travel", ("waypoints", route.Waypoints.Count), ("length", route.Length),
                    ("position", destination), ("landing", route.Waypoints[^1]));
                var moved = HuntMove.Blocked;
                try
                {
                    moved = await MoveAsync(frame, MailboxWalk(route), SafeAsync, token)
                        .ConfigureAwait(false);
                }
                catch (RouteWalkBlockedException error)
                {
                    Log("mailbox.travel_blocked", ("reason", error.Message), ("waypoint", error.BlockedWaypoint));
                }
                if (moved is HuntMove.Died or HuntMove.Interrupted) return false;
                frame = await ReadWorldAsync(token).ConfigureAwait(false);
            }
            var range = PathRecordingBuffer.Distance(frame.Position.Point, destination);
            Log("mailbox.approach", ("distance", range), ("position", frame.Position.Point));
            if (!CanContinue(frame) || range > MailboxObject.Reach)
                return false;
            if (!face) return true;
            var faced = await FaceAsync(frame, destination, SafeAsync, token, precise: true).ConfigureAwait(false);
            await ReleaseCameraAsync().ConfigureAwait(false);
            return faced == HuntMove.Arrived;
        }

        Task<bool> SafeAsync(HuntWorld frame, CancellationToken cancellation) => Task.FromResult(CanContinue(frame));

        async Task<MailboxWindow?> OpenAsync(MailboxObject box, int attempt)
        {
            if (openDispatched && !await snapshots.PrepareServiceRetryAsync(UiRemedy.Mailbox, expected.Session, token)
                .ConfigureAwait(false)) return null;
            using var open = CancellationTokenSource.CreateLinkedTokenSource(token);
            var openStarted = Environment.TickCount64;
            phase = "before_input";
            WowSnapshotStamp? stamp = null;
            open.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                do
                {
                    if (!await keepGoing(open.Token).ConfigureAwait(false)) return null;
                    stamp = await snapshots.TryOpenMailboxAsync(expected.Session, box, async cancellation =>
                    {
                        phase = "sending_input";
                        openDispatched = true;
                        var receipt = await input.PressKeyAsync(HuntWorld.InteractionKey, Tap, cancellation).ConfigureAwait(false);
                        Log("mailbox.open_sent", ("attempt", attempt), ("acknowledged", receipt.Success));
                    }, open.Token).ConfigureAwait(false);
                    if (stamp is null) await Task.Delay(120, open.Token).ConfigureAwait(false);
                } while (stamp is null);
                phase = "confirm_open";
                Log("mailbox.open_wait", ("attempt", attempt), ("sessionGeneration", stamp.Value.Generation),
                    ("boundaryVersion", stamp.Value.Version), ("elapsedMs", Environment.TickCount64 - openStarted));
                var ui = await WaitAsync(stamp, sample => sample.Open, open.Token).ConfigureAwait(false);
                if (ui is not null) Log("mailbox.opened", ("attempt", attempt));
                return ui;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && open.IsCancellationRequested)
            {
                Log("mailbox.open_not_confirmed", ("attempt", attempt), ("phase", phase),
                    ("boundaryVersion", stamp?.Version), ("elapsedMs", Environment.TickCount64 - openStarted));
                return null;
            }
        }

        async Task<string> CollectAsync(MailboxWindow window)
        {
            using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(token);
            WowSnapshotStamp? stamp = null;
            var sawCollecting = window.Collecting;
            var limit = MailCollectionLimit(sawCollecting);
            confirmation.CancelAfter(limit);
            try
            {
                if (!sawCollecting)
                {
                    for (var attempt = 1; attempt <= 2; attempt++)
                    {
                        var ready = await WaitAsync(null, ui => WowSkillSnapshotProvider.SameMailbox(window, ui) &&
                            !ui.Button(MailboxControl.OpenAll).IsEmpty, confirmation.Token).ConfigureAwait(false);
                        if (ready is null || !await keepGoing(confirmation.Token).ConfigureAwait(false)) return "interrupted";
                        stamp = await ClickAsync(ready, MailboxControl.OpenAll, confirmation.Token).ConfigureAwait(false);
                        if (stamp is not null)
                        {
                            Log("mailbox.collect_submitted", ("attempt", attempt));
                            break;
                        }
                        Log("mailbox.collect_retry", ("attempt", attempt), ("reason", "click_not_sent"));
                    }
                    if (stamp is null) return "click_not_sent";
                    limit = MailCollectionLimit(submittedOrCollecting: true);
                    confirmation.CancelAfter(limit);
                }
                var finished = await WaitAsync(stamp, ui =>
                {
                    if (!WowSkillSnapshotProvider.SameMailbox(window, ui)) return false;
                    if (ui.Collecting && !sawCollecting) Log("mailbox.collect_started");
                    sawCollecting |= ui.Collecting;
                    return sawCollecting && !ui.Collecting && !ui.Loading && !ui.OpenAll.IsEmpty;
                }, confirmation.Token).ConfigureAwait(false);
                return finished is null ? "window_changed" : "ui_completed";
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && confirmation.IsCancellationRequested)
            {
                Log("mailbox.collect_confirmation_timeout", ("submitted", stamp is not null), ("observedCollecting", sawCollecting),
                    ("seconds", (int)limit.TotalSeconds));
                return stamp is not null || sawCollecting ? "submitted_unconfirmed" : "button_unconfirmed";
            }
        }

        async Task<bool> CloseAsync(MailboxWindow? window, CancellationToken outer)
        {
            using var close = CancellationTokenSource.CreateLinkedTokenSource(outer);
            close.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                for (var attempt = 1; attempt <= 2; attempt++)
                {
                    var current = await snapshots.ReadMailboxWindowAsync(expected.Session, close.Token).ConfigureAwait(false);
                    if (current is null || current.Blocked) return false;
                    if (!current.Open) return true;
                    if (window is not null && !WowSkillSnapshotProvider.SameMailbox(window, current)) return false;
                    if (boundPosition is not null && current.InboxEmpty != true) return false;
                    var stamp = await ClickAsync(current, MailboxControl.Close, close.Token).ConfigureAwait(false);
                    if (stamp is null) continue;
                    var result = await WaitAsync(stamp, ui => !ui.Open, close.Token).ConfigureAwait(false);
                    Log("mailbox.close", ("confirmed", result is not null), ("attempt", attempt));
                    return result is not null;
                }
                return false;
            }
            catch (OperationCanceledException) when (!outer.IsCancellationRequested && close.IsCancellationRequested)
            {
                Log("mailbox.close", ("confirmed", false), ("reason", "timeout"));
                return false;
            }
        }

        async Task<MailboxWindow?> WaitAsync(WowSnapshotStamp? after, Func<MailboxWindow, bool> accepts, CancellationToken cancellation)
        {
            while (true)
            {
                var ui = await snapshots.ReadMailboxWindowAsync(expected.Session, cancellation, after).ConfigureAwait(false);
                if (ui is null || ui.Blocked || accepts(ui)) return ui is { Blocked: false } ? ui : null;
                await Task.Delay(100, cancellation).ConfigureAwait(false);
            }
        }

        async Task<WowSnapshotStamp?> ClickAsync(MailboxWindow window, MailboxControl control, CancellationToken cancellation)
        {
            var bounds = window.Button(control);
            if (bounds.IsEmpty) return null;
            var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
            var mouse = new FeedbackMouseMover(input, async ct =>
                (await snapshots.ReadMailboxWindowAsync(window.Session, ct).ConfigureAwait(false))?.Cursor
                    ?? throw new InvalidOperationException("邮箱光标会话已变化。"), movementMode: pointMouseMovement, logger: logger, context: "mailbox");
            try { await mouse.MoveAsync(center, cancellation, arrivalTolerance: 3, targetSize: bounds.Size).ConfigureAwait(false); }
            catch (MouseMovementTimeoutException) { return null; }
            var acknowledged = false;
            var sent = await snapshots.TryClickMailboxAsync(window, control, async ct =>
            {
                try
                {
                    var down = await input.MouseDownAsync(InputMouseButton.Left, ct).ConfigureAwait(false);
                    Log("mailbox.button_sent", ("button", control.ToString()), ("acknowledged", down.Success));
                    acknowledged = down.Success;
                    if (down.Success) await Task.Delay(MouseHold, ct).ConfigureAwait(false);
                }
                finally
                {
                    using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    if (!(await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                    {
                        acknowledged = false;
                        await ReleaseAsync(release.Token).ConfigureAwait(false);
                    }
                }
            }, cancellation).ConfigureAwait(false);
            return boundPosition is not null && !acknowledged ? null : sent;
        }

        void Log(string message, params (string Key, object? Value)[] extra)
        {
            if (logger is null) return;
            var fields = extra.ToDictionary(field => field.Key, field => field.Value);
            fields["entryId"] = auctioneer?.EntryId;
            fields["processId"] = expected.Session.ProcessId;
            fields["mapId"] = expected.Session.Map;
            fields["mailboxEntryId"] = chosen?.EntryId;
            fields["mailboxId"] = chosen?.Id;
            logger.Info(message, fields);
        }
    }
}
