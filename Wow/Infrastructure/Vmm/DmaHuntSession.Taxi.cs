using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Hunting;
using Wow.Core.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession : IHuntTaxiSession
{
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
            var opened = await WaitForWindowAsync(ui => ui.GossipOpen || ui.MapOpen).ConfigureAwait(false);
            if (opened is null) { Unavailable("master_window"); return; }
            if (!opened.MapOpen)
            {
                if (opened.Service is not { } service) { Unavailable("flight_service"); return; }
                await MoveCursorAsync(service.Bounds).ConfigureAwait(false);
                if (!await snapshots.TryTaxiInputAsync(expected, (actor, ui) => actor.Selected == npc &&
                    ui.GossipOpen && ui.Service == service && service.Bounds.Contains(ui.Cursor.Position),
                    (_, cancel) => ClickTaxiAsync(cancel), token).ConfigureAwait(false))
                { Unavailable("open_map"); return; }
                opened = await WaitForWindowAsync(ui => ui.MapOpen).ConfigureAwait(false);
                if (opened is null) { Unavailable("flight_map"); return; }
            }

            var origin = await FindButtonAsync(opened, from, static ui => ui.CurrentStation).ConfigureAwait(false);
            if (origin is null) { Unavailable("origin_button"); return; }
            var destination = await FindButtonAsync(opened, to, static ui => TaxiWindow.TryReadFare(ui.Detail, out _)).ConfigureAwait(false);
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

        void Unavailable(string reason) => logger?.Info("hunt.maintenance.taxi_unavailable", new Dictionary<string, object?>
        {
            ["from"] = from.EntryId, ["to"] = to.EntryId, ["reason"] = reason
        });

        async Task<bool> IsSafeAsync()
        {
            var current = await ReadWorldAsync(token).ConfigureAwait(false);
            return current.Session == expected.Session && current.Life == HuntLife.Alive && current.OnTaxi == false &&
                await keepSafe(current, token).ConfigureAwait(false);
        }

        async Task<TaxiWindow?> WaitForWindowAsync(Func<TaxiWindow, bool> verify)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                while (true)
                {
                    var ui = await snapshots.ReadCurrentTaxiWindowAsync(wait.Token).ConfigureAwait(false);
                    if (ui is { } current && (current.Session != expected.Session || current.Blocked)) return null;
                    if (ui is not null && verify(ui)) return ui;
                    await Task.Delay(80, wait.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        }

        async Task<(TaxiButton Button, TaxiWindow Window)?> FindButtonAsync(TaxiWindow window, TaxiStation station,
            Func<TaxiWindow, bool> accepts)
        {
            foreach (var candidate in window.Buttons.OrderByDescending(item => item.Slot == station.Slot).Take(24))
            {
                await MoveCursorAsync(candidate.Bounds).ConfigureAwait(false);
                await Task.Delay(125, token).ConfigureAwait(false);
                var ui = await snapshots.ReadCurrentTaxiWindowAsync(token).ConfigureAwait(false);
                if (ui is not { MapOpen: true, Blocked: false } || ui.Session != expected.Session) return null;
                if (ui.Buttons.Contains(candidate) && candidate.Bounds.Contains(ui.Cursor.Position) &&
                    station.MatchesName(ui.Label) && accepts(ui)) return (candidate, ui);
            }
            return null;
        }

        Task MoveCursorAsync(Rectangle targetBounds)
        {
            var mover = new FeedbackMouseMover(input, async cancel =>
            {
                var ui = await snapshots.ReadCurrentTaxiWindowAsync(cancel).ConfigureAwait(false);
                return ui is { Blocked: false } && ui.Session == expected.Session && (ui.GossipOpen || ui.MapOpen)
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
