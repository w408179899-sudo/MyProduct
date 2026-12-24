using System.Numerics;
using Wow.Core.Accounts;
using Wow.Core.Radar;

namespace Wow.Infrastructure.Paths;

internal sealed class RadarSurfaceProbe(TriangleGeometry geometry)
{
    private const float NormalStep = .60f;
    private const float DoorThresholdStep = .75f;

    public static Vector3 ToMesh(HuntRoutePoint p) => new((float)p.X, (float)p.Z, (float)p.Y);
    public static HuntRoutePoint ToWorld(Vector3 p) => new((decimal)p.X, (decimal)p.Z, (decimal)p.Y);

    public bool Check(RadarDoor requested, bool checkSideSupport = false, bool allowDoorThreshold = false)
    {
        var a = ToMesh(requested.Outside);
        var b = ToMesh(requested.Inside);
        var direction = new Vector3(b.X - a.X, 0, b.Z - a.Z);
        var distance = direction.Length();
        if (distance is < .4f or > 12 || Math.Abs(a.Y - b.Y) > 2) return false;
        var lateral = new Vector3(-direction.Z, 0, direction.X) / distance * .28f;
        var count = (int)MathF.Ceiling(distance / .4f);
        var adjusted = new Vector3[count + 1];
        var threshold = -1;
        for (var i = 0; i <= count; i++)
        {
            var sample = Vector3.Lerp(a, b, (float)i / count);
            if (!FindFloor(sample, i == 0 || i == count ? 1.35f : 1.15f, out var ground)) return false;
            var step = i == 0 ? 0 : Math.Abs(adjusted[i - 1].Y - ground.Y);
            if (step > NormalStep)
            {
                if (!allowDoorThreshold || threshold >= 0 || step > DoorThresholdStep) return false;
                threshold = i;
            }
            adjusted[i] = ground;
        }

        var offsets = new[] { -lateral, Vector3.Zero, lateral };
        var heights = new[] { .25f, .8f, 1.45f };
        for (var i = 0; i < adjusted.Length; i++)
        {
            var to = adjusted[i];
            var previous = i == 0 ? to : adjusted[i - 1];
            var crossingHeight = Math.Max(previous.Y, to.Y);
            var crossingStart = i == threshold ? previous with { Y = crossingHeight } : previous;
            var crossingEnd = i == threshold ? to with { Y = crossingHeight } : to;
            foreach (var side in offsets)
            {
                var foot = to + side;
                if (checkSideSupport && !FindFloor(foot, .6f, out _)) return false;
                if (Intersects(foot + Vector3.UnitY * .16f, foot + Vector3.UnitY * 1.8f)) return false;
                if (i == 0) continue;
                if (i == threshold)
                {
                    // Step up on the low side before moving over the riser, then check headroom at that height.
                    var lifted = (previous.Y < to.Y ? crossingStart : crossingEnd) + side;
                    if (Intersects(lifted + Vector3.UnitY * .16f, lifted + Vector3.UnitY * 1.8f)) return false;
                }
                foreach (var height in heights)
                {
                    var offset = side + Vector3.UnitY * height;
                    if (Intersects(crossingStart + offset, crossingEnd + offset)) return false;
                }
            }
        }
        return true;
    }

