using System.Diagnostics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast;
using DotRecast.Recast.Geom;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

internal static partial class ClientGroundNavigation
{
    private const float CellSize = .50f;
    private const float CellHeight = .20f;
    private const int CellsPerTile = 192;
    private const float TileSize = CellsPerTile * CellSize;
    private const float Origin = -WowMapGeometry.WorldOrigin;
    private const float AgentRadius = 1.1f;
    private const float AgentHeight = 2f;
    internal const float AgentClimb = .60f;
    private const int PolygonVertices = 6;
    private const int TileBudget = 768;
    private const int Border = 6;
    private const float DefaultGoalHeightTolerance = 1.75f;
    private static readonly float[] LocalSearchMargins = [72];
    private static readonly float[] DetailedTravelSearchMargins = [72, 180, 240, 360];
    private static readonly float[] LongTravelSearchMargins = [.. DetailedTravelSearchMargins, 540, 720];
    private static readonly float[] GroundSearchMargins = [72, 180, 360, 720];
    private static readonly int WorldTileCount = (int)Math.Ceiling(-2 * Origin / TileSize);
    private static readonly RcConfig Config = new(true, CellsPerTile, CellsPerTile, Border,
        RcPartition.WATERSHED, CellSize, CellHeight, 42, AgentHeight, AgentRadius, AgentClimb,
        1.0f, 4.0f, 12, 1.0f, PolygonVertices, 6, 1, true, true, true, new RcAreaModification(1), true);
    private const float DetailedCellSize = .25f;
    private const float DetailedRadius = .6f;
    private static readonly RcConfig DetailedConfig = new(true, 384, 384, Border,
        RcPartition.WATERSHED, DetailedCellSize, .10f, 42, AgentHeight, DetailedRadius, AgentClimb,
        1.0f, 4.0f, 12, 1.0f, PolygonVertices, 6, 1, true, true, true, new RcAreaModification(1), true);

    public static CoordinateRoute Plan(string selectedDirectory, RoutePosition position, HuntRoutePoint goal, CancellationToken token,
        Action<IReadOnlyDictionary<string, object?>>? reportSearch = null, IReadOnlyList<RadarDoor>? doors = null,
        NavigationMeshCache? cache = null)
    {
        token.ThrowIfCancellationRequested();
        using var archive = BundledNavigationArchive.Open(selectedDirectory);
        return Plan(archive, position, goal, token, reportSearch, doors, cache);
    }

