using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal readonly record struct HuntMonsterCircle(HuntRoutePoint Center, decimal Radius, decimal HalfHeight, bool IsDanger)
{
    internal bool Predicted { get; init; }
    internal bool ContainsDistanceSquared(decimal distanceSquared) => IsDanger
        ? distanceSquared <= Radius * Radius : distanceSquared < Radius * Radius;
}

internal sealed class HuntMonsterObstacles
{
    private readonly HashSet<Guid> _grouped;

    private HuntMonsterObstacles(HashSet<Guid> grouped, HuntMonsterCircle[] circles, IReadOnlyList<HuntMonsterCircle>? exitRisks = null,
        IReadOnlyList<PatrolDirection>? patrols = null)
    {
        _grouped = grouped;
        Circles = circles;
        ExitRisks = exitRisks ?? [];
        Patrols = patrols ?? [];
    }

    internal static HuntMonsterObstacles Empty { get; } = new([], []);
    internal IReadOnlyList<HuntMonsterCircle> Circles { get; }
    // Preserve unit identity even when two overlapping circles collapse into one geometry.
    // Temporary terrain exclusions and projected centers have no physical track.
    internal IReadOnlyDictionary<Guid, HuntMonsterCircle>? MovingUnits { get; private init; }
    internal HuntMonsterObstacles WithForecasts(List<HuntMonsterCircle> projected) =>
        new(_grouped, [.. Circles, .. projected], ExitRisks, Patrols) { MovingUnits = MovingUnits };
    private HuntMonsterObstacles? SteeringLimits { get; init; }
    internal HuntMonsterObstacles ForSteering => SteeringLimits ?? this;
    internal HuntMonsterObstacles WithWallMargins(List<HuntMonsterCircle> walls) =>
        new(_grouped, [.. Circles, .. walls], ExitRisks, Patrols)
        {
            MovingUnits = MovingUnits,
            // Reserve extra turning space when planning. A slight deviation into that
            // margin is not a moving hazard. Real unit circles retain their full size.
            SteeringLimits = WithForecasts(walls.Select(w => w with { Radius = .6m }).ToList())
        };
    internal IReadOnlyList<PatrolDirection> Patrols { get; }
    internal HuntMonsterObstacles WithPatrols(IReadOnlyList<PatrolDirection> patrols) =>
        new(_grouped, [.. Circles, .. patrols.SelectMany(p => p.Project())], ExitRisks, patrols) { MovingUnits = MovingUnits };
    internal double PatrolPenalty(HuntRoutePoint start, HuntRoutePoint end)
    {
        var cost = 0d;
        foreach (var patrol in Patrols) cost = Math.Max(cost, patrol.Penalty(start, end));
        return cost;
    }
    // Soft costs for retreat and patrol avoidance. Never block normal hunting or travel.
    internal IReadOnlyList<HuntMonsterCircle> ExitRisks { get; }
    internal HuntMonsterObstacles WithExitLimits(IReadOnlyDictionary<HuntMonsterCircle, decimal> limits) =>
        limits.Count == 0 ? this : new(_grouped, Circles.Select(circle =>
            limits.TryGetValue(circle, out var radius) ? circle with { Radius = radius } : circle).ToArray(), ExitRisks, Patrols);
    internal HuntMonsterObstacles WithTerrainExclusion(HuntRoutePoint point) =>
        new(_grouped, [.. Circles, new(point, 3, 2.5m, false)], ExitRisks, Patrols) { MovingUnits = MovingUnits };

    internal bool Contains(Guid id) => _grouped.Contains(id);
    internal bool CoversDanger(HuntRoutePoint point) => BlocksDanger(point, point);
    internal bool BlocksTarget(Guid id, HuntRoutePoint? position) => Contains(id) || position is { } point && CoversDanger(point);
    internal bool BlocksDanger(HuntRoutePoint start, HuntRoutePoint end) => Blocks(start, end, dangerOnly: true);
    internal bool BlocksDanger(CoordinateRoute route) => Blocks(route.Start, route.Waypoints, 0, dangerOnly: true);

    internal double Clearance(HuntRoutePoint point)
    {
        var minimum = double.PositiveInfinity;
        foreach (var circle in Circles)
        {
            if (Math.Abs(point.Z - circle.Center.Z) > circle.HalfHeight) continue;
            var distance = Math.Sqrt((double)HorizontalSquared(point, circle.Center));
            minimum = Math.Min(minimum, distance - (double)circle.Radius);
        }
        return minimum;
    }

    internal static HuntMonsterObstacles? ForBreak(HuntMonsters survey)
    {
        var circles = new HashSet<HuntMonsterCircle>();
        foreach (var unit in survey.Units)
        {
            if (!unit.Aggressive && !unit.IsElite && unit.Target != survey.Session.Player) continue;
            if (unit.Position is not { } point) return null;
            circles.Add(new(point, unit.IsElite ? 50 : 40, 10, true));
        }
        foreach (var contact in survey.Contacts) circles.Add(new(contact.Position, 50, 10, true));
        return circles.Count == 0 ? Empty : new([], circles.ToArray());
    }

