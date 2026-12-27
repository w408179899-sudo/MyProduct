using Wow.Application.Hunting;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession : IHuntPanels, IHuntMovementPanels
{
    private SkillGameSession? _movementPanelRetry;

    public Task<bool> RetryMovementPanelsAsync(HuntWorld frame, CancellationToken token)
    {
        if (_movementPanelRetry == frame.Session)
            return ClearActionPanelsAsync(frame.Session, token, "move");
        _movementPanelRetry = null;
        return Task.FromResult(true);
    }

    private sealed record Panel(SkillGameSession Session, bool Bags, string Key, long CloseAt);
    private Panel? _panel;
    private long _toggleAfter;
    private long _verifyAfter;
    public bool ViewingBags => _panel is { Bags: true };

    public async Task UpdatePanelsAsync(HuntWorld frame, bool allowPanel, CancellationToken token)
    {
        if (_panel is { } current)
        {
            if (current.Session != frame.Session)
            {
                _panel = null;
                _verifyAfter = _toggleAfter = 0;
            }
            else if (!allowPanel || Environment.TickCount64 >= current.CloseAt ||
                frame.Target is { Defending: true, Health: > 0 })
                await ClosePanelAsync(token).ConfigureAwait(false);
            return;
        }
        if (allowPanel) await ConsiderPanelAsync(frame, HuntOpportunity.PanelCheck, token).ConfigureAwait(false);
    }

    public Task AfterLootAsync(HuntWorld frame, CancellationToken token) =>
        ConsiderPanelAsync(frame, HuntOpportunity.LootFinished, token);

    private async Task ConsiderPanelAsync(HuntWorld frame, HuntOpportunity opportunity, CancellationToken token)
    {
        if (actions is null || _panel is not null || snapshots.HasPendingTrade()) return;
        var plan = await actions.PanelAsync(frame, opportunity, token).ConfigureAwait(false);
        if (plan.Action == OptionalAction.Skip) return;
        var bags = plan.Action == OptionalAction.Bags;
        var duration = plan.DurationMs;
        await ReleaseCameraAsync().ConfigureAwait(false);
        await _panels.WaitAsync(token).ConfigureAwait(false);
        await snapshots.TryPanelActionAsync(frame.Session, true, async (ui, ct) =>
        {
            if (ui.OpenKey(bags, plan.Panel) is not { } key) return false;
            _panel = new(frame.Session, bags, key, Environment.TickCount64 + duration);
            _verifyAfter = _toggleAfter = Environment.TickCount64 + 450;
            var sent = await PressPanelAsync(key, ct).ConfigureAwait(false);
            logger?.Info("hunt.panel.open_requested", new Dictionary<string, object?>
                { ["key"] = key, ["durationMs"] = duration, ["sent"] = sent.Success });
            return sent.Success;
        }, token).ConfigureAwait(false);
    }

    private async Task<bool> ClearActionPanelsAsync(SkillGameSession session, CancellationToken token, string action)
    {
        var cleared = await CheckActionPanelsAsync(session, token, action).ConfigureAwait(false);
        if (action is "move" or "face") _movementPanelRetry = cleared ? null : session;
        return cleared;
    }

    private async Task<bool> CheckActionPanelsAsync(SkillGameSession session, CancellationToken token, string action)
    {
        if (_panel is { } panel && panel.Session == session && !snapshots.HasPendingTrade())
        {
            try { await ClosePanelAsync(token).ConfigureAwait(false); }
            catch (TimeoutException error)
            {
                logger?.Warn("hunt.panel.action_deferred", new Dictionary<string, object?>
                    { ["action"] = action, ["reason"] = "tracked_panel_timeout", ["detail"] = error.Message });
                return false;
            }
        }
        var cleared = await snapshots.ClearActionPanelsAsync(session, async ct =>
        {
            await ReleaseCameraAsync().ConfigureAwait(false);
            var sent = await input.PressKeyAsync("Escape", Tap, ct).ConfigureAwait(false);
            logger?.Info("hunt.panel.close_requested", new Dictionary<string, object?>
                { ["action"] = action, ["key"] = "Escape", ["sent"] = sent.Success });
        }, token, action).ConfigureAwait(false);
        if (cleared) _panel = null;
        else logger?.Info("hunt.panel.action_deferred", new Dictionary<string, object?>
            { ["action"] = action, ["pendingTrade"] = snapshots.HasPendingTrade() });
        return cleared;
    }

    private async Task ClosePanelAsync(CancellationToken token)
    {
        var panel = _panel;
        if (panel is null && actions is null) return;
        if ((panel?.Session ?? _cameraSession) is not { } session) return;
        var start = Environment.TickCount64;
        var mapKey = panel is { Bags: false, Key: "L" } ? "L" : "M";
        var attempts = 0;
        var verifyPanel = panel is { Bags: true } or { Key: not "M" };
        while (Environment.TickCount64 - start < 1800)
        {
            if (panel is null || Environment.TickCount64 >= _verifyAfter)
            {
                if (panel is not null) await _panels.WaitAsync(token).ConfigureAwait(false);
                if (verifyPanel && await snapshots.TryPanelActionAsync(session, false, async (ui, ct) =>
                {
                    if (ui.Map || !(panel!.Bags ? ui.Bags : ui.Matches(panel.Key))) return true;
                    await ToggleAsync(panel.Key, ct).ConfigureAwait(false);
                    return false;
                }, token).ConfigureAwait(false)) verifyPanel = false;
                if (!verifyPanel && await snapshots.CheckMapAsync(session, ct => ToggleAsync(mapKey, ct), token).ConfigureAwait(false))
                {
                    if (panel is not null)
                        logger?.Info("hunt.panel.closed", new Dictionary<string, object?>
                            { ["key"] = panel.Key, ["closeAttempts"] = attempts });
                    _panel = null;
                    return;
                }
            }
            await Task.Delay(50, token).ConfigureAwait(false);
        }
        throw new TimeoutException("Waiting for panel closure before mouse input");

        async Task ToggleAsync(string key, CancellationToken ct)
        {
            if (Environment.TickCount64 < _toggleAfter) return;
            _verifyAfter = Environment.TickCount64 + 75;
            _toggleAfter = Environment.TickCount64 + 650;
            var sent = await PressPanelAsync(key, ct).ConfigureAwait(false);
            attempts++;
            logger?.Info("hunt.panel.close_requested", new Dictionary<string, object?>
                { ["key"] = key, ["attempt"] = attempts, ["sent"] = sent.Success });
        }
    }
}