    internal static CoordinateRoute Plan(IWowNavigationArchive archive, RoutePosition position, HuntRoutePoint goal,
        CancellationToken token, Action<IReadOnlyDictionary<string, object?>>? reportSearch = null,
        IReadOnlyList<RadarDoor>? doors = null, NavigationMeshCache? cache = null, double goalReach = 0,
        Func<CoordinateRoute, bool>? acceptRoute = null, IReadOnlyList<RadarWall>? goalWalls = null,
        HuntMonsterObstacles? monsterObstacles = null, bool detailed = false, bool expandDetailedArea = false,
        float? goalHeightTolerance = null, List<float>? searchMargins = null, bool refineEndpoints = false,
        Func<HuntRoutePoint, HuntRoutePoint, bool>? smoothPassage = null,
        Func<CoordinateRoute?>? recoverStart = null, Func<HuntRoutePoint, bool>? checkStand = null)
    {
        var start = ToMesh(position.Point);
        var end = ToMesh(goal);
        token.ThrowIfCancellationRequested();
        var source = new WowMapGeometry(archive, position.MapId, cache);
        // Both resolutions cover the same 96-yard tiles. Detour links matching edges at
        // their actual heights, so one corridor must connect both ends without a straight-line splice.
        var fineTiles = refineEndpoints
            ? Corridor(start, start, 144).Concat(Corridor(end, end, 144)).ToHashSet()
            : null;
        var tileSource = new NavigationTiles(archive, source, position.MapId, cache, token, detailed: detailed, fineTiles: fineTiles);
        var nav = NewMesh();
        var links = new DoorLinks(source, doors, token);
        var built = new HashSet<(int X, int Z)>();
        var meshTiles = 0;
        var triedDoors = false;
        var preferWidth = monsterObstacles?.Circles.Count is null or 0 && goalWalls?.Count is null or 0;
        var margins = !detailed ? GroundSearchMargins : !expandDetailedArea ? LocalSearchMargins :
            HorizontalDistance(start, end) > 160 ? LongTravelSearchMargins : DetailedTravelSearchMargins;
        foreach (var margin in margins)
        {
            searchMargins?.Add(margin);
            var started = Stopwatch.StartNew();
            var tiles = Corridor(start, end, margin).Where(tile => !built.Contains(tile)).ToArray();
            if (built.Count + tiles.Length > TileBudget)
                throw new InvalidOperationException("寻路区域太大，请先输入更近的中途坐标。");
            foreach (var tile in tiles)
            {
                token.ThrowIfCancellationRequested();
                var mesh = tileSource.Make(tile.X, tile.Z, links);
                if (mesh is not null)
                {
                    if (!nav.AddTile(mesh, 0, 0, out _).Succeeded())
                        throw new InvalidOperationException("无法拼接地面导航网格。");
                    meshTiles++;
                }
                built.Add(tile);
            }
            token.ThrowIfCancellationRequested();
            var details = new Dictionary<string, object?>();
            details["validatedDoorCount"] = links.EnableConnected(nav);
            var outcome = FindPath(nav, start, end, out var route, details, token: token, preferWidth: preferWidth,
                acceptAdjusted: AcceptAdjusted);
            if (recoverStart is not null && outcome != SearchOutcome.Reached && SuspectStart(details))
            {
                // One checked departure before expanding the same failed corridor.
                var corrected = recoverStart();
                recoverStart = null;
                if (corrected is not null && Accept(corrected)) return corrected;
            }
            if (outcome == SearchOutcome.PartialCorridor && !triedDoors)
            {
                triedDoors = true;
                var candidates = DiscoverDoors(source, nav, NearbyPortals(source, start, end, token), token);
                var active = AddDiscoveredDoors(tileSource, nav, links, candidates, token);
                if (active > 0)
                {
                    details["validatedDoorCount"] = active;
                    outcome = FindPath(nav, start, end, out route, details, token: token, preferWidth: preferWidth,
                        acceptAdjusted: AcceptAdjusted);
                }
                details["portalCandidates"] = candidates.Length;
                details["portalBridges"] = candidates.Count(door => door.Bridges);
            }
            details["outcome"] = outcome.ToString();
            details["searchMargin"] = margin;
            details["addedTileCount"] = tiles.Length;
            details["testedTileCount"] = built.Count;
            details["meshTileCount"] = meshTiles;
            tileSource.Report(details);
            details["attemptMs"] = started.ElapsedMilliseconds;
            reportSearch?.Invoke(details);
            HuntMonsterObstacles? avoid = null;
            if (outcome == SearchOutcome.Reached)
            {
                var exact = CreateRoute(position, start, route, details) with { DetailedGround = detailed };
                if (Accept(exact)) return PrepareGround(exact, nav, smoothPassage, monsterObstacles, token);
                // Keep an in-range interaction on this side of a wall ahead of a
                // long detour. Rasterized clearance can otherwise erase the stand.
                if (monsterObstacles is { } limits && limits.ForSteering != limits && goalReach > 0 &&
                    goalWalls is { Count: > 0 } && WallLandingSamples(end, goalWalls, (float)goalReach).Any())
                {
                    var stand = FindRouteNear(nav, position, start, end, (float)goalReach,
                        goalHeightTolerance ?? DefaultGoalHeightTolerance,
                        candidate => !limits.ForSteering.Blocks(candidate) &&
                            !limits.CoversDanger(candidate.Waypoints.LastOrDefault(candidate.Start)) &&
                            acceptRoute?.Invoke(candidate) != false, goalWalls, token, preferWidth, out _, checkStand);
                    if (stand is not null)
                        return PrepareGround(stand with { DetailedGround = detailed }, nav, smoothPassage, limits, token);
                }
                if (monsterObstacles?.Blocks(exact) == true)
                {
                    avoid = monsterObstacles;
                    details = [];
                    if (FindPath(nav, start, end, out route, details, token: token, preferWidth: false,
                        acceptAdjusted: AcceptAdjusted, avoid: avoid) == SearchOutcome.Reached)
                    {
                        var detour = CreateRoute(position, start, route, details) with { DetailedGround = detailed };
                        if (Accept(detour)) return PrepareGround(detour, nav, smoothPassage, monsterObstacles, token);
                    }
                }
            }
            var hasNearbyGround = false;
            if (goalReach > 0 && outcome != SearchOutcome.StartOutside)
            {
                var nearby = FindRouteNear(nav, position, start, end, (float)goalReach, goalHeightTolerance ?? DefaultGoalHeightTolerance,
                    Accept, goalWalls ?? [], token, preferWidth, out hasNearbyGround, checkStand, avoid);
                if (nearby is not null) return PrepareGround(nearby with { DetailedGround = detailed }, nav,
                    smoothPassage, monsterObstacles, token);
            }
            if (outcome == SearchOutcome.StartOutside)
                throw new InvalidOperationException("当前位置附近没有可走的地面，请先移动到开阔地。");
            if (outcome == SearchOutcome.EndOutside && !hasNearbyGround)
                throw new InvalidOperationException("目标坐标附近没有可走的地面，请检查 XYZ。");
        }
        throw new InvalidOperationException("目标没有可达的同层地面路线，请检查目标坐标和 Z 高度。");

        bool Accept(CoordinateRoute route) => monsterObstacles?.Blocks(route) != true &&
            monsterObstacles?.CoversDanger(route.Waypoints.LastOrDefault(route.Start)) != true && acceptRoute?.Invoke(route) != false;

        bool AcceptAdjusted(RcVec3f[] points) => Accept(CreateRoute(position, start, points, []));
    }

