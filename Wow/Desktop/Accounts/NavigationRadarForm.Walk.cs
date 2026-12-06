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
        _walk.Text = UiText.Get(_walking ? "停止走路" : "A* 走过去");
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
            RadarDoors = map.Doors,
            WalkDistanceLimit = _walkDistanceLimit.Value
        };
        RouteExecutionProgress? stoppedAt = null;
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
            }
            var current = update.Movement?.Position ?? (_live.Checked ? update.CurrentPosition : null) ?? update.PlanningStart;
            if (current is { } position && position.MapId == map.MapId)
                ApplyLivePosition(position);
            if (update.Movement is { } movement && movement.PointNumber == movement.PointCount) stoppedAt = movement;
        });
        await _navigate!(request, progress, token);
        token.ThrowIfCancellationRequested();
        if (!IsDisposed)
            _status.Text = stoppedAt is { } stop ? UiText.Format("已停稳 · 距规划终点 {0:F2} 码", stop.Distance)
                : UiText.Get("角色已在目标附近。");
    }
}
