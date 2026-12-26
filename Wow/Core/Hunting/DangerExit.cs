using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal sealed class DangerExit
{
    private const double Buffer = 5;
    internal const decimal OrdinaryRadius = 20;
    private readonly Dictionary<HuntMonsterCircle, decimal> _limits = [];
    private readonly HuntMonsterCircle[] _inside;
    private readonly HuntRoutePoint _start;
    internal IReadOnlyList<HuntRoutePoint> Destinations { get; }

    internal DangerExit(HuntRoutePoint start, HuntMonsterObstacles obstacles)
    {
        _start = start;
        _inside = obstacles.Circles.Where(c => c.IsDanger && SameFloor(start, c) && Distance(start, c.Center) <= (double)c.Radius)
            .OrderBy(c => Distance(start, c.Center)).ToArray();
        if (_inside.Length == 0) { Destinations = []; return; }
        var nearest = _inside[0].Center;
        var heading = Math.Atan2((double)(start.Y - nearest.Y), (double)(start.X - nearest.X));
        var candidates = new HashSet<HuntRoutePoint>();
        for (var i = 0; i < 36; i++)
        {
            var angle = heading + i * Math.PI / 18;
            AddRay((decimal)Math.Cos(angle), (decimal)Math.Sin(angle));
        }
        // Include exact tangents: opposite centers can leave only a perpendicular exit.
        foreach (var c in _inside)
        {
            var x = start.Y - c.Center.Y;
            var y = c.Center.X - start.X;
            AddRay(x, y);
            AddRay(-x, -y);
        }
        void AddRay(decimal directionX, decimal directionY)
        {
            var norm = Math.Sqrt((double)(directionX * directionX + directionY * directionY));
            if (norm == 0) return;
            var dx = (double)directionX / norm;
            var dy = (double)directionY / norm;
            // Intersect the ray with each buffered circle covering the start.
            var length = 0d;
            foreach (var circle in _inside)
            {
                var x = (double)(circle.Center.X - start.X);
                var y = (double)(circle.Center.Y - start.Y);
                var along = x * dx + y * dy;
                var across = x * dy - y * dx;
                var radius = (double)circle.Radius + Buffer + .9; // follower stops within .85 yd
                length = Math.Max(length, along + Math.Sqrt(radius * radius - across * across));
            }
            var scale = Math.Round((decimal)(length / norm), 10);
            var end = new HuntRoutePoint(start.X + directionX * scale, start.Y + directionY * scale, start.Z);
            if (SafeEnd(end, obstacles)) candidates.Add(end);
        }
        // Only allow a limited approach when surrounded. Keep the original limits
        // throughout the walk so repeated scans cannot progressively loosen them.
        if (Surrounded(_inside))
        {
            var actuallySurrounded = Surrounded(_inside.Where(c => !c.Predicted));
            foreach (var circle in _inside)
            {
                // Forecasts alone must never relax the player's distance from a real monster.
                if (!circle.Predicted && !actuallySurrounded) continue;
                var distance = (decimal)Distance(start, circle.Center);
                if (distance > 0) _limits[circle] = Math.Max(distance * .8m, distance - 5);
            }
        }
        Destinations = candidates.Where(p => _limits.Count > 0 || _inside.All(c =>
            (p.X - start.X) * (start.X - c.Center.X) + (p.Y - start.Y) * (start.Y - c.Center.Y) >= 0)).ToArray();
    }

    // A gap of at least half a turn leaves a direction that approaches no center.
    private bool Surrounded(IEnumerable<HuntMonsterCircle> circles)
    {
        var angles = circles.Where(c => c.Center.X != _start.X || c.Center.Y != _start.Y)
            .Select(c => Math.Atan2((double)(c.Center.Y - _start.Y), (double)(c.Center.X - _start.X)))
            .Order().ToArray();
        if (angles.Length < 3 || angles[0] + 2 * Math.PI - angles[^1] >= Math.PI - 1e-9) return false;
        for (var i = 1; i < angles.Length; i++)
            if (angles[i] - angles[i - 1] >= Math.PI - 1e-9) return false;
        return true;
    }

    internal HuntMonsterObstacles Limits(HuntMonsterObstacles obstacles) => obstacles.WithExitLimits(_limits);

    internal static bool SafeEnd(HuntRoutePoint end, HuntMonsterObstacles obstacles) =>
        obstacles.Circles.All(c => !c.IsDanger || !SameFloor(end, c) || Distance(end, c.Center) >= (double)c.Radius + Buffer);

    internal static (int Along, int AtExit) Risk(HuntRoutePoint start, IReadOnlyList<HuntRoutePoint> points,
        int first, HuntMonsterObstacles obstacles)
    {
        var along = 0;
        var atExit = 0;
        foreach (var circle in obstacles.ExitRisks)
        {
            if (SameFloor(points[^1], circle) && Distance(points[^1], circle.Center) < (double)circle.Radius + Buffer)
                atExit++;
            var previous = start;
            for (var i = first; i < points.Count; i++)
            {
                if (HuntMonsterObstacles.Intersects(previous, points[i], circle))
                {
                    along++;
                    break;
                }
                previous = points[i];
            }
        }
        return (along, atExit);
    }

    internal CoordinateRoute? Choose(uint map, IReadOnlyList<CoordinateRoute?> routes, HuntMonsterObstacles obstacles,
        HuntRoutePoint? preferred = null, List<(CoordinateRoute Route, ExitOption Option)>? options = null)
    {
        var limits = Limits(obstacles);
        CoordinateRoute? best = null;
        var score = (int.MaxValue, int.MaxValue, double.PositiveInfinity);
        foreach (var route in routes)
        {
            if (route is not { Waypoints.Count: > 0 } || route.MapId != map || route.Start != _start ||
                !SafeEnd(route.Waypoints[^1], obstacles) || limits.Blocks(route)) continue;
            var loss = 0d;
            foreach (var circle in _inside)
            {
                var previous = _start;
                var initial = Distance(previous, circle.Center);
                foreach (var point in route.Waypoints)
                {
                    var dx = point.X - previous.X;
                    var dy = point.Y - previous.Y;
                    var lengthSquared = dx * dx + dy * dy;
                    var t = lengthSquared == 0 ? 0 : Math.Clamp(((circle.Center.X - previous.X) * dx +
                        (circle.Center.Y - previous.Y) * dy) / lengthSquared, 0, 1);
                    var closest = new HuntRoutePoint(previous.X + dx * t, previous.Y + dy * t, previous.Z);
                    loss = Math.Max(loss, initial - Distance(closest, circle.Center));
                    previous = point;
                }
            }
            var risk = Risk(_start, route.Waypoints, 0, obstacles);
            // A nearby previous exit can win a close tie, never a riskier route.
            var change = preferred is { } prior ? Math.Min(Buffer, Distance(prior, route.Waypoints[^1]) / 4) : 0;
            var cost = (risk.Along, risk.AtExit, route.Length + 10 * loss + change +
                obstacles.PatrolPenalty(_start, route.Waypoints[^1]) + (route.AtFootOfSlope ? 0 : 8));
            if (options != null && double.IsFinite(cost.Item3))
            {
                var end = route.Waypoints[^1];
                options.Add((route,new((float)end.X,(float)end.Y,(float)end.Z,route.Length,risk.Along,risk.AtExit,cost.Item3)
                    { Turns = route.Waypoints.Count - 1, Patrol = obstacles.Patrols.Count > 0 }));
            }
            if (cost.CompareTo(score) >= 0) continue;
            best = route;
            score = cost;
        }
        return best;
    }

    private static bool SameFloor(HuntRoutePoint p, HuntMonsterCircle c) => Math.Abs(p.Z - c.Center.Z) <= c.HalfHeight;
    private static double Distance(HuntRoutePoint a, HuntRoutePoint b) =>
        Math.Sqrt((double)((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)));
}