    private static CoordinateRoute? FindRouteNear(DtNavMesh mesh, RoutePosition position, RcVec3f start, RcVec3f goal,
        float reach, float heightTolerance, Func<CoordinateRoute, bool> acceptRoute, IReadOnlyList<RadarWall> walls,
        CancellationToken token, bool preferWidth, out bool hasGround, Func<HuntRoutePoint, bool>? checkStand,
        HuntMonsterObstacles? avoid = null)
    {
        var query = new DtNavMeshQuery(mesh);
        var filter = new DtQueryDefaultFilter();
        var nearbyPolygons = new long[1024];
        query.QueryPolygons(goal, new(reach, heightTolerance, reach), filter, nearbyPolygons, out var count, nearbyPolygons.Length);
        var candidates = new HashSet<RcVec3f>();
        for (var index = 0; index < count; index++)
        {
            mesh.ClosestPointOnPoly(nearbyPolygons[index], goal, out var projected, out _);
            AddCandidate(projected);
        }
        foreach (var sample in WallLandingSamples(goal, walls, reach))
            if (Project(query, filter, sample, out _, out var ground, heightTolerance)) AddCandidate(ground);
        var tried = new HashSet<RcVec3f>();
        hasGround = false;
        // Reuse the same mesh and never retry a rejected stand in a wider ring.
        for (var radius = Math.Min(checkStand is null ? 2f : .85f, reach); ; radius = Math.Min(reach,
            checkStand is null ? radius * 2 : radius switch { < 1.5f => 1.5f, < 2.5f => 2.5f, < 3 => 3, < 4 => 4, _ => reach }))
        {
            token.ThrowIfCancellationRequested();
            var floorTolerance = Math.Min(heightTolerance, Math.Max(DefaultGoalHeightTolerance, radius));
            foreach (var direction in RecoveryDirections)
            {
                var sample = new RcVec3f(goal.X + direction.X * radius * .8f, goal.Y, goal.Z + direction.Y * radius * .8f);
                if (Project(query, filter, sample, out _, out var ground, floorTolerance)) AddCandidate(ground);
            }
            foreach (var candidate in candidates.Where(point => GoalGap(point) <= radius &&
                    Math.Abs(point.Y - goal.Y) <= floorTolerance && !tried.Contains(point))
                .OrderBy(point => MathF.Round(GoalGap(point), 2)).ThenBy(point => HorizontalDistance(start, point)).Take(24))
            {
                token.ThrowIfCancellationRequested();
                tried.Add(candidate);
                hasGround = true;
                if (checkStand?.Invoke(ToWorld(candidate)) == false) continue;
                var details = new Dictionary<string, object?>();
                if (FindPath(mesh, start, candidate, out var points, details, targetHeightTolerance: DefaultGoalHeightTolerance,
                        token: token, preferWidth: preferWidth, acceptAdjusted: Adjusted, avoid: avoid) != SearchOutcome.Reached) continue;
                var landing = points.Length == 0 ? start : points[^1];
                if (GoalGap(landing) > reach || Math.Abs(landing.Y - goal.Y) > floorTolerance) continue;
                var route = CreateRoute(position, start, points, details) with { ProjectedGoal = ToWorld(landing) };
                if (acceptRoute(route)) return route;
            }
            if (radius == reach) return null;
        }

        bool Adjusted(RcVec3f[] points) => acceptRoute(CreateRoute(position, start, points, []));

        void AddCandidate(RcVec3f ground)
        {
            if (GoalGap(ground) <= reach && Math.Abs(ground.Y - goal.Y) <= heightTolerance) candidates.Add(ground);
        }

        float GoalGap(RcVec3f point)
        {
            var horizontal = HorizontalDistance(point, goal);
            var height = point.Y - goal.Y;
            return MathF.Sqrt(horizontal * horizontal + height * height);
        }
    }

