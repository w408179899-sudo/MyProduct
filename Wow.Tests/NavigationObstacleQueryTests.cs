using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class NavigationObstacleQueryTests
{
    public static void DynamicCirclesReuseGround()
    {
        NavigationBundleTests.WithHuntPlatforms([(0, 156, 0, 84, 7)], (directory, cache) =>
        {
            var start = new RoutePosition(34, new(-9, -42, 7), DateTimeOffset.UnixEpoch);
            var goal = new HuntRoutePoint(-146, -42, 7);
            var writer = new NavigationMeshCache(Path.Combine(directory, "mesh-cache"), requireStorage: true);
            ClientGroundNavigation.Prebuild(directory, writer, 34, null, default, complete: true);
            using var archive = BundledNavigationArchive.Open(directory);
            Check(cache.IsPrepared(archive, 34), "完整预生成的地图没有被识别。");
            var direct = ClientGroundNavigation.Plan(archive, start, goal, default, cache: cache);
            var detailed = ClientGroundNavigation.Plan(archive, start, goal, default, cache: cache, detailed: true);
            var warm = cache.Statistics;
            Check(warm.DiskHits > 0 && warm.Builds == 0, "冷启动必须从预生成缓存读取地面。");
            for (var i = 0; i < 8; i++)
            {
                var obstacles = HuntMonsterObstacles.Empty.WithForecasts([
                    new(new(-59 - i, -42, 7), 16, 4, true),
                    new(new(-78 - i, -38, 7), 13, 4, true),
                    new(new(-100 - i, -42, 7), 8, 4, false)]);
                Check(obstacles.Blocks(direct), "测试危险圈未挡住原路线。");
                var detour = ClientGroundNavigation.Plan(archive, start, goal, default, cache: cache,
                    monsterObstacles: obstacles, detailed: i % 2 == 1);
                var expected = i % 2 == 1 ? detailed : direct;
                Check(detour.Waypoints.Count > 1 && !obstacles.Blocks(detour) && detour.Waypoints[^1] == expected.Waypoints[^1],
                    "多个重叠圆和移动的危险圆应保持原终点且逐段避开。");
                var local = ClientGroundNavigation.PlanLocal(archive, start, [goal, new(-59 - i, -42, 7)], true,
                    null, cache, default, obstacles);
                Check(local[0] is { } route && !obstacles.Blocks(route) && local[1] is null,
                    "附近批量寻路必须绕开动态圆并拒绝危险终点。");
            }
            var upper = HuntMonsterObstacles.Empty.WithForecasts([new(new(-60, -42, 22), 12, 4, true)]);
            var restored = ClientGroundNavigation.Plan(archive, start, goal, default, cache: cache, monsterObstacles: upper);
            Check(restored.Waypoints.SequenceEqual(direct.Waypoints), "另一楼层的危险圆不可改变当前路线。");
            // The funnel path turns on a shared tile vertex. Raycast and nearest-poly
            // may choose different faces there even though the surface is continuous.
            var group = HuntMonsterObstacles.Empty.WithForecasts([
                new(new(-54, -48, 7), 18, 3, false), new(new(-73, -48, 7), 18, 3, false)]);
            var across = ClientGroundNavigation.PlanLocal(archive, start with { Point = new(-10, -48, 7) },
                [new(-130, -48, 7)], false, null, cache, default, group)[0];
            Check(across is { Waypoints.Count: > 1 } && !group.Blocks(across),
                "重叠怪群附近的同层区块接缝应允许连续绕行。");
            var wall = HuntMonsterObstacles.Empty.WithWallMargins(Enumerable.Range(0, 81)
                .Select(i => new HuntMonsterCircle(new(-80, -17 - i * .625m, 7), 1.1m, 1.75m, false)).ToList());
            var around = ClientGroundNavigation.Plan(archive, start with { Point = new(-75, -42, 7) },
                new(-85, -42, 7), default, cache: cache, monsterObstacles: wall);
            Check(!wall.Blocks(around) && around.Waypoints.Any(p => p.Y < -67 || p.Y > -17),
                "连续手绘墙必须绕过端点，不能只绕开与原路线相交的几段。");
            var after = cache.Statistics;
            Check(after.Builds == warm.Builds && after.Decodes == warm.Decodes && after.MemoryHits > warm.MemoryHits,
                "动态绕圈时应只使用已加载的静态网格。");
        });
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
