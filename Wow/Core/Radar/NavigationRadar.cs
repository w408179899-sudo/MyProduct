using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Radar;

internal sealed class RadarObstacleSegment
{
    public RadarPoint Start { get; init; }
    public RadarPoint End { get; init; }
    public double Length => Start.DistanceTo(End);
}

internal readonly record struct RadarWall(HuntRoutePoint Start, HuntRoutePoint End)
{
    public bool IsOnFloor(decimal height) =>
        height >= Math.Min(Start.Z, End.Z) - 1.75m && height <= Math.Max(Start.Z, End.Z) + 1.75m;
}
internal readonly record struct RadarDoor(HuntRoutePoint Outside, HuntRoutePoint Inside, bool Bidirectional = true);
internal sealed record RadarDoorCandidate(uint ModelId, uint PlacementId, int PortalIndex,
    HuntRoutePoint Center, RadarDoor? WalkablePassage, bool Bridges = false);
internal sealed record RadarPolygon(long Reference, int Component, HuntRoutePoint[] Boundary);
internal sealed record RadarScene(uint MapId, RadarPolygon[] Polygons, RadarWall[] Collision,
    RadarDoorCandidate[] Candidates, HuntRoutePoint[] Route, bool Reached);

internal sealed record NavigationRadarMap(uint MapId, int ClientBuild, RadarWall[] Walls, RadarDoor[] Doors, Guid Revision = default);

internal interface INavigationRadarStore
{
    NavigationRadarMap Load(uint mapId);
    Task<NavigationRadarMap> SaveAsync(NavigationRadarMap map, CancellationToken token);
}

internal delegate Task<RadarScene> InspectNavigationRadar(string clientDirectory, RoutePosition center,
    decimal floor, HuntRoutePoint? destination, IReadOnlyList<RadarDoor> doors, CancellationToken token);

internal delegate Task<RadarDoor?> ValidateRadarDoor(string clientDirectory, uint mapId, RadarDoor door, CancellationToken token);

internal enum RadarPreviewKind { HandDrawn, ClientMesh }