    private static bool SuspectStart(Dictionary<string, object?> details) =>
        details.GetValueOrDefault("startProjected") is false ||
        details.GetValueOrDefault("startProjectionZ") is float dz && dz < -.69f;

    internal static IReadOnlyList<CoordinateRoute?> PlanLocal(IWowNavigationArchive archive, RoutePosition position,
        IReadOnlyList<HuntRoutePoint> destinations, bool projectGround, IReadOnlyList<RadarDoor>? doors,
        NavigationMeshCache? cache, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null,
        Func<HuntRoutePoint, HuntRoutePoint, bool>? smoothPassage = null,
        Func<HuntRoutePoint, CoordinateRoute?>? recoverStart = null)
    {
        var results = new CoordinateRoute?[destinations.Count];
        if (destinations.Count == 0) return results;
        var start = ToMesh(position.Point);
        var targets = destinations.Select(point => InMapBounds(point) ? ToMesh(point) : (RcVec3f?)null).ToArray();
        var mesh = LoadLocalMesh(archive, position.MapId, start, targets, 72f, doors, cache, token);
        var tolerance = projectGround ? 12f : 2.5f;
        var terrain = projectGround && monsterObstacles?.Circles.Any(c => c.IsDanger) == true
            ? new DtNavMeshQuery(mesh) : null;
        var filter = new DtQueryDefaultFilter();
        var suspect = false;
        for (var index = 0; index < targets.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (targets[index] is not { } end) continue;
            var route = PlanOn(end);
            if (route is null && suspect && recoverStart is not null)
            {
                var corrected = recoverStart(destinations[index]);
                if (corrected is not null && monsterObstacles?.CoversDanger(corrected.Waypoints[^1]) != true)
                    results[index] = corrected;
                continue;
            }
            if (route is not null && monsterObstacles?.CoversDanger(route.Waypoints.LastOrDefault(route.Start)) == true) continue;
            if (route is not null && monsterObstacles?.Blocks(route) == true)
            {
                var landing = route.Waypoints.Count == 0 ? route.Start : route.Waypoints[^1];
                if (monsterObstacles.Blocks(landing, landing)) continue;
                route = PlanOn(end, monsterObstacles);
                if (route is not null && monsterObstacles.Blocks(route)) continue;
            }
            if (terrain is not null && route is { Waypoints.Count: > 0 } && AtFoot(ToMesh(route.Waypoints[^1])))
                route = route with { AtFootOfSlope = true };
            results[index] = route is null || smoothPassage is null ? route :
                PrepareGround(route, mesh, smoothPassage, monsterObstacles, token);
        }
        return results;

        bool AtFoot(RcVec3f point)
        {
            // A level shelf below a rising slope, with flat ground on the opposite side.
            for (var i = 0; i < 8; i++)
            {
                var angle = i * MathF.PI / 4;
                var dx = MathF.Cos(angle);
                var dz = MathF.Sin(angle);
                if (Sample(9, out var high) && high >= 3 && Sample(5, out var mid) && mid >= 1 && mid < high &&
                    Sample(2, out var near) && Math.Abs(near) <= .8f &&
                    Sample(-6, out var open) && Math.Abs(open) <= 1.5f) return true;

                bool Sample(float distance, out float rise)
                {
                    var ok = Project(terrain!, filter, new(point.X + dx * distance, point.Y, point.Z + dz * distance),
                        out _, out var projected, 8, .75f);
                    rise = projected.Y - point.Y;
                    return ok;
                }
            }
            return false;
        }

        CoordinateRoute? PlanOn(RcVec3f end, HuntMonsterObstacles? avoid = null)
        {
            var details = new Dictionary<string, object?>();
            var outcome = FindPath(mesh, start, end, out var points, details, targetHeightTolerance: tolerance,
                    token: token, preferWidth: false, improveCorners: false, avoid: avoid);
            suspect = SuspectStart(details);
            return outcome == SearchOutcome.Reached ? CreateRoute(position, start, points, details) : null;
        }
    }

