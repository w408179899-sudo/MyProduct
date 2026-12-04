using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal readonly record struct HuntMonsterCircle(HuntRoutePoint Center, decimal Radius)
{
    internal bool IsElite => Radius == HuntMonsterObstacles.EliteRadius;

    internal bool ContainsDistanceSquared(decimal distanceSquared) => IsElite
        ? distanceSquared <= Radius * Radius : distanceSquared < Radius * Radius;
}

internal sealed class HuntMonsterObstacles
{
    private const decimal GroupRadius = 18;
    internal const decimal EliteRadius = 40;
    internal const decimal FloorTolerance = 3;
    private const decimal GroupDistance = 30;
    private readonly HashSet<Guid> _grouped;

    private HuntMonsterObstacles(HashSet<Guid> grouped, HuntMonsterCircle[] circles)
    {
        _grouped = grouped;
        Circles = circles;
    }

    internal static HuntMonsterObstacles Empty { get; } = new([], []);
    internal IReadOnlyList<HuntMonsterCircle> Circles { get; }
    internal bool Contains(Guid id) => _grouped.Contains(id);
    internal bool CoversElite(HuntRoutePoint point) => BlocksElite(point, point);
    internal bool BlocksTarget(Guid id, HuntRoutePoint? position) => Contains(id) || position is { } point && CoversElite(point);
    internal bool BlocksElite(HuntRoutePoint start, HuntRoutePoint end) => Blocks(start, end, eliteOnly: true);
    internal bool BlocksElite(CoordinateRoute route) => Blocks(route.Start, route.Waypoints, 0, eliteOnly: true);

    internal static HuntMonsterObstacles From(IReadOnlyList<NearbyMonster> units, bool includeAggressiveGroups = true)
    {
        var active = includeAggressiveGroups ? units.Where(unit => unit is { Aggressive: true, Position: not null }).ToArray() : [];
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
        var circles = new HashSet<HuntMonsterCircle>();
        foreach (var unit in units)
        {
            if (unit.Position is not { } position) continue;
            if (unit.IsElite)
            {
                grouped.Add(unit.Id);
                circles.Add(new(position, EliteRadius));
            }
            else if (grouped.Contains(unit.Id)) circles.Add(new(position, GroupRadius));
        }
        return circles.Count == 0 ? Empty : new(grouped, circles.ToArray());
    }

    internal bool Blocks(CoordinateRoute route) => Blocks(route.Start, route.Waypoints);

    internal bool Blocks(HuntRoutePoint start, IReadOnlyList<HuntRoutePoint> points, int firstPoint = 0) =>
        Blocks(start, points, firstPoint, eliteOnly: false);

    private bool Blocks(HuntRoutePoint start, IReadOnlyList<HuntRoutePoint> points, int firstPoint, bool eliteOnly)
    {
        if (Circles.Count == 0) return false;
        for (var index = firstPoint; index < points.Count; index++)
        {
            var point = points[index];
            if (Blocks(start, point, eliteOnly)) return true;
            start = point;
        }
        return false;
    }

    internal bool Blocks(HuntRoutePoint start, HuntRoutePoint end) => Blocks(start, end, eliteOnly: false);

    private bool Blocks(HuntRoutePoint start, HuntRoutePoint end, bool eliteOnly)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var dz = end.Z - start.Z;
        var length = dx * dx + dy * dy;
        foreach (var circle in Circles)
        {
            if (eliteOnly && !circle.IsElite) continue;
            var center = circle.Center;
            var low = center.Z - FloorTolerance;
            var high = center.Z + FloorTolerance;
            if (Math.Max(start.Z, end.Z) < low || Math.Min(start.Z, end.Z) > high) continue;

            var x = start.X - center.X;
            var y = start.Y - center.Y;
            var dot = x * dx + y * dy;
            // A moving group can surround the player. Allow a leg that only moves farther from that center.
            if (start.Z >= low && start.Z <= high && circle.ContainsDistanceSquared(x * x + y * y) && dot >= 0 && length > 0)
                continue;

            var first = dz == 0 ? 0 : Math.Clamp((low - start.Z) / dz, 0, 1);
            var last = dz == 0 ? 1 : Math.Clamp((high - start.Z) / dz, 0, 1);
            var t = length == 0 ? first : Math.Clamp(-dot / length, Math.Min(first, last), Math.Max(first, last));
            var nearestX = x + dx * t;
            var nearestY = y + dy * t;
            if (circle.ContainsDistanceSquared(nearestX * nearestX + nearestY * nearestY)) return true;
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
