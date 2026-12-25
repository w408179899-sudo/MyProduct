using System.Diagnostics;
using System.Numerics;
using Wow.Application.Hunting;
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
    NavigationMeshCache? cache, IAppLogger logger, IReadOnlyList<RadarDoor>? doorOverrides = null,
    string? npcFile = null) : IHuntNavigation, IDisposable
{
    public ITaxiDirectory? Taxis { get; } = npcFile is null ? null : new RadarTaxiDirectory(npcFile, logger);
    internal bool SmoothNavigation { get; init; }
    private readonly ObstacleSettings _wallSettings = BuiltInRadarWalls.Settings(obstacles);
    private static readonly TimeSpan HuntPlanBudget = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DetailedPlanBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TravelPlanBudget = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan TravelPlanningDeadline = TravelPlanBudget + DetailedPlanBudget + TimeSpan.FromSeconds(5);
    private const double DetailedTravelDistance = 2000;
    private const double LocalTravelDistance = 160;
    private DateTimeOffset _nextFailureLog;
    private string? _directory;
    private IWowNavigationArchive? _archive;
    private (uint Map, CollisionWalkGrid Grid)? _walkGrid;
    // A transfer alternates between two local areas of the same map. Only reuse static ground.
    private CollisionWalkGrid? _otherTaxiGrid;

    public CoordinateRoute? PlanStart(RoutePosition start, HuntRoutePoint destination, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null)
    {
        var distance = RouteDistance(start.Point, destination);
        return PlanRoute("start", start, destination, token, goalReach: 7, monsterObstacles,
            retryDetailed: distance <= DetailedTravelDistance, expandDetailedArea: distance > LocalTravelDistance);
    }

    public CoordinateRoute? PlanNear(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null)
        => PlanRoute("near", start, destination, token, Math.Max(0, reach - .85), monsterObstacles);

    public CoordinateRoute? PlanLootApproach(RoutePosition start, HuntRoutePoint corpse, HuntMonsterObstacles obstacles,
        Func<HuntRoutePoint, bool> acceptLanding, CancellationToken token)
        => PlanRoute("loot", start, corpse, token, (double)HuntLoot.Reach, obstacles,
            acceptLanding: acceptLanding);

    public CoordinateRoute? PlanCorpseApproach(RoutePosition start, HuntRoutePoint corpse, double approachReach, double searchReach,
        IReadOnlyCollection<HuntRoutePoint> tried, CancellationToken token, HuntMonsterObstacles? exclusions = null)
    {
        const float corpseHeightTolerance = 12;
        var distance = RouteDistance(start.Point, corpse);
        return PlanRoute("corpse", start, corpse, token, Math.Max(0, Math.Max(approachReach, searchReach) - .85),
            monsterObstacles: exclusions, retryDetailed: distance <= DetailedTravelDistance,
            expandDetailedArea: distance > LocalTravelDistance, goalHeightTolerance: corpseHeightTolerance,
            acceptLanding: point => RouteDistance(start.Point, point) > 1.5 && tried.All(seen => RouteDistance(seen, point) > 1.5));
    }

    internal static RadarScene PreviewRadar(string directory, RoutePosition position, HuntRoutePoint goal,
        NavigationRadarMap map, ObstacleSettings settings, NavigationMeshCache cache, IAppLogger logger,
        CancellationToken token, bool auctioneer = false, RouteArrival? serviceArrival = null)
    {
        using var navigation = new DmaHuntNavigation(() => directory,
            new CloudNavigationRadarStore(map.ClientBuild, [map]), settings, cache, logger, map.Doors);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TravelPlanningDeadline);
        var watch = Stopwatch.StartNew();
        try
        {
            var arrival = serviceArrival ?? (auctioneer ? RouteArrival.Auctioneer : RouteArrival.RadarCoordinate);
            var reach = arrival.Radius;
            var route = navigation.PlanArrival(position, goal, arrival, deadline.Token);
            if (route is not null && !arrival.Contains(route.Waypoints.LastOrDefault(route.Start), goal))
                route = null;
            logger.Info("radar.preview.planned", new Dictionary<string, object?> {
                ["map"] = position.MapId, ["startZ"] = position.Point.Z, ["goalZ"] = goal.Z,
                ["reach"] = reach, ["waypoints"] = route?.Waypoints.Count, ["length"] = route?.Length,
                ["detailed"] = route?.DetailedGround, ["elapsedMs"] = watch.ElapsedMilliseconds });
            return new(position.MapId, [], [], [], route?.Waypoints.ToArray() ?? [], route is not null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("地图预览规划超时。");
        }
    }

    public CoordinateRoute? PlanTravelLeg(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null) =>
        reach == RouteArrival.Auctioneer.Radius && OrgrimmarAuctionRoute.NearCounter(start.MapId, destination)
            ? PlanArrival(start, destination, RouteArrival.Auctioneer, token, monsterObstacles)
            : PlanTravel(start, destination, reach, token, monsterObstacles, null);

    public CoordinateRoute? PlanArrival(RoutePosition start, HuntRoutePoint destination, RouteArrival arrival,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles = null, bool taxiLeg = false)
    {
        // Large area objectives and precision anchors have their own completion rules.
        if (arrival.Radius <= .85 || arrival.Radius > RouteArrival.Auctioneer.Radius)
            return PlanTravel(start, destination, arrival.Radius, token, monsterObstacles, null, taxiLeg);

        token.ThrowIfCancellationRequested();
        RadarSurfaceProbe? probe = null;
        var checkedPoints = new Dictionary<HuntRoutePoint, bool>();
        var map = LoadMap(start.MapId);
        // Adjacent NPCs can share a stand. Verify the same floor and line to the NPC
        // before moving to a different projected point beside a counter.
        if (!taxiLeg && monsterObstacles is null && arrival == RouteArrival.Ground((double)RouteArrival.MerchantInteractionReach))
        {
            try { if (Accept(start.Point)) return new(start.MapId, start.Point, [], 0); }
            catch (Exception error) when (IsNavigationFailure(error)) { LogFailure(start.MapId, error); }
        }
        var route = PlanTravel(start, destination, arrival.Radius, token, monsterObstacles, Accept, taxiLeg);
        if (route is null) return null;
        var end = route.Waypoints.LastOrDefault(route.Start);
        // A fixed route may reach this final check without loading the local terrain archive.
        try { if (!Accept(end)) return null; }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(start.MapId, error);
            return null;
        }
        var gap = RouteDistance(end, destination);
        if (gap > .85)
            logger.Info("hunt.navigation.expanded_arrival", new Dictionary<string, object?>
            {
                ["mapId"] = start.MapId, ["landingDistance"] = gap, ["arrivalRadius"] = arrival.Radius,
                ["landingHeightDelta"] = end.Z - destination.Z, ["checkedPoints"] = checkedPoints.Count,
                ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z
            });
        return route;

        bool Accept(HuntRoutePoint point)
        {
            token.ThrowIfCancellationRequested();
            var distance = RouteDistance(point, destination);
            if (!arrival.Contains(point, destination)) return false;
            if (distance <= .85) return true;
            // The follower may stop .85 yards before its planned endpoint.
            if (distance > arrival.Radius - .85) return false;
            if (checkedPoints.TryGetValue(point, out var safe)) return safe;
            if (!HandDrawnRadar.IsDirect(point, destination, map, _wallSettings) ||
                CrossesWallOnSlope(point, destination, map.Walls)) return checkedPoints[point] = false;
            if (OrgrimmarAuctionRoute.IsRecordedEndpoint(start.MapId, point, destination)) return true;
            if (probe is null)
            {
                var source = new WowMapGeometry(GetArchive(token), start.MapId);
                var center = RadarSurfaceProbe.ToMesh(destination);
                var pad = (float)arrival.Radius + 1;
                var geometry = source.Read(center.X - pad, center.Z - pad, center.X + pad, center.Z + pad, token);
                probe = new RadarSurfaceProbe(geometry).Around(center, pad, token);
            }
            return checkedPoints[point] = probe.SupportsArrival(point, destination,
                arrival == RouteArrival.RadarCoordinate, arrival == RouteArrival.Auctioneer);
        }
    }

    private CoordinateRoute? PlanTravel(RoutePosition start, HuntRoutePoint destination, double reach,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles, Func<HuntRoutePoint, bool>? acceptLanding, bool taxiLeg = false)
    {
        token.ThrowIfCancellationRequested();
        if (OrgrimmarInnRoute.TryCreate(start, destination) is { } ascent &&
            monsterObstacles?.Blocks(ascent) != true && AllowsFixedRoute(ascent))
        {
            logger.Info("hunt.navigation.orgrimmar_inn_to_flight", new Dictionary<string, object?>
            {
                ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
                ["waypoints"] = ascent.Waypoints.Count, ["length"] = ascent.Length, ["reach"] = reach
            });
            return ascent;
        }
        if (OrgrimmarAuctionRoute.TryCreate(start, destination, reach) is { } descent &&
            monsterObstacles?.Blocks(descent) != true && RespectWalls(descent, LoadMap(start.MapId)) is not null)
        {
            logger.Info("hunt.navigation.orgrimmar_auction_descent", new Dictionary<string, object?>
            {
                ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
                ["waypoints"] = descent.Waypoints.Count, ["length"] = descent.Length, ["reach"] = reach
            });
            return descent;
        }

        var distance = RouteDistance(start.Point, destination);
        // Prefer a local grid for short transfers before building cold mesh tiles.
        var preferDetailed = taxiLeg && CollisionWalkGrid.WithinDistance(start.Point, destination, CollisionWalkGrid.MaxTaxiDistance) ||
            Math.Abs(start.Point.Z - destination.Z) > 2.5m && distance <= LocalTravelDistance;
        var goalReach = Math.Max(0, reach - .85);
        // A nearby destination can require a long detour to reach its floor.
        var margins = new List<float>(6);
        var route = PlanRoute("travel", start, destination, token, goalReach, monsterObstacles, preferDetailed,
            retryDetailed: !preferDetailed && distance <= DetailedTravelDistance, expandDetailedArea: true,
            acceptLanding: acceptLanding, detailedMargins: margins, taxiLeg: taxiLeg);
        if (route is null) return PlanViaGroundPassages(start, destination, goalReach, token, monsterObstacles, acceptLanding);
        if (!taxiLeg && distance is > CollisionWalkGrid.MaxDistance and <= 2 * CollisionWalkGrid.MaxDistance &&
            route is { SmoothGround: not null, RecordedPassages: 0, JumpWaypoints.Count: 0 })
            route = RefineLongWalk(route, start, destination, goalReach, monsterObstacles, acceptLanding, token) ?? route;
        if (!route.DetailedGround) return route;

        // Keep verified stair crossings and jump points ahead of a newly available wide detour.
        if (distance <= LocalTravelDistance && margins.Count > 1)
            route = PlanViaGroundPassages(start, destination, goalReach, token, monsterObstacles, acceptLanding) ?? route;
        logger.Info("hunt.navigation.travel_detailed", new Dictionary<string, object?>
        {
            ["mapId"] = start.MapId, ["targetX"] = destination.X, ["targetY"] = destination.Y,
            ["targetZ"] = destination.Z, ["searchMargins"] = string.Join(",", margins),
            ["length"] = route.Length, ["waypointCount"] = route.Waypoints.Count, ["recordedPassages"] = route.RecordedPassages
        });
        return route;
    }

    // A long mesh corridor can contain an unwalkable corner even though both ends project.
    // Only replace it if two complete collision searches prove a connected alternative.
    private CoordinateRoute? RefineLongWalk(CoordinateRoute route, RoutePosition start, HuntRoutePoint goal,
        double reach, HuntMonsterObstacles? obstacles, Func<HuntRoutePoint, bool>? accept, CancellationToken token)
    {
        var trace = route.SmoothGround!.Open();
        var broken = false;
        var best = (double)CollisionWalkGrid.MaxDistance;
        HuntRoutePoint? middle = null;
        for (var i = route.SmoothGround.FirstSmoothLeg; i < route.Waypoints.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!route.IsPlannedLeg(i)) continue;
            var point = route.Waypoints[i];
            var previous = i == 0 ? start.Point : route.Waypoints[i - 1];
            if (!broken && (trace(previous, point) is not { } hit || Math.Abs(hit.End.Z - point.Z) > .69m))
                broken = true;
            var longest = Math.Max(RouteDistance(start.Point, point), RouteDistance(point, goal) + .85);
            if (longest > best || route.PreciseCorners.Contains(point)) continue;
            best = longest;
            middle = point;
        }
        if (!broken || middle is not { } via) return null;
        var first = PlanCollisionGrid(start, via, 0, IncludeWalls(start, [via], obstacles), token);
        if (first is not { SmoothGround: { } firstGround, Waypoints.Count: > 0 }) return null;
        var joint = first.Waypoints[^1];
        var next = start with { Point = joint };
        var last = PlanCollisionGrid(next, goal, reach, IncludeWalls(next, [goal], obstacles), token, acceptLanding: accept);
        if (last is not { SmoothGround: { } lastGround, StartCorrection: null, Waypoints.Count: > 0 }) return null;
        logger.Info("hunt.navigation.travel_split", new Dictionary<string, object?>
        {
            ["mapId"] = start.MapId, ["viaX"] = joint.X, ["viaY"] = joint.Y, ["viaZ"] = joint.Z,
            ["firstLength"] = first.Length, ["lastLength"] = last.Length
        });
        return first with
        {
            Waypoints = [.. first.Waypoints, .. last.Waypoints], PreciseCorners = [.. first.PreciseCorners, joint],
            Length = first.Length + last.Length, ProjectedGoal = last.ProjectedGoal, FinalReach = last.FinalReach,
            SmoothGround = new(() =>
            {
                var a = firstGround.Open();
                var b = lastGround.Open();
                return (from, to) => a(from, to) ?? b(from, to);
            }, obstacles?.ForSteering ?? HuntMonsterObstacles.Empty, AllowReplan: false)
        };
    }

    private CoordinateRoute? PlanViaGroundPassages(RoutePosition start, HuntRoutePoint destination, double goalReach,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles, Func<HuntRoutePoint, bool>? acceptLanding)
    {
        var passages = RecordedGroundPassage.ForMap(start.MapId);
        var candidates = passages.Where(passage => passage.Near(start.Point) || passage.Near(destination))
            .OrderBy(passage => RouteDistance(start.Point, passage.Start) + RouteDistance(passage.End, destination)).ToArray();
        if (candidates.Length == 0) return null;
        var map = LoadMap(start.MapId);
        var plans = new Dictionary<(HuntRoutePoint From, HuntRoutePoint To, double Reach), CoordinateRoute?>();
        return Connect(start, previous: null);

        CoordinateRoute? Connect(RoutePosition origin, RecordedGroundPassage? previous)
        {
            foreach (var passage in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (passage.Site == previous?.Site) continue;
                var approach = Leg(origin, passage.Start, .35);
                if (approach is null) continue;
                var afterPassage = origin with { Point = passage.End };
                var remaining = Leg(afterPassage, destination, goalReach) ??
                    (previous is null ? Connect(afterPassage, passage) : null);
                if (remaining is null) continue;

                var points = approach.Waypoints.ToList();
                if (points.LastOrDefault(origin.Point) != passage.Start) points.Add(passage.Start);
                var jump = passage.JumpOnLastStep ? points.Count + passage.Path.Length - 2 : -1;
                points.AddRange(passage.Path.Skip(1));
                var following = points.Count;
                points.AddRange(remaining.Waypoints);
                var route = new CoordinateRoute(start.MapId, origin.Point, points,
                    approach.Length + RouteDistance(approach.Waypoints.LastOrDefault(origin.Point), passage.Start) +
                        passage.Length + remaining.Length, approach.ThroughDoor || remaining.ThroughDoor)
                {
                    DetailedGround = true,
                    ProjectedGoal = remaining.ProjectedGoal,
                    CenteredCorners = [.. approach.CenteredCorners, .. remaining.CenteredCorners],
                    PreciseCorners = [.. approach.PreciseCorners, .. passage.Path, .. remaining.PreciseCorners],
                    RecordedPassages = 1 + remaining.RecordedPassages,
                    PlannedLegs = approach.PlannedIndices()
                        .Concat(remaining.PlannedIndices().Select(index => following + index)).ToHashSet(),
                    JumpWaypoints = jump < 0
                        ? remaining.JumpWaypoints.Select(index => index + following).ToArray()
                        : [jump, .. remaining.JumpWaypoints.Select(index => index + following)]
                };
                if (RespectWalls(route, map) is not null && monsterObstacles?.Blocks(route) != true) return route;
            }
            return null;
        }

        CoordinateRoute? Leg(RoutePosition from, HuntRoutePoint to, double reach)
        {
            if (RouteDistance(from.Point, to) <= .45) return new(from.MapId, from.Point, [], 0);
            var key = (from.Point, to, reach);
            if (plans.TryGetValue(key, out var cached)) return cached;
            var nearby = RouteDistance(from.Point, to) <= 160;
            var route = PlanRoute("travel", from, to, token, reach, monsterObstacles, nearby,
                acceptLanding: to == destination ? acceptLanding : null);
            if (route is not null && RouteDistance(route.Waypoints.LastOrDefault(from.Point), to) > Math.Max(.9, reach))
                route = null;
            plans[key] = route;
            return route;
        }
    }

    private static double RouteDistance(HuntRoutePoint first, HuntRoutePoint second) => PathRecordingBuffer.Distance(first, second);

    private CoordinateRoute? PlanRoute(string operation, RoutePosition start, HuntRoutePoint destination, CancellationToken token,
        double goalReach, HuntMonsterObstacles? monsterObstacles, bool tryDetailed = false, bool retryDetailed = false,
        bool expandDetailedArea = false, float? goalHeightTolerance = null, Func<HuntRoutePoint, bool>? acceptLanding = null,
        List<float>? detailedMargins = null, bool taxiLeg = false)
    {
        if (!taxiLeg) _otherTaxiGrid = null;
        PlanFailure? detailedFailure = null;
        // A short shop-to-shop trip may still have to leave both buildings and cross a plaza.
        var localTravel = operation == "travel" && !taxiLeg && expandDetailedArea &&
            RouteDistance(start.Point, destination) <= LocalTravelDistance;
        monsterObstacles = IncludeWalls(start, [destination], monsterObstacles, localTravel);
        var limit = taxiLeg ? CollisionWalkGrid.MaxTaxiDistance : CollisionWalkGrid.MaxDistance;
        var canUseGrid = CollisionWalkGrid.WithinDistance(start.Point, destination, limit) &&
            !RecordedGroundPassage.ForMap(start.MapId).Any(p => p.Near(start.Point) || p.Near(destination));
        if (tryDetailed && PlanDetailed() is { } detailed) return detailed;

        var planBudget = operation == "travel" ? TravelPlanBudget : HuntPlanBudget;
        var route = TryPlanRoute(start, destination, token, goalReach, monsterObstacles, false, planBudget, out var failure,
            goalHeightTolerance: goalHeightTolerance, acceptLanding: acceptLanding, smooth: AllowSmooth(), travelLeg: operation == "travel",
            recoverStart: canUseGrid && !tryDetailed ? RecoverStart : null);
        // A* may project the start onto an eroded edge farther than the probe can safely follow.
        // Resolve this while stationary, before publishing the surface to the movement loop.
        if (retryDetailed && route is { SmoothGround: null, ThroughDoor: false, RecordedPassages: 0,
            JumpWaypoints.Count: 0 } && AllowSmooth() && PlanDetailed() is { SmoothGround: not null } finer)
            return finer;
        if (route is null && retryDetailed && failure is not null &&
            (failure.Kind == "path_unavailable" || failure.Search?.GetValueOrDefault("outcome") is "PartialCorridor" ||
             failure.Kind == "budget_exhausted" && RouteDistance(start.Point, destination) <= CollisionWalkGrid.MaxDistance) &&
            PlanDetailed() is { } fallback)
            return fallback;
        if (failure is null || !CanLogFailure()) return route;

        logger.Warn("hunt.free.navigation_failed", new Dictionary<string, object?>
        {
            ["operation"] = operation, ["mapId"] = start.MapId,
            ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
            ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z,
            ["goalReach"] = goalReach,
            ["reason"] = failure.Reason, ["failureKind"] = failure.Kind, ["elapsedMs"] = failure.ElapsedMs,
            ["budgetMs"] = (int)planBudget.TotalMilliseconds, ["searchOutcome"] = failure.Search?.GetValueOrDefault("outcome"),
            ["testedTileCount"] = failure.Search?.GetValueOrDefault("testedTileCount"),
            ["corridorPolygons"] = failure.Search?.GetValueOrDefault("corridorPolygons"),
            ["detailedFailureKind"] = detailedFailure?.Kind, ["detailedReason"] = detailedFailure?.Reason,
            ["detailedElapsedMs"] = detailedFailure?.ElapsedMs,
            ["detailedBudgetMs"] = detailedFailure is null ? null : (int)DetailedPlanBudget.TotalMilliseconds,
            ["detailedSearchOutcome"] = detailedFailure?.Search?.GetValueOrDefault("outcome"),
            ["detailedSearchMargins"] = detailedMargins is { Count: > 0 } ? string.Join(",", detailedMargins) : null
        });
        return route;

        CoordinateRoute? RecoverStart()
        {
            return PlanCollisionGrid(start, destination, goalReach, monsterObstacles, token, verifyDeparture: true,
                acceptLanding: acceptLanding, localTravel: localTravel);
        }

        CoordinateRoute? PlanDetailed()
        {
            if (operation is "travel" or "start" && canUseGrid &&
                PlanCollisionGrid(start, destination, goalReach, monsterObstacles, token, acceptLanding: acceptLanding,
                    taxiLeg: taxiLeg, localTravel: localTravel) is { } gridRoute)
            {
                detailedMargins?.Add(_walkGrid?.Grid.SearchMargin ?? CollisionWalkGrid.Margin);
                return gridRoute;
            }
            return TryPlanRoute(start, destination, token, goalReach, monsterObstacles, true, DetailedPlanBudget, out detailedFailure,
                expandDetailedArea, goalHeightTolerance, acceptLanding, detailedMargins, AllowSmooth(), travelLeg: operation == "travel");
        }

        bool AllowSmooth() => SmoothNavigation && operation is "travel" or "start" or "near" or "loot";
    }

    private CoordinateRoute? PlanCollisionGrid(RoutePosition start, HuntRoutePoint destination, double goalReach,
        HuntMonsterObstacles? monsters, CancellationToken token, bool verifyDeparture = false,
        Func<HuntRoutePoint, bool>? acceptLanding = null, bool taxiLeg = false, bool localTravel = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        var watch = Stopwatch.StartNew();
        var result = "unreachable";
        var phase = "archive";
        long? gridReadyMs = null;
        int? gridMargin = null;
        var cached = false;
        int? restoredSteps = null;
        double? landingDistance = null;
        HuntRoutePoint? correction = null;
        float? departureZ = null;
        try
        {
            var archive = GetArchive(budget.Token);
            phase = "grid_build";
            var current = _walkGrid is { } active && active.Map == start.MapId ? active.Grid : null;
            var grid = current;
            CollisionWalkGrid BuildGrid(bool detour)
            {
                var source = new WowMapGeometry(archive, start.MapId);
                return new CollisionWalkGrid(start.Point, destination,
                    (x, y, x2, y2) => source.Read(x, y, x2, y2, budget.Token), budget.Token, taxiLeg, detour);
            }
            if (grid is null || !grid.Covers(start.Point) || !grid.Covers(destination))
            {
                if (taxiLeg && current is not null && _otherTaxiGrid is { } other &&
                    other.Covers(start.Point) && other.Covers(destination))
                {
                    grid = other;
                    cached = true;
                }
                else grid = BuildGrid(false);
                _otherTaxiGrid = taxiLeg ? current : null;
                _walkGrid = (start.MapId, grid);
            }
            else cached = true;
            CoordinateRoute? SearchGrid(CollisionWalkGrid surface)
            {
                gridReadyMs = watch.ElapsedMilliseconds;
                gridMargin = surface.SearchMargin;
                phase = "departure";
                restoredSteps = surface.RestoredStepCells;
                departureZ = surface.DepartureHeight(start.Point);
                if (departureZ is null)
                {
                    result = "start_unverified";
                    return null;
                }
                phase = "search";
                return surface.Search(start, destination, Math.Max(.5, goalReach), monsters, budget.Token, verifyDeparture, acceptLanding);
            }
            var route = SearchGrid(grid);
            // Expand only a failed local search. Both attempts share the four-second budget.
            if (route == null && departureZ.HasValue && localTravel && grid.SearchMargin < CollisionWalkGrid.DetourMargin)
            {
                cached = false;
                phase = "grid_build";
                grid = BuildGrid(true);
                _walkGrid = (start.MapId, grid);
                route = SearchGrid(grid);
            }
            if (route == null) return null;
            phase = "validation";
            correction = route.StartCorrection;
            var map = LoadMap(start.MapId);
            if (monsters?.Blocks(route) == true || monsters?.CoversDanger(route.Waypoints[^1]) == true ||
                RespectWalls(route, map) == null)
            {
                result = "blocked";
                return null;
            }
            result = "planned";
            if (SmoothNavigation)
            {
                var passage = PassageCheck(map, _wallSettings);
                route = route with { SmoothGround = new(() => (from, to) =>
                    grid.Trace(from, to, correction.HasValue && RouteDistance(start.Point, from) <= 5) is { } hit &&
                        passage(from, hit.End) ? hit : null,
                    monsters?.ForSteering ?? HuntMonsterObstacles.Empty, route.CanReplanGround) };
            }
            // Ordinary radar clicks allow .85 yd including the grid projection.
            var offset = RouteDistance(route.Waypoints[^1], destination);
            landingDistance = offset;
            return offset > goalReach ? route with { FinalReach = (decimal)(goalReach + .85 - offset) } : route;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            result = "timeout";
            return null;
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            result = error.Message;
            return null;
        }
        finally
        {
            logger.Info("hunt.navigation.collision_grid", new Dictionary<string, object?>
            {
                ["mapId"] = start.MapId, ["result"] = result, ["cached"] = cached,
                ["phase"] = phase, ["gridReadyMs"] = gridReadyMs, ["gridMargin"] = gridMargin,
                ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
                ["groundZ"] = departureZ, ["startHeightDelta"] = (float)start.Point.Z - departureZ,
                ["correctionX"] = correction?.X, ["correctionY"] = correction?.Y, ["correctionZ"] = correction?.Z,
                ["correctionDistance"] = correction is { } p ? RouteDistance(start.Point, p) : null,
                ["restoredStepCells"] = restoredSteps, ["landingDistance"] = landingDistance, ["goalReach"] = goalReach,
                ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z,
                ["elapsedMs"] = watch.ElapsedMilliseconds
            });
        }
    }

    private CoordinateRoute? TryPlanRoute(RoutePosition start, HuntRoutePoint destination, CancellationToken token, double goalReach,
        HuntMonsterObstacles? monsterObstacles, bool detailed, TimeSpan planBudget, out PlanFailure? failure, bool expandDetailedArea = false,
        float? goalHeightTolerance = null, Func<HuntRoutePoint, bool>? acceptLanding = null, List<float>? margins = null,
        bool smooth = false, Func<CoordinateRoute?>? recoverStart = null, bool travelLeg = false)
    {
        failure = null;
        IReadOnlyDictionary<string, object?>? lastSearch = null;
        var started = Stopwatch.GetTimestamp();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(planBudget);
        try
        {
            var map = LoadMap(start.MapId);
            var archive = GetArchive(budget.Token);
            var walls = PlanningWalls(map, destination.Z);
            // The mixed and all-fine searches share the original fallback deadline.
            if (detailed && expandDetailedArea && RouteDistance(start.Point, destination) > 2 * LocalTravelDistance)
            {
                try
                {
                    var mixed = Search(refineEndpoints: true);
                    logger.Info("hunt.navigation.mixed_ground", new Dictionary<string, object?>
                    {
                        ["mapId"] = start.MapId, ["length"] = mixed.Length, ["waypointCount"] = mixed.Waypoints.Count,
                        ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
                        ["targetX"] = destination.X, ["targetY"] = destination.Y, ["targetZ"] = destination.Z,
                        ["searchMargin"] = lastSearch?.GetValueOrDefault("searchMargin"),
                        ["elapsedMs"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds
                    });
                    return mixed;
                }
                catch (InvalidOperationException) when (lastSearch is not null)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    lastSearch = null;
                    margins?.Clear();
                }
            }
            return Search(refineEndpoints: false);

            CoordinateRoute Search(bool refineEndpoints)
            {
                var result = ClientGroundNavigation.Plan(archive, start, destination, budget.Token,
                    reportSearch: details => lastSearch = details, searchMargins: margins,
                    doors: doorOverrides ?? map.Doors, cache: cache, goalReach: goalReach,
                    acceptRoute: route => RespectWalls(route, map) is not null &&
                        acceptLanding?.Invoke(route.Waypoints.LastOrDefault(route.Start)) != false,
                    goalWalls: walls, monsterObstacles: monsterObstacles, detailed: detailed,
                    expandDetailedArea: expandDetailedArea, goalHeightTolerance: goalHeightTolerance, refineEndpoints: refineEndpoints,
                    smoothPassage: smooth ? PassageCheck(map, _wallSettings) : null, recoverStart: recoverStart,
                    checkStand: travelLeg ? acceptLanding : null);
                // Pursuit and loot can replace individual waypoints while walking.
                // Only travel retains a fixed, paired entrance and exit throughout.
                if (!travelLeg && result.ThroughDoor) result = result with { SmoothGround = null };
                if (smooth) logger.Info("route.smooth.prepared", new Dictionary<string, object?>
                {
                    ["mapId"] = result.MapId, ["length"] = result.Length, ["waypoints"] = result.Waypoints.Count,
                    ["resident"] = result.SmoothGround is not null, ["detailed"] = detailed, ["doors"] = result.ThroughDoor,
                    ["firstSmoothLeg"] = result.SmoothGround?.FirstSmoothLeg, ["doorExits"] = result.DoorExits,
                    ["tiles"] = lastSearch?.GetValueOrDefault("meshTileCount"),
                    ["built"] = lastSearch?.GetValueOrDefault("builtNavTiles"),
                    ["disk"] = lastSearch?.GetValueOrDefault("cachedNavTilesDisk"),
                    ["memory"] = lastSearch?.GetValueOrDefault("cachedNavTilesMemory"),
                    ["elapsedMs"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds
                });
                return result;
            }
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
        => PlanRecovery(start, goal, tried, token, monsterObstacles, sideStep: false);

    public CoordinateRoute? PlanStartRecovery(RoutePosition start, IReadOnlyCollection<HuntRoutePoint> tried,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles = null)
        => PlanRecovery(start, null, tried, token, monsterObstacles, sideStep: false, recoverStart: true);

    public CoordinateRoute? PlanBlockedSideStep(RoutePosition start, HuntRoutePoint blocked, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null, bool preferLeft = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try { return PlanRecovery(start, blocked, [], deadline.Token, monsterObstacles, sideStep: true, preferLeft: preferLeft); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { return null; }
    }

    private CoordinateRoute? PlanRecovery(RoutePosition start, HuntRoutePoint? goal, IReadOnlyCollection<HuntRoutePoint> tried,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles, bool sideStep, bool recoverStart = false, bool preferLeft = false)
    {
        try
        {
            var map = LoadMap(start.MapId);
            var recoveryMap = map with { Walls = PlanningWalls(map, start.Point.Z), Doors = doorOverrides?.ToArray() ?? map.Doors };
            var archive = GetArchive(token);
            return recoverStart
                ? ClientGroundNavigation.PlanStartRecovery(archive, start, tried, recoveryMap.Doors, IsClear, cache, token)
                : ClientGroundNavigation.PlanRecovery(archive, start, goal, tried, recoveryMap, IsClear, cache, token, sideStep, preferLeft);

            bool IsClear(HuntRoutePoint point) => monsterObstacles?.Blocks(start.Point, point) != true &&
                HandDrawnRadar.IsDirect(start.Point, point, map, _wallSettings);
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
            var recoveryAttempted = false;
            monsterObstacles = IncludeWalls(start, destinations, monsterObstacles);
            return ClientGroundNavigation.PlanLocal(GetArchive(token), start, destinations, projectGround, map.Doors, cache, token, monsterObstacles,
                    SmoothNavigation ? PassageCheck(map, _wallSettings) : null, Recover)
                .Select(route => route is null ? null : RespectWalls(route, map)).ToArray();

            CoordinateRoute? Recover(HuntRoutePoint goal)
            {
                if (RouteDistance(start.Point, goal) > CollisionWalkGrid.MaxDistance ||
                    RecordedGroundPassage.ForMap(start.MapId).Any(p => p.Near(start.Point) || p.Near(goal))) return null;
                // One grid build per batch, even when many pursuit candidates fail together.
                if (recoveryAttempted && (_walkGrid is not { } entry || entry.Map != start.MapId ||
                    !entry.Grid.Covers(start.Point) || !entry.Grid.Covers(goal))) return null;
                recoveryAttempted = true;
                return PlanCollisionGrid(start, goal, 0, monsterObstacles, token, verifyDeparture: true);
            }
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(start.MapId, error);
            return new CoordinateRoute?[destinations.Count];
        }
    }

    public CoordinateRoute RefineApproach(CoordinateRoute route, HuntMonsterObstacles monsters, CancellationToken token)
    {
        if (!SmoothNavigation) return route;
        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = ClientGroundNavigation.RefineApproach(route, monsters, () =>
                cache is null || _archive is null ? null :
                    ClientGroundNavigation.ResidentApproach(_archive, cache, route,
                        PassageCheck(LoadMap(route.MapId), _wallSettings), token), token);
            if (result != route)
                logger.Info("route.smooth.approach_refined", new Dictionary<string, object?>
                {
                    ["mapId"] = route.MapId, ["before"] = route.Waypoints.Count, ["after"] = result.Waypoints.Count,
                    ["detailed"] = result.DetailedGround, ["elapsedMs"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds
                });
            return result;
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(route.MapId, error);
            return route;
        }
    }

    private (uint Map, Vector3 Min, Vector3 Max, RadarSurfaceProbe Probe)? _shotArea;

    public bool HasClearShot(RoutePosition origin, CameraProjection? camera, HuntRoutePoint target, decimal height,
        CancellationToken token) => TraceShot(origin, camera, target, height, token) == AttackSight.Clear;

    public AttackSight CheckAttackSight(RoutePosition origin, HuntRoutePoint target, CancellationToken token) =>
        TraceShot(origin, null, target, MonsterSnapSettings.DefaultHeight, token);

    private AttackSight TraceShot(RoutePosition origin, CameraProjection? camera, HuntRoutePoint target, decimal height,
        CancellationToken token)
    {
        // Only mouse selection needs a second ray from the camera.
        var player = RadarSurfaceProbe.ToMesh(origin.Point) + Vector3.UnitY * 1.5f;
        var eye = camera is null ? player : new Vector3(camera.Eye.X, camera.Eye.Z, camera.Eye.Y);
        var aim = RadarSurfaceProbe.ToMesh(target) + Vector3.UnitY * Math.Max(.05f, (float)height);
        var min = Vector3.Min(eye, Vector3.Min(player, aim));
        var max = Vector3.Max(eye, Vector3.Max(player, aim));
        try
        {
            var archive = GetArchive(token);
            if (_shotArea is not { } area || area.Map != origin.MapId || min.X < area.Min.X ||
                min.Z < area.Min.Z || max.X > area.Max.X || max.Z > area.Max.Z)
            {
                // Bound the cache to one local area and reuse it across nearby candidates.
                var padding = new Vector3(24, 0, 24);
                var lower = min - padding;
                var upper = max + padding;
                var mesh = new WowMapGeometry(archive, origin.MapId).Read(lower.X, lower.Z, upper.X, upper.Z, token);
                if (mesh.Triangles.Count == 0) return AttackSight.Unavailable;
                area = (origin.MapId, lower, upper, new RadarSurfaceProbe(mesh));
                _shotArea = area;
            }
            return area.Probe.ClearShot(player, camera is null ? null : eye, aim) ? AttackSight.Clear : AttackSight.Blocked;
        }
        catch (Exception error) when (error is InvalidDataException || IsNavigationFailure(error))
        {
            LogFailure(origin.MapId, error);
            return AttackSight.Unavailable;
        }
    }

    public GroundTrace? OpenPursuitTrace(RoutePosition start, HuntRoutePoint target, CancellationToken token)
    {
        if (!SmoothNavigation) return null;
        try
        {
            return ClientGroundNavigation.OpenPursuitTrace(GetArchive(token), start, target, cache,
                PassageCheck(LoadMap(start.MapId), _wallSettings), token);
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(start.MapId, error);
            return null;
        }
    }

    public int FindDirect(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations, CancellationToken token)
    {
        if (destinations.Count == 0) return -1;
        try
        {
            var map = LoadMap(start.MapId);
            if (map.Walls.Length == 0 && _wallSettings.Segments.Count == 0)
                return ClientGroundNavigation.FindDirect(GetArchive(token), start, destinations, cache, token);
            var allowed = destinations.Select((point, index) => (Point: point, Index: index))
                .Where(candidate => HandDrawnRadar.IsDirect(start.Point, candidate.Point, map, _wallSettings)).ToArray();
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

    public EscapeStep? PlanEscape(RoutePosition start, HuntRoutePoint? goal, HuntEscape memory,
        HuntMonsterObstacles danger, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        var trace = new Dictionary<string, object?>
        {
            ["escapeId"] = memory.Id, ["attempt"] = memory.Attempt, ["mapId"] = start.MapId,
            ["start"] = start.Point, ["goal"] = goal, ["parent"] = memory.Parent,
            ["visited"] = memory.Count, ["depth"] = memory.Depth, ["failedDirections"] = memory.FailedDirections,
            ["circles"] = danger.Circles.Count, ["budgetMs"] = HuntPlanBudget.TotalMilliseconds
        };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(HuntPlanBudget);
        try
        {
            var map = LoadMap(start.MapId);
            var step = ClientGroundNavigation.PlanEscape(GetArchive(budget.Token), start, goal, memory,
                Clear, Connected, cache, budget.Token, trace);
            trace["result"] = step?.Kind.ToString() ?? "no_step";
            trace["step"] = step?.Point;
            trace["exit"] = step?.Exit;
            return step;

            bool Clear(HuntRoutePoint point)
            {
                var reason = danger.Blocks(start.Point, point) ? "circleBlocked" :
                    !HandDrawnRadar.IsDirect(start.Point, point, map, _wallSettings) ? "wallBlocked" : null;
                if (reason is null) return true;
                trace[reason] = trace.TryGetValue(reason, out var n) ? (int)n! + 1 : 1;
                return false;
            }

            bool Connected(HuntRoutePoint exit)
            {
                var from = start with { Point = exit };
                if (goal is { } center) return PlanStart(from, center, budget.Token, danger) is not null;
                return PlanLocal(from, [exit with { X = exit.X + 15 }, exit with { X = exit.X - 15 },
                    exit with { Y = exit.Y + 15 }, exit with { Y = exit.Y - 15 }], true, budget.Token, danger)
                    .Any(route => route is { Length: >= 10 });
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            trace["result"] = "budget_exhausted";
            return null;
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            trace["result"] = "navigation_error";
            trace["reason"] = error.Message;
            LogFailure(start.MapId, error);
            return null;
        }
        finally
        {
            trace.TryAdd("result", token.IsCancellationRequested ? "cancelled" : "exception");
            trace["elapsedMs"] = Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 1);
            logger.Info("hunt.escape.plan", trace);
        }
    }

    public bool IsOutsideWalkableGround(RoutePosition position, CancellationToken token)
    {
        try { return ClientGroundNavigation.IsOutsideWalkableGround(GetArchive(token), position, cache, token); }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(position.MapId, error);
            return false;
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

    private NavigationRadarMap LoadMap(uint mapId) => BuiltInRadarWalls.Merge(
        radar?.Load(mapId) ?? new(mapId, WowNavigationMaps.DataBuild.Revision, [], []), obstacles.Enabled);

    // Use the existing temporary A* exclusion volumes, never mutate shared mesh tiles.
    // Keep the exact segment checks as the final authority on both paths and steering.
    private HuntMonsterObstacles? IncludeWalls(RoutePosition start, IReadOnlyList<HuntRoutePoint> goals,
        HuntMonsterObstacles? existing, bool localTravel = false)
    {
        var walls = LoadMap(start.MapId).Walls;
        if (walls.Length == 0) return existing;
        var minX = start.Point.X;
        var maxX = minX;
        var minY = start.Point.Y;
        var maxY = minY;
        foreach (var p in goals)
        {
            minX = Math.Min(minX, p.X);
            maxX = Math.Max(maxX, p.X);
            minY = Math.Min(minY, p.Y);
            maxY = Math.Max(maxY, p.Y);
        }
        var margin = (localTravel ? CollisionWalkGrid.DetourMargin : CollisionWalkGrid.Margin) + 2;
        List<HuntMonsterCircle> volumes = [];
        foreach (var wall in walls)
        {
            var a = wall.Start;
            var b = wall.End;
            if (Math.Max(a.X, b.X) < minX - margin || Math.Min(a.X, b.X) > maxX + margin ||
                Math.Max(a.Y, b.Y) < minY - margin || Math.Min(a.Y, b.Y) > maxY + margin) continue;
            var count = Math.Max(1, (int)Math.Ceiling(RouteDistance(a, b) / .65));
            for (int i = 0; i <= count; i++)
            {
                var t = (decimal)i / count;
                var x = a.X + (b.X - a.X) * t;
                var y = a.Y + (b.Y - a.Y) * t;
                if (x < minX - margin || x > maxX + margin || y < minY - margin || y > maxY + margin) continue;
                volumes.Add(new(new(x, y, a.Z + (b.Z - a.Z) * t), 1.1m, 1.75m, false));
            }
        }
        return volumes.Count == 0 ? existing : (existing ?? HuntMonsterObstacles.Empty).WithWallMargins(volumes);
    }

    private void ReleaseArchive()
    {
        _shotArea = null;
        _walkGrid = null;
        _otherTaxiGrid = null;
        var archive = _archive;
        _archive = null;
        _directory = null;
        archive?.Dispose();
    }

    public bool AllowsFixedRoute(CoordinateRoute route) =>
        RespectWalls(route, LoadMap(route.MapId)) is not null;

    private static Func<HuntRoutePoint, HuntRoutePoint, bool> PassageCheck(NavigationRadarMap map, ObstacleSettings settings) =>
        !settings.Enabled ? static (_, _) => true :
            (from, to) => HandDrawnRadar.IsDirect(from, to, map, settings) && !CrossesWallOnSlope(from, to, map.Walls);

    private CoordinateRoute? RespectWalls(CoordinateRoute route, NavigationRadarMap map)
    {
        if (map.Walls.Length == 0 && _wallSettings.Segments.Count == 0) return route;
        var prior = route.Start;
        foreach (var point in route.Waypoints)
        {
            if (!HandDrawnRadar.IsDirect(prior, point, map, _wallSettings) ||
                CrossesWallOnSlope(prior, point, map.Walls)) return null;
            prior = point;
        }
        return route;
    }

    // A single mesh segment can span a staircase. Also check the floor at the crossing.
    private static bool CrossesWallOnSlope(HuntRoutePoint start, HuntRoutePoint end, RadarWall[] walls)
    {
        if (walls.Length == 0 || start.Z == end.Z) return false;
        var from = new RadarPoint((double)start.X, (double)start.Y);
        var to = new RadarPoint((double)end.X, (double)end.Y);
        var length = from.DistanceTo(to);
        if (length <= RadarGeometry.CoordinateTolerance) return false;
        var direction = new RadarPoint((to.X - from.X) / length, (to.Y - from.Y) / length);
        foreach (var wall in walls)
        {
            if (wall.IsOnFloor(start.Z)) continue;
            var segment = new RadarObstacleSegment
            {
                Start = new((double)wall.Start.X, (double)wall.Start.Y),
                End = new((double)wall.End.X, (double)wall.End.Y)
            };
            if (RadarGeometry.TryRayIntersectionDistance(from, direction, segment, out var distance) &&
                distance <= length && wall.IsOnFloor(start.Z + (end.Z - start.Z) * (decimal)(distance / length)))
                return true;
        }
        return false;
    }

    private RadarWall[] PlanningWalls(NavigationRadarMap map, decimal floor) => obstacles.Enabled
        ? [.. map.Walls, .. obstacles.Segments.Select(s => new RadarWall(new(s.X1, s.Y1, floor), new(s.X2, s.Y2, floor)))]
        : map.Walls;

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
