using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal static class OrgrimmarAuctionRoute
{
    private static readonly HuntRoutePoint Landing = TaxiStation.Catalog.Single(s => s.EntryId == 3310).Landing;
    private static readonly HuntRoutePoint Auctioneer = new(1687.257m, -4464.714m, 20.06493m); // 萨苏恩 8673

    // One-way descent on 71346. Keep the original mesh corner flags and tower-to-street crossing.
    private static readonly (HuntRoutePoint Point, bool Centered)[] Descent =
    [
        (new(1668.566m, -4333.148m, 61.24034m), true),
        (new(1667.334m, -4336.541m, 61.30564m), true),
        (new(1671.523m, -4339.727m, 60.0753m), true),
        (new(1675.584m, -4338.416m, 58.40891m), false),
        (new(1676.084m, -4337.666m, 58.00891m), false),
        (new(1676.334m, -4334.416m, 56.10891m), false),
        (new(1675.584m, -4333.666m, 55.60891m), false),
        (new(1673.584m, -4332.916m, 54.30891m), false),
        (new(1670.316m, -4332.148m, 53.30968m), true),
        (new(1671.084m, -4336.166m, 51.90891m), false),
        (new(1671.834m, -4337.416m, 51.10891m), false),
        (new(1672.334m, -4338.166m, 50.60891m), false),
        (new(1675.084m, -4337.916m, 49.00891m), false),
        (new(1677.395m, -4337.727m, 48.22063m), true),
        (new(1677.645m, -4334.105m, 46.72285m), true),
        (new(1675.334m, -4333.666m, 46.00891m), false),
        (new(1674.334m, -4333.166m, 45.20892m), false),
        (new(1673.084m, -4333.166m, 44.60891m), false),
        (new(1669.584m, -4335.291m, 42.85315m), true),
        (new(1671.148m, -4339.227m, 41.26805m), true),
        (new(1675.334m, -4338.166m, 39.40891m), false),
        (new(1678.102m, -4338.934m, 38.75886m), true),
        (new(1679.209m, -4335.041m, 37.45891m), true),
        (new(1675.584m, -4333.166m, 36.40891m), false),
        (new(1674.334m, -4332.416m, 35.70892m), false),
        (new(1672.834m, -4332.416m, 35.00891m), false),
        (new(1670.334m, -4334.916m, 33.40891m), false),
        (new(1665.292m, -4345.958m, 32.46158m), false),
        (new(1665.292m, -4345.958m, 32.476m), false),
        (new(1663.920m, -4349.120m, 31.330m), false),
        (new(1663.567m, -4350.347m, 30.624m), false),
        (new(1670.084m, -4430.916m, 18.96257m), false),
        (new(1669.523m, -4432.977m, 19.49792m), true),
        (new(1686.53m, -4461.077m, 18.86257m), false),
    ];

    private static readonly IReadOnlyList<HuntRoutePoint> Points = Array.AsReadOnly(Descent.Select(p => p.Point).ToArray());
    private static readonly IReadOnlyList<HuntRoutePoint> Corners =
        Array.AsReadOnly(Descent.Where(p => p.Centered).Select(p => p.Point).ToArray());

    // Only the surveyed counter position and its recorded approach share a known terminal segment.
    internal static bool IsRecordedEndpoint(uint map, HuntRoutePoint point, HuntRoutePoint target) =>
        map == 1 && point == Points[^1] && target with { RecordedAt = null } == Auctioneer;

    internal static bool NearCounter(uint map, HuntRoutePoint target) =>
        map == 1 && PathRecordingBuffer.Distance(target, Auctioneer) <= 1;

    internal static CoordinateRoute? TryCreate(RoutePosition start, HuntRoutePoint destination, double reach)
    {
        if (!NearCounter(start.MapId, destination) ||
            Math.Abs(destination.Z - Points[^1].Z) > 2.5m ||
            PathRecordingBuffer.Distance(Points[^1], destination) + .85 > reach)
            return null;

        var first = PathRecordingBuffer.Distance(start.Point, Landing) <= 1 ? 0 : ResumeIndex(start.Point);
        if (first < 0) return null;
        var remaining = first == 0 ? Points : Points.Skip(first).ToArray();
        var length = PathRecordingBuffer.Distance(start.Point, remaining[0]);
        for (var i = 1; i < remaining.Count; i++)
            length += PathRecordingBuffer.Distance(remaining[i - 1], remaining[i]);
        return new(start.MapId, start.Point, remaining, length)
        {
            DetailedGround = true,
            RecordedPassages = 1,
            CenteredCorners = first == 0 ? Corners : Corners.Where(remaining.Contains).ToArray(),
            ProjectedGoal = Points[^1]
        };
    }

    // Match the actual stair segment in 3D. XY alone also matches the floors above and below.
    private static int ResumeIndex(HuntRoutePoint here)
    {
        var best = double.PositiveInfinity;
        var index = -1;
        for (var i = 0; i < Descent.Length; i++)
        {
            var a = i == 0 ? Landing : Points[i - 1];
            var b = Points[i];
            var x = b.X - a.X;
            var y = b.Y - a.Y;
            var span = x * x + y * y;
            if (span == 0) continue;
            var t = Math.Clamp(((here.X - a.X) * x + (here.Y - a.Y) * y) / span, 0m, 1m);
            var projection = new HuntRoutePoint(a.X + x * t, a.Y + y * t, a.Z + (b.Z - a.Z) * t);
            var distance = PathRecordingBuffer.Distance(here, projection);
            if (distance >= best || distance > 1.25 || Math.Abs(here.Z - projection.Z) > .8m) continue;
            best = distance;
            index = i;
        }
        return index;
    }
}
