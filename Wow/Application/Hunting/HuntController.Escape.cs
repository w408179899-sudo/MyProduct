using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly Queue<HuntRoutePoint> _approachTrail = new();
    private HuntEscape? _escape;
    private (HuntRoutePoint Origin, int Failures)? _stationaryRecovery;
    private bool _escapingStationaryBlock;

    private void RecordTrail(HuntWorld frame)
    {
        if (!IsFreeHunt || frame.Life != HuntLife.Alive || frame.OnTaxi == true)
        {
            ResetEscape(frame.OnTaxi == true ? "taxi" : "not_alive");
            return;
        }
        var at = frame.Position.Point;
        if (_stationaryRecovery is { } recovery && PathRecordingBuffer.Distance(recovery.Origin, at) >= 1)
            _stationaryRecovery = null;
        if (_approachTrail.Count > 0)
        {
            var distance = PathRecordingBuffer.Distance(_approachTrail.Last(), at);
            if (distance > 10) ResetEscape("position_jump", at);
            else if (distance < 1.5) return;
        }
        _approachTrail.Enqueue(at);
        if (_approachTrail.Count > 32) _approachTrail.Dequeue();
    }

    private void LogEscapeRoute(CoordinateRoute route)
    {
        if (_escape is null) return;
        logger.Info("hunt.escape.route", new Dictionary<string, object?>
        {
            ["escapeId"] = _escape.Id, ["attempt"] = _escape.Attempt, ["state"] = State.ToString(),
            ["start"] = route.Start, ["length"] = route.Length, ["waypoints"] = route.Waypoints.Count
        });
    }

    private void ResetEscape(string reason, HuntRoutePoint? actual = null)
    {
        if (_escape is { } memory)
            logger.Info("hunt.escape.end", new Dictionary<string, object?>
            {
                ["escapeId"] = memory.Id, ["attempt"] = memory.Attempt, ["reason"] = reason,
                ["actual"] = actual, ["visited"] = memory.Count, ["failedDirections"] = memory.FailedDirections
            });
        _escape = null;
        _escapingStationaryBlock = false;
        _stationaryRecovery = null;
        _approachTrail.Clear();
    }

    private async Task EscapeGroundAsync(HuntWorld frame, HuntRoutePoint? goal,
        HuntMonsterObstacles danger, CancellationToken token)
    {
        var start = frame.Position;
        if (frame.OnTaxi == true) return;
        void Retry(TimeSpan delay)
        {
            if (goal is null) _nextExploration = _clock.GetUtcNow() + delay;
            else _nextFreeCenterRetry = _clock.GetUtcNow() + delay;
        }
        var memory = _escape ??= new(start.Point, _approachTrail);
        reportActivity?.Invoke("尝试脱困");
        memory.BeginAttempt();
        var fields = new Dictionary<string, object?>
        {
            ["escapeId"] = memory.Id, ["attempt"] = memory.Attempt, ["mapId"] = start.MapId,
            ["state"] = State.ToString(), ["start"] = start.Point, ["goal"] = goal, ["visited"] = memory.Count
        };
        if (memory.Attempt == 1)
        {
            fields["trailPoints"] = _approachTrail.Count;
            logger.Info("hunt.escape.begin", new Dictionary<string, object?>(fields));
        }
        var step = memory.Count < 128 ? FreeNavigation.PlanEscape(start, goal, memory, danger, token) : null;
        if (step is null)
        {
            fields["reason"] = memory.Count >= 128 ? "memory_limit" : "no_step";
            fields["retryAfterMs"] = 6000;
            fields["circles"] = danger.Circles.Count;
            logger.Warn("hunt.escape.wait", fields);
            Retry(TimeSpan.FromSeconds(6));
            if (memory.Count >= 128 || danger.Circles.Count == 0) ResetEscape("round_exhausted", start.Point);
            return;
        }

        fields["kind"] = step.Kind.ToString();
        fields["step"] = step.Point;
        fields["exit"] = step.Exit;
        string? stop = null;
        bool Ready(HuntWorld world)
        {
            stop = world.Session != frame.Session ? "session_changed" : world.Life != HuntLife.Alive ? "not_alive" :
                world.OnTaxi == true ? "taxi" : world.PlayerCastingOrChanneling ? "casting" :
                world.Target.Defending ? "defense" : null;
            return stop is null;
        }
        void Paused(string stage, string reason)
        {
            fields["stage"] = stage;
            fields["reason"] = reason;
            logger.Info("hunt.escape.paused", fields);
        }
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        var guard = HuntTravelMovementGuard((next, monsters) => !monsters.Blocks(next.Position.Point, step.Point),
            reason => stop = reason);
        if (!Ready(current) || PathRecordingBuffer.Distance(start.Point, current.Position.Point) > .6 ||
            !await guard(current, token).ConfigureAwait(false))
        {
            fields["actual"] = current.Position.Point;
            Paused("before_move", stop ?? "position_changed");
            return;
        }
        var route = new CoordinateRoute(start.MapId, start.Point, [step.Point],
            PathRecordingBuffer.Distance(start.Point, step.Point));
        var request = route.ToWalkRequest(settings.NavigationReach) with { ReachDistance = .4m, PreciseProgressTimeout = TimeSpan.FromSeconds(2) };
        var started = _clock.GetTimestamp();
        fields["distance"] = route.Length;
        logger.Info("hunt.escape.move", new Dictionary<string, object?>(fields));
        HuntMove result;
        try
        {
            result = await MoveAsync(current, request, (next, ct) => Ready(next) ? guard(next, ct) : Task.FromResult(false),
                token, recoveryStep: true).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Paused("move", error is OperationCanceledException ? "cancelled" : error.Message);
            throw;
        }
        fields["elapsedMs"] = _clock.GetElapsedTime(started).TotalMilliseconds;
        fields["result"] = result.ToString();
        if (result is HuntMove.Died or HuntMove.Interrupted)
        {
            Paused("move", stop ?? result.ToString());
            return;
        }
        var after = await game.ReadWorldAsync(token).ConfigureAwait(false);
        fields["actual"] = after.Position.Point;
        if (!Ready(after))
        {
            Paused("feedback", stop!);
            return;
        }
        memory.Observe(start.Point, step, after.Position.Point, result == HuntMove.Blocked);
        fields["moved"] = PathRecordingBuffer.Distance(start.Point, after.Position.Point);
        fields["remaining"] = PathRecordingBuffer.Distance(after.Position.Point, step.Point);
        fields["visited"] = memory.Count;
        fields["failedDirections"] = memory.FailedDirections;
        fields["depth"] = memory.Depth;
        logger.Info("hunt.escape.step", fields);
        Retry(TimeSpan.FromMilliseconds(300));
    }
}
