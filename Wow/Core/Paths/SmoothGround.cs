using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Core.Paths;

// One query per walk. A query can only see the immutable, connected surface prepared by the planner.
internal readonly record struct GroundSample(HuntRoutePoint End, double Clearance);
internal delegate GroundSample? GroundTrace(HuntRoutePoint from, HuntRoutePoint to);
internal sealed record SmoothGround(Func<GroundTrace> Open, HuntMonsterObstacles Obstacles, bool AllowReplan = true)
{
    internal int FirstSmoothLeg { get; init; }
    internal IReadOnlySet<int>? PreciseLegs { get; init; }
    internal IReadOnlyCollection<HuntRoutePoint> CenteredCorners { get; init; } = [];
}
