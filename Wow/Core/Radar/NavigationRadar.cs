using System.Numerics;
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
internal sealed record RadarPolygon(long Reference, int Component, HuntRoutePoint[] Boundary, bool Underground = false, bool Transition = false)
{
    // Detour triangle indices address boundary vertices first, then interior samples.
    public HuntRoutePoint[] Samples { get; init; } = [];
    public byte[] Triangles { get; init; } = [];
}
internal sealed record RadarScene(uint MapId, RadarPolygon[] Polygons, RadarWall[] Collision,
    RadarDoorCandidate[] Candidates, HuntRoutePoint[] Route, bool Reached);

internal readonly record struct RadarSceneView(uint MapId, decimal Floor, RadarBounds Bounds, RadarDoor[] Doors)
{
    internal bool Covers(RadarSceneView view) => MapId == view.MapId && Floor == view.Floor && Bounds.Contains(view.Bounds) &&
        Doors.AsSpan().SequenceEqual(view.Doors);
}

internal readonly record struct RadarBounds(float MinX, float MinY, float MaxX, float MaxY)
{
    private const float MaxSceneSpan = 448;
    public float Width => MaxX - MinX;
    public float Height => MaxY - MinY;
    public bool CanScanScene => Width is > 0 and <= MaxSceneSpan && Height is > 0 and <= MaxSceneSpan;
    public bool Contains(RadarBounds other) =>
        MinX <= other.MinX && MinY <= other.MinY && MaxX >= other.MaxX && MaxY >= other.MaxY;
    public bool Intersects(RadarBounds other) =>
        MinX <= other.MaxX && MinY <= other.MaxY && MaxX >= other.MinX && MaxY >= other.MinY;

    public RadarBounds WithMargin()
    {
        var x = Width * .2f;
        var y = Height * .2f;
        return new(MinX - x, MinY - y, MaxX + x, MaxY + y);
    }
}

internal readonly record struct RadarTerrainView(RadarBounds Bounds, int Step)
{
    public bool IsOverview => Step == 0;
    public bool Covers(RadarTerrainView other) => Step == other.Step && Bounds.Contains(other.Bounds);

    public RadarTerrainView WithMargin() => this with { Bounds = Bounds.WithMargin() };
}

internal readonly record struct RadarTerrainTriangle(Vector3 A, Vector3 B, Vector3 C, bool Water = false, bool Model = false, ushort Area = 0);
internal sealed record RadarTerrainScene(uint MapId, RadarTerrainView View, RadarBounds Extent,
    RadarBounds[] Coverage, RadarTerrainTriangle[] Triangles)
{
    public bool Covers(RadarTerrainView view) => View.Covers(view) || View.IsOverview && view.IsOverview;
}

internal delegate Task<RadarTerrainScene> ReadRadarTerrain(uint mapId, RadarTerrainView view, CancellationToken token);

internal sealed record NavigationRadarMap(uint MapId, int ClientBuild, RadarWall[] Walls, RadarDoor[] Doors, Guid Revision = default)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RadarWall[]? RemovedBuiltInWalls { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RadarDoor[]? RemovedBuiltInDoors { get; init; }
}

internal interface INavigationRadarStore
{
    NavigationRadarMap Load(uint mapId);
    Task<NavigationRadarMap> SaveAsync(NavigationRadarMap map, CancellationToken token);
}

internal delegate Task<RadarScene> InspectNavigationRadar(string clientDirectory, RoutePosition center,
    decimal floor, HuntRoutePoint? destination, IReadOnlyList<RadarDoor> doors, RadarBounds? viewport, CancellationToken token);

internal delegate Task<RadarDoor?> ValidateRadarDoor(string clientDirectory, uint mapId, RadarDoor door, CancellationToken token);

internal enum RadarPreviewKind { HandDrawn, ClientMesh }
