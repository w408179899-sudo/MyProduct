namespace Wow.Core.Radar;

internal static class RadarNavigationGraphBuilder
{
    private const double ExtensionMeters = 1.7;

    public static RadarNavigationGraph Prepare(
        IReadOnlyList<RadarObstacleSegment> obstacles, CancellationToken cancellationToken = default,
        double extensionMeters = ExtensionMeters)
    {
        cancellationToken.ThrowIfCancellationRequested();
        extensionMeters = double.IsFinite(extensionMeters) ? Math.Clamp(extensionMeters, .1, 100) : ExtensionMeters;
        var points = BuildPoints(obstacles, extensionMeters, cancellationToken);
        var adjacency = points.Select(_ => new List<(int Target, double Cost)>()).ToArray();
        for (var from = 0; from < points.Count; from++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var to = from + 1; to < points.Count; to++)
            {
                if (!RadarGeometry.IsPathClear(points[from], points[to], obstacles)) continue;
                var distance = points[from].DistanceTo(points[to]);
                adjacency[from].Add((to, distance));
                adjacency[to].Add((from, distance));
            }
        }
        return new RadarNavigationGraph(obstacles.ToArray(), points, adjacency, extensionMeters);
    }

    private static List<RadarPoint> BuildPoints(
        IReadOnlyList<RadarObstacleSegment> obstacles,
        double extensionMeters,
        CancellationToken cancellationToken)
    {
        var points = new List<RadarPoint>(obstacles.Count * 2);
        // Do not round to millimetres: distinct points in a sub-millimetre gap matter.
        var unique = new HashSet<RadarPoint>();
        for (var index = 0; index < obstacles.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segment = obstacles[index];
            AddEndpoint(segment.Start, segment.End, index);
            AddEndpoint(segment.End, segment.Start, index);
        }
        return points;

        void AddEndpoint(RadarPoint endpoint, RadarPoint otherEnd, int ownIndex)
        {
            var length = endpoint.DistanceTo(otherEnd);
            if (length <= RadarGeometry.CoordinateTolerance) return;
            var direction = new RadarPoint((endpoint.X - otherEnd.X) / length, (endpoint.Y - otherEnd.Y) / length);
            var nearest = double.PositiveInfinity;
            for (var index = 0; index < obstacles.Count; index++)
            {
                if (index == ownIndex) continue;
                // Shared endpoints are at the ray origin. Only hits ahead shorten the extension.
                if (RadarGeometry.TryRayIntersectionDistance(endpoint, direction, obstacles[index], out var distance) &&
                    distance > RadarGeometry.CoordinateTolerance)
                    nearest = Math.Min(nearest, distance);
            }
            var extension = nearest <= extensionMeters + RadarGeometry.CoordinateTolerance
                ? nearest / 2.0D
                : extensionMeters;
            var point = new RadarPoint(endpoint.X + direction.X * extension, endpoint.Y + direction.Y * extension);
            // An extension inside a collinear wall still contributes a point. Visibility checks leave it disconnected.
            if (unique.Add(point)) points.Add(point);
        }
    }

}
