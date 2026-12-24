using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Tests;

internal static class SmoothSideInterceptTests
{
    internal static void TangentialDanger() => Intercept(pack: false, corridor: false);
    internal static void TangentialPack() => Intercept(pack: true, corridor: false);
    internal static void NoSideExitStops()
    {
        Intercept(pack: false, corridor: true);
        Intercept(pack: true, corridor: true);
    }

    private static void Intercept(bool pack, bool corridor)
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var origin = new HuntRoutePoint(0, 0, 0);
        var goal = new HuntRoutePoint(25, 0, 0);
        var previous = new HuntWorld(new(1, 1, 1, Guid.NewGuid(), 1),
            new(1, origin, DateTimeOffset.UnixEpoch), HuntLife.Alive, new(Guid.Empty, 0, false, false), null, 7);
        var current = previous with { Position = new(1, origin, DateTimeOffset.UnixEpoch.AddMilliseconds(700)) };
        var ground = new SmoothGround(() => (_, p) =>
            corridor && (p.X < 0 || p.Y != 0) ? null : new(p, 2), HuntMonsterObstacles.Empty);
        var progress = new HuntController.HuntRouteProgress(static o => o);
        var request = progress.Track((new CoordinateRoute(1, origin, [goal], 25) { SmoothGround = ground }).ToWalkRequest());

        // A 6 yd/s crossing moves 4.2 yards per scan. The current circle misses the
        // entire road. Future circles cover the origin, so a tangent can look safe.
        HuntMonsterObstacles Scan(decimal gap)
        {
            NearbyMonster[] units = pack
                ? [new(first, 1, "侧面甲", new(0, 18 + gap, 0), Level: 7, Aggressive: true),
                   new(second, 2, "侧面乙", new(-1, 18 + gap, 0), Level: 7, Aggressive: true)]
                : [new(first, 1, "侧面危险怪", new(0, 40 + gap, 0), Level: 11, Aggressive: true)];
            return HuntMonsterObstacles.From(units, 7, settings: new() { GroupRadius = 18, DangerRadius = 40 });
        }

        var live = Scan(2);
        var next = Scan(-2.2m);
        var straight = new HuntRoutePoint(4.9m, 0, 0);
        if (live.Blocks(origin, goal) || !next.Blocks(straight, straight) ||
            progress.BlocksWithin(previous, Scan(6.2m), 12) || request.TakeAvoidance!(previous.Position) is not null)
            throw new InvalidOperationException("首帧应能直行，维持 7 码每秒直走到下一次扫描才会入圈。");

        var stop = progress.BlocksWithin(current, live, 12);
        var escape = request.TakeAvoidance!(current.Position);
        if (corridor)
        {
            if (!stop || escape is not null)
                throw new InvalidOperationException("侧面怪物即将压过来，只有会入圈的前路时必须中断，不能沿切线继续走。");
            return;
        }
        if (stop || escape is not { Waypoints.Count: > 0 } || live.Blocks(escape))
            throw new InvalidOperationException("侧面怪物即将压过来，开阔地应立即改道或退让。");
        var position = origin;
        var remaining = 4.9;
        foreach (var target in escape.Waypoints)
        {
            var length = RouteFollower.Distance(position, target);
            if (length > remaining)
            {
                var fraction = (decimal)(remaining / length);
                position = new(position.X + (target.X - position.X) * fraction,
                    position.Y + (target.Y - position.Y) * fraction, 0);
                break;
            }
            position = target;
            remaining -= length;
        }
        if (next.Blocks(position, position))
            throw new InvalidOperationException("改道后按 7 码每秒行走，下一轮扫描时仍在移动怪物的圈内。");
    }
}
