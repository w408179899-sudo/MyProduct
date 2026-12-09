using System.Diagnostics;
using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Hunting;
using Wow.Core.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession : IHuntTaxiSession
{
    private static readonly TimeSpan TaxiMasterWindowTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TaxiMapTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TaxiTooltipTimeout = TimeSpan.FromMilliseconds(650);

    public async Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
        Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token)
    {
        await ReleaseCameraAsync().ConfigureAwait(false);
        var target = await snapshots.ReadCurrentTaxiTargetAsync(token).ConfigureAwait(false);
        if (target?.Session != expected.Session) { Unavailable("target_snapshot"); return; }
        if (!target.CanBoard(from))
        {
            if (await FaceAsync(expected, from.Master, keepSafe, token).ConfigureAwait(false) != HuntMove.Arrived)
            { Unavailable("face_master"); return; }
            await ReleaseCameraAsync().ConfigureAwait(false);
            target = await snapshots.ReadCurrentTaxiTargetAsync(token).ConfigureAwait(false);
            if (target?.Session != expected.Session || !target.CanBoard(from)) { Unavailable("master_interaction"); return; }
        }
        var npc = target.SoftTarget;
        if (!await IsSafeAsync().ConfigureAwait(false) ||
            !await snapshots.TryTaxiInputAsync(expected, (actor, ui) => actor.SoftTarget == npc && actor.CanBoard(from) &&
                !ui.GossipOpen && !ui.MapOpen, async (actor, cancel) =>
                { await input.PressKeyAsync(actor.Key!, Tap, cancel).ConfigureAwait(false); }, token).ConfigureAwait(false))
        { Unavailable("open_master"); return; }

        var committed = false;
        try
        {
            var masterWaitStarted = Stopwatch.GetTimestamp();
            var master = await WaitForWindowAsync(ui => ui.MapOpen || ui.GossipOpen && ui.Service is not null,
                TaxiMasterWindowTimeout).ConfigureAwait(false);
            if (master.Window is not { } opened || master.Failure is { })
            {
                Unavailable(master.Failure ?? "window_timeout", "master_window", master.Window,
                    (long)Stopwatch.GetElapsedTime(masterWaitStarted).TotalMilliseconds);
                return;
            }

            if (!opened.MapOpen && opened.Service is { } service)
            {
                await MoveCursorAsync(service.Bounds).ConfigureAwait(false);
                if (!await snapshots.TryTaxiInputAsync(expected, (actor, ui) => actor.Selected == npc &&
                    ui.GossipOpen && ui.Service == service && service.Bounds.Contains(ui.Cursor.Position),
                    (_, cancel) => ClickTaxiAsync(cancel), token).ConfigureAwait(false))
                { Unavailable("open_map"); return; }
            }

            if (!opened.MapOpen || opened.Buttons.Length == 0)
            {
                var waitStarted = Stopwatch.GetTimestamp();
                var map = await WaitForWindowAsync(ui => ui.MapOpen && ui.Buttons.Length > 0, TaxiMapTimeout)
                    .ConfigureAwait(false);
                if (map.Window is not { } ready || map.Failure is { })
                {
                    Unavailable(map.Failure ?? "window_timeout", "flight_map", map.Window,
                        (long)Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds);
                    return;
                }
                opened = ready;
            }

            var origin = await FindButtonAsync(opened, from, static ui => ui.CurrentStation).ConfigureAwait(false);
            if (origin is not { Window: { } originWindow }) { Unavailable("origin_button"); return; }
            var destination = await FindButtonAsync(originWindow, to, static ui => TaxiWindow.TryReadFare(ui.Detail, out _))
                .ConfigureAwait(false);
            if (destination is not { Button: { } button, Window: { } hovered } ||
                !TaxiWindow.TryReadFare(hovered.Detail, out var fare) || !await IsSafeAsync().ConfigureAwait(false))
            { Unavailable("destination_offer"); return; }

            if (!await snapshots.TryTaxiInputAsync(expected, (actor, ui) => actor.Selected == npc && ui.MapOpen &&
                ui.Buttons.Contains(button) && button.Bounds.Contains(ui.Cursor.Position) && to.MatchesName(ui.Label) &&
                TaxiWindow.TryReadFare(ui.Detail, out var currentFare) && currentFare == fare,
                async (_, cancel) =>
                {
                    committed = true;
                    submitted();
                    await ClickTaxiAsync(cancel).ConfigureAwait(false);
                }, token, fare).ConfigureAwait(false)) Unavailable("purchase_guard");
        }
        catch (Exception error) when (error is IOException or MouseMovementTimeoutException) { Unavailable(error.Message); }
        finally
        {
            if (!committed && !token.IsCancellationRequested)
                await snapshots.TryTaxiInputAsync(expected, (actor, ui) => actor.Selected == npc &&
                    (ui.MapOpen || ui.GossipOpen && ui.Service is not null), async (_, cancel) =>
                    { await input.PressKeyAsync("Escape", Tap, cancel).ConfigureAwait(false); }, token).ConfigureAwait(false);
        }

        void Unavailable(string reason, string? phase = null, TaxiWindow? window = null, long? waitElapsedMs = null) =>
            logger?.Info("hunt.maintenance.taxi_unavailable", new Dictionary<string, object?>
        {
            ["from"] = from.EntryId, ["to"] = to.EntryId, ["reason"] = reason, ["phase"] = phase,
            ["mapOpen"] = window?.MapOpen, ["gossipOpen"] = window?.GossipOpen, ["taxiButtonCount"] = window?.Buttons.Length,
            ["serviceFound"] = window is null ? null : window.Service is not null, ["waitElapsedMs"] = waitElapsedMs,
            ["processId"] = expected.Session.ProcessId
        });

        async Task<bool> IsSafeAsync()
        {
            var current = await ReadWorldAsync(token).ConfigureAwait(false);
            return current.Session == expected.Session && current.Life == HuntLife.Alive && current.OnTaxi == false &&
                await keepSafe(current, token).ConfigureAwait(false);
        }

        async Task<(TaxiWindow? Window, string? Failure)> WaitForWindowAsync(Func<TaxiWindow, bool> verify,
            TimeSpan timeout, bool requireOpenMap = false)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(timeout);
            TaxiWindow? last = null;
            try
            {
                while (true)
                {
                    last = await snapshots.ReadTaxiWindowAsync(wait.Token).ConfigureAwait(false);
                    if (last.Session != expected.Session) return (last, "session_changed");
                    if (last.Blocked) return (last, "window_blocked");
                    if (requireOpenMap && !last.MapOpen) return (last, "map_closed");
                    if (verify(last)) return (last, null);
                    await Task.Delay(50, wait.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && wait.IsCancellationRequested)
            { return (last, "window_timeout"); }
        }

        async Task<(TaxiButton Button, TaxiWindow Window)?> FindButtonAsync(TaxiWindow window, TaxiStation station,
            Func<TaxiWindow, bool> accepts)
        {
            foreach (var candidate in window.Buttons.OrderByDescending(item => item.Slot == station.Slot).Take(24))
            {
                await MoveCursorAsync(candidate.Bounds).ConfigureAwait(false);
                var hover = await WaitForWindowAsync(ui => ui.Buttons.Contains(candidate) &&
                    candidate.Bounds.Contains(ui.Cursor.Position) && station.MatchesName(ui.Label) && accepts(ui),
                    TaxiTooltipTimeout, requireOpenMap: true).ConfigureAwait(false);
                if (hover is { Window: { } hoveredWindow, Failure: null }) return (candidate, hoveredWindow);
                if (hover is not { Window: not null, Failure: "window_timeout" }) return null;
            }
            return null;
        }

        Task MoveCursorAsync(Rectangle targetBounds)
        {
            var mover = new FeedbackMouseMover(input, async cancel =>
            {
                var ui = await snapshots.ReadTaxiWindowAsync(cancel).ConfigureAwait(false);
                return !ui.Blocked && ui.Session == expected.Session && (ui.GossipOpen || ui.MapOpen)
                    ? ui.Cursor : throw new IOException("航线窗口已改变。");
            });
            return mover.MoveAsync(new Point(targetBounds.Left + targetBounds.Width / 2,
                targetBounds.Top + targetBounds.Height / 2), token, arrivalTolerance: 2);
        }
    }

    private async Task ClickTaxiAsync(CancellationToken cancellation)
    {
        try
        {
            if ((await input.MouseDownAsync(InputMouseButton.Left, cancellation).ConfigureAwait(false)).Success)
                await Task.Delay(Tap, cancellation).ConfigureAwait(false);
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (!(await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                await ReleaseAsync(release.Token).ConfigureAwait(false);
        }
    }
}
