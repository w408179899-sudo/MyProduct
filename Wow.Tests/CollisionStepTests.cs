using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class CollisionStepTests
{
    private static readonly RoutePosition Street = new(0, new(-4, 0, 0), DateTimeOffset.UnixEpoch);
    private static readonly HuntRoutePoint Upper = new(4, 0, .51975m);

    internal static void PassableStep()
    {
        var grid = Build();
        var upstairs = Street with { Point = Upper };
        var exclusion = HuntMonsterObstacles.Empty.WithTerrainExclusion(default);
        if (grid.RestoredStepCells == 0 ||
            grid.Trace(Street.Point, Upper) is null || grid.Trace(Upper, Street.Point) is null ||
            grid.Search(Street, Upper, .5, null, default) is null ||
            grid.Search(upstairs, Street.Point, .5, null, default) is null ||
            grid.Search(Street, Upper, .5, exclusion, default) is not null ||
            grid.Search(Street, Upper, .5, null, default) is null)
            throw new InvalidOperationException("台阶应支持双向行走，每次搜索仍需单独检查动态障碍。");
    }

    internal static void RejectBarriers()
    {
        Reject("只有矮墙", Build(fence: true), Upper with { Z = 0 });
        Reject("缺少上层落脚面", Build(gap: true), Upper);
        Reject("踏面上方有低顶", Build(ceiling: true), Upper);
        Reject("台阶超过攀爬高度", Build(height: .65f), Upper with { Z = .65m });

        static void Reject(string name, CollisionWalkGrid grid, HuntRoutePoint goal)
        {
            if (grid.Trace(Street.Point, goal) is not null || grid.Search(Street, goal, .5, null, default) is not null)
                throw new InvalidOperationException($"{name}时不应接通两侧地面。");
        }
    }

    internal static void CorrectDeparture()
    {
        var grid = Build();
        var raised = Street with { Point = Street.Point with { Z = .983m } };
        var route = grid.Search(raised, Upper, .5, null, default);
        if (route?.StartCorrection is not { } stand || route.Start != raised.Point ||
            route.Waypoints[0] != stand || route.ToWalkRequest(5).CornerReachOverride!(0) != .4m ||
            grid.Trace(raised.Point, stand) != null || grid.Trace(raised.Point, stand, true) == null ||
            grid.Search(Street, Upper, .5, null, default)?.StartCorrection != null)
            throw new InvalidOperationException("纠偏只适用于起点，不能受普通拐点滑块影响。");
        foreach (var z in new[] { 1.26m, -1m, 5m })
            if (grid.Search(Street with { Point = Street.Point with { Z = z } }, Upper, .5, null, default) != null)
                throw new InvalidOperationException("不得跨楼层或从地面以下吸附。");
        foreach (var blocked in new[] { Build(gap: true), Build(ceiling: true), Build(height: 1), Build(fence: true) })
            if (blocked.Search(raised, Upper, .5, null, default) != null)
                throw new InvalidOperationException("纠偏不得跨墙、越过断层或低顶。");
        if (grid.Search(raised, Upper, .5, HuntMonsterObstacles.Empty.WithTerrainExclusion(default), default) != null)
            throw new InvalidOperationException("纠偏不能穿过动态禁区。");
        if (Build(lowRoof: true).Search(raised, Upper, .5, null, default) is not null)
            throw new InvalidOperationException("起点上方净空不足不能向下吸附。");
        if (grid.Search(Street, Upper, .5, null, default, verifyDeparture: true)?.StartCorrection is null)
            throw new InvalidOperationException("普通网格起点失配时可使用已核实的同层碰撞地面。");
        foreach (var (inner, outer) in new[] { (0, 1), (1, 3), (3, 5), (5, 0) })
        {
            var limits = HuntMonsterObstacles.Empty.WithForecasts([new(Street.Point, inner + .1m, 2, true)]);
            var next = grid.Search(raised, Upper, .5, limits, default);
            if (outer == 0 && next == null) continue;
            if (next?.StartCorrection is not { } point || point.X - Street.Point.X <= inner ||
                point.X - Street.Point.X > outer || limits.Blocks(next))
                throw new InvalidOperationException($"纠偏落脚点未按 {inner} 到 {outer} 码的范围选择。");
        }
        try
        {
            grid.Search(raised, Upper, .5, null, new CancellationToken(true));
            throw new InvalidOperationException("已取消的规划不能继续纠偏。");
        }
        catch (OperationCanceledException) { }
    }

    // The vertical face is between samples. Its padded upper edge overlaps
    // the last street cell, like the 0.51975 yd rise at the Ironforge entrance.
    private static CollisionWalkGrid Build(float height = .51975f, bool fence = false,
        bool gap = false, bool ceiling = false, bool lowRoof = false)
    {
        var mesh = new TriangleGeometry();
        const float edge = .15f;
        Strip(-6, 0, edge, 0);
        Strip(edge, 0, edge, height);
        Strip(gap ? 1 : edge, fence ? 0 : height, 6, fence ? 0 : height);
        if (ceiling) Strip(1, 1.8f, -.2f, 1.8f);
        if (lowRoof) Strip(-3, 2.6f, -5, 2.6f);
        return new(Street.Point, Upper, (_, _, _, _) => mesh, default);

        void Strip(float x, float z, float nextX, float nextZ)
        {
            var i = mesh.VertexCount;
            mesh.AddVertex(new(x, z, -2));
            mesh.AddVertex(new(x, z, 2));
            mesh.AddVertex(new(nextX, nextZ, 2));
            mesh.AddVertex(new(nextX, nextZ, -2));
            mesh.AddTriangle(i, i + 1, i + 2);
            mesh.AddTriangle(i, i + 2, i + 3);
        }
    }

    internal static void VerifyIronforge(string directory)
    {
        var start = new RoutePosition(0, new(-4926.515m, -950.5002m, 501.56m), DateTimeOffset.UnixEpoch);
        var log = new InMemoryAppLogger();
        var cache = new NavigationMeshCache(Path.Combine(AppContext.BaseDirectory, "ironforge-test-mesh"));
        using var preview = new DmaHuntNavigation(() => directory, null, new(), cache, log);
        using var walking = new DmaHuntNavigation(() => directory, null, new(), cache, log) { SmoothNavigation = true };
        foreach (var entry in new uint[] { 8720, 9859, 8671 })
        {
            var npc = RadarAtlas.Reference(0).Marks.Single(m => m.Entry == entry);
            var arrival = RouteArrival.Auctioneer;
            var shown = preview.PlanTravelLeg(start, npc.Point, arrival.Radius, default);
            var route = walking.PlanTravelLeg(start, npc.Point, arrival.Radius, default);
            if (shown == null || route is not { Waypoints.Count: > 0, SmoothGround: { } ground } ||
                !route.Waypoints.SequenceEqual(shown.Waypoints) || !arrival.Contains(route.Waypoints[^1], npc.Point))
                throw new InvalidOperationException($"{npc.Name} 预览与执行路线不一致或未到交互范围。");
            var trace = ground.Open();
            var from = start.Point;
            foreach (var point in route.Waypoints)
            {
                if (trace(from, point) is not { } hit || Math.Abs(hit.End.Z - point.Z) > .1m)
                    throw new InvalidOperationException($"{npc.Name} 地面不连续，{from} 到 {point}。");
                from = point;
            }
            Console.WriteLine($"{entry} {npc.Name} length={route.Length:F3} points={route.Waypoints.Count} " +
                $"distance={PathRecordingBuffer.Distance(from, npc.Point):F3} height={Math.Abs(from.Z - npc.Point.Z):F3}");
        }
        var inn = new HuntRoutePoint(-4840.670m,-857.094m,501.997m);
        foreach (var origin in new HuntRoutePoint[] { new(-4823.029m,-1153.439m,502.2097m),
            new(-4864.89m,-1109.99m,502.21m), new(-4863.732m,-1109.558m,502.6942m) })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var detour = walking.PlanTravelLeg(start with { Point = origin }, inn, 4, deadline.Token);
            Console.WriteLine($"5111 from={origin} length={detour?.Length} first={detour?.Waypoints.First()}");
            if (detour is null || !RouteArrival.Ground(4).Contains(detour.Waypoints[^1], inn) ||
                !walking.AllowsFixedRoute(detour)) throw new InvalidOperationException("铁炉堡旅店路线未绕开内置墙。");
        }
        var departure = start with { Point = new(-4962.265m, -907.0222m, 504.8201m) };
        var master = new HuntRoutePoint(-4821.125m, -1152.396m, 502.2125m);
        foreach (var planner in new[] { preview, walking })
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var leg = planner.PlanTravelLeg(departure, master, RouteArrival.FlightMaster.Radius, budget.Token);
            Console.WriteLine($"1573 elapsed={timer.ElapsedMilliseconds} length={leg?.Length} correction={leg?.StartCorrection} end={leg?.Waypoints.Last()}");
            if (leg?.StartCorrection is not { } first || leg.Waypoints[0] != first ||
                !RouteArrival.FlightMaster.Contains(leg.Waypoints[^1], master))
                throw new InvalidOperationException("拍卖行起点纠偏后未能到达铁炉堡飞行师。");
            if (planner == preview) continue;
            var trace = leg.SmoothGround!.Open();
            var prior = departure.Point;
            foreach (var point in leg.Waypoints)
            {
                if (trace(prior, point) is not { } hit || Math.Abs(hit.End.Z - point.Z) > .1m)
                    throw new InvalidOperationException($"纠偏路线地面断开 {prior} -> {point}");
                prior = point;
            }
        }
    }
}
