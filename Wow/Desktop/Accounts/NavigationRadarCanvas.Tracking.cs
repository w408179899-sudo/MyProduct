using Wow.Core.Accounts;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarCanvas
{
    private readonly System.Windows.Forms.Timer _zoomTimer = new() { Interval = 40 };
    private double _normalScale = 7;
    private double _targetScale;
    private bool _centerPlayer;
    private bool _fitRoute;
    private bool _paused;
    private bool _manuallyPanned;
    internal event Action? ManualPanStarted;
    private bool _fitted;

    private bool TrackingPlayer => !_paused && _centerPlayer && Player.HasValue;
    private bool TrackingRoute => !_paused && _fitRoute && EnabledLayer(RadarLayer.Routes) && ActiveRoute is { Waypoints.Count: > 0 };

    internal RadarBounds SceneBounds
    {
        get
        {
            var visible = VisibleTerrain.Bounds;
            if (!TrackingRoute || visible.WithMargin().CanScanScene || Player is not { } player) return visible;
            // Keep the detailed mesh local even when a long route spans many terrain tiles.
            var x = (float)player.X;
            var y = (float)player.Y;
            return new(x - 100, y - 100, x + 100, y + 100);
        }
    }

    internal void SetTracking(bool center, bool fit)
    {
        if (!TrackingPlayer && !_fitted && !_paused) _normalScale = _scale;
        _centerPlayer = center;
        _fitRoute = fit;
        if (_manuallyPanned && !center) return;
        _manuallyPanned = false;
        FollowPosition(resume: true);
    }

    // Keep explicit atlas searches and the full map in view until locate or a new route.
    private void PauseTracking()
    {
        _paused = true;
        _fitted = false;
        _zoomTimer.Stop();
    }

    internal void LocatePlayer(HuntRoutePoint point, HuntRoutePoint? goal)
    {
        _manuallyPanned = false;
        if (!_centerPlayer) Center(point, goal);
        if (!_centerPlayer) _normalScale = _scale;
        FollowPosition(resume: true, immediate: true);
    }

    internal void FollowPosition(bool resume = false, bool resized = false, bool immediate = false)
    {
        if (resume && !_manuallyPanned) _paused = false;
        var before = (_x, _y, _scale);
        if (TrackingPlayer)
        {
            _x = (double)Player!.Value.X;
            _y = (double)Player.Value.Y;
        }
        if (TrackingRoute && Width > 0 && Height > 0)
        {
            if (!_fitted && !TrackingPlayer) _normalScale = _scale;
            _fitted = true;
            var route = ActiveRoute!;
            var (next, from) = RemainingRoute(route);
            var minX = (double)from.X;
            var minY = (double)from.Y;
            var maxX = minX;
            var maxY = minY;
            for (var i = next; i < route.Waypoints.Count; i++)
            {
                var point = route.Waypoints[i];
                minX = Math.Min(minX, (double)point.X);
                maxX = Math.Max(maxX, (double)point.X);
                minY = Math.Min(minY, (double)point.Y);
                maxY = Math.Max(maxY, (double)point.Y);
            }
            if (!TrackingPlayer)
            {
                _x = (minX + maxX) / 2;
                _y = (minY + maxY) / 2;
            }
            // World X is vertical. Reserve 10% at both ends of each screen axis.
            var vertical = Math.Max(_x - minX, maxX - _x);
            var horizontal = Math.Max(_y - minY, maxY - _y);
            var fit = Math.Min(Height * .4 / Math.Max(.01, vertical), Width * .4 / Math.Max(.01, horizontal));
            ZoomTo(Math.Min(_normalScale, fit), immediate);
        }
        else if (_fitted || TrackingPlayer)
        {
            _fitted = false;
            ZoomTo(_normalScale, immediate);
        }
        if (resized || before != (_x, _y, _scale)) ViewChanged();
    }

    private void ZoomTo(double scale, bool immediate)
    {
        // Never animate through a clipped route. Ease back in as the route shortens.
        _targetScale = scale;
        if (immediate || scale <= _scale * 1.005)
        {
            _zoomTimer.Stop();
            _scale = scale;
        }
        else _zoomTimer.Start();
    }

    private void AdvanceZoom()
    {
        ZoomTo(_targetScale, false);
        if (_zoomTimer.Enabled) _scale *= Math.Pow(_targetScale / _scale, .32);
        ViewChanged();
    }
}
