using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Radar;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarForm
{
    private bool CanWalk => _navigate is not null && !string.IsNullOrWhiteSpace(_clientDirectory);

    private void UpdateWalkControl(bool ready)
    {
        _walk.Text = UiText.Get(_walking ? "停止走路" : "走过去");
        _walk.Enabled = _walking ? _operation is { IsCancellationRequested: false } : ready && CanWalk && _target.HasValue;
        _walkDistanceLimit.Enabled = ready && CanWalk;
    }

    private Task WalkOrStopAsync()
    {
        if (_walking)
        {
            StopWalking();
            return Task.CompletedTask;
        }
        return CanWalk && _target is { } target && _map is { } map
            ? RunAsync(token => WalkAsync(map, target, token), pauseLive: true, walking: true)
            : Task.CompletedTask;
    }

    private void StopWalking()
    {
        if (_operation is not { IsCancellationRequested: false } operation) return;
        _status.Text = UiText.Get("正在停止…");
        operation.Cancel();
        UpdateWalkControl(ready: false);
    }

    private async Task WalkAsync(NavigationRadarMap map, HuntRoutePoint target, CancellationToken token)
    {
        InvalidatePreview();
        var request = new CoordinateNavigationRequest(_clientDirectory, target, Walk: true)
        {
            ExpectedMapId = map.MapId,
            ServiceArrival = _serviceArrival,
            RadarDoors = map.Doors,
            WalkDistanceLimit = _walkDistanceLimit.Value
        };
        RouteExecutionProgress? stoppedAt = null;
        RadarActiveRoute? walkingRoute = null;
        var progress = new CoordinateNavigationUiProgress(this, update =>
        {
            if (IsDisposed || _operation?.Token != token || token.IsCancellationRequested) return;
            if (update.Message.Length != 0) _status.Text = UiText.Get(update.Message);
            if (update.Route is { } route)
            {
                _canvas.RouteStart = route.Start;
                _canvas.Route = route.Waypoints.ToArray();
                _canvas.Reached = true;
                _canvas.Invalidate();
                walkingRoute = _canvas.Route.Length == 0 ? null : new(Guid.NewGuid(), route.Start, _canvas.Route, 0);
            }
            if (update.Movement is { } movement && walkingRoute is { } active)
                walkingRoute = active with { NextWaypoint = movement.PointNumber };
            var current = update.Movement?.Position ?? (_live.Checked ? update.CurrentPosition : null) ?? update.PlanningStart;
            if (current is { } position && position.MapId == map.MapId)
                ApplyLivePosition(position with { ActiveRoute = walkingRoute });
            else
                UpdateActiveRoute(walkingRoute);
            if (update.Movement is { } final && final.PointNumber == final.PointCount) stoppedAt = final;
        });
        try { await _navigate!(request, progress, token); }
        finally { if (!IsDisposed) UpdateActiveRoute(null); }
        token.ThrowIfCancellationRequested();
        if (!IsDisposed)
            _status.Text = stoppedAt is { } stop ? UiText.Format("已停稳 · 距规划终点 {0:F2} 码", stop.Distance)
                : UiText.Get("角色已在目标附近。");
    }
}
