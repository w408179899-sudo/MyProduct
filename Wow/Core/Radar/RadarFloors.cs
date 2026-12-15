using Wow.Core.Accounts;

namespace Wow.Core.Radar;

internal static class RadarFloors
{
    internal const float WalkableCosine = .7431448f; // 42 degrees in both navigation mesh configurations.

    // Use the navigation surface's triangulation, including dips inside a convex boundary.
    internal static decimal[] At(RadarScene? scene, HuntRoutePoint point)
    {
        if (scene is null) return [];
        var levels = new List<decimal>();
        foreach (var polygon in scene.Polygons)
        {
            var vertices = polygon.Boundary;
            var indices = polygon.Triangles;
            var count = indices.Length == 0 ? vertices.Length - 2 : indices.Length / 3;
            HuntRoutePoint Vertex(int index) => index < vertices.Length ? vertices[index] : polygon.Samples[index - vertices.Length];
            for (var i = 0; i < count; i++)
            {
                var a = indices.Length == 0 ? vertices[0] : Vertex(indices[i * 3]);
                var b = indices.Length == 0 ? vertices[i + 1] : Vertex(indices[i * 3 + 1]);
                var c = indices.Length == 0 ? vertices[i + 2] : Vertex(indices[i * 3 + 2]);
                if (point.X < Math.Min(a.X, Math.Min(b.X, c.X)) || point.X > Math.Max(a.X, Math.Max(b.X, c.X)) ||
                    point.Y < Math.Min(a.Y, Math.Min(b.Y, c.Y)) || point.Y > Math.Max(a.Y, Math.Max(b.Y, c.Y))) continue;
                var det = Cross(a, b, c);
                if (det == 0) continue;
                var u = Cross(a, point, c) / det;
                var v = Cross(a, b, point) / det;
                if (u < 0 || v < 0 || u + v > 1) continue;
                var z = decimal.Round(a.Z + u * (b.Z - a.Z) + v * (c.Z - a.Z), 2);
                if (!levels.Any(h => Math.Abs(h - z) < .6m)) levels.Add(z);
                break;
            }
        }
        levels.Sort();
        return levels.ToArray();

        static decimal Cross(HuntRoutePoint a, HuntRoutePoint b, HuntRoutePoint c) =>
            (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    }

    internal static bool OnFloor(RadarPolygon polygon, decimal floor) =>
        polygon.Boundary.Min(p => p.Z) <= floor + 2.1m && polygon.Boundary.Max(p => p.Z) >= floor - 2.1m;
}
