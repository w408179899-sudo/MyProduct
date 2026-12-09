using System.Diagnostics;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed class DmaHuntNavigation(Func<string> readDirectory, INavigationRadarStore? radar, ObstacleSettings obstacles,
    NavigationMeshCache? cache, IAppLogger logger, IReadOnlyList<RadarDoor>? doorOverrides = null) : IHuntNavigation, IDisposable
{
    private static readonly TimeSpan HuntPlanBudget = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DetailedPlanBudget = TimeSpan.FromSeconds(15);
    private DateTimeOffset _nextFailureLog;
    private string? _directory;
    private IWowNavigationArchive? _archive;

    public CoordinateRoute? PlanStart(RoutePosition start, HuntRoutePoint destination, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null)
        => PlanRoute("start", start, destination, token, goalReach: 7, monsterObstacles);

    public CoordinateRoute? PlanNear(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null)
        => PlanRoute("near", start, destination, token, Math.Max(0, reach - .85), monsterObstacles);

    public CoordinateRoute? PlanTravelLeg(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null)
    {
        var localStairs = Math.Abs(start.Point.Z - destination.Z) > 2.5m &&
            PathRecordingBuffer.Distance(start.Point, destination) <= 160;
        return PlanRoute("travel", start, destination, token, Math.Max(0, reach - .85), monsterObstacles, localStairs);
    }

    private CoordinateRoute? PlanRoute(string operation, RoutePosition start, HuntRoutePoint destination, CancellationToken token,
        double goalReach, HuntMonsterObstacles? monsterObstacles, bool tryDetailed = false)
    {
        PlanFailure? detailedFailure = null;
        if (tryDetailed && TryPlanRoute(start, destination, token, goalReach, monsterObstacles, true, out detailedFailure) is { } detailed)
            return detailed;

        var route = TryPlanRoute(start, destination, token, goalReach, monsterObstacles, false, out var failure);
        if (failure is null || !CanLogFailure()) return route;

        logger.Warn("hunt.free.navigation_failed", new Dictionary<string, object?>
        {
            ["operation"] = operation, ["mapId"] = start.MapId,
            ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
            ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z,
            ["goalReach"] = goalReach,
            ["reason"] = failure.Reason, ["failureKind"] = failure.Kind, ["elapsedMs"] = failure.ElapsedMs,
            ["budgetMs"] = (int)HuntPlanBudget.TotalMilliseconds, ["searchOutcome"] = failure.Search?.GetValueOrDefault("outcome"),
            ["testedTileCount"] = failure.Search?.GetValueOrDefault("testedTileCount"),
            ["corridorPolygons"] = failure.Search?.GetValueOrDefault("corridorPolygons"),
            ["detailedFailureKind"] = detailedFailure?.Kind, ["detailedReason"] = detailedFailure?.Reason,
            ["detailedElapsedMs"] = detailedFailure?.ElapsedMs,
            ["detailedBudgetMs"] = detailedFailure is null ? null : (int)DetailedPlanBudget.TotalMilliseconds,
            ["detailedSearchOutcome"] = detailedFailure?.Search?.GetValueOrDefault("outcome")
        });
        return route;
    }

    private CoordinateRoute? TryPlanRoute(RoutePosition start, HuntRoutePoint destination, CancellationToken token, double goalReach,
        HuntMonsterObstacles? monsterObstacles, bool detailed, out PlanFailure? failure)
    {
        failure = null;
        IReadOnlyDictionary<string, object?>? lastSearch = null;
        var started = Stopwatch.GetTimestamp();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(detailed ? DetailedPlanBudget : HuntPlanBudget);
        try
        {
            var map = LoadMap(start.MapId);
            return ClientGroundNavigation.Plan(GetArchive(budget.Token), start, destination, budget.Token,
                reportSearch: details => lastSearch = details,
                doors: doorOverrides ?? map.Doors, cache: cache, goalReach: goalReach,
                acceptRoute: route => RespectWalls(route, map) is not null, goalWalls: PlanningWalls(map, destination.Z),
                monsterObstacles: monsterObstacles, detailed: detailed);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            failure = new("budget_exhausted", error.Message, Stopwatch.GetElapsedTime(started).TotalMilliseconds, lastSearch);
            return null;
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            failure = new(lastSearch is null ? "navigation_error" : "path_unavailable", error.Message,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, lastSearch);
            return null;
        }
    }

    public CoordinateRoute? PlanRecovery(RoutePosition start, HuntRoutePoint? goal, IReadOnlyCollection<HuntRoutePoint> tried,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles = null)
    {
        try
        {
            var map = LoadMap(start.MapId);
            var recoveryMap = map with { Walls = PlanningWalls(map, start.Point.Z) };
            return ClientGroundNavigation.PlanRecovery(GetArchive(token), start, goal, tried, recoveryMap,
                point => monsterObstacles?.Blocks(start.Point, point) != true &&
                    (!obstacles.Enabled || HandDrawnRadar.IsDirect(start.Point, point, map, obstacles)), cache, token);
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(start.MapId, error);
            return null;
        }
    }

    public IReadOnlyList<CoordinateRoute?> PlanLocal(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations,
        bool projectGround, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null)
    {
        if (destinations.Count == 0) return [];
        try
        {
            var map = LoadMap(start.MapId);
            return ClientGroundNavigation.PlanLocal(GetArchive(token), start, destinations, projectGround, map.Doors, cache, token, monsterObstacles)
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

            var map = LoadMap(start.MapId);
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

    private NavigationRadarMap LoadMap(uint mapId) => radar?.Load(mapId) ?? new(mapId, 0, [], []);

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

    private RadarWall[] PlanningWalls(NavigationRadarMap map, decimal floor) => obstacles.Enabled
        ? [.. map.Walls, .. obstacles.Segments.Select(s => new RadarWall(new(s.X1, s.Y1, floor), new(s.X2, s.Y2, floor)))]
        : [];

    private static bool IsNavigationFailure(Exception error) =>
        error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException;

    private sealed record PlanFailure(string Kind, string Reason, double ElapsedMs, IReadOnlyDictionary<string, object?>? Search);

    private bool CanLogFailure()
    {
        var now = DateTimeOffset.UtcNow;
        if (now < _nextFailureLog) return false;
        _nextFailureLog = now.AddSeconds(5);
        return true;
    }

    private void LogFailure(uint map, Exception error)
    {
        if (CanLogFailure())
            logger.Warn("hunt.free.navigation_failed", new Dictionary<string, object?> { ["mapId"] = map, ["reason"] = error.Message });
    }
}
