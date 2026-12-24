using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static Wow.Application.Paths.RouteFollower;

namespace Wow.Application.Paths;

// One history per smooth walk. Forecasts inform only this route, never target selection.
internal sealed class MovingHazards(HuntRoutePoint? destination = null)
{
    private IReadOnlyDictionary<Guid, HuntMonsterCircle>? _previous;
    private DateTimeOffset _time;
    private SkillGameSession _session;
    private uint _map;
    private List<HuntMonsterCircle>? _crossing;
    private readonly List<(HuntMonsterCircle Circle, double Vx, double Vy)> _close = [];

    internal HuntMonsterObstacles ForPlanning(HuntMonsterObstacles near) =>
        _crossing is null ? near : near.WithForecasts(_crossing);

    // A future circle can already contain the player. The normal outward-exit
    // rule then permits a tangent even if the moving edge will overtake it.
    internal bool Intercepts(HuntRoutePoint from, HuntRoutePoint to)
    {
        if (_close.Count == 0) return false;
        var length = Distance(from, to);
        var scale = 7 / Math.Max(.01, length);
        foreach (var (circle, vx, vy) in _close)
        {
            var x = (double)(from.X - circle.Center.X);
            var y = (double)(from.Y - circle.Center.Y);
            var dx = (double)(to.X - from.X) * scale - vx;
            var dy = (double)(to.Y - from.Y) * scale - vy;
            var closest = Math.Clamp(-(x * dx + y * dy) / Math.Max(.001, dx * dx + dy * dy),
                0, Math.Min(.95, length / 7));
            var radius = (double)circle.Radius;
            if (x * x + y * y <= radius * radius) continue;
            x += dx * closest;
            y += dy * closest;
            if (x * x + y * y <= radius * radius) return true;
        }
        return false;
    }

    internal HuntMonsterObstacles Observe(HuntWorld frame, HuntMonsterObstacles actual, out bool closing)
    {
        closing = false;
        _crossing = null;
        _close.Clear();
        var position = frame.Position;
        var previous = _previous;
        var seconds = (position.CapturedAt - _time).TotalSeconds;
        var continuous = _session == frame.Session && _map == position.MapId;
        _previous = actual.MovingUnits;
        _time = position.CapturedAt;
        _session = frame.Session;
        _map = position.MapId;
        if (!continuous || seconds is < .15 or > 1.8 || previous is null || _previous is null) return actual;

        List<HuntMonsterCircle>? projected = null;
        foreach (var (id, circle) in _previous)
        {
            var center = circle.Center;
            if (!previous.TryGetValue(id, out var prior) || prior.Radius != circle.Radius ||
                prior.IsDanger != circle.IsDanger || Math.Abs(prior.Center.Z - center.Z) > circle.HalfHeight ||
                Math.Abs(position.Point.Z - center.Z) > circle.HalfHeight) continue;
            var distance = Distance(position.Point, center);
            var gap = distance - (double)circle.Radius;
            if (gap > 100) continue;
            var step = Distance(prior.Center, center);
            var speed = step / seconds;
            if (step < .3 || speed is < .6 or > 12) continue;
            if (gap < 20)
                _close.Add((circle, (double)(center.X - prior.Center.X) / seconds,
                    (double)(center.Y - prior.Center.Y) / seconds));
            // Compare both monster centers to the SAME character position. The player's
            // own movement must not turn a stationary monster into a pursuer.
            var toward = (Distance(position.Point, prior.Center) - distance) / seconds;
            if (toward > 1 && gap < 6 + 1.8 * toward) closing = true;

            // Cross traffic needs more lead time for a wide turn. Keep head-on
            // projections shorter so a prediction does not seal the way out behind us.
            var lateral = false;
            if (destination is { } goal && Distance(position.Point, goal) is > 10 and var runway)
            {
                var dot = (center.X - prior.Center.X) * (goal.X - position.Point.X) +
                    (center.Y - prior.Center.Y) * (goal.Y - position.Point.Y);
                lateral = Math.Abs((double)dot) < .55 * step * runway;
            }
            var travel = Math.Min(18, speed * 1.8);
            var spacing = Math.Clamp((double)circle.Radius / 2, 1, 5);
            var count = (int)Math.Ceiling(travel / spacing);
            for (var i = 1; i <= count; i++) (projected ??= []).Add(Project(travel * i / count));
            if (lateral)
            {
                var extra = Math.Min(26, speed * 3.6) - travel;
                count = (int)Math.Ceiling(extra / spacing);
                for (var i = 1; i <= count; i++) (_crossing ??= []).Add(Project(travel + extra * i / count));
            }

            HuntMonsterCircle Project(double ahead)
            {
                var factor = (decimal)(ahead / step);
                var point = center with
                {
                    X = center.X + (center.X - prior.Center.X) * factor,
                    Y = center.Y + (center.Y - prior.Center.Y) * factor
                };
                return circle with { Center = point, Radius = circle.Radius + 1, Predicted = true };
            }
        }
        return projected is null ? actual : actual.WithForecasts(projected);
    }
}