    private static CoordinateRoute CreateRoute(RoutePosition position, RcVec3f start, RcVec3f[] points,
        Dictionary<string, object?> details) => new(position.MapId, position.Point, points.Select(ToWorld).ToArray(), Measure(start, points),
        details.TryGetValue("doorCrossings", out var crossings) && crossings is int count && count > 0)
        {
            PreciseCorners = details.GetValueOrDefault("doorPoints") is HashSet<RcVec3f> doors
                ? doors.Select(ToWorld).ToHashSet() : [],
            DoorExits = details.GetValueOrDefault("doorExits") is List<int> exits ? exits.ToArray() : [],
            CenteredCorners = details.GetValueOrDefault("centeredCorners") is RcVec3f[] centered
                ? centered.Select(ToWorld).ToHashSet() : []
        };

    internal static int FindDirect(IWowNavigationArchive archive, RoutePosition position, IReadOnlyList<HuntRoutePoint> destinations,
        NavigationMeshCache? cache, CancellationToken token)
    {
        if (destinations.Count == 0) return -1;
        var start = ToMesh(position.Point);
        var targets = destinations.Select(point => InMapBounds(point) ? ToMesh(point) : (RcVec3f?)null).ToArray();
        var mesh = LoadLocalMesh(archive, position.MapId, start, targets, 2f, null, cache, token);
        var query = new DtNavMeshQuery(mesh);
        var filter = new DtQueryDefaultFilter();
        if (!Project(query, filter, start, out var startRef, out var a)) return -1;

        // A ray can pass over the target on the wrong floor. Require its final polygon to match.
        for (var index = 0; index < targets.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (targets[index] is not { } end || !Project(query, filter, end, out var endRef, out var b)) continue;
            if (HasContinuousGround(query, filter, startRef, a, endRef, b))
                return index;
        }
        return -1;
    }

    internal static bool IsOutsideWalkableGround(IWowNavigationArchive archive, RoutePosition position,
        NavigationMeshCache? cache, CancellationToken token)
    {
        if (!InMapBounds(position.Point)) return false;
        var start = ToMesh(position.Point);
        var mesh = LoadLocalMesh(archive, position.MapId, start, [start], 2f, null, cache, token);
        return MeshTiles(mesh).Any() && !Project(new DtNavMeshQuery(mesh), new DtQueryDefaultFilter(), start, out _, out _);
    }

