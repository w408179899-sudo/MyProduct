using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

// Owned by one controller. Only a failed walk can establish a collision site.
internal sealed class HuntBlockMemory
{
    internal const int Limit = 3;

    private sealed class Site(HuntRoutePoint origin, HuntRoutePoint goal)
    {
        internal readonly HuntRoutePoint Origin = origin;
        internal readonly HuntRoutePoint Goal = goal;
        internal int Attempts;
        internal bool MissingRoute;
        internal DateTimeOffset Expires;
        internal HuntRoutePoint? Avoid;
        internal HuntRoutePoint? Progress;
        internal bool? MovedRight;
    }

    private readonly List<Site> _sites = [];
    internal void Clear() => _sites.Clear();

    internal void Arrived(HuntRoutePoint goal) => _sites.RemoveAll(site => site.Goal == goal);

    internal void ObserveWalk(HuntRoutePoint current)
    {
        // Require two normal walking samples away from the site. A side step or a
        // short excursion followed by backtracking is insufficient.
        if (_sites.Count == 0) return;
        _sites.RemoveAll(site =>
        {
            var distance = PathRecordingBuffer.Distance(site.Origin, current);
            if (distance < 10) site.Progress = null;
            else if (site.Progress is not { } previous) site.Progress = current;
            else if (distance >= PathRecordingBuffer.Distance(site.Origin, previous) + 2) return true;
            return false;
        });
    }

    internal bool CoolingDown(HuntRoutePoint at, DateTimeOffset now)
    {
        Expire(now);
        if (_sites.Count == 0) return false;
        return _sites.Exists(site => site.Avoid is not null && Math.Abs(site.Origin.Z - at.Z) <= 2.5m &&
            PathRecordingBuffer.Distance(at, site.Origin) <= 10);
    }

    internal static HuntRoutePoint EscapeDirection(HuntRoutePoint at, HuntRoutePoint toward, int attempt)
    {
        var dx = toward.X - at.X;
        var dy = toward.Y - at.Y;
        return attempt switch
        {
            1 => new(at.X - dy, at.Y + dx, at.Z),
            2 => new(at.X + dy, at.Y - dx, at.Z),
            _ => new(at.X - dx, at.Y - dy, at.Z)
        };
    }

    internal int Record(HuntRoutePoint at, HuntRoutePoint goal, HuntRoutePoint? heading, DateTimeOffset now)
    {
        Expire(now);
        var site = Find(at, goal, heading is null);
        if (site is null)
        {
            if (_sites.Count == 8) _sites.RemoveAt(0);
            _sites.Add(site = new(at, goal));
        }
        if (site.Avoid is not null || site.Attempts >= Limit && heading is null) return Limit + 1;
        site.MissingRoute |= heading is null;
        site.Progress = null;
        site.Expires = now.AddSeconds(60);
        if (++site.Attempts >= Limit && heading is { } toward)
        {
            // Put the exclusion ahead of the player so the way out remains open.
            var dx = toward.X - at.X;
            var dy = toward.Y - at.Y;
            var scale = 3m / Math.Max(.01m, (decimal)Math.Sqrt((double)(dx * dx + dy * dy)));
            site.Avoid = new(at.X + dx * scale, at.Y + dy * scale, at.Z);
        }
        return site.Attempts;
    }

    private Site? Find(HuntRoutePoint at, HuntRoutePoint goal, bool missingRoute = false) =>
        _sites.Find(s => s.Goal == goal && Math.Abs(s.Origin.Z - at.Z) <= 2.5m &&
            PathRecordingBuffer.Distance(s.Origin, at) <= (s.MissingRoute || missingRoute ? 10 : 5));

    internal bool? PreviousSideWasRight(HuntRoutePoint at, HuntRoutePoint goal) => Find(at, goal)?.MovedRight;

    internal void ObserveSide(HuntRoutePoint at, HuntRoutePoint goal, HuntRoutePoint heading, HuntRoutePoint landed)
    {
        if (Find(at, goal) is not { } site) return;
        var dx = heading.X - at.X;
        var dy = heading.Y - at.Y;
        var cross = dx * (landed.Y - at.Y) - dy * (landed.X - at.X);
        // Measure actual lateral displacement, not the requested direction or camera turn.
        if (cross * cross >= .09m * (dx * dx + dy * dy) && cross != 0)
            site.MovedRight = cross < 0;
    }

    internal HuntMonsterObstacles Apply(HuntMonsterObstacles obstacles, DateTimeOffset now)
    {
        Expire(now);
        foreach (var site in _sites)
            if (site.Avoid is { } point) obstacles = obstacles.WithTerrainExclusion(point);
        return obstacles;
    }

    private void Expire(DateTimeOffset now)
    {
        if (_sites.Count > 0) _sites.RemoveAll(site => now >= site.Expires);
    }
}
