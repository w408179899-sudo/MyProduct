namespace Wow.Core.Radar;

internal sealed class RadarNavigationGraph(
    IReadOnlyList<RadarObstacleSegment> obstacles,
    IReadOnlyList<RadarPoint> points,
    List<(int Target, double Cost)>[] adjacency,
    double extensionMeters)
{
    public IReadOnlyList<RadarObstacleSegment> Obstacles { get; } = obstacles;
    public IReadOnlyList<RadarPoint> Points { get; } = points;
    public double ExtensionMeters { get; } = extensionMeters;
    public IReadOnlyList<(int Target, double Cost)> Neighbors(int node) => adjacency[node];
}