    public RadarWall[] Slice(float minX, float minY, float maxX, float maxY, float floor, CancellationToken token = default)
    {
        var edges = new List<RadarWall>();
        var level = floor + .85f;
        Span<Vector3> intersections = stackalloc Vector3[3];
        for (var i = 0; i < geometry.Triangles.Count; i += 3)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var (a, b, c) = Triangle(i);
            if (Math.Max(a.X, Math.Max(b.X, c.X)) < minX || Math.Min(a.X, Math.Min(b.X, c.X)) > maxX ||
                Math.Max(a.Z, Math.Max(b.Z, c.Z)) < minY || Math.Min(a.Z, Math.Min(b.Z, c.Z)) > maxY) continue;
            // A height slice through a walkable ramp is a contour, not a collision wall.
            var normal = Vector3.Cross(b - a, c - a);
            if (Math.Abs(normal.Y) >= normal.Length() * RadarFloors.WalkableCosine) continue;
            var count = 0;
            IntersectHeight(a, b, level, intersections, ref count);
            IntersectHeight(b, c, level, intersections, ref count);
            IntersectHeight(c, a, level, intersections, ref count);
            if (count >= 2 && Vector3.DistanceSquared(intersections[0], intersections[1]) > .001f)
                edges.Add(new(ToWorld(intersections[0]), ToWorld(intersections[1])));
        }
        return edges.ToArray();
    }

    internal bool FindFloor(Vector3 point, float tolerance, out Vector3 floor, float minimumCosine = .74f)
    {
        floor = default;
        var best = tolerance;
        var found = false;
        for (var index = 0; index < geometry.Triangles.Count; index += 3)
        {
            var (a, b, c) = Triangle(index);
            if (point.X < Math.Min(a.X, Math.Min(b.X, c.X)) || point.X > Math.Max(a.X, Math.Max(b.X, c.X)) ||
                point.Z < Math.Min(a.Z, Math.Min(b.Z, c.Z)) || point.Z > Math.Max(a.Z, Math.Max(b.Z, c.Z))) continue;
            var normal = Vector3.Cross(b - a, c - a);
            if (normal.Y <= .0001f || normal.Y < normal.Length() * minimumCosine) continue;
            var y = a.Y - (normal.X * (point.X - a.X) + normal.Z * (point.Z - a.Z)) / normal.Y;
            var difference = Math.Abs(y - point.Y);
            if (difference > best) continue;
            var sample = point with { Y = y };
            if (Vector3.Dot(Vector3.Cross(b - a, sample - a), normal) < -.0001f ||
                Vector3.Dot(Vector3.Cross(c - b, sample - b), normal) < -.0001f ||
                Vector3.Dot(Vector3.Cross(a - c, sample - c), normal) < -.0001f) continue;
            floor = sample;
            best = difference;
            found = true;
        }
        return found;
    }

    // A single WMO read can include the whole city. Keep only triangles that
    // could intersect the end of this route before testing individual stands.
    internal RadarSurfaceProbe Around(Vector3 center, float radius, CancellationToken token)
    {
        var local = new TriangleGeometry();
        var extent = new Vector3(radius, 6, radius);
        var min = center - extent;
        var max = center + extent;
        for (var i = 0; i < geometry.Triangles.Count; i += 3)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var (a, b, c) = Triangle(i);
            var lower = Vector3.Min(a, Vector3.Min(b, c));
            var upper = Vector3.Max(a, Vector3.Max(b, c));
            if (lower.X > max.X || lower.Y > max.Y || lower.Z > max.Z ||
                upper.X < min.X || upper.Y < min.Y || upper.Z < min.Z) continue;
            var index = local.VertexCount;
            local.AddVertex(a);
            local.AddVertex(b);
            local.AddVertex(c);
            local.AddTriangle(index, index + 1, index + 2);
        }
        return new(local);
    }

    internal bool SupportsArrival(HuntRoutePoint landing, HuntRoutePoint target, bool coordinate, bool auctioneer = false)
    {
        if (coordinate) return Check(new(landing, target), checkSideSupport: true);
        // A service counter can obstruct the feet. Require continuous ground below
        // the interaction and clear sight above it, without walking into the counter.
        var a = ToMesh(landing);
        var b = ToMesh(target);
        var distance = Vector3.Distance(a, b);
        var count = Math.Max(1, (int)MathF.Ceiling(distance / .3f));
        var previous = a;
        var counterStart = -1;
        var crossedCounter = false;
        for (var i = 0; i <= count; i++)
        {
            var sample = Vector3.Lerp(a, b, (float)i / count);
            if (!FindFloor(sample, auctioneer ? 1.5f : 1.1f, out var floor)) return false;
            var rise = floor.Y - previous.Y;
            if (Math.Abs(rise) > NormalStep)
            {
                // A raised auction platform ends at the NPC. A service counter
                // must have a broad top and return to the original floor.
                if (auctioneer && rise is > 0 and <= 1.5f && Vector3.Distance(sample, b) <= 1.5f &&
                    Math.Abs(floor.Y - b.Y) <= .4f) { previous = floor; continue; }
                if (rise is > 0 and <= 1.1f && counterStart < 0 && !crossedCounter) counterStart = i;
                else if (rise is < 0 and >= -1.1f && counterStart >= 0 && Math.Abs(floor.Y - a.Y) <= .4f &&
                    (i - counterStart) * distance / count >= .7f)
                {
                    crossedCounter = true;
                    counterStart = -1;
                }
                else return false;
            }
            previous = floor;
        }
        return counterStart < 0 && Math.Abs(previous.Y - b.Y) <= .85f &&
            (crossedCounter || auctioneer || ClearShot(a + Vector3.UnitY * .75f, null, b + Vector3.UnitY * .75f)) &&
            ClearShot(a + Vector3.UnitY * 1.45f, null, b + Vector3.UnitY * 1.45f);
    }

    internal bool ClearShot(Vector3 player, Vector3? camera, Vector3 target) =>
        geometry.Triangles.Count > 0 && !Intersects(player, target) &&
        (camera is not { } eye || !Intersects(eye, target));

    private bool Intersects(Vector3 start, Vector3 end)
    {
        var direction = end - start;
        var min = Vector3.Min(start, end);
        var max = Vector3.Max(start, end);
        for (var index = 0; index < geometry.Triangles.Count; index += 3)
        {
            var (a, b, c) = Triangle(index);
            var lower = Vector3.Min(a, Vector3.Min(b, c));
            var upper = Vector3.Max(a, Vector3.Max(b, c));
            if (lower.X > max.X || lower.Y > max.Y || lower.Z > max.Z ||
                upper.X < min.X || upper.Y < min.Y || upper.Z < min.Z) continue;
            var edge1 = b - a;
            var edge2 = c - a;
            var h = Vector3.Cross(direction, edge2);
            var determinant = Vector3.Dot(edge1, h);
            if (Math.Abs(determinant) < .00001f) continue;
            var delta = start - a;
            var u = Vector3.Dot(delta, h) / determinant;
            if (u < 0 || u > 1) continue;
            var q = Vector3.Cross(delta, edge1);
            var v = Vector3.Dot(direction, q) / determinant;
            if (v < 0 || u + v > 1) continue;
            var t = Vector3.Dot(edge2, q) / determinant;
            if (t >= 0 && t <= 1) return true;
        }
        return false;
    }

    private (Vector3 A, Vector3 B, Vector3 C) Triangle(int index) =>
        (Vertex(geometry.Triangles[index]), Vertex(geometry.Triangles[index + 1]), Vertex(geometry.Triangles[index + 2]));

    private Vector3 Vertex(int index)
    {
        var offset = index * 3;
        return new(geometry.Vertices[offset], geometry.Vertices[offset + 1], geometry.Vertices[offset + 2]);
    }

    private static void IntersectHeight(Vector3 a, Vector3 b, float level, Span<Vector3> intersections, ref int count)
    {
        if ((a.Y > level) == (b.Y > level)) return;
        intersections[count++] = Vector3.Lerp(a, b, (level - a.Y) / (b.Y - a.Y));
    }
}
