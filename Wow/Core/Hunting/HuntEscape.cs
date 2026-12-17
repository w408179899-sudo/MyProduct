using Wow.Core.Accounts;
using static Wow.Core.Paths.PathRecordingBuffer;

namespace Wow.Core.Hunting;

internal enum EscapeKind { Trail, Exit, Explore, Backtrack }
internal sealed record EscapeStep(HuntRoutePoint Point, EscapeKind Kind, HuntRoutePoint? Exit = null);

// One walk out of unmeshed terrain. Failed headings are local to a point, not global bans.
internal sealed class HuntEscape(HuntRoutePoint start, IEnumerable<HuntRoutePoint> history)
{
    private readonly List<HuntRoutePoint> _trail = history.Reverse().ToList();
    private readonly List<HuntRoutePoint> _visited = [start];
    private readonly Stack<HuntRoutePoint> _parents = new();
    private readonly List<(HuntRoutePoint From, HuntRoutePoint To)> _failed = [];
    internal int Count => _visited.Count;
    internal Guid Id { get; } = Guid.NewGuid();
    internal int Attempt { get; private set; }
    internal void BeginAttempt() => Attempt++;
    internal int FailedDirections => _failed.Count;
    internal int Depth => _parents.Count;
    internal HuntRoutePoint? Parent => _parents.TryPeek(out var p) ? p : null;
    internal HuntRoutePoint? Previous(HuntRoutePoint at)
    {
        while (_trail.Count > 1 && Distance(at, _trail[0]) < 3 && Distance(at, _trail[1]) <= 5)
            _trail.RemoveAt(0);
        if (_trail.Count > 0 && Distance(at, _trail[0]) < 1) _trail.RemoveAt(0);
        return _trail.Count > 0 && Distance(at, _trail[0]) <= 6 ? _trail[0] : null;
    }

    internal bool Visited(HuntRoutePoint point) => _visited.Exists(p => Distance(p, point) < 2.5);
    internal bool Failed(HuntRoutePoint from, HuntRoutePoint to) =>
        _failed.Exists(pair => Distance(pair.From, from) < 3 &&
            Math.Cos(Angle(pair.From, pair.To) - Angle(from, to)) > .92);

    internal void Observe(HuntRoutePoint from, EscapeStep step, HuntRoutePoint actual, bool blocked)
    {
        var moved = Distance(from, actual);
        if (blocked || moved < .6)
        {
            if (_failed.Count == 128) _failed.RemoveAt(0);
            _failed.Add((actual, step.Point));
            if (step.Kind == EscapeKind.Trail) _trail.Clear();
        }
        if (moved < 1) return;
        if (step.Kind != EscapeKind.Trail) _trail.Clear();
        if (step.Kind == EscapeKind.Backtrack && Parent is { } parent && Distance(parent, actual) < 1)
            _parents.Pop();
        else if (step.Kind != EscapeKind.Backtrack) _parents.Push(from);
        _visited.Add(actual);
    }

    private static double Angle(HuntRoutePoint a, HuntRoutePoint b) =>
        Math.Atan2((double)(b.Y - a.Y), (double)(b.X - a.X));
}
