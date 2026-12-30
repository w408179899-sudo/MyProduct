using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class CityCheck
{
    internal static int Run(string directory)
    {
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "ironforge-test-mesh"));
        var log = new InMemoryAppLogger();
        using var nav = new DmaHuntNavigation(() => directory, null, new(), cache, log)
            { SmoothNavigation = true };
        foreach (var city in new[] { IronforgeMaintenance.GunRoute, IronforgeMaintenance.BowRoute, StormwindMaintenance.Route })
        {
            var merchant = city.Merchant.Position!.Value;
            HuntRoutePoint Test(string name, HuntRoutePoint from, HuntRoutePoint goal, RouteArrival arrival)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var start = new RoutePosition(city.MapId, from, DateTimeOffset.UnixEpoch);
                var result = city.Plan(start, goal, nav, HuntMonsterObstacles.Empty, timeout.Token,
                    fromInn: name == "inn", fromMerchant: name == "direct");
                if (result is not { Waypoints.Count: > 0, SmoothGround: not null } || result.Start != from ||
                    !arrival.Contains(result.Waypoints[^1], goal) || result.BuiltInCityRoute)
                {
                    foreach (var entry in log.Entries.TakeLast(6))
                        Console.WriteLine(entry.EventName + " " + string.Join(" ", entry.Fields.Select(p => $"{p.Key}={p.Value}")));
                    throw new InvalidOperationException($"{city.Key} {city.Merchant.EntryId} {name} failed {result}");
                }
                var end = result.Waypoints[^1];
                var trace = result.SmoothGround.Open();
                var misses = result.PlannedIndices().Count(i => trace(i == 0 ? from : result.Waypoints[i - 1], result.Waypoints[i]) == null);
                Console.WriteLine($"{city.Key} {city.Merchant.EntryId} {name} {watch.ElapsedMilliseconds}ms length={result.Length:F1} end={end} misses={misses}/{result.Waypoints.Count}");
                if (misses != 0) throw new InvalidOperationException("自动路线存在无法探照的路段。");
                return end;
            }
            var stormwind = city == StormwindMaintenance.Route;
            var shop = Test("inn", stormwind ? new(-8867.79m, 673.673m, 97.98177m) : new(-4840.232m, -860.3801m, 501.9138m),
                merchant, RouteArrival.Ground(4));
            var fromFlight = Test("flight", city.Flight, merchant, RouteArrival.Ground(4));
            if (stormwind)
            {
                foreach (var stand in new[] { shop, fromFlight })
                {
                    var start = new RoutePosition(city.MapId, stand, DateTimeOffset.UnixEpoch);
                    if (city.PlanFixed(start, city.Flight, nav, null, default, fromMerchant: true)?.SmoothGround is null ||
                        city.PlanFixed(start, city.Mail, nav, null, default)?.SmoothGround is null)
                        throw new InvalidOperationException("暴风城自动到店后无法接上离店路线。");
                }
                continue;
            }
            Test("direct", fromFlight, city.Flight, RouteArrival.FlightMaster);
            var mail = Test("mail", shop, city.Mail, RouteArrival.Ground(3));
            var auction = Test("auction", mail, city.Auction.Position!.Value, RouteArrival.Auctioneer);
            Test("return", auction, city.Flight, RouteArrival.FlightMaster);
        }
        using var normal = new DmaHuntNavigation(() => directory, null, new(), cache, log);
        var sw = StormwindMaintenance.Route;
        if (sw.Plan(new(0, sw.Flight, DateTimeOffset.UnixEpoch), sw.Merchant.Position!.Value,
                normal, null, default) is not { SmoothGround: not null, PlannedLegs: null })
            throw new InvalidOperationException("整备自动寻路应独立开启流畅寻路。");
        var org = OrgrimmarMaintenance.Route;
        var tower = org.PlanFixed(new(org.MapId, org.Legs[2].Approach[^1], DateTimeOffset.UnixEpoch),
            org.Flight, normal, null, default)?.ToWalkRequest();
        if (tower is not { JumpWaypoints.Count: 1, SmoothGround.PreciseLegs: { } precise } ||
            !precise.Contains(tower.JumpWaypoints.Single()))
            throw new InvalidOperationException("奥格瑞玛兜底应保留跳跃，其他可通行路段启用探照。");
        return 0;
    }
}
