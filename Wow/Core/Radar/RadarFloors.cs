using Wow.Core.Accounts;

namespace Wow.Core.Radar;

internal static class RadarFloors
{
    internal const float WalkableCosine = .7431448f; // 42 degrees in both navigation mesh configurations.

    // Mesh polygons are convex. Interpolate at the cursor instead of using the centre of a ramp.
    internal static decimal[] At(RadarScene? scene, HuntRoutePoint point)
    {
        if (scene is null) return [];
        var levels = new List<decimal>();
        foreach (var polygon in scene.Polygons)
        {
            var vertices = polygon.Boundary;
            for (var i = 2; i < vertices.Length; i++)
            {
                var a = vertices[0];
                var b = vertices[i - 1];
                var c = vertices[i];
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
