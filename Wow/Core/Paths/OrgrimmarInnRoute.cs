using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Core.Paths;

internal static class OrgrimmarInnRoute
{
    private static readonly HuntRoutePoint Innkeeper = new(1633.99m, -4439.37m, 15.5167m); // Gryshka 6929
    private static readonly HuntRoutePoint Master = TaxiStation.Catalog.Single(s => s.EntryId == TaxiStation.OrgrimmarEntry).Master;

    // 奥格旅店到飞行师, recorded 2026-12-20. Keep the last tower turn before Doras.
    private static readonly IReadOnlyList<HuntRoutePoint> Points = Array.AsReadOnly<HuntRoutePoint>(
    [
        new(1636.816m, -4442.3m, 15.40646m),
        new(1612.203m, -4427.08m, 11.3501m),
        new(1634.384m, -4422.506m, 14.86916m),
        new(1665.094m, -4399.473m, 19.84869m),
        new(1676.666m, -4394.172m, 20.31886m),
        new(1661.899m, -4376.23m, 24.37875m),
        new(1655.631m, -4358.572m, 24.57408m),
        new(1664.849m, -4346.539m, 32.45369m),
        new(1668.117m, -4339.062m, 32.32078m),
        new(1671.196m, -4331.787m, 34.37946m),
        new(1676.167m, -4332.413m, 36.19558m),
        new(1677.367m, -4337.462m, 38.33557m),
        new(1672.692m, -4339.149m, 40.54526m),
        new(1670.219m, -4334.977m, 42.75825m),
        new(1676.998m, -4333.404m, 46.22303m),
        new(1675.534m, -4338.905m, 48.83624m),
        new(1670.905m, -4338.689m, 50.75058m),
        new(1670.47m, -4332.745m, 53.07915m),
        new(1675.723m, -4331.445m, 55.02185m),
        new(1678.726m, -4336.305m, 56.931m),
        new(1672.239m, -4340.963m, 59.54364m),
        new(1668.167m, -4335.021m, 61.14812m),
        new(1673.154m, -4325.876m, 61.2467m),
        new(1681.107m, -4316.832m, 61.30136m),
        Master
    ]);

    internal static CoordinateRoute? TryCreate(RoutePosition start, HuntRoutePoint destination)
    {
        if (start.MapId != 1 || PathRecordingBuffer.Distance(destination, Master) > .5 ||
            Math.Abs(start.Point.Z - Innkeeper.Z) > 2.5m ||
            (PathRecordingBuffer.Distance(start.Point, Innkeeper) > 6 &&
             PathRecordingBuffer.Distance(start.Point, Points[0]) > 5)) return null;

        var length = Points.Prepend(start.Point).Zip(Points, PathRecordingBuffer.Distance).Sum();
        return new(1, start.Point, Points, length)
        {
            DetailedGround = true, RecordedPassages = 1, ProjectedGoal = Master
        };
    }
}
