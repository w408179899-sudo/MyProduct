using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal sealed class ElitePatrol
{
    private readonly Dictionary<Guid, List<(DateTimeOffset Time, HuntRoutePoint Point)>> _tracks = [];
    private SkillGameSession? _session;

    internal HuntMonsterObstacles Observe(HuntWorld frame, IReadOnlyList<NearbyMonster> units,
        HuntMonsterObstacles actual, MonsterAvoidanceSettings settings, DateTimeOffset now, bool includeOrdinary = false)
    {
        if (_session != frame.Session)
        {
            _tracks.Clear();
            _session = frame.Session;
        }
        var seen = new HashSet<Guid>();
        var forecasts = new List<PatrolDirection>();
        foreach (var unit in units)
        {
            if (!(unit.IsElite || includeOrdinary && unit.Aggressive) || unit.Position is not { } point ||
                unit.Id == Guid.Empty || !seen.Add(unit.Id)) continue;
            var high = unit.IsElite || unit.Level - frame.PlayerLevel >= settings.DangerLevelDifference;
            if (high && !settings.DangerAvoidance) continue;
            if (!_tracks.TryGetValue(unit.Id, out var track)) _tracks[unit.Id] = track = [];
            track.RemoveAll(sample => (now - sample.Time).TotalSeconds > 5);
            var changed = true;
            if (track.Count > 0)
            {
                var (time, previous) = track[^1];
                var elapsed = (now - time).TotalSeconds;
                var dx = point.X - previous.X;
                var dy = point.Y - previous.Y;
                var step = Math.Sqrt((double)(dx * dx + dy * dy));
                if (elapsed < 0 || elapsed > 2 || Math.Abs(point.Z - previous.Z) > settings.FloorTolerance ||
                    step > Math.Max(4, elapsed * 12)) track.Clear();
                else if (step < .25)
                {
                    if (elapsed >= 1.2) track.Clear();
                    else changed = false;
                }
                else if (track.Count >= 2)
                {
                    var first = track[0].Point;
                    var x = previous.X - first.X;
                    var y = previous.Y - first.Y;
                    if ((double)(dx * x + dy * y) < .7 * step * Math.Sqrt((double)(x * x + y * y)))
                        track.RemoveRange(0, track.Count - 1);
                }
            }
            if (changed) track.Add((now, point));
            if (track.Count < 3) continue;
            var seconds = (track[^1].Time - track[0].Time).TotalSeconds;
            if (seconds < .6) continue;
            var vx = (double)(track[^1].Point.X - track[0].Point.X);
            var vy = (double)(track[^1].Point.Y - track[0].Point.Y);
            var length = Math.Sqrt(vx * vx + vy * vy);
            if (length < 1 || length / seconds > 12) continue;
            forecasts.Add(new(point, vx / length, vy / length, Math.Min(40, (high ? 10 : 5) * length / seconds),
                high ? settings.DangerRadius : settings.LowAggressorRadius, settings.FloorTolerance)
                { Speed=length/seconds });
        }
        foreach (var id in _tracks.Keys.Where(id => !seen.Contains(id)).ToArray()) _tracks.Remove(id);
        return forecasts.Count == 0 ? actual : actual.WithPatrols(forecasts);
    }
}

internal readonly record struct PatrolDirection(HuntRoutePoint Origin, double X, double Y, double Travel,
    decimal Radius, decimal Height)
{
    internal double Speed {get;init;}
    internal bool Approaches(HuntRoutePoint point)
    {
        if (Speed<=0 || Math.Abs(point.Z-Origin.Z)>Height) return false;
        double dx=(double)(point.X-Origin.X),dy=(double)(point.Y-Origin.Y);
        double along=dx*X+dy*Y;
        double radius=(double)Radius;
        if (along<=0 || dx*dx+dy*dy<=radius*radius) return false;
        double delta=radius*radius-(dx*dx+dy*dy-along*along);
        return delta>=0 && along-Math.Sqrt(delta)<=8*Speed;
    }

    internal IEnumerable<HuntMonsterCircle> Project()
    {
        var count = (int)Math.Ceiling(Travel / Math.Clamp((double)Radius / 2, 1, 6));
        for (var i = 1; i <= count; i++)
            yield return new(new(Origin.X + (decimal)(X * Travel * i / count),
                Origin.Y + (decimal)(Y * Travel * i / count), Origin.Z), Radius, Height, true) { Predicted = true };
    }

    internal double Penalty(HuntRoutePoint start, HuntRoutePoint end)
    {
        if (Math.Abs(start.Z - Origin.Z) > Height) return 0;
        var x = (double)(start.X - Origin.X);
        var y = (double)(start.Y - Origin.Y);
        var distance = Math.Sqrt(x * x + y * y);
        if (distance > (double)Radius + Travel + 30) return 0;
        var dx = (double)(end.X - start.X);
        var dy = (double)(end.Y - start.Y);
        var cosine = (dx * X + dy * Y) / Math.Max(.01, Math.Sqrt(dx * dx + dy * dy));
        // Head-on encounters favor crossing sideways instead of running down the patrol lane.
        return x * X + y * Y > .8 * distance ? 18 * Math.Abs(cosine) : 9 * (1 + cosine);
    }
}
