using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession : IAuctionMailboxSession
{
    internal static TimeSpan MailCollectionLimit(bool submittedOrCollecting) =>
        TimeSpan.FromSeconds(submittedOrCollecting ? 10 : 5);
    internal static readonly TimeSpan MailVisitLimit = TimeSpan.FromSeconds(50);
    internal static RouteExecutionRequest MailboxWalk(CoordinateRoute route) =>
        route.ToWalkRequest() with { ReachDistance = 1.15m, SmoothGround = null };

    public async Task VisitMailboxAsync(HuntWorld expected, CleanupNpcBinding auctioneer, IHuntNavigation navigation,
        Func<CancellationToken, Task<bool>> keepGoing, CancellationToken cancellationToken, uint? fixedEntry = null)
    {
        await ClosePanelAsync(cancellationToken).ConfigureAwait(false);
        var fixedBox = fixedEntry switch
        {
            StormwindMaintenance.MailEntry => StormwindMaintenance.Mail,
            OrgrimmarMaintenance.MailEntry => OrgrimmarMaintenance.Mail,
            IronforgeMaintenance.MailEntry => IronforgeMaintenance.Mail,
            _ => (HuntRoutePoint?)null
        };
        if (auctioneer.Position is not { } anchor || auctioneer.MapId != expected.Session.Map) return;
        using var visit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = Environment.TickCount64;
        var phase = "scan";
        visit.CancelAfter(MailVisitLimit);
        var token = visit.Token;
        MailboxObject? chosen = null;
        MailboxWindow? opened = null;
        var openDispatched = false;
        var result = "mailbox_unavailable";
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
                    if (!await ApproachAsync(frame, box).ConfigureAwait(false)) continue;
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

        async Task<bool> ApproachAsync(HuntWorld frame, MailboxObject box)
        {
            var distance = PathRecordingBuffer.Distance(frame.Position.Point, box.Position);
            if (distance > 3)
            {
                var route = navigation.PlanTravelLeg(frame.Position, box.Position, 2.8, token);
                if (route is not { Waypoints.Count: > 0 } ||
                    PathRecordingBuffer.Distance(route.Waypoints[^1], box.Position) > 2.8)
                {
                    Log("mailbox.route_unavailable", ("distance", distance));
                    return false;
                }
                Log("mailbox.travel", ("waypoints", route.Waypoints.Count), ("length", route.Length),
                    ("position", box.Position), ("landing", route.Waypoints[^1]));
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
            var range = PathRecordingBuffer.Distance(frame.Position.Point, box.Position);
            Log("mailbox.approach", ("distance", range), ("position", frame.Position.Point));
            if (!CanContinue(frame) || range > MailboxObject.Reach)
                return false;
            var faced = await FaceAsync(frame, box.Position, SafeAsync, token, precise: true).ConfigureAwait(false);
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
            return await snapshots.TryClickMailboxAsync(window, control, async ct =>
            {
                try
                {
                    var down = await input.MouseDownAsync(InputMouseButton.Left, ct).ConfigureAwait(false);
                    Log("mailbox.button_sent", ("button", control.ToString()), ("acknowledged", down.Success));
                    if (down.Success) await Task.Delay(MouseHold, ct).ConfigureAwait(false);
                }
                finally
                {
                    using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    if (!(await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                        await ReleaseAsync(release.Token).ConfigureAwait(false);
                }
            }, cancellation).ConfigureAwait(false);
        }

        void Log(string message, params (string Key, object? Value)[] extra)
        {
            if (logger is null) return;
            var fields = extra.ToDictionary(field => field.Key, field => field.Value);
            fields["entryId"] = auctioneer.EntryId;
            fields["processId"] = expected.Session.ProcessId;
            fields["mapId"] = expected.Session.Map;
            fields["mailboxEntryId"] = chosen?.EntryId;
            fields["mailboxId"] = chosen?.Id;
            logger.Info(message, fields);
        }
    }
}
