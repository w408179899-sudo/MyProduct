using System.Diagnostics;
using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Common;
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
    private static readonly TimeSpan TaxiServiceInputTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TaxiBoardingRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan TaxiReloadJumpDelay = TimeSpan.FromSeconds(1);
    private const int TaxiServiceAttempts = 3;
    private const int TaxiDestinationCursorRetries = 3;
    private const int TaxiBoardingRetries = 2;

    public async Task TryBoardTaxiAsync(HuntWorld expected, TaxiStation from, TaxiStation to,
        Func<HuntWorld, CancellationToken, Task<bool>> keepSafe, Action submitted, CancellationToken token, ITaxiDirectory? directory = null)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        var boardingAttempt = 1;
        var interactionKeyAttempted = false;
        bool? interactionKeyAcknowledged = null;
        var committed = false;
        try
        {
            if (await FaceAndInteractAsync(token).ConfigureAwait(false) is not { } sent) return;
            TaxiWindow? existing = null;
            WowSnapshotStamp? afterKey = sent;
            var reloaded = false;
            while (true)
            {
                var retry = await BoardOnceAsync(existing, afterKey).ConfigureAwait(false);
                // Opening the dialogue, publishing the map and loading its buttons have separate budgets.
                // A retry check that times out still belongs to the stage that requested it.
                var retries = new Dictionary<string, int>();
                while (!committed && retry is { } cause)
                {
                    var stage = cause.WaitFor ?? cause.Phase;
                    var count = retries.GetValueOrDefault(stage);
                    if (count >= TaxiBoardingRetries) break;
                    retries[stage] = count + 1;
                    boardingAttempt++;
                    logger?.Info("hunt.maintenance.taxi_boarding_retry", new Dictionary<string, object?>
                    {
                        ["from"] = from.EntryId, ["to"] = to.EntryId, ["processId"] = expected.Session.ProcessId,
                        ["boardingAttempt"] = boardingAttempt, ["reason"] = cause.Reason, ["phase"] = cause.Phase,
                        ["stageRetry"] = count + 1,
                        ["waitFor"] = cause.WaitFor, ["retryDelayMs"] = (int)TaxiBoardingRetryDelay.TotalMilliseconds
                    });
                    await Task.Delay(TaxiBoardingRetryDelay, token).ConfigureAwait(false);
                    if (!await IsSafeAsync(token).ConfigureAwait(false))
                    { Unavailable("unsafe_to_interact", "retry_check"); return; }

                    TaxiWindow window;
                    WowSnapshotStamp? reopened = null;
                    using (var check = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        check.CancelAfter(cause.Phase == "flight_map" ? TaxiMapTimeout : TaxiMasterWindowTimeout);
                        try
                        {
                            var current = await snapshots.ReadTaxiRetryStateAsync(expected.Session, check.Token).ConfigureAwait(false);
                            if (current.Window is not { } observed)
                            { Unavailable("session_changed", "retry_check"); return; }
                            if (observed.Blocked)
                            { Unavailable("window_blocked", "retry_check", observed); return; }
                            if (current.Actor is not { Alive: true, OnTaxi: false } actor)
                            { Unavailable("actor_not_ready", "retry_check", observed); return; }
                            if (!actor.AtStation(from))
                            { Unavailable("station_out_of_range", "retry_check", observed); return; }

                            window = observed;
                            if (!window.MapOpen && !window.GossipOpen)
                            {
                                if (!await snapshots.PrepareServiceRetryAsync(UiRemedy.Taxi, expected.Session, check.Token)
                                    .ConfigureAwait(false))
                                { Unavailable("unsafe_to_interact", "retry_check"); return; }
                                reopened = await FaceAndInteractAsync(check.Token).ConfigureAwait(false);
                                if (reopened is null) return;
                            }
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested && check.IsCancellationRequested)
                        {
                            Unavailable("window_timeout", "retry_check");
                            continue;
                        }
                    }
                    retry = await BoardOnceAsync(window, reopened).ConfigureAwait(false);
                }

                var reloadDispatched = false;
                if (reloaded || committed || stall?.Progress.ReloadSent == true || input is not ITextInput ||
                    await snapshots.RecoverTaxiWindowAsync(expected.Session, IsSafeAsync,
                        async (verifyChat, cancel) => reloadDispatched = await ReloadGameUiAsync(verifyChat, cancel)
                            .ConfigureAwait(false), token)
                        .ConfigureAwait(false) is not { Blocked: false } restored) return;

                reloaded = true;
                boardingAttempt++;
                existing = restored;
                afterKey = null;
                if (restored is { MapOpen: false, GossipOpen: false })
                {
                    if (await FaceAndInteractAsync(token, jumpFirst: reloadDispatched).ConfigureAwait(false) is not { } afterReload) return;
                    existing = null;
                    afterKey = afterReload;
                }
            }
        }
        catch (Exception error) when (error is IOException or MouseMovementTimeoutException) { Unavailable(error.Message); }
        finally
        {
            if (interactionKeyAttempted && !committed && !token.IsCancellationRequested)
            {
                using var close = CancellationTokenSource.CreateLinkedTokenSource(token);
                close.CancelAfter(TaxiCloseTimeout);
                try
                {
                    await snapshots.TryTaxiInputAsync(expected.Session, from,
                        ui => ui.MapOpen || ui.GossipOpen && ui.Service is not null, async cancel =>
                        { await input.PressKeyAsync("Escape", Tap, cancel).ConfigureAwait(false); }, close.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && close.IsCancellationRequested) { }
            }
        }

        async Task<(string Phase, string? WaitFor, string Reason)?> BoardOnceAsync(TaxiWindow? existing, WowSnapshotStamp? afterKey)
        {
            var masterWaitStarted = Stopwatch.GetTimestamp();
            var master = existing is { MapOpen: true } or { GossipOpen: true, Service: not null }
                ? (Window: existing, Failure: (string?)null)
                : await WaitForWindowAsync(ui => ui.MapOpen || ui.GossipOpen && ui.Service is not null,
                    TaxiMasterWindowTimeout, afterKey: afterKey).ConfigureAwait(false);
            if (master.Window is not { } opened || master.Failure is { })
            {
                Unavailable(master.Failure ?? "window_timeout", "master_window", master.Window,
                    (long)Stopwatch.GetElapsedTime(masterWaitStarted).TotalMilliseconds);
                return master.Failure == "window_timeout" ? ("master_window", null, master.Failure) : null;
            }

            if (!opened.MapOpen && opened.Service is { } service && !await OpenTaxiMapAsync(service).ConfigureAwait(false))
            { Unavailable("open_map", "service_click"); return null; }

            if (!opened.MapOpen)
            {
                var waitStarted = Stopwatch.GetTimestamp();
                var map = await WaitForWindowAsync(ui => ui.MapOpen, TaxiMapTimeout).ConfigureAwait(false);
                if (map.Failure is { } failure)
                {
                    Unavailable(failure, "flight_map", map.Window,
                        (long)Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds, waitFor: "map_open");
                    return failure == "window_timeout" ? ("flight_map", "map_open", failure) : null;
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
                    (long)Stopwatch.GetElapsedTime(buttonsWaitStarted).TotalMilliseconds, waitFor: "buttons");
                return buttons.Failure is "window_timeout" or "map_closed" ? ("flight_map", "buttons", buttons.Failure) : null;
            }

            if (directory is not null)
            {
                // Learn the origin only from the current-station tooltip. Never click a discovery candidate.
                var slot = from.Slot;
                var label = from.ChineseName;
                if (slot == 0)
                {
                    var known = TaxiStation.Catalog.Where(s => s.MapId == from.MapId).Select(s => s.Slot).ToHashSet();
                    foreach (var buttonToCheck in ready.Buttons.OrderBy(b => known.Contains(b.Slot)).Take(24))
                    {
                        if (!await IsSafeAsync(token).ConfigureAwait(false)) return null;
                        await MoveCursorAsync(buttonToCheck.HoverBounds, _ => { }).ConfigureAwait(false);
                        var hint = await WaitForWindowAsync(ui => ui.Buttons.Contains(buttonToCheck) &&
                            buttonToCheck.Bounds.Contains(ui.Cursor.Position) && !string.IsNullOrWhiteSpace(ui.Label) &&
                            (IsCurrent(ui.Detail) || TaxiWindow.TryReadFare(ui.Detail, out _)),
                            TaxiTooltipTimeout, requireOpenMap: true).ConfigureAwait(false);
                        if (hint is not { Window: { } tooltip, Failure: null }) continue;
                        ready = tooltip;
                        logger?.Info("taxi.station.tooltip", new Dictionary<string, object?>
                        {
                            ["slot"] = buttonToCheck.Slot, ["label"] = tooltip.Label, ["detail"] = tooltip.Detail
                        });
                        if (!IsCurrent(tooltip.Detail)) continue;
                        slot = buttonToCheck.Slot;
                        label = tooltip.Label;
                        break;
                    }
                }
                directory.Observe(from, expected.Session.Player, ready.Buttons.Select(b => b.Slot).ToArray(), slot, label);
            }
            static bool IsCurrent(string text) => text.Trim().TrimEnd('.', '。') is "你在这里" or "You are here" or "You Are Here";

            var destination = await FindDestinationAsync(ready, settleDelayMs).ConfigureAwait(false);
            if (destination is not { Button: { } button, Window: { } hovered } ||
                !TaxiWindow.TryReadFare(hovered.Detail, out var fare) || !await IsSafeAsync(token).ConfigureAwait(false))
            { Unavailable("destination_offer", "destination"); return null; }

            if (!await snapshots.TryTaxiInputAsync(expected.Session, from, ui => ui.MapOpen &&
                ui.Buttons.Contains(button) && button.Bounds.Contains(ui.Cursor.Position) && to.MatchesName(ui.Label) &&
                TaxiWindow.TryReadFare(ui.Detail, out var currentFare) && currentFare == fare,
                async cancel =>
                {
                    committed = true;
                    submitted();
                    await ClickServiceAsync(cancel).ConfigureAwait(false);
                }, token, fare).ConfigureAwait(false)) Unavailable("purchase_guard");
            return null;
        }

        async Task<WowSnapshotStamp?> FaceAndInteractAsync(CancellationToken cancel, bool jumpFirst = false)
        {
            if (await FaceAsync(expected, from.Master, keepSafe, cancel, precise: true).ConfigureAwait(false) != HuntMove.Arrived)
            { Unavailable("face_master", "master_input"); return null; }

            if (jumpFirst)
            {
                cancel.ThrowIfCancellationRequested();
                var jump = await input.PressKeyAsync("Space", Tap, cancel).ConfigureAwait(false);
                logger?.Info("hunt.maintenance.taxi_reload_jump", new Dictionary<string, object?>
                {
                    ["from"] = from.EntryId, ["to"] = to.EntryId, ["processId"] = expected.Session.ProcessId,
                    ["acknowledged"] = jump.Success, ["error"] = jump.Error,
                    ["delayMs"] = (int)TaxiReloadJumpDelay.TotalMilliseconds
                });
                if (!jump.Success) return null;
                await Task.Delay(TaxiReloadJumpDelay, cancel).ConfigureAwait(false);
                if (!await IsSafeAsync(cancel).ConfigureAwait(false))
                { Unavailable("unsafe_to_interact", "master_input"); return null; }
            }

            return await snapshots.DispatchTaxiInteractionAsync(async inputToken =>
            {
                interactionKeyAttempted = true;
                interactionKeyAcknowledged = null;
                var result = await input.PressKeyAsync(HuntWorld.InteractionKey, Tap, inputToken).ConfigureAwait(false);
                interactionKeyAcknowledged = result.Success;
                logger?.Info("hunt.maintenance.taxi_master_input", new Dictionary<string, object?>
                {
                    ["from"] = from.EntryId, ["to"] = to.EntryId, ["processId"] = expected.Session.ProcessId,
                    ["boardingAttempt"] = boardingAttempt, ["key"] = HuntWorld.InteractionKey,
                    ["acknowledged"] = result.Success, ["error"] = result.Error
                });
            }, cancel).ConfigureAwait(false);
        }

        void Unavailable(string reason, string? phase = null, TaxiWindow? window = null, long? waitElapsedMs = null,
            string? waitFor = null) =>
            logger?.Info("hunt.maintenance.taxi_unavailable", new Dictionary<string, object?>
        {
            ["from"] = from.EntryId, ["to"] = to.EntryId, ["reason"] = reason, ["phase"] = phase,
            ["mapOpen"] = window?.MapOpen, ["gossipOpen"] = window?.GossipOpen, ["taxiButtonCount"] = window?.Buttons.Length,
            ["serviceFound"] = window is null ? null : window.Service is not null, ["waitElapsedMs"] = waitElapsedMs,
            ["waitFor"] = waitFor, ["boardingAttempt"] = boardingAttempt,
            ["interactionKeyAttempted"] = interactionKeyAttempted, ["interactionKeyAcknowledged"] = interactionKeyAcknowledged,
            ["processId"] = expected.Session.ProcessId
        });

        async Task<bool> IsSafeAsync(CancellationToken cancel)
        {
            var current = await ReadWorldAsync(cancel).ConfigureAwait(false);
            return current.Session == expected.Session && current.Life == HuntLife.Alive && current.OnTaxi == false &&
                await keepSafe(current, cancel).ConfigureAwait(false);
        }

        async Task<bool> OpenTaxiMapAsync(RecoveryButton service)
        {
            for (var attempt = 1; attempt <= TaxiServiceAttempts; attempt++)
            {
                await MoveCursorAsync(service.Bounds).ConfigureAwait(false);
                string? reason = null;
                Point cursor = default;
                using var inputDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                inputDeadline.CancelAfter(TaxiServiceInputTimeout);
                try
                {
                    if (await snapshots.TryTaxiInputAsync(expected.Session, from, ui =>
                        {
                            cursor = ui.Cursor.Position;
                            reason = !ui.GossipOpen || ui.Service?.Slot != service.Slot ? "service_changed" :
                                ui.Service != service ? "service_moved" :
                                !service.Bounds.Contains(ui.Cursor.Position) ? "cursor_outside_service" : null;
                            return reason is null;
                        }, cancel =>
                        {
                            var started = Stopwatch.GetTimestamp();
                            return ClickServiceAsync(cancel, (down, up) => logger?.Info("hunt.maintenance.taxi_service_click",
                                new Dictionary<string, object?>
                                {
                                    ["from"] = from.EntryId, ["to"] = to.EntryId, ["processId"] = expected.Session.ProcessId,
                                    ["attempt"] = attempt, ["boardingAttempt"] = boardingAttempt,
                                    ["serviceId"] = service.Slot, ["serviceBounds"] = service.Bounds.ToString(),
                                    ["cursorX"] = cursor.X, ["cursorY"] = cursor.Y,
                                    ["downSucceeded"] = down?.Success, ["downError"] = down?.Error,
                                    ["upSucceeded"] = up?.Success, ["upError"] = up?.Error,
                                    ["elapsedMs"] = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds
                                }));
                        }, inputDeadline.Token, stillSafe: IsSafeAsync,
                        rejected: failure => reason ??= failure).ConfigureAwait(false)) return true;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && inputDeadline.IsCancellationRequested)
                {
                    reason = "service_input_timeout";
                    LogRejection();
                    return false;
                }

                LogRejection();
                if (attempt == TaxiServiceAttempts || reason is not ("service_moved" or "cursor_outside_service"))
                    return false;
                await Task.Delay(TimeSpan.FromMilliseconds(120), token).ConfigureAwait(false);
                var current = await snapshots.ReadTaxiWindowAsync(token).ConfigureAwait(false);
                if (current.Session != expected.Session || current.Blocked || !current.GossipOpen ||
                    current.Service is not { } refreshed || refreshed.Slot != service.Slot) return false;
                service = refreshed;

                void LogRejection() => logger?.Info("hunt.maintenance.taxi_input_rejected", new Dictionary<string, object?>
                {
                    ["phase"] = "service_click", ["from"] = from.EntryId, ["to"] = to.EntryId,
                    ["attempt"] = attempt, ["boardingAttempt"] = boardingAttempt, ["reason"] = reason
                });
            }
            return false;
        }

        async Task<(TaxiWindow? Window, string? Failure)> WaitForWindowAsync(Func<TaxiWindow, bool> verify,
            TimeSpan timeout, bool requireOpenMap = false, WowSnapshotStamp? afterKey = null)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(timeout);
            TaxiWindow? last = null;
            try
            {
                while (true)
                {
                    last = afterKey is { } sent
                        ? await snapshots.ReadTaxiWindowAfterAsync(expected.Session, sent, wait.Token).ConfigureAwait(false)
                        : await snapshots.ReadTaxiWindowAsync(wait.Token).ConfigureAwait(false);
                    if (last is null || last.Session != expected.Session) return (last, "session_changed");
                    afterKey = null;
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
                ["phase"] = "destination", ["boardingAttempt"] = boardingAttempt,
                ["station"] = to.ChineseName, ["expectedSlot"] = to.Slot,
                ["mouseMovementMode"] = pointMouseMovement.ToString(),
                ["expectedSlotVisible"] = window.Buttons.Any(button => button.Slot == to.Slot),
                ["taxiButtonSlots"] = string.Join(",", window.Buttons.Select(button => button.Slot)),
                ["settleDelayMs"] = settleDelayMs
            });

            var searchStarted = Stopwatch.GetTimestamp();
            var tried = new HashSet<TaxiButton>();
            var cursorRetries = 0;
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
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var started = Stopwatch.GetTimestamp();
                    TaxiWindow? moveWindow = null;
                    try
                    {
                        await MoveCursorAsync(candidate.HoverBounds, ui => moveWindow = ui).ConfigureAwait(false);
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
                    if (cursorRetries >= TaxiDestinationCursorRetries || !latest.Buttons.Contains(candidate) ||
                        candidate.Bounds.Contains(latest.Cursor.Position)) break;
                    cursorRetries++;
                }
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
                    ["cursorRetries"] = cursorRetries, ["slot"] = candidate.Slot, ["buttonBounds"] = candidate.Bounds.ToString(),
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
            }, confirmationTimeout: TaxiPointerTimeout, movementMode: pointMouseMovement, logger: logger, context: "taxi");
            return mover.MoveIntoAsync(targetBounds, TaxiPointerTimeout, token);
        }
    }

    private async Task ClickServiceAsync(CancellationToken cancellation,
        Action<OperationResult?, OperationResult?>? report = null)
    {
        OperationResult? down = null;
        try
        {
            down = await input.MouseDownAsync(InputMouseButton.Left, cancellation).ConfigureAwait(false);
            if (down.Success) await Task.Delay(Tap, cancellation).ConfigureAwait(false);
        }
        finally
        {
            OperationResult? up = null;
            try
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                up = await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false);
                if (!up.Success) await ReleaseAsync(release.Token).ConfigureAwait(false);
            }
            finally { report?.Invoke(down, up); }
        }
    }
}
