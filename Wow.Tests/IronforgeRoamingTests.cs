using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class IronforgeRoamingTests
{
    internal static async Task<int> Verify(string directory)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var nav = new DmaHuntNavigation(() => directory, null, new(), new NavigationMeshCache(folder.FullName),
                new InMemoryAppLogger(), npcFile: Path.Combine(folder.FullName, "camp-npcs.json")) { SmoothNavigation = true };
            var hub = TaxiStation.Catalog.Single(t => t.EntryId == 1573);
            var targets = RadarAtlas.Reference(0).Marks.Where(m => m.Kind.HasFlag(RadarLayer.Trainer) &&
                m.Point.X is > -5200 and < -4450 && m.Point.Y is > -1600 and < -600 && m.Point.Z is > 470 and < 580)
                .OrderBy(m => m.Entry).ToArray();
            if (targets.Length < 51) throw new InvalidOperationException("铁炉堡训练师资料不完整");
            var failed = 0;
            var walked = 0;
            var planned = 0;
            var retries = 0;
            var field = new HuntRoutePoint(-5155.085m, -2842.791m, 333.0817m);
            var auction = new HuntRoutePoint(-4951.6m, -916.4m, 504.2627m);
            await Flight(field, auction, 1572, 1573);
            await Flight(auction, field, 1573, 1572);
            foreach (var npc in targets)
            {
                var end = await Walk($"trainer-{npc.Entry}", hub.Landing, npc.Point, npc.ServiceArrival!.Value);
                if (end.HasValue) await Walk($"return-{npc.Entry}", end.Value, hub.Master, RouteArrival.FlightMaster);
            }
            // Cross shops and floors continuously, starting each leg from the actual stopping point.
            HuntRoutePoint? current = auction;
            foreach (var id in new uint[] { 5137, 5150, 11065, 5157, 5164, 5127, 6291 })
            {
                var npc = targets.Single(m => m.Entry == id);
                current = await Walk($"city-{id}", current.Value, npc.Point, npc.ServiceArrival!.Value, taxiLeg: false);
                if (current is null) break;
            }
            var mine = targets.Single(t => t.Entry == 4254);
            var rogue = targets.Single(t => t.Entry == 5165);
            // The first smooth trace used to stop at this exact position on both attempts.
            using var cold = new DmaHuntNavigation(() => directory, null, new(), new NavigationMeshCache(folder.FullName),
                new InMemoryAppLogger()) { SmoothNavigation = true };
            var shop = await Walk("stairs-4254", new(-4653.308m, -1117.051m, 504.9384m),
                mine.Point, mine.ServiceArrival!.Value, taxiLeg: false, planner: cold);
            if (shop.HasValue) await Walk("stairs-5165", shop.Value, rogue.Point, rogue.ServiceArrival!.Value,
                taxiLeg: false, planner: cold);
            var weapons = targets.Single(t => t.Entry == 11865);
            await Walk("cross-5146-11865", targets.Single(t => t.Entry == 5146).Point, weapons.Point,
                weapons.ServiceArrival!.Value, taxiLeg: false, seed: 50);
            Console.WriteLine($"trainers={targets.Length} planned={planned} walked={walked} retries={retries} failed={failed}");
            return failed == 0 ? 0 : 1;

            async Task Flight(HuntRoutePoint start, HuntRoutePoint end, uint from, uint to)
            {
                using var budget = new CancellationTokenSource(PointTaxiRoute.SelectionBudgetMs);
                var plan = PointTaxiRoute.Choose(nav, new(0, start, DateTimeOffset.UtcNow), end, RouteArrival.Coordinate(false),
                    800, null, HuntMonsterObstacles.Empty, budget.Token, out var reason, Guid.NewGuid(), purpose: "coordinate_navigation");
                if (plan?.From.EntryId != from || plan.To.EntryId != to)
                    throw new InvalidOperationException($"飞行接驳错误 {from} -> {to} {reason}");
                await Walk($"depart-{from}", start, plan.From.Master, RouteArrival.FlightMaster);
                await Walk($"land-{to}", plan.To.Landing, end, null);
            }

            async Task<HuntRoutePoint?> Walk(string name, HuntRoutePoint start, HuntRoutePoint goal,
                RouteArrival? service, bool taxiLeg = true, DmaHuntNavigation? planner = null, int? seed = null)
            {
                try
                {
                    var request = new CoordinateNavigationRequest(directory, goal, true) { ServiceArrival = service };
                    var position = start;
                    var samples = new Random(seed ?? planned + 1);
                    var input = new RouteExecutionTests.SimulatedInput(samples.Next(360), 10) { YawDegreesPerCount = 1 / 4.45 };
                    CoordinateRoute Plan()
                    {
                        using var budget = new CancellationTokenSource(taxiLeg ? TimeSpan.FromSeconds(8) : DmaHuntNavigation.TravelPlanningDeadline);
                        var route = (planner ?? nav).PlanArrival(new(0, position, DateTimeOffset.UtcNow), goal, request.PlanningArrival,
                            budget.Token, taxiLeg: taxiLeg) ?? throw new InvalidOperationException("no_route");
                        if (!request.PlanningArrival.Contains(route.Waypoints.LastOrDefault(position), goal))
                            throw new InvalidOperationException("wrong_endpoint");
                        return route;
                    }
                    var route = Plan();
                    planned++;
                    using var walkLimit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
                    await DmaRouteExecutor.ExecutePreparedRouteAsync(request.WalkRoute(route, 3m),
                        (walk, ct) => Follow(position, walk, input, samples, point => position = point, ct),
                        (error, _) =>
                        {
                            Console.WriteLine($"REPLAN {name} {position} {error.Message}");
                            retries++;
                            var replacement = Plan();
                            return Task.FromResult<RouteExecutionRequest?>(replacement.Waypoints.Count == 0
                                ? null : request.WalkRoute(replacement, 3m));
                        }, walkLimit.Token);
                    var end = position;
                    if (!request.PlanningArrival.Contains(end, goal))
                        throw new InvalidOperationException($"outside_range {end}");
                    walked++;
                    Console.WriteLine($"OK {name} yards={route.Length:F1} gap={PathRecordingBuffer.Distance(end, goal):F2}");
                    return end;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"FAIL {name} {ex.Message} start={start} goal={goal}");
                    failed++;
                    return null;
                }
            }
        }
        finally { folder.Delete(true); }
    }

    private static async Task Follow(HuntRoutePoint start, RouteExecutionRequest walk,
        RouteExecutionTests.SimulatedInput input, Random random, Action<HuntRoutePoint> update, CancellationToken token)
    {
        var trace = walk.SmoothGround?.Open() ?? throw new InvalidOperationException("no_trace");
        var position = start;
        var heading = input.Yaw;
        var now = DateTimeOffset.UtcNow;
        var frames = 0;
        Task<RouteFollowPose> Read(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (++frames > 4000) throw new InvalidOperationException($"no_progress {position}");
            var ms = random.Next(50, 96);
            if (input.Walking)
            {
                var yaw = (heading + RouteFollower.ShortestYaw(input.Yaw - heading) * .5) * Math.PI / 180;
                var next = position with { X = position.X + (decimal)(ms * .007 * Math.Cos(yaw)),
                    Y = position.Y + (decimal)(ms * .007 * Math.Sin(yaw)) };
                if (trace(position, next) is not { } hit || RouteFollower.Distance(next, hit.End) > .1)
                    throw new InvalidOperationException($"off_ground {position} -> {next}");
                position = next with { Z = hit.End.Z };
                update(position);
            }
            heading = input.Yaw;
            now = now.AddMilliseconds(ms);
            return Task.FromResult(new RouteFollowPose(new(0, position, now), new(heading, input.Pitch, now), false));
        }
        var follower = new RouteFollower(Read, input, dragOptions: new(PathPollMs: 0, YawPixelsPerDegree: 4.45, PathYawTolerance: 1)
            { PrecisionTurning = true, CorrectionCountsPerDegree = 4.45 });
        try { await follower.ExecuteAsync(walk, token); }
        finally
        {
            if (input.Walking || input.Right) throw new InvalidOperationException("未释放移动输入");
        }
    }
}
