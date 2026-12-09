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
    private static readonly TimeSpan TaxiPointerTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan TaxiTooltipTimeout = TimeSpan.FromMilliseconds(650);
    private static readonly TimeSpan TaxiCloseTimeout = TimeSpan.FromMilliseconds(650);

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
        if (!await snapshots.TryTaxiInputAsync(expected, (actor, ui) => actor.SoftTarget == npc && actor.CanBoard(from) &&
                !ui.GossipOpen && !ui.MapOpen, async (actor, cancel) =>
                { await input.PressKeyAsync(actor.Key!, Tap, cancel).ConfigureAwait(false); }, token,
                stillSafe: IsSafeAsync).ConfigureAwait(false))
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
                    (_, cancel) => ClickTaxiAsync(cancel), token, stillSafe: IsSafeAsync).ConfigureAwait(false))
                { Unavailable("open_map"); return; }
            }

            if (!opened.MapOpen)
            {
                var waitStarted = Stopwatch.GetTimestamp();
                var map = await WaitForWindowAsync(ui => ui.MapOpen, TaxiMapTimeout).ConfigureAwait(false);
                if (map.Failure is { } failure)
                {
                    Unavailable(failure, "flight_map", map.Window,
                        (long)Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds);
                    return;
                }
            }

            var settleDelayMs = Random.Shared.Next(300, 501);
            await Task.Delay(settleDelayMs, token).ConfigureAwait(false);

            var buttonsWaitStarted = Stopwatch.GetTimestamp();
            var buttons = await WaitForWindowAsync(ui => ui.Buttons.Length > 0, TaxiMapTimeout, requireOpenMap: true)
                .ConfigureAwait(false);
            if (buttons.Window is not { } ready || buttons.Failure is { })
            {
                Unavailable(buttons.Failure ?? "window_timeout", "flight_map", buttons.Window,
                    (long)Stopwatch.GetElapsedTime(buttonsWaitStarted).TotalMilliseconds);
                return;
            }

            var destination = await FindDestinationAsync(ready, settleDelayMs).ConfigureAwait(false);
            if (destination is not { Button: { } button, Window: { } hovered } ||
                !TaxiWindow.TryReadFare(hovered.Detail, out var fare) || !await IsSafeAsync(token).ConfigureAwait(false))
            { Unavailable("destination_offer", "destination"); return; }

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
            {
                using var close = CancellationTokenSource.CreateLinkedTokenSource(token);
                close.CancelAfter(TaxiCloseTimeout);
                try
                {
                    await snapshots.TryTaxiInputAsync(expected, (actor, ui) => actor.Selected == npc &&
                        (ui.MapOpen || ui.GossipOpen && ui.Service is not null), async (_, cancel) =>
                        { await input.PressKeyAsync("Escape", Tap, cancel).ConfigureAwait(false); }, close.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && close.IsCancellationRequested) { }
            }
        }

        void Unavailable(string reason, string? phase = null, TaxiWindow? window = null, long? waitElapsedMs = null) =>
            logger?.Info("hunt.maintenance.taxi_unavailable", new Dictionary<string, object?>
        {
            ["from"] = from.EntryId, ["to"] = to.EntryId, ["reason"] = reason, ["phase"] = phase,
            ["mapOpen"] = window?.MapOpen, ["gossipOpen"] = window?.GossipOpen, ["taxiButtonCount"] = window?.Buttons.Length,
            ["serviceFound"] = window is null ? null : window.Service is not null, ["waitElapsedMs"] = waitElapsedMs,
            ["processId"] = expected.Session.ProcessId
        });

        async Task<bool> IsSafeAsync(CancellationToken cancel)
        {
            var current = await ReadWorldAsync(cancel).ConfigureAwait(false);
            return current.Session == expected.Session && current.Life == HuntLife.Alive && current.OnTaxi == false &&
                await keepSafe(current, cancel).ConfigureAwait(false);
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

        async Task<(TaxiButton Button, TaxiWindow Window)?> FindDestinationAsync(TaxiWindow window, int settleDelayMs)
        {
            logger?.Info("hunt.maintenance.taxi_button_search", new Dictionary<string, object?>
            {
                ["from"] = from.EntryId, ["to"] = to.EntryId, ["processId"] = expected.Session.ProcessId,
                ["phase"] = "destination", ["station"] = to.ChineseName, ["expectedSlot"] = to.Slot,
                ["mouseMovementMode"] = pointMouseMovement.ToString(),
                ["expectedSlotVisible"] = window.Buttons.Any(button => button.Slot == to.Slot),
                ["taxiButtonSlots"] = string.Join(",", window.Buttons.Select(button => button.Slot)),
                ["settleDelayMs"] = settleDelayMs
            });

            var searchStarted = Stopwatch.GetTimestamp();
            var tried = new HashSet<TaxiButton>();
            while (tried.Count < 24)
            {
                var candidate = window.Buttons.OrderByDescending(button => button.Slot == to.Slot)
                    .FirstOrDefault(button => !tried.Contains(button));
                if (candidate is null)
                {
                    var remaining = TaxiMapTimeout - Stopwatch.GetElapsedTime(searchStarted);
                    if (remaining <= TimeSpan.Zero) return null;
                    var updated = await WaitForWindowAsync(ui => ui.Buttons.Any(button => !tried.Contains(button)),
                        remaining, requireOpenMap: true).ConfigureAwait(false);
                    if (updated is not { Window: { } next, Failure: null }) return null;
                    window = next;
                    continue;
                }

                tried.Add(candidate);
                var started = Stopwatch.GetTimestamp();
                TaxiWindow? moveWindow = null;
                try
                {
                    await MoveCursorAsync(candidate.Bounds, ui => moveWindow = ui).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or MouseMovementTimeoutException)
                {
                    LogHover(candidate, moveWindow, "move_failed", started, null, error.Message);
                    throw;
                }
                var waitStarted = Stopwatch.GetTimestamp();
                var hover = await WaitForWindowAsync(ui => ui.Buttons.Contains(candidate) &&
                    candidate.Bounds.Contains(ui.Cursor.Position) && to.MatchesName(ui.Label) && TaxiWindow.TryReadFare(ui.Detail, out _),
                    TaxiTooltipTimeout, requireOpenMap: true).ConfigureAwait(false);
                LogHover(candidate, hover.Window, hover.Failure ?? "matched", started, waitStarted);
                if (hover is { Window: { } hoveredWindow, Failure: null }) return (candidate, hoveredWindow);
                if (hover is not { Window: { } latest, Failure: "window_timeout" }) return null;
                window = latest;
            }
            return null;

            void LogHover(TaxiButton candidate, TaxiWindow? ui, string outcome, long started, long? waitStarted, string? error = null)
            {
                if (logger is null) return;
                var observedButton = ui?.Buttons.FirstOrDefault(button => button.Slot == candidate.Slot);
                var inside = ui is null ? (bool?)null : candidate.Bounds.Contains(ui.Cursor.Position);
                var nameMatches = ui is null ? (bool?)null : to.MatchesName(ui.Label);
                var reason = outcome switch
                {
                    "matched" => null,
                    "window_timeout" when ui is null => "no_window_observed",
                    "window_timeout" when observedButton is null => "button_missing",
                    "window_timeout" when observedButton != candidate => "button_bounds_changed",
                    "window_timeout" when inside == false => "cursor_outside",
                    "window_timeout" when string.IsNullOrEmpty(ui?.Label) => "tooltip_missing",
                    "window_timeout" when nameMatches == false => "station_name_mismatch",
                    "window_timeout" when string.IsNullOrEmpty(ui?.Detail) => "tooltip_detail_missing",
                    "window_timeout" => "fare_invalid",
                    _ => outcome
                };
                logger.Info("hunt.maintenance.taxi_button_hover", new Dictionary<string, object?>
                {
                    ["from"] = from.EntryId, ["to"] = to.EntryId, ["processId"] = expected.Session.ProcessId,
                    ["phase"] = "destination", ["station"] = to.ChineseName, ["expectedSlot"] = to.Slot,
                    ["slot"] = candidate.Slot, ["buttonBounds"] = candidate.Bounds.ToString(),
                    ["observedButtonBounds"] = observedButton?.Bounds.ToString(),
                    ["cursorX"] = ui?.Cursor.Position.X, ["cursorY"] = ui?.Cursor.Position.Y, ["cursorInside"] = inside,
                    ["mapOpen"] = ui?.MapOpen, ["blocked"] = ui?.Blocked,
                    ["label"] = ui?.Label, ["detail"] = ui?.Detail, ["stationNameMatches"] = nameMatches,
                    ["outcome"] = outcome, ["reason"] = reason, ["error"] = error,
                    ["elapsedMs"] = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    ["waitElapsedMs"] = waitStarted is { } wait ? (long)Stopwatch.GetElapsedTime(wait).TotalMilliseconds : null
                });
            }
        }

        Task MoveCursorAsync(Rectangle targetBounds, Action<TaxiWindow>? observe = null)
        {
            var mover = new FeedbackMouseMover(input, async cancel =>
            {
                var ui = await snapshots.ReadTaxiWindowAsync(cancel).ConfigureAwait(false);
                observe?.Invoke(ui);
                return !ui.Blocked && ui.Session == expected.Session && (ui.GossipOpen || ui.MapOpen)
                    ? ui.Cursor : throw new IOException("航线窗口已改变。");
            }, confirmationTimeout: TaxiPointerTimeout, movementMode: pointMouseMovement);
            return mover.MoveIntoAsync(targetBounds, TaxiPointerTimeout, token);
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
