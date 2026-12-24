using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;

namespace Wow.Tests;

internal static class SmoothLocalApproachTests
{
    private static readonly HuntMonsterObstacles Empty = HuntMonsterObstacles.Empty;
    private static readonly HuntRoutePoint Goal = new(10, 0, 0);
    private static readonly CoordinateRoute Route = new(0, default,
        [new(4, 2, 0), new(5, 2, 0), new(6, 2, 0), Goal], 11)
    {
        FinalReach = .6m,
        SmoothGround = new(() => (_, to) => new(to, 0), Empty)
    };

    internal static void Widen()
    {
        var clear = new SmoothGround(() => (_, to) => new(to, 2), Empty);
        var direct = ClientGroundNavigation.RefineApproach(Route, Empty, () => clear, default);
        if (!direct.DetailedGround || direct.Waypoints.Count != 1 || direct.Waypoints[0] != Goal ||
            direct.Length != 10 || direct.FinalReach != Route.FinalReach)
            throw new InvalidOperationException("找怪时合并贴边短拐点必须保留原目标和到达距离。");

        var group = Empty.WithForecasts([new(new(5, 0, 0), 1, 2, false)]);
        var around = ClientGroundNavigation.RefineApproach(Route, group, () => clear, default);
        if (around.Waypoints.Count != 2 || around.Waypoints[^1] != Goal || group.Blocks(around) ||
            around.SmoothGround?.Obstacles != group)
            throw new InvalidOperationException("中间有怪群时需要保留安全转弯，不能用直线穿过。");
    }

    internal static void Protected()
    {
        foreach (var route in new[] { Route with { ThroughDoor = true }, Route with { JumpWaypoints = [1] },
            Route with { PreciseCorners = [Route.Waypoints[0]] }, Route with { RecordedPassages = 1 },
            Route with { CenteredCorners = [Route.Waypoints[1]] }, Route with { SmoothGround = null },
            Route with { SmoothGround = Route.SmoothGround! with { AllowReplan = false } } })
        {
            if (ClientGroundNavigation.RefineApproach(route, Empty,
                    () => throw new InvalidOperationException("特殊路线不应触发精细地面查询。"), default) != route)
                throw new InvalidOperationException("禁止修改特殊路线。");
        }

        var gap = new SmoothGround(() => (from, to) => from.X < 5 && to.X >= 5 ? null : new(to, 2), Empty);
        var upstairs = new SmoothGround(() => (_, to) => new(to with { Z = 8 }, 2), Empty);
        foreach (var fine in new SmoothGround?[] { null, gap, upstairs })
            if (ClientGroundNavigation.RefineApproach(Route, Empty, () => fine, default) != Route)
                throw new InvalidOperationException("精细网格不可用、断开或与原楼层不匹配时应保留原路线。");
    }
}