    private static DtNavMesh LoadLocalMesh(IWowNavigationArchive archive, uint map, RcVec3f start, IReadOnlyList<RcVec3f?> targets,
        float margin, IReadOnlyList<RadarDoor>? doors, NavigationMeshCache? cache, CancellationToken token,
        bool detailed = false, bool sequential = false)
    {
        var source = new WowMapGeometry(archive, map, cache);
        var tiles = new NavigationTiles(archive, source, map, cache, token, detailed);
        var mesh = NewMesh();
        var links = new DoorLinks(source, doors, token);
        var covered = new HashSet<(int X, int Z)>();
        var endpoints = targets.OfType<RcVec3f>();
        if (!sequential) endpoints = endpoints.OrderBy(point => HorizontalDistance(start, point));
        var from = start;
        foreach (var end in endpoints)
        {
            foreach (var tile in Corridor(from, end, margin))
            {
                token.ThrowIfCancellationRequested();
                if (covered.Count >= TileBudget) break;
                if (!covered.Add(tile)) continue;
                var data = tiles.Make(tile.X, tile.Z, links);
                if (data is not null && !mesh.AddTile(data, 0, 0, out _).Succeeded())
                    throw new InvalidOperationException("无法拼接地面导航网格。");
            }
            if (sequential) from = end;
        }
        links.EnableConnected(mesh);
        return mesh;
    }

    private static DtNavMesh NewMesh()
    {
        var nav = new DtNavMesh();
        if (!nav.Init(new DtNavMeshParams
        {
            orig = new(Origin, 0, Origin), tileWidth = TileSize, tileHeight = TileSize,
            maxTiles = TileBudget, maxPolys = 16_384
        }, PolygonVertices).Succeeded())
            throw new InvalidOperationException("无法初始化地面导航网格。");
        return nav;
    }

    private static DtNavMeshCreateParams? BuildTile(WowMapGeometry source, int x, int z, CancellationToken token,
        bool detailed = false)
    {
        var pad = (detailed ? DetailedCellSize : CellSize) * Border;
        var minX = Origin + x * TileSize;
        var minZ = Origin + z * TileSize;
        var geometry = source.Read(minX - pad, minZ - pad, minX + TileSize + pad, minZ + TileSize + pad, token);
        if (geometry.Triangles.Count == 0) return null;
        var input = new RcSampleInputGeomProvider(geometry.Vertices, geometry.Triangles);
        var boundsMin = new RcVec3f(Origin, input.GetMeshBoundsMin().Y - 2, Origin);
        var boundsMax = new RcVec3f(-Origin, input.GetMeshBoundsMax().Y + 2, -Origin);
        var result = new RcBuilder().Build(input, new RcBuilderConfig(detailed ? DetailedConfig : Config, boundsMin, boundsMax, x, z), false);
        var mesh = result.Mesh;
        if (mesh.npolys == 0) return null;
        Array.Fill(mesh.flags, 1);
        var detail = result.MeshDetail;
        return new DtNavMeshCreateParams
        {
            verts = mesh.verts, vertCount = mesh.nverts, polys = mesh.polys, nvp = mesh.nvp,
            polyFlags = mesh.flags, polyAreas = mesh.areas, polyCount = mesh.npolys,
            detailMeshes = detail.meshes, detailVerts = detail.verts, detailVertsCount = detail.nverts,
            detailTris = detail.tris, detailTriCount = detail.ntris, tileX = x, tileZ = z,
            bmin = mesh.bmin, bmax = mesh.bmax, cs = mesh.cs, ch = mesh.ch,
            walkableHeight = AgentHeight, walkableRadius = detailed ? DetailedRadius : AgentRadius,
            walkableClimb = AgentClimb, buildBvTree = true
        };
    }

