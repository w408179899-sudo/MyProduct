using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaHuntNavigation(Func<string> readDirectory, INavigationRadarStore radar, ObstacleSettings obstacles,
    NavigationMeshCache cache, IAppLogger logger) : IHuntNavigation, IDisposable
{
    private DateTimeOffset _nextFailureLog;
    private string? _directory;
    private IWowNavigationArchive? _archive;

    public CoordinateRoute? PlanStart(RoutePosition start, HuntRoutePoint destination, CancellationToken token)
    {
        try
        {
            var map = radar.Load(start.MapId);
            var route = ClientGroundNavigation.Plan(GetArchive(token), start, destination, token, doors: map.Doors, cache: cache);
            return RespectWalls(route, map);
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(start.MapId, error);
            return null;
        }
    }

    public IReadOnlyList<CoordinateRoute?> PlanLocal(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations,
        bool projectGround, CancellationToken token)
    {
        if (destinations.Count == 0) return [];
        try
        {
            var map = radar.Load(start.MapId);
            return ClientGroundNavigation.PlanLocal(GetArchive(token), start, destinations, projectGround, map.Doors, cache, token)
                .Select(route => route is null ? null : RespectWalls(route, map)).ToArray();
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(start.MapId, error);
            return new CoordinateRoute?[destinations.Count];
        }
    }

    public int FindDirect(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations, CancellationToken token)
    {
        if (destinations.Count == 0) return -1;
        try
        {
            if (!obstacles.Enabled)
                return ClientGroundNavigation.FindDirect(GetArchive(token), start, destinations, cache, token);

            var map = radar.Load(start.MapId);
            var allowed = destinations.Select((point, index) => (Point: point, Index: index))
                .Where(candidate => HandDrawnRadar.IsDirect(start.Point, candidate.Point, map, obstacles)).ToArray();
            if (allowed.Length == 0) return -1;
            var match = ClientGroundNavigation.FindDirect(GetArchive(token), start,
                allowed.Select(candidate => candidate.Point).ToArray(), cache, token);
            return match < 0 ? -1 : allowed[match].Index;
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(start.MapId, error);
            return -1;
        }
    }

    private IWowNavigationArchive GetArchive(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var directory = readDirectory();
        if (_archive is not null && string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase))
            return _archive;

        ReleaseArchive();
        if (directory.Length == 0)
            throw new InvalidOperationException(UiText.Get("请在全局设置中选择魔兽世界客户端目录。"));
        _archive = BundledNavigationArchive.Open(directory);
        _directory = directory;
        return _archive;
    }

    public void Dispose() => ReleaseArchive();

    private void ReleaseArchive()
    {
        var archive = _archive;
        _archive = null;
        _directory = null;
        archive?.Dispose();
    }

    private CoordinateRoute? RespectWalls(CoordinateRoute route, NavigationRadarMap map)
    {
        if (!obstacles.Enabled) return route;
        var prior = route.Start;
        foreach (var point in route.Waypoints)
        {
            if (!HandDrawnRadar.IsDirect(prior, point, map, obstacles)) return null;
            prior = point;
        }
        return route;
    }

    private static bool IsNavigationFailure(Exception error) =>
        error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException;

    private void LogFailure(uint map, Exception error)
    {
        var now = DateTimeOffset.UtcNow;
        if (now < _nextFailureLog) return;
        _nextFailureLog = now.AddSeconds(5);
        logger.Warn("hunt.free.navigation_failed", new Dictionary<string, object?> { ["mapId"] = map, ["reason"] = error.Message });
    }
}
