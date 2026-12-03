using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal sealed class HuntMonsterObstacles
{
    internal const decimal Radius = 18;
    internal const decimal FloorTolerance = 3;
    private const decimal GroupDistance = 30;
    private readonly HashSet<Guid> _grouped;

    private HuntMonsterObstacles(HashSet<Guid> grouped, HuntRoutePoint[] centers)
    {
        _grouped = grouped;
        Centers = centers;
    }

    internal static HuntMonsterObstacles Empty { get; } = new([], []);
    internal IReadOnlyList<HuntRoutePoint> Centers { get; }
    internal bool Contains(Guid id) => _grouped.Contains(id);

    internal static HuntMonsterObstacles From(IReadOnlyList<NearbyMonster> units)
    {
        var active = units.Where(unit => unit is { Aggressive: true, Position: not null }).ToArray();
        if (active.Length < 2) return Empty;

        var grouped = new HashSet<Guid>();
        for (var i = 0; i < active.Length - 1; i++)
        {
            var a = active[i];
            var first = a.Position!.Value;
            for (var j = i + 1; j < active.Length; j++)
            {
                var b = active[j];
                var second = b.Position!.Value;
                if (a.Id == b.Id || Math.Abs(first.Z - second.Z) > FloorTolerance ||
                    HorizontalSquared(first, second) >= GroupDistance * GroupDistance) continue;
                grouped.Add(a.Id);
                grouped.Add(b.Id);
            }
        }
        return grouped.Count == 0 ? Empty : new(grouped,
            active.Where(unit => grouped.Contains(unit.Id)).Select(unit => unit.Position!.Value).Distinct().ToArray());
    }

    internal bool Blocks(CoordinateRoute route) => Blocks(route.Start, route.Waypoints);

    internal bool Blocks(HuntRoutePoint start, IReadOnlyList<HuntRoutePoint> points, int firstPoint = 0)
    {
        if (Centers.Count == 0) return false;
        for (var index = firstPoint; index < points.Count; index++)
        {
            var point = points[index];
            if (Blocks(start, point)) return true;
            start = point;
        }
        return false;
    }

    internal bool Blocks(HuntRoutePoint start, HuntRoutePoint end)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var dz = end.Z - start.Z;
        var length = dx * dx + dy * dy;
        foreach (var center in Centers)
        {
            var low = center.Z - FloorTolerance;
            var high = center.Z + FloorTolerance;
            if (Math.Max(start.Z, end.Z) < low || Math.Min(start.Z, end.Z) > high) continue;

            var x = start.X - center.X;
            var y = start.Y - center.Y;
            var dot = x * dx + y * dy;
            // A moving group can surround the player. Allow a leg that only moves farther from that center.
            if (start.Z >= low && start.Z <= high && x * x + y * y < Radius * Radius && dot >= 0 && length > 0)
                continue;

            var first = dz == 0 ? 0 : Math.Clamp((low - start.Z) / dz, 0, 1);
            var last = dz == 0 ? 1 : Math.Clamp((high - start.Z) / dz, 0, 1);
            var t = length == 0 ? first : Math.Clamp(-dot / length, Math.Min(first, last), Math.Max(first, last));
            var nearestX = x + dx * t;
            var nearestY = y + dy * t;
            if (nearestX * nearestX + nearestY * nearestY < Radius * Radius) return true;
        }
        return false;
    }

    private static decimal HorizontalSquared(HuntRoutePoint first, HuntRoutePoint second)
    {
        var x = first.X - second.X;
        var y = first.Y - second.Y;
        return x * x + y * y;
    }
}