    private static SearchOutcome FindPath(DtNavMesh nav, RcVec3f start, RcVec3f end, out RcVec3f[] waypoints,
        Dictionary<string, object?> details, bool allowPartial = false, float targetHeightTolerance = 2.5f,
        CancellationToken token = default, bool preferWidth = true, bool improveCorners = true,
        Func<RcVec3f[], bool>? acceptAdjusted = null, HuntMonsterObstacles? avoid = null)
    {
        waypoints = [];
        var query = new DtNavMeshQuery(nav);
        var filter = new DtQueryDefaultFilter();
        var startAccepted = Project(query, filter, start, out var startRef, out var a);
        var endAccepted = Project(query, filter, end, out var endRef, out var b, targetHeightTolerance);
        RecordProjection("start", start, startRef, a, startAccepted);
        RecordProjection("target", end, endRef, b, endAccepted);
        if (!startAccepted) return SearchOutcome.StartOutside;
        if (!endAccepted) return SearchOutcome.EndOutside;
        var corridor = new long[16_384];
        IDtQueryFilter costFilter = avoid is not null ? new ObstacleCostFilter(avoid, token) :
            preferWidth ? new GroundClearanceFilter(nav, token) : filter;
        var found = query.FindPath(startRef, endRef, a, b, costFilter, corridor, out var count, corridor.Length);
        details["pathQuerySucceeded"] = found.Succeeded();
        details["corridorPolygons"] = count;
        details["corridorLastPolygon"] = count == 0 ? 0 : corridor[count - 1];
        if (!found.Succeeded() || count == 0) return SearchOutcome.NoCorridor;
        var partial = corridor[count - 1] != endRef;
        if (partial)
        {
            if (!allowPartial) return SearchOutcome.PartialCorridor;
            nav.ClosestPointOnPoly(corridor[count - 1], b, out b, out _);
        }
        var straight = new DtStraightPath[count * 2 + 2];
        var result = query.FindStraightPath(a, b, corridor, count, straight, out var corners, straight.Length, 0);
        details["straightQuerySucceeded"] = result.Succeeded();
        details["straightPointCount"] = corners;
        details["straightLastFlags"] = corners == 0 ? 0 : straight[corners - 1].flags;
        if (!result.Succeeded() || corners == 0 || (straight[corners - 1].flags & 2) == 0) return SearchOutcome.NoStraightPath;
        if (!partial && startRef == endRef && HorizontalDistance(start, b) <= .60f && Math.Abs(start.Y - b.Y) <= 1.65f)
            return SearchOutcome.Reached;
        var points = new List<RcVec3f>();
        var doorCrossings = 0;
        HashSet<RcVec3f>? doorPoints = null;
        List<int>? doorExits = null;
        for (var i = 0; i < corners; i++)
        {
            var point = straight[i];
            if (i != 0 || corners == 1) AddPoint(point.pos);
            if ((point.flags & 4) == 0) continue;
            var index = Array.IndexOf(corridor, point.refs, 0, count);
            RcVec3f entrance = default;
            RcVec3f exit = default;
            if (index > 0 && nav.GetOffMeshConnectionPolyEndPoints(corridor[index - 1], point.refs,
                ref entrance, ref exit).Succeeded())
            {
                AddPoint(entrance);
                AddPoint(exit);
                (doorExits ??= []).Add(points.Count - 1);
                (doorPoints ??= []).Add(entrance);
                doorPoints.Add(exit);
                doorCrossings++;
            }
        }
        if (avoid is not null && !AvoidObstacles(nav, query, filter, start, points, doorPoints, doorExits, avoid, token))
            return SearchOutcome.NoStraightPath;
        details["doorCrossings"] = doorCrossings;
        if (doorExits is not null) details["doorExits"] = doorExits;
        else details.Remove("doorExits");
        if (doorPoints is not null) details["doorPoints"] = doorPoints;
        else details.Remove("doorPoints");
        waypoints = points.ToArray();
        if (!partial && improveCorners && doorCrossings == 0)
        {
            var adjusted = CenterGroundCorners(query, filter, a, points, token, out var centered);
            if (centered.Length > 0 && acceptAdjusted?.Invoke(adjusted) != false)
            {
                waypoints = adjusted;
                details["centeredCorners"] = centered;
            }
        }
        return partial ? SearchOutcome.PartialCorridor : SearchOutcome.Reached;

        void AddPoint(RcVec3f point)
        {
            if (points.Count == 0 || points[^1] != point) points.Add(point);
        }

        void RecordProjection(string prefix, RcVec3f original, long polygon, RcVec3f point, bool accepted)
        {
            details[prefix + "Polygon"] = polygon;
            details[prefix + "Projected"] = accepted;
            if (polygon == 0) return;
            details[prefix + "ProjectedX"] = point.X;
            details[prefix + "ProjectedY"] = point.Z;
            details[prefix + "ProjectedZ"] = point.Y;
            details[prefix + "ProjectionXY"] = HorizontalDistance(original, point);
            details[prefix + "ProjectionZ"] = point.Y - original.Y;
        }
    }

