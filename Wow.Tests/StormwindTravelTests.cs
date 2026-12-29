using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Application.Hunting;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class StormwindTravelTests
{
    internal static void SkipAuctionReturn()
    {
        var navigation = new HuntTests.FakeHuntNavigation
        {
            MaintenanceLeg = (_, _, _) => throw new InvalidOperationException("商人返程不应接回拍卖行路线")
        };
        foreach (var city in new[] { StormwindMaintenance.Route, IronforgeMaintenance.GunRoute,
            IronforgeMaintenance.BowRoute, OrgrimmarMaintenance.Route })
        {
            var start = new RoutePosition(city.MapId, city.Legs[0].Approach[^1], DateTimeOffset.UtcNow);
            var path = city.Plan(start, city.Flight, navigation, null, default, fromMerchant: true);
            if (path is null || !RouteArrival.FlightMaster.Contains(path.Waypoints[^1], city.Flight) ||
                path.Waypoints.Any(p => RouteArrival.Auctioneer.Contains(p, city.Auction.Position!.Value) ||
                    RouteArrival.Ground(3).Contains(p, city.Mail)) ||
                city.TowerJump is not null && path.JumpWaypoints.Count != 1)
                throw new InvalidOperationException($"{city.Key} 跳过拍卖后应从商店返回飞行师");
        }
    }

    internal static void Ironforge()
    {
        var manual = StormwindMaintenance.Merchant;
        var saved = MaintenanceNpcSettings.From(new MaintenanceSettings
            { FixedCity = "Ironforge", CleanupNpc = manual, UseCityHearthstone = true }).Normalize().ApplyTo(new());
        var nav = new HuntTests.FakeHuntNavigation
        {
            MaintenanceLeg = (_, _, _) => throw new InvalidOperationException("固定整备路段不应重新规划。")
        };
        foreach (var (subclass, entry) in new[] { (3u, 5123u), (2u, 5122u), (18u, 5122u) })
        {
            var resolved = CityRoute.Resolve(saved, new(default, 123, 2, subclass));
            var city = resolved.City ?? throw new InvalidOperationException();
            if (!saved.UseCityHearthstone || saved.CleanupNpc != manual || city.Merchant.EntryId != entry ||
                resolved.CleanupNpc != city.Merchant || resolved.RepairNpc != city.Merchant ||
                resolved.ArrowNpc != city.Merchant || resolved.AuctionNpc is not null ||
                city.MailEntry != 650593 || CityRoute.Find(city.Key, entry) != city)
                throw new InvalidOperationException("铁炉堡应按枪、弓和弩分配商人，保留手工绑定。");
            var start = new RoutePosition(0, city.Flight, DateTimeOffset.UnixEpoch);
            var inn = start with { Point = new(-4840.232m, -860.3801m, 501.9138m) };
            var fromInn = city.Plan(inn, city.Merchant.Position!.Value, nav, null, default, fromInn: true);
            if (!city.DirectFromHearthstone(true, inn) || fromInn is null ||
                fromInn.Waypoints[^1] != city.Legs[0].Approach[^1] || fromInn.Waypoints[0].Y != -870.666m)
                throw new InvalidOperationException("铁炉堡旅店路线必须先出门，再接入正确楼层。");
            var holidayObstacle = HuntMonsterObstacles.Empty.WithForecasts([new(new(-4924m, -984.4m, 501.45m), 4, 2, false)]);
            foreach (var (goal, arrival) in new[] { (city.Merchant.Position!.Value, RouteArrival.Ground((double)RouteArrival.MerchantInteractionReach)),
                (city.Mail, RouteArrival.Ground(3)), (city.Auction.Position!.Value, RouteArrival.Auctioneer),
                (city.Flight, RouteArrival.FlightMaster) })
            {
                var leg = city.Plan(start, goal, nav, holidayObstacle, default);
                if (leg is not { Waypoints.Count: > 0 } || !arrival.Contains(leg.Waypoints[^1], goal) ||
                    leg.Waypoints.Prepend(start.Point).Zip(leg.Waypoints, PathRecordingBuffer.Distance).Any(d => d > 32) ||
                    city.Plan(start with { MapId = 1 }, goal, nav, null, default) is not null)
                    throw new InvalidOperationException($"铁炉堡固定路线衔接失败 {entry} {goal}");
                start = start with { Point = leg.Waypoints[^1] };
            }
        }
    }

    internal static void CityFlights()
    {
        var navigation = new HuntTests.FakeHuntNavigation();
        var field = new HuntRoutePoint(-10430.687m, 875.247m, 44.48m);
        var master = StormwindMaintenance.Flight;
        PointTaxiRoute? Choose(HuntRoutePoint from, HuntRoutePoint to, string purpose) =>
            PointTaxiRoute.Choose(navigation, new(0, from, DateTimeOffset.UnixEpoch), to, RouteArrival.Ground(2.25),
                5000, null, HuntMonsterObstacles.Empty, default, out _, purpose: purpose);
        if (Choose(field, master, "city_in") is not { From.EntryId: 523, To.EntryId: 352 } ||
            Choose(field, IronforgeMaintenance.Flight, "city_in") is not { From.EntryId: 523, To.EntryId: 1573 } ||
            Choose(IronforgeMaintenance.Flight, field, "city_out") is not { From.EntryId: 1573, To.EntryId: 523 } ||
            Choose(master, field, "city_out") is not { From.EntryId: 352, To.EntryId: 523 } ||
            Choose(field, master, "maintenance") is not { From.EntryId: 523, To.EntryId: 352 })
            throw new InvalidOperationException("固定路线应独立选择往返航线。");
    }

    internal static void Orgrimmar()
    {
        var original = new MaintenanceSettings { FixedCity = "Orgrimmar", UseCityHearthstone = true,
            CleanupNpc = StormwindMaintenance.Merchant };
        var saved = MaintenanceNpcSettings.From(original).Normalize().ApplyTo(new());
        var settings = CityRoute.Resolve(saved);
        var city = settings.City ?? throw new InvalidOperationException();
        if (saved.CleanupNpc != original.CleanupNpc || !saved.UseCityHearthstone ||
            settings.CleanupNpc?.EntryId != 3410 || settings.ArrowNpc != settings.CleanupNpc ||
            settings.RepairNpc != settings.CleanupNpc || settings.AuctionNpc is not null || city.MailEntry != 658919)
            throw new InvalidOperationException("奥格瑞玛服务绑定错误。");
        var endpoints = new[] { city.Flight, city.Merchant.Position!.Value, city.Mail, city.Auction.Position!.Value, city.Flight };
        if (city.Legs.Count != 4 || city.Legs.Where((leg, i) => leg.Origin != endpoints[i] || leg.Destination != endpoints[i + 1]).Any())
            throw new InvalidOperationException("每段起终点应使用站点坐标。");
        var nav = new HuntTests.FakeHuntNavigation();
        var field = TaxiStation.Catalog.First(s => s.MapId == 1 && s.EntryId == 3615).Master;
        PointTaxiRoute? Trip(HuntRoutePoint from, HuntRoutePoint to, string purpose) =>
            PointTaxiRoute.Choose(nav, new(1, from, DateTimeOffset.UnixEpoch), to, RouteArrival.Ground(2.25),
                5000, null, HuntMonsterObstacles.Empty, default, out _, purpose: purpose);
        if (Trip(field, city.Flight, "city_in")?.To.EntryId != 3310 ||
            Trip(city.Flight, field, "city_out")?.From.EntryId != 3310)
            throw new InvalidOperationException("奥格瑞玛往返选站错误。");
        nav.MaintenanceLeg = (_, _, _) => throw new InvalidOperationException("固定路线不应重新规划。");
        var start = new RoutePosition(1, city.Flight, DateTimeOffset.UnixEpoch);
        foreach (var (goal, arrival) in new[]
        {
            (city.Merchant.Position!.Value, RouteArrival.Ground(4)),
            (city.Mail, RouteArrival.Ground(3)),
            (city.Auction.Position!.Value, RouteArrival.Auctioneer),
            (city.Flight, RouteArrival.FlightMaster)
        })
        {
            var route = city.Plan(start, goal, nav, null, default);
            if (route is not { DetailedGround: true, MapId: 1 } || !arrival.Contains(route.Waypoints[^1], goal) ||
                (goal == city.Flight) != (route.JumpWaypoints.Count == 1) ||
                route.Waypoints.Any(p => PathRecordingBuffer.Distance(p, new(1880.455m, -4553.546m, 28.46m)) < 6))
                throw new InvalidOperationException(goal.ToString());
            start = start with { Point = route.Waypoints[^1] };
        }
        if (city.Plan(start with { MapId = 0 }, city.Mail, nav, null, default) is not null)
            throw new InvalidOperationException("地图错误应拒绝执行。");
    }

    internal static void HiltonApproach()
    {
        var actual = new HuntRoutePoint(-8824.283m, 665.7112m, 97.38422m);
        var city = StormwindMaintenance.Route;
        var end = city.Legs[2].Approach[^1];
        var path = Environment.GetEnvironmentVariable("WOW_STORMWIND_TEST_MAP");
        var radarPath = Environment.GetEnvironmentVariable("WOW_STORMWIND_TEST_RADAR");
        var radar = string.IsNullOrEmpty(radarPath) ? null : new JsonNavigationRadarStore(radarPath, WowNavigationMaps.DataBuild.Revision);
        using var navigation = new DmaHuntNavigation(() => path ?? "", radar, new() { Enabled = radar is null },
            new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "hilton-test-mesh")), NoOpAppLogger.Instance);
        HuntRoutePoint[] starts = [new(-8811.861m, 666.7384m, 95.42358m), new(-8803.029m, 663.9794m, 96.20195m),
            StormwindMaintenance.Mail, city.Legs[2].Approach[0]];
        if (!string.IsNullOrEmpty(path)) starts = [.. starts, new(-8813.864m, 647.8316m, 94.36224m)];
        foreach (var start in starts)
        {
            var position = new RoutePosition(0, start, DateTimeOffset.UnixEpoch);
            var route = navigation.PlanArrival(position, actual, RouteArrival.Auctioneer, default);
            if (route is not { Waypoints.Count: > 0 } || route.Waypoints[^1] != end ||
                !RouteArrival.Auctioneer.Contains(end, actual) || !navigation.AllowsFixedRoute(route))
                throw new InvalidOperationException($"从 {start} 未能接入希尔顿柜台前站位。");
        }
        using var wall = new DmaHuntNavigation(() => "", null, new() { Enabled = true,
            Segments = [new(-8817, 662, -8817, 671)] }, null, NoOpAppLogger.Instance);
        var hall = new RoutePosition(0, starts[0], DateTimeOffset.UnixEpoch);
        if (wall.PlanArrival(hall, actual, RouteArrival.Auctioneer, default) is not null)
            throw new InvalidOperationException("录制路线不能穿过手绘墙。");
    }

    internal static void FixedLegs()
    {
        var navigation = new HuntTests.FakeHuntNavigation
        {
            MaintenanceLeg = (_, _, _) => throw new InvalidOperationException("已在录制路线上，不应重新规划。")
        };
        var start = new RoutePosition(0, StormwindMaintenance.Flight, DateTimeOffset.UnixEpoch);
        var landing = start with { Point = new(-8867.79m, 673.673m, 97.98177m) };
        var merchant = StormwindMaintenance.Merchant.Position!.Value;
        var inn = StormwindMaintenance.Route.Plan(landing, merchant, navigation, null, default, fromInn: true);
        var flight = StormwindMaintenance.Route.Plan(start, merchant, navigation, null, default);
        if (inn is not { DetailedGround: true, Waypoints.Count: 15 } || flight is null ||
            !inn.Waypoints.Take(3).Any(p => PathRecordingBuffer.Distance(p, new(-8858.913m, 659.8846m, 97.00203m)) < 1) ||
            !inn.Waypoints.TakeLast(6).SequenceEqual(flight.Waypoints.TakeLast(6)) ||
            !RouteArrival.Ground(4).Contains(inn.Waypoints[^1], merchant))
            throw new InvalidOperationException("Inn route must exit through the doorway and reach the recorded counter.");
        foreach (var point in inn.Waypoints.SkipLast(1))
            if (StormwindMaintenance.Route.Plan(landing with { Point = point }, merchant, navigation, null, default,
                    fromInn: true)?.Waypoints[^1] != inn.Waypoints[^1])
                throw new InvalidOperationException("Cannot resume the inn route.");
        if (!StormwindMaintenance.Route.DirectFromHearthstone(true, landing) ||
            StormwindMaintenance.Route.DirectFromHearthstone(false, start) ||
            StormwindMaintenance.Route.DirectFromHearthstone(true, landing with { MapId = 1 }) ||
            StormwindMaintenance.Route.DirectFromHearthstone(true, landing with { Point = new(-10650, 1167, 34) }))
            throw new InvalidOperationException("??????????????????");
        foreach (var (goal, arrival) in new[]
        {
            (StormwindMaintenance.Merchant.Position!.Value, RouteArrival.Ground(4)),
            (StormwindMaintenance.Mail, RouteArrival.Ground(3)),
            (StormwindMaintenance.Auction.Position!.Value, RouteArrival.Auctioneer),
            (StormwindMaintenance.Flight, RouteArrival.FlightMaster)
        })
        {
            var route = StormwindMaintenance.Route.Plan(start, goal, navigation, null, default);
            if (route is not { DetailedGround: true, Waypoints.Count: > 5 } ||
                !arrival.Contains(route.Waypoints[^1], goal)) throw new InvalidOperationException(goal.ToString());
            start = new(0, route.Waypoints[^1], start.CapturedAt);
        }
        if (StormwindMaintenance.Route.Plan(start with { MapId = 1 }, StormwindMaintenance.Mail, navigation, null, default) is not null)
            throw new InvalidOperationException("地图错误时不应套用固定路线。");
    }

    internal static void FixedSettings()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<MaintenanceSettings>(
            """{"FixedCity":"Stormwind","UseCityHearthstone":true}""")! with
        {
            CleanupNpc = new(1668, "Original", 0) { Position = new(10, 20, 30) }
        };
        var saved = MaintenanceNpcSettings.From(settings).Normalize().ApplyTo(new()).Normalize();
        var json = System.Text.Json.JsonSerializer.Serialize(saved);
        if (!json.Contains("\"FixedCity\":\"Stormwind\"") || !json.Contains("\"UseCityHearthstone\":true") ||
            saved.CleanupNpc != settings.CleanupNpc) throw new InvalidOperationException(json);
    }

    internal static void GridSafety()
    {
        var geometry = new TriangleGeometry();
        void Floor(float z)
        {
            var i = geometry.VertexCount;
            geometry.AddVertex(new(-10, z, -8));
            geometry.AddVertex(new(-10, z, 8));
            geometry.AddVertex(new(10, z, 8));
            geometry.AddVertex(new(10, z, -8));
            geometry.AddTriangle(i, i + 1, i + 2);
            geometry.AddTriangle(i, i + 2, i + 3);
        }
        void Wall(float from, float to)
        {
            var i = geometry.VertexCount;
            geometry.AddVertex(new(0, 0, from));
            geometry.AddVertex(new(0, 3, from));
            geometry.AddVertex(new(0, 3, to));
            geometry.AddVertex(new(0, 0, to));
            geometry.AddTriangle(i, i + 1, i + 2);
            geometry.AddTriangle(i, i + 2, i + 3);
        }
        Floor(0);
        Floor(5);
        Wall(-8, 2);
        Wall(5, 8);
        var start = new RoutePosition(0, new(-8, 0, 0), DateTimeOffset.UnixEpoch);
        HuntRoutePoint goal = new(8, 0, 0);
        CollisionWalkGrid Build() => new(start.Point, goal, (_, _, _, _) => geometry, default);
        var grid = Build();
        var path = grid.Search(start, goal, .5, null, default);
        if (path == null || !path.Waypoints.Any(p => p.Y > 2 && p.Y < 5) || path.Waypoints.Any(p => p.Z != 0))
            throw new InvalidOperationException("Expected a detour through the lower doorway.");
        var hazard = HuntMonsterObstacles.Empty.WithTerrainExclusion(new(0, 3.5m, 0));
        if (grid.Search(start, goal, .5, hazard, default) != null ||
            grid.Search(start, goal with { Z = 5 }, .5, null, default) != null ||
            grid.Search(start, goal, .5, null, default) == null)
            throw new InvalidOperationException("A search crossed floors or reused a dynamic exclusion.");
        Wall(2, 5);
        if (Build().Search(start, goal, .5, null, default) != null)
            throw new InvalidOperationException("A closed wall was traversed.");
        try { grid.Search(start, goal, .5, null, new CancellationToken(true)); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Grid search ignored cancellation.");
    }

    internal static int Verify(string directory)
    {
        var log = new InMemoryAppLogger();
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "stormwind-test-mesh"));
        using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, log);
        HuntRoutePoint flight = new(-8832.475m, 484.288m, 109.6137m);
        HuntRoutePoint merchant = new(-8795.484m, 709.1133m, 102.2838m);
        HuntRoutePoint auction = new(-8824.283m, 665.7112m, 97.38406m);
        HuntRoutePoint mailbox = new(-8815.169m, 652.9228m, 94.89658m);
        (string Name, HuntRoutePoint From, HuntRoutePoint To, RouteArrival Arrival)[] cases =
        [
            ("radar", new(-8848.679m, 496.1458m, 109.6048m), auction, RouteArrival.Auctioneer),
            ("merchant", new(-8833.517m, 483.4529m, 109.6122m), merchant, RouteArrival.Ground((double)RouteArrival.MerchantInteractionReach)),
            ("mail", new(-8795.801m, 705.2503m, 102.2821m), mailbox, RouteArrival.Ground(2.8)),
            ("auction", new(-8813.843m, 651.8971m, 94.89671m), auction, RouteArrival.Auctioneer),
            ("return", new(-8821.511m, 666.876m, 95.42579m), flight, RouteArrival.FlightMaster),
            ("street", new(-8833.517m, 483.4529m, 109.6122m), new(-8837.802m, 541.7248m, 97.44958m), RouteArrival.Coordinate(false)),
            ("offGround", new(-8833.517m, 483.4529m, 109.6122m), new(-8850, 577, 94), RouteArrival.Coordinate(false))
        ];
        var failures = 0;
        var platform = new RoutePosition(0, new(-8842.239m, 493.8703m, 109.6093m), DateTimeOffset.UnixEpoch);
        var radarAuction = new HuntRoutePoint(-8824.280m, 665.711m, 97.467m);
        var descent = nav.PlanArrival(platform, radarAuction, RouteArrival.Auctioneer, default);
        if (descent is null || !descent.Waypoints.Any(p => RouteArrival.Ground(3).Contains(p, mailbox)) ||
            !RouteArrival.Auctioneer.Contains(descent.Waypoints[^1], radarAuction))
            throw new InvalidOperationException("Stormwind auction approach must connect through the mailbox.");
        var shop = new HuntRoutePoint(-8802.570m, 767.463m, 96.421m);
        var hall = platform with { Point = new(-8821.484m, 666.8452m, 95.4257m) };
        foreach (var (npc, arrival) in new (HuntRoutePoint, RouteArrival)[]
        {
            (new(-8821.530m, 659.886m, 97.465m), RouteArrival.Auctioneer),
            (new(-8931.230m, 605.801m, 99.606m), RouteArrival.Ground(4)),
            (new(-8935.270m, 613.135m, 99.606m), RouteArrival.Ground(4)),
            (new(-8939.280m, 620.538m, 99.606m), RouteArrival.Ground(4))
        })
        {
            var walk = nav.PlanArrival(hall, npc, arrival, default);
            if (walk is not { Waypoints.Count: > 0 } || !arrival.Contains(walk.Waypoints[^1], npc) ||
                PathRecordingBuffer.Distance(walk.Waypoints[^1], npc) + (double)walk.FinalReach > arrival.Radius + .00001)
                throw new InvalidOperationException($"Unreachable Stormwind counter {npc}.");
        }
        var counter = new HuntRoutePoint(-8796.79m, 706.0299m, 102.2846m);
        foreach (var (from, to) in new[] { (counter, shop), (shop, counter) })
        {
            var walk = nav.PlanArrival(platform with { Point = from }, to, RouteArrival.Ground(4), default);
            if (walk is null || !RouteArrival.Ground(4).Contains(walk.Waypoints[^1], to))
                throw new InvalidOperationException("Unreachable Stormwind shop threshold.");
        }
        var park = platform with { Point = new(-8727.997m, 1102.026m, 92.52041m) };
        var druid = new HuntRoutePoint(-8741.680m, 1095.500m, 93.796m);
        var parkWalk = nav.PlanArrival(park, druid, RouteArrival.Ground(4), default);
        if (parkWalk is not { Waypoints.Count: > 0 } || !RouteArrival.Ground(4).Contains(parkWalk.Waypoints[^1], druid))
            throw new InvalidOperationException("Unreachable Stormwind park trainer.");
        var blocked = platform with { Point = new(-8409.561m, 680.488m, 95.28509m) };
        var smith = new HuntRoutePoint(-8419.300m, 646.603m, 97.532m);
        var detour = nav.PlanArrival(blocked, smith, RouteArrival.Ground(4), default);
        if (detour is not { Waypoints.Count: > 0 } || !nav.AllowsFixedRoute(detour) ||
            !RouteArrival.Ground(4).Contains(detour.Waypoints[^1], smith))
            throw new InvalidOperationException("Unreachable Stormwind smith after obstacle detour.");
        var tower = platform with { Point = new(-9009.449m, 877.6143m, 29.6207m) };
        foreach (var trainer in new HuntRoutePoint[]
        {
            new(-9006.110m, 885.375m, 29.704m), new(-9012.530m, 867.142m, 29.704m),
            new(-8989.700m, 861.881m, 29.704m), new(-8991.900m, 847.484m, 29.704m)
        })
        {
            var walk = nav.PlanArrival(tower, trainer, RouteArrival.Ground(4), default);
            if (walk is null || !RouteArrival.Ground(4).Contains(walk.Waypoints[^1], trainer))
                throw new InvalidOperationException($"Unreachable trainer in Stormwind tower {trainer}.");
            tower = tower with { Point = walk.Waypoints[^1] };
        }
        // Service coordinates identify the ends of a leg. The next walk starts where the previous
        // one landed, since a counter or raised platform may separate the NPC from the player.
        (string Name, HuntRoutePoint Point, RouteArrival Arrival)[] stops =
        [
            ("flight", flight, RouteArrival.FlightMaster),
            ("merchant", merchant, RouteArrival.Ground((double)RouteArrival.MerchantInteractionReach)),
            ("mail", mailbox, RouteArrival.Ground(2.8)),
            ("auction", auction, RouteArrival.Auctioneer)
        ];
        var stand = flight;
        for (var i = 0; i < stops.Length; i++)
        {
            var source = stops[i];
            var target = stops[(i + 1) % stops.Length];
            var leg = nav.PlanTravelLeg(new(0, stand, DateTimeOffset.UnixEpoch), target.Point, target.Arrival.Radius, default);
            if (leg is not { MapId: 0, Waypoints.Count: > 0 } || leg.Start != stand ||
                !source.Arrival.Contains(leg.Start, source.Point) || !target.Arrival.Contains(leg.Waypoints[^1], target.Point))
                throw new InvalidOperationException($"Unreachable service leg {source.Name} to {target.Name} from {stand}.");
            stand = leg.Waypoints[^1];
            Console.WriteLine($"{source.Name} {source.Point} -> {target.Name} {target.Point} stand={stand}");
        }
        foreach (var (name, from, to, arrival) in cases)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var route = nav.PlanTravelLeg(new(0, from, DateTimeOffset.UnixEpoch), to, arrival.Radius, default);
            var ok = route is { MapId: 0, Waypoints.Count: > 0 } && arrival.Contains(route.Waypoints[^1], to);
            Console.WriteLine($"{name} ok={ok} elapsed={watch.ElapsedMilliseconds}ms length={route?.Length:F1} points={route?.Waypoints.Count} last={route?.Waypoints.LastOrDefault()}");
            if (name == "offGround" ? route != null : !ok) failures++;
            if (to == mailbox && ok && PathRecordingBuffer.Distance(route!.Waypoints[^1], to) < 1) failures++;
            if (name == "street" && ok && PathRecordingBuffer.Distance(route!.Waypoints[^1], to) +
                (double)route.ToWalkRequest().ReachDistance > arrival.Radius + .00001) failures++;
            if (name is "radar" or "merchant")
            {
                var request = new CoordinateNavigationRequest(directory, to, true) { ServiceArrival = arrival };
                var preview = DmaHuntNavigation.PreviewRadar(directory, new(0, from, DateTimeOffset.UnixEpoch), to,
                    new(0, WowNavigationMaps.DataBuild.Revision, [], []), new(), cache, log, default, serviceArrival: arrival);
                var previewOk = preview.Reached && preview.Route.Length > 0 && request.Arrival.Contains(preview.Route[^1], to);
                Console.WriteLine($"preview {name} ok={previewOk} points={preview.Route.Length}");
                if (!previewOk) failures++;
            }
        }
        return failures;
    }
}