    internal static HuntMonsterObstacles From(IReadOnlyList<NearbyMonster> units, int? playerLevel = null,
        bool includeAggressiveGroups = true, MonsterAvoidanceSettings? settings = null, bool includeDanger = true)
    {
        settings ??= MonsterAvoidanceSettings.Default;
        var active = includeAggressiveGroups && settings.GroupAvoidance ? units.Where(unit => unit is { Aggressive: true, Position: not null }).ToArray() : [];
        var grouped = new HashSet<Guid>();
        var groupDistanceSquared = settings.GroupDistance * settings.GroupDistance;
        for (var i = 0; i < active.Length - 1; i++)
        {
            var a = active[i];
            var first = a.Position!.Value;
            for (var j = i + 1; j < active.Length; j++)
            {
                var b = active[j];
                var second = b.Position!.Value;
                if (a.Id == b.Id || Math.Abs(first.Z - second.Z) > settings.GroupHeightTolerance ||
                    HorizontalSquared(first, second) >= groupDistanceSquared) continue;
                grouped.Add(a.Id);
                grouped.Add(b.Id);
            }
        }
        var circles = new HashSet<HuntMonsterCircle>();
        Dictionary<Guid, HuntMonsterCircle>? tracks = null;
        foreach (var unit in units)
        {
            if (unit.Position is not { } position) continue;
            var belongsToGroup = grouped.Contains(unit.Id);
            var dangerous = includeDanger && settings.DangerAvoidance && (unit.IsElite || unit.Aggressive && playerLevel is > 0 && unit.Level is > 0 &&
                unit.Level.Value - playerLevel.Value >= settings.DangerLevelDifference);
            if (dangerous)
            {
                grouped.Add(unit.Id);
                circles.Add(new(position, settings.DangerRadius, settings.FloorTolerance, IsDanger: true));
            }
            if (belongsToGroup && (!dangerous || settings.GroupRadius > settings.DangerRadius))
                circles.Add(new(position, settings.GroupRadius, settings.FloorTolerance, IsDanger: false));
            if ((belongsToGroup || dangerous) && unit.Id != Guid.Empty)
            {
                var dangerCircle = dangerous && (!belongsToGroup || settings.DangerRadius >= settings.GroupRadius);
                (tracks ??= [])[unit.Id] = new(position, dangerCircle ? settings.DangerRadius : settings.GroupRadius,
                    settings.FloorTolerance, dangerCircle);
            }
        }
        if (circles.Count == 0) return Empty;
        var risks = circles.Any(c => c.IsDanger)
            ? units.Where(u => u.Aggressive && u.Position.HasValue && !grouped.Contains(u.Id))
                .Select(u => new HuntMonsterCircle(u.Position!.Value, DangerExit.OrdinaryRadius, settings.FloorTolerance, false)).ToArray()
            : null;
        return new(grouped, circles.ToArray(), risks) { MovingUnits = tracks };
    }

    internal bool Blocks(CoordinateRoute route) => Blocks(route.Start, route.Waypoints);

    internal bool Blocks(HuntRoutePoint start, IReadOnlyList<HuntRoutePoint> points, int firstPoint = 0) =>
        Blocks(start, points, firstPoint, dangerOnly: false);

    private bool Blocks(HuntRoutePoint start, IReadOnlyList<HuntRoutePoint> points, int firstPoint, bool dangerOnly)
    {
        if (Circles.Count == 0) return false;
        for (var index = firstPoint; index < points.Count; index++)
        {
            var point = points[index];
            if (Blocks(start, point, dangerOnly)) return true;
            start = point;
        }
        return false;
    }

    internal bool Blocks(HuntRoutePoint start, HuntRoutePoint end) => Blocks(start, end, dangerOnly: false);

    private bool Blocks(HuntRoutePoint start, HuntRoutePoint end, bool dangerOnly)
    {
        foreach (var circle in Circles)
            if ((!dangerOnly || circle.IsDanger) && Intersects(start, end, circle)) return true;
        return false;
    }

    internal static bool Intersects(HuntRoutePoint start, HuntRoutePoint end, HuntMonsterCircle circle)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var dz = end.Z - start.Z;
        var length = dx * dx + dy * dy;
        var center = circle.Center;
        var low = center.Z - circle.HalfHeight;
        var high = center.Z + circle.HalfHeight;
        if (Math.Max(start.Z, end.Z) < low || Math.Min(start.Z, end.Z) > high) return false;

        var x = start.X - center.X;
        var y = start.Y - center.Y;
        var dot = x * dx + y * dy;
        // Allow a leg moving away from a circle that already covers the player.
        if (start.Z >= low && start.Z <= high && circle.ContainsDistanceSquared(x * x + y * y) && dot >= 0 && length > 0)
            return false;

        var first = dz == 0 ? 0 : Math.Clamp((low - start.Z) / dz, 0, 1);
        var last = dz == 0 ? 1 : Math.Clamp((high - start.Z) / dz, 0, 1);
        var t = length == 0 ? first : Math.Clamp(-dot / length, Math.Min(first, last), Math.Max(first, last));
        var nearestX = x + dx * t;
        var nearestY = y + dy * t;
        return circle.ContainsDistanceSquared(nearestX * nearestX + nearestY * nearestY);
    }

    private static decimal HorizontalSquared(HuntRoutePoint first, HuntRoutePoint second)
    {
        var x = first.X - second.X;
        var y = first.Y - second.Y;
        return x * x + y * y;
    }
}