    private static bool Project(DtNavMeshQuery query, IDtQueryFilter filter, RcVec3f point, out long polygon, out RcVec3f projected,
        float heightTolerance = 2.5f, float horizontalTolerance = 1.2f)
    {
        query.FindNearestPoly(point, new(horizontalTolerance, heightTolerance, horizontalTolerance), filter, out polygon, out projected, out _);
        return polygon != 0 && HorizontalDistance(projected, point) <= horizontalTolerance &&
            Math.Abs(projected.Y - point.Y) <= heightTolerance;
    }

    private static IEnumerable<(int X, int Z)> Corridor(RcVec3f a, RcVec3f b, float margin)
    {
        var radius = margin + TileSize * .71f;
        var dx = b.X - a.X;
        var dz = b.Z - a.Z;
        var length = dx * dx + dz * dz;
        for (var z = TileIndex(Math.Min(a.Z, b.Z) - margin); z <= TileIndex(Math.Max(a.Z, b.Z) + margin); z++)
        for (var x = TileIndex(Math.Min(a.X, b.X) - margin); x <= TileIndex(Math.Max(a.X, b.X) + margin); x++)
        {
            var cx = Origin + (x + .5f) * TileSize;
            var cz = Origin + (z + .5f) * TileSize;
            var t = length <= .01f ? 0 : Math.Clamp(((cx - a.X) * dx + (cz - a.Z) * dz) / length, 0, 1);
            var ex = cx - a.X - t * dx;
            var ez = cz - a.Z - t * dz;
            if (ex * ex + ez * ez <= radius * radius) yield return (x, z);
        }
    }

    private static int TileIndex(float axis) => Math.Clamp((int)Math.Floor((axis - Origin) / TileSize), 0, WorldTileCount - 1);
    private static RcVec3f ToMesh(HuntRoutePoint p)
    {
        if (!InMapBounds(p))
            throw new ArgumentOutOfRangeException(nameof(p), "坐标超出地图范围。");
        return new((float)p.X, (float)p.Z, (float)p.Y);
    }
    private static bool InMapBounds(HuntRoutePoint p) =>
        p.X > -(decimal)WowMapGeometry.WorldOrigin && p.X < (decimal)WowMapGeometry.WorldOrigin &&
        p.Y > -(decimal)WowMapGeometry.WorldOrigin && p.Y < (decimal)WowMapGeometry.WorldOrigin &&
        p.Z is > -20_000 and < 20_000;
    private static HuntRoutePoint ToWorld(RcVec3f p) => new((decimal)p.X, (decimal)p.Z, (decimal)p.Y);
    private static float HorizontalDistance(RcVec3f a, RcVec3f b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));

    private static double Measure(RcVec3f a, RcVec3f[] points)
    {
        double length = 0;
        foreach (var b in points)
        {
            var horizontal = HorizontalDistance(a, b);
            var climb = a.Y - b.Y;
            length += Math.Sqrt(horizontal * horizontal + climb * climb);
            a = b;
        }
        return length;
    }

    private enum SearchOutcome { Reached, StartOutside, EndOutside, NoCorridor, PartialCorridor, NoStraightPath }
}
