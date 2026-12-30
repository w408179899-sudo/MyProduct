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
            if (StormwindMageTower.NeedsPortal(position, goal, serviceArrival))
            {
                var upper = navigation.PlanTowerEntrance(position, deadline.Token);
                return new(position.MapId, [], [], [], upper?.Waypoints.ToArray() ?? [], false);
            }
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
        CancellationToken token, HuntMonsterObstacles? monsterObstacles = null, bool taxiLeg = false) =>
        PlanArrivalCore(start, destination, arrival, token, monsterObstacles, taxiLeg, citySearch: false);

    public CoordinateRoute? PlanCityArrival(RoutePosition start, HuntRoutePoint destination, RouteArrival arrival,
        HuntMonsterObstacles? avoid, CancellationToken token)
    {
        // Reserve time for the built-in route without swallowing a worker stop.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(38));
        using var smooth = SmoothNavigation ? null :
            new DmaHuntNavigation(readDirectory, radar, obstacles, cache, logger, doorOverrides) { SmoothNavigation = true };
        try
        {
            var route = (smooth ?? this).PlanArrivalCore(start, destination, arrival, budget.Token, avoid, false, citySearch: true);
            return route is { SmoothGround: not null, SupportsSmoothGround: true } ? route : null;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(start.MapId, error);
            return null;
        }
    }

    private CoordinateRoute? PlanArrivalCore(RoutePosition start, HuntRoutePoint destination, RouteArrival arrival,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles, bool taxiLeg, bool citySearch)
    {
        // Large area objectives and precision anchors have their own completion rules.
        if (arrival.Radius <= .85 || arrival.Radius > RouteArrival.Auctioneer.Radius)
            return PlanTravel(start, destination, arrival.Radius, token, monsterObstacles, null, taxiLeg);

        token.ThrowIfCancellationRequested();
        var city = StormwindMaintenance.Route;
        var stormwindCounter = arrival == RouteArrival.Auctioneer && start.MapId == city.MapId &&
            RouteDistance(destination, city.Auction.Position!.Value) <= 1;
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
        // Hilton stands behind the counter. Join the recorded mailbox-to-hall leg on its own floor.
        var route = !citySearch && stormwindCounter && (RouteDistance(start.Point, city.Flight) <= 30 ||
            city.Legs[2].Approach.Any(p => Math.Abs(start.Point.Z - p.Z) <= 1.5m && RouteDistance(start.Point, p) <= 12))
            ? city.PlanFixed(start, city.Auction.Position!.Value, this, monsterObstacles, token)
            : null;
        if (start.MapId == 0 && TryCounterStand(destination, arrival) is { } stand)
        {
            var approach = RouteDistance(start.Point, stand) <= .15
                ? new CoordinateRoute(start.MapId, start.Point, [], 0)
                : arrival == RouteArrival.Auctioneer
                ? PlanTravel(start, stand, .85, token, monsterObstacles, null, taxiLeg)
                : PlanCollisionGrid(start, stand, .5, IncludeWalls(start, [stand], monsterObstacles), token,
                    acceptLanding: point => RouteDistance(point, stand) <= .15);
            var endPoint = approach?.Waypoints.LastOrDefault(start.Point) ?? start.Point;
            var margin = arrival.Radius - RouteDistance(endPoint, destination);
            if (approach is not null && margin >= .12 && RouteDistance(endPoint, stand) <= .85 &&
                arrival.Contains(endPoint, destination) && HandDrawnRadar.IsDirect(endPoint, destination, map, _wallSettings) &&
                !CrossesWallOnSlope(endPoint, destination, map.Walls))
            {
                var geometry = new WowMapGeometry(GetArchive(token), start.MapId, cache);
                var x = (float)destination.X;
                var y = (float)destination.Y;
                var counter = new RadarSurfaceProbe(geometry.Read(x - 8, y - 8, x + 8, y + 8, token));
                var eye = System.Numerics.Vector3.UnitY * 1.45f;
                if (counter.ClearShot(RadarSurfaceProbe.ToMesh(endPoint) + eye, null, RadarSurfaceProbe.ToMesh(destination) + eye))
                    return approach with { FinalReach = (decimal)Math.Min(.85, margin) };
            }
        }
        if (start.MapId == 0 && !taxiLeg && RouteDistance(start.Point, city.Flight) < 30 &&
            arrival is { Radius: 4 or 1.15, MaxHeight: 2.5m } &&
            destination is { X: >= -9150 and <= -8100, Y: >= 200 and <= 1800, Z: >= 80 and <= 150 } &&
            StormwindService(start, destination, arrival, monsterObstacles, token, p => CheckStand(p, .2)) is { } service)
            return service;
        route ??= PlanTravel(start, destination, arrival.Radius, token, monsterObstacles, Accept, taxiLeg, citySearch);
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

        bool Accept(HuntRoutePoint point) => CheckStand(point, .85);

        bool CheckStand(HuntRoutePoint point, double reserve)
        {
            token.ThrowIfCancellationRequested();
            var distance = RouteDistance(point, destination);
            if (!arrival.Contains(point, destination)) return false;
            if (distance <= .85) return true;
            // The follower may stop .85 yards before its planned endpoint.
            if (distance > arrival.Radius - reserve) return false;
            if (checkedPoints.TryGetValue(point, out var safe)) return safe;
            if (!HandDrawnRadar.IsDirect(point, destination, map, _wallSettings) ||
                CrossesWallOnSlope(point, destination, map.Walls)) return checkedPoints[point] = false;
            if (OrgrimmarAuctionRoute.IsRecordedEndpoint(start.MapId, point, destination)) return true;
            if (stormwindCounter && point == city.Legs[2].Approach[^1]) return true;
            if (probe is null)
            {
                var source = new WowMapGeometry(GetArchive(token), start.MapId, cache);
                var center = RadarSurfaceProbe.ToMesh(destination);
                var pad = (float)arrival.Radius + 1;
                var geometry = source.Read(center.X - pad, center.Z - pad, center.X + pad, center.Z + pad, token);
                probe = new RadarSurfaceProbe(geometry).Around(center, pad, token);
            }
            var supported = probe.SupportsArrival(point, destination,
                arrival == RouteArrival.RadarCoordinate, arrival == RouteArrival.Auctioneer);
            if (!supported && reserve == .2 && arrival.Radius == 4 &&
                (Math.Abs(point.Z - destination.Z) <= .5m ||
                 TryCounterStand(destination, arrival) is { } known && RouteDistance(known, point) < .15))
            {
                var eye = Vector3.UnitY * 1.45f;
                var npc = RadarSurfaceProbe.ToMesh(destination);
                supported = probe.FindFloor(npc, .5f, out _) &&
                    probe.ClearShot(RadarSurfaceProbe.ToMesh(point) + eye, null, npc + eye);
            }
            return checkedPoints[point] = supported;
        }
    }

    internal CoordinateRoute? PlanTowerEntrance(RoutePosition start, CancellationToken token)
    {
        var route = StormwindService(start, StormwindMageTower.Entrance, RouteArrival.Ground(1.15),
            null, token, p => StormwindMageTower.InTrigger(p, .85m));
        return route != null && StormwindMageTower.InTrigger(route.Waypoints[^1], route.FinalReach) ? route : null;
    }

    private CoordinateRoute? StormwindService(RoutePosition start, HuntRoutePoint goal, RouteArrival arrival,
        HuntMonsterObstacles? obstacles, CancellationToken token, Func<HuntRoutePoint, bool> accept)
    {
        HuntRoutePoint oldTown = new(-8747, 569, 98);
        HuntRoutePoint canal = new(-8843, 711, 97);
        HuntRoutePoint square = new(-8718, 729, 99);
        HuntRoutePoint[] via = goal switch
        {
            { X: > -8500, Y: < 660 } => [oldTown, new(-8558, 516, 100)],
            { X: > -8500 } => [square, new(-8501, 661, 100)],
            { Y: < 530, X: > -8810 } => [oldTown],
            { Y: > 950, X: > -8820 } => [square, new(-8724, 926, 101)],
            { Y: > 760, X: > -8810 } => [square],
            { Y: > 920 } => [canal, new(-8901, 912, 111)],
            { Y: > 770 } => [canal],
            _ => []
        };
        return PlanGridLegs(start, via, goal, arrival.Radius, .2, obstacles, token, accept);
    }

    private CoordinateRoute? PlanGridLegs(RoutePosition start, HuntRoutePoint[] via, HuntRoutePoint goal,
        double radius, double reserve, HuntMonsterObstacles? obstacles, CancellationToken token,
        Func<HuntRoutePoint, bool>? accept)
    {
        var current = start;
        var legs = new List<CoordinateRoute>();
        for (var i = 0; i <= via.Length; i++)
        {
            var final = i == via.Length;
            var stop = final ? goal : via[i];
            var leg = PlanCollisionGrid(current, stop, final ? radius - reserve : 4,
                IncludeWalls(current, [stop], obstacles), token, acceptLanding: final ? accept : _ => true);
            if (leg is null || !final && leg.ThroughDoor || legs.Count > 0 && leg.StartCorrection.HasValue) return null;
            legs.Add(leg);
            current = current with { Point = leg.Waypoints[^1] };
        }
        var margin = radius - RouteDistance(current.Point, goal);
        if (margin < reserve - .01 || accept?.Invoke(current.Point) == false) return null;
        return legs[0] with
        {
            Waypoints = legs.SelectMany(l => l.Waypoints).ToArray(),
            ThroughDoor = legs[^1].ThroughDoor,
            DoorExits = legs[^1].DoorExits.Select(i => i + legs.SkipLast(1).Sum(l => l.Waypoints.Count)).ToArray(),
            PreciseCorners = [.. legs.SelectMany(l => l.PreciseCorners), .. legs.Skip(1).Select(l => l.Start)],
            Length = legs.Sum(l => l.Length), ProjectedGoal = current.Point,
            FinalReach = Math.Min(.85m, (decimal)margin),
            SmoothGround = legs.Any(l => l.SmoothGround is null) ? null : new(() =>
            {
                var traces = legs.Select(l => l.SmoothGround!.Open()).ToArray();
                return (from, to) =>
                {
                    foreach (var trace in traces)
                        if (trace(from, to) is { } hit) return hit;
                    return null;
                };
            }, obstacles?.ForSteering ?? HuntMonsterObstacles.Empty, AllowReplan: false)
        };
    }

    private CoordinateRoute? PlanTravel(RoutePosition start, HuntRoutePoint destination, double reach,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles, Func<HuntRoutePoint, bool>? acceptLanding,
        bool taxiLeg = false, bool citySearch = false)
    {
        token.ThrowIfCancellationRequested();
        if (!citySearch && OrgrimmarInnRoute.TryCreate(start, destination) is { } ascent &&
            monsterObstacles?.Blocks(ascent) != true && AllowsFixedRoute(ascent))
        {
            logger.Info("hunt.navigation.orgrimmar_inn_to_flight", new Dictionary<string, object?>
            {
                ["startX"] = start.Point.X, ["startY"] = start.Point.Y, ["startZ"] = start.Point.Z,
                ["waypoints"] = ascent.Waypoints.Count, ["length"] = ascent.Length, ["reach"] = reach
            });
            return ascent;
        }
        if (!citySearch && OrgrimmarAuctionRoute.TryCreate(start, destination, reach) is { } descent &&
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
        // Long-range mesh searches can stop inside the auction hall. Use the gate
        // and the bends of the mountain road only as search targets.
        // Each grid starts at the preceding leg's actual landing, including its height.
        static bool AtHall(HuntRoutePoint p) => p.Z is > 490 and < 515 &&
            CollisionWalkGrid.WithinDistance(p, IronforgeMaintenance.Auction.Position!.Value, 90);
        static bool BelowPass(HuntRoutePoint p) => p is { Z: > 370 and < 420, Y: < -715 } &&
            CollisionWalkGrid.WithinDistance(p, new(-5339, -711, 393), 300);
        if (start.MapId == 0 && reach is >= 1.4 and <= 7 && distance > CollisionWalkGrid.MaxDistance &&
            (AtHall(start.Point) && BelowPass(destination) || BelowPass(start.Point) && AtHall(destination)))
        {
            HuntRoutePoint[] bends = [new(-5063, -783, 494), new(-5192, -746, 447.6m),
                new(-5264, -524, 388), new(-5339, -711, 393)];
            var returning = AtHall(destination);
            if (returning) Array.Reverse(bends);
            if (PlanGridLegs(start, bends, destination, reach, .85, monsterObstacles, token, acceptLanding) is { } road)
            {
                logger.Info(returning ? "hunt.navigation.ironforge_return" : "hunt.navigation.ironforge_exit",
                    new Dictionary<string, object?> { ["length"] = road.Length, ["waypointCount"] = road.Waypoints.Count });
                return road;
            }
        }
        // Prefer a local grid for short transfers before building cold mesh tiles.
        // In Ironforge the coarse mesh can expand hundreds of tiles without connecting
        // the shop stairs. Give the fine search time to load cold tiles first.
        var ironforge = citySearch && start.MapId == 0 && IronforgeMaintenance.GunRoute.InCity(start.Point);
        var preferDetailed = ironforge || taxiLeg && CollisionWalkGrid.WithinDistance(start.Point, destination, CollisionWalkGrid.MaxTaxiDistance) ||
            Math.Abs(start.Point.Z - destination.Z) > 2.5m && distance <= LocalTravelDistance;
        var goalReach = Math.Max(0, reach - .85);
        // A nearby destination can require a long detour to reach its floor.
        var margins = new List<float>(6);
        var route = PlanRoute("travel", start, destination, token, goalReach, monsterObstacles, preferDetailed,
            retryDetailed: !preferDetailed && distance <= DetailedTravelDistance, expandDetailedArea: true,
            acceptLanding: acceptLanding, detailedMargins: margins, taxiLeg: taxiLeg,
            detailedBudget: ironforge ? TimeSpan.FromSeconds(35) : null);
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
        List<float>? detailedMargins = null, bool taxiLeg = false, TimeSpan? detailedBudget = null)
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
            ["detailedBudgetMs"] = detailedFailure is null ? null : (int)(detailedBudget ?? DetailedPlanBudget).TotalMilliseconds,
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
            return TryPlanRoute(start, destination, token, goalReach, monsterObstacles, true, detailedBudget ?? DetailedPlanBudget, out detailedFailure,
                expandDetailedArea, goalHeightTolerance, acceptLanding, detailedMargins, AllowSmooth(), travelLeg: operation == "travel");
        }

        bool AllowSmooth() => SmoothNavigation && operation is "travel" or "start" or "near" or "loot" or "corpse";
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
                if (cache?.IsPrepared(archive, start.MapId) == true)
                {
                    phase = "grid_load";
                    var prepared = cache.LoadCollision(archive, start.MapId, start.Point, destination, taxiLeg, detour, budget.Token);
                    cached = true;
                    return prepared;
                }
                var source = new WowMapGeometry(archive, start.MapId, cache);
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
                var path = surface.Search(start, destination, Math.Max(.5, goalReach), monsters, budget.Token,
                    verifyDeparture, acceptLanding);
                return path ?? (start.MapId == 0 && !verifyDeparture
                    ? StormwindShopThreshold(surface, start, destination, goalReach, monsters, budget.Token, acceptLanding)
                    : null);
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
            if (SmoothNavigation && !route.ThroughDoor)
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

    // Surveyed floor positions outside the Stormwind counters, keyed by NPC position.
    private static HuntRoutePoint? TryCounterStand(HuntRoutePoint destination, RouteArrival arrival)
    {
        if (arrival == RouteArrival.Auctioneer && RouteDistance(destination, new(-8821.531m, 659.8862m, 97.38125m)) <= .5)
            return new(-8820.857m, 664.2889m, 95.4257m);
        if (arrival != RouteArrival.Ground(4)) return null;
        if (RouteDistance(destination, new(-8741.680m, 1095.500m, 93.796m)) <= .5)
            return new(-8739.601m, 1093.6m, 92.5461m);
        if (RouteDistance(destination, new(-8931.233m, 605.8006m, 99.52338m)) <= .5)
            return new(-8928m, 607.6m, 99.52264m);
        if (RouteDistance(destination, new(-8935.272m, 613.1346m, 99.52325m)) <= .5)
            return new(-8932m, 615.2m, 99.52264m);
        if (RouteDistance(destination, new(-8939.276m, 620.5379m, 99.52312m)) <= .5)
            return new(-8936m, 622.4m, 99.52264m);
        return null;
    }

    private CoordinateRoute? StormwindShopThreshold(CollisionWalkGrid grid, RoutePosition start,
        HuntRoutePoint destination, double reach, HuntMonsterObstacles? obstacles, CancellationToken token,
        Func<HuntRoutePoint, bool>? acceptLanding)
    {
        // The shop threshold spans one missing grid column. Check the actual floor and
        // headroom before joining the two independent walks, in either direction.
        HuntRoutePoint outside = new(-8796m, 760m, 96.95844m);
        HuntRoutePoint inside = new(-8796m, 760.8m, 96.28781m);
        if (destination is { X: > -8400 and < -8380, Y: > 680 and < 700 })
        {
            outside = new(-8402.8m, 682.4m, 95.28661m);
            inside = new(-8402.4m, 682.8m, 95.961624m);
        }
        else if (destination is { X: > -9100 and < -9030, Y: > 820 and < 860 })
        {
            outside = new(-9024.525m, 836.8986m, 105.6183m);
            inside = new(-9025.726m, 838.4985m, 107.0678m);
        }
        else if (Math.Min(RouteDistance(start.Point, inside), RouteDistance(destination, inside)) > 15) return null;
        if (!grid.Covers(outside) || !grid.Covers(inside)) return null;
        var geometry = new WowMapGeometry(GetArchive(token), start.MapId, cache);
        var x = (float)outside.X;
        var y = (float)outside.Y;
        var probe = new RadarSurfaceProbe(geometry.Read(x - 5, y - 5, x + 5, y + 5, token));
        if (!probe.Check(new(outside, inside), checkSideSupport: true, allowDoorThreshold: true)) return null;
        if (RouteDistance(start.Point, inside) < 15 && RouteDistance(start.Point, inside) < RouteDistance(destination, inside))
            (inside, outside) = (outside, inside);
        var approach = grid.Search(start, outside, .35, obstacles, token);
        if (approach is null || grid.Trace(approach.Waypoints[^1], outside) is null) return null;
        var exit = grid.Search(start with { Point = inside }, destination, Math.Max(.5, reach), obstacles,
            token, acceptLanding: acceptLanding);
        if (exit is null) return null;
        var approachEnd = approach.Waypoints[^1];
        IReadOnlyList<HuntRoutePoint> entry = approachEnd == outside ? approach.Waypoints : [.. approach.Waypoints, outside];
        return new(start.MapId, start.Point, [.. entry, inside, .. exit.Waypoints],
            approach.Length + RouteDistance(approachEnd, outside) + RouteDistance(outside, inside) + exit.Length, true)
        {
            DetailedGround = true, ProjectedGoal = exit.ProjectedGoal, StartCorrection = approach.StartCorrection,
            PreciseCorners = [.. approach.PreciseCorners, outside, inside], DoorExits = [entry.Count]
        };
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
        return PlanLocalCore(start,destinations,projectGround,token,monsterObstacles,SmoothNavigation);
    }

    public IReadOnlyList<CoordinateRoute?> PlanFlight(RoutePosition start,IReadOnlyList<HuntRoutePoint> goals,
        CancellationToken token,HuntMonsterObstacles obstacles) => PlanLocalCore(start,goals,true,token,obstacles,true);

    private IReadOnlyList<CoordinateRoute?> PlanLocalCore(RoutePosition start,IReadOnlyList<HuntRoutePoint> destinations,
        bool projectGround,CancellationToken token,HuntMonsterObstacles? monsterObstacles,bool smooth)
    {
        if (destinations.Count == 0) return [];
        try
        {
            var map = LoadMap(start.MapId);
            var recoveryAttempted = false;
            monsterObstacles = IncludeWalls(start, destinations, monsterObstacles);
            return ClientGroundNavigation.PlanLocal(GetArchive(token), start, destinations, projectGround, map.Doors, cache, token, monsterObstacles,
                    smooth ? PassageCheck(map, _wallSettings) : null, Recover)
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
                var mesh = new WowMapGeometry(archive, origin.MapId, cache).Read(lower.X, lower.Z, upper.X, upper.Z, token);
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
                Clear, cache, budget.Token, trace);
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

    public SmoothGround? PrepareFixedGround(CoordinateRoute route, HuntMonsterObstacles? obstacles, CancellationToken token)
    {
        try
        {
            return ClientGroundNavigation.PrepareFixedGround(GetArchive(token), route, cache,
                PassageCheck(LoadMap(route.MapId), _wallSettings), obstacles, token);
        }
        catch (Exception error) when (IsNavigationFailure(error))
        {
            LogFailure(route.MapId, error);
            return null;
        }
    }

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
        error is IOException or InvalidDataException or InvalidOperationException or ArgumentException or UnauthorizedAccessException;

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
