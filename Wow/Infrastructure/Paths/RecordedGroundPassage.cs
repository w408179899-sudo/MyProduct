using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Paths;

internal sealed record RecordedGroundPassage(string Site, HuntRoutePoint[] Path, bool JumpOnLastStep = false)
{
    private static readonly HuntRoutePoint TowerFoot = new(1665.292m, -4345.958m, 32.476m);
    private static readonly HuntRoutePoint TowerStreet = new(1663.567m, -4350.347m, 30.624m);
    private static readonly HuntRoutePoint AuctionStreet = new(1686.473m, -4460.441m, 18.844m);
    private static readonly HuntRoutePoint AuctionCurb = new(1686.421m, -4461.672m, 18.82142m);

    private static readonly RecordedGroundPassage[] Orgrimmar =
    [
        // The same curb and the flight-tower crossing were observed with client build 71346.
        new("Orgrimmar auction curb", [AuctionCurb, AuctionStreet]),
        new("Orgrimmar auction curb", [AuctionStreet, AuctionCurb]),
        new("Orgrimmar flight tower", [TowerFoot, new(1663.920m, -4349.120m, 31.330m), TowerStreet]),
        new("Orgrimmar flight tower", [new(1660.402m, -4368.846m, 24.500m),
            new(1666.251m, -4356.583m, 29.476m), new(1663.920m, -4349.120m, 31.330m), TowerFoot],
            JumpOnLastStep: true)
    ];

    internal HuntRoutePoint Start => Path[0];
    internal HuntRoutePoint End => Path[^1];
    internal double Length => Path.Zip(Path.Skip(1), PathRecordingBuffer.Distance).Sum();

    internal bool Near(HuntRoutePoint point) =>
        PathRecordingBuffer.Distance(Start, point) <= 180 || PathRecordingBuffer.Distance(End, point) <= 180;

    internal static IReadOnlyList<RecordedGroundPassage> ForMap(uint map) => map == 1 ? Orgrimmar : [];
}
