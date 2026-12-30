using System.Diagnostics;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using SimulatedInput = Wow.Tests.RouteExecutionTests.SimulatedInput;

namespace Wow.Tests;

internal static class MonsterTurnTests
{
    private static readonly RouteDragOptions Drag = RouteDragOptions.ForCamera(new() { PrecisionTurning = true });
    private static HuntRoutePoint Goal(double degrees) => new(
        (decimal)(20 * Math.Cos(degrees * Math.PI / 180)), (decimal)(20 * Math.Sin(degrees * Math.PI / 180)), 0);

    private static void Check(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    internal static async Task FacingAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        foreach (var (start, finish, tolerance, gain) in new[]
        {
            (350, 0, 15d, 4.45), (10, 0, .5, 4.45), (30, 0, 3, 4.45), (60, 0, 5, 4.45),
            (90, 0, 15, 4.45), (176, 0, 15, 4.9), (-176, 0, 15, 4.9),
            (180, 0, 15, 4.45), (150, 25, 3, 4.9), (-150, -30, 3, 4.45)
        })
        {
            var input = new SimulatedInput(start, 10) { YawDegreesPerCount = 1 / gain };
            var aim = Goal(0);
            var stamp = DateTimeOffset.UnixEpoch;
            var follower = new RouteFollower(_ =>
            {
                stamp = stamp.AddMilliseconds(32);
                if (input.Moves.Count > 0) aim = Goal(finish);
                return Task.FromResult(new RouteFollowPose(new(1, default, stamp), new(input.Yaw, 10, stamp), false));
            }, input, dragOptions: Drag);
            var clock = Stopwatch.StartNew();
            var ok = await follower.FaceAsync(aim, stop.Token, combatYawTolerance: tolerance, currentAim: () => aim);
            var error = Math.Abs(RouteFollower.ShortestYaw(input.Yaw - finish));
            var already = Math.Abs(RouteFollower.ShortestYaw(start)) <= tolerance;
            Console.WriteLine($"face {start} to {finish} ms={clock.ElapsedMilliseconds} error={error:F2} reports={input.Moves.Count}");
            Check(ok && error <= (already ? tolerance : Math.Min(5, tolerance)) && !input.Right &&
                !input.Walking && (input.Moves.Count == 0) == already && input.Moves.All(m =>
                    Math.Abs(m.X) <= 8 && Math.Abs(m.Y) <= 8), $"angle or release failed {start} to {finish}");
        }
    }

    internal static async Task ChaseAsync()
    {
        foreach (var smooth in new[] { true, false })
        {
            foreach (var angle in new[] { 0, 1, 25 })
                await RunAsync(smooth, angle, "moving");
            await ChangeSideAsync(smooth);
        }
    }

    private static async Task ChangeSideAsync(bool smooth)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var input = new SimulatedInput(0, 10) { YawDegreesPerCount = 1 / 4.45 };
        var aim = Goal(0);
        var request = new CoordinateRoute(1, default, [aim], 20).ToWalkRequest() with
        {
            CombatApproach = true, SmoothPursuit = smooth, ChaseStartAngle = () => 1,
            CombatYawTolerance = 15, MovingTarget = () => aim
        };
        var stamp = DateTimeOffset.UnixEpoch;
        var crossed = false;
        double? restart = null;
        input.Walked += () =>
        {
            if (input.Starts == 2) restart = Math.Abs(RouteFollower.ShortestYaw(input.Yaw - 185));
        };
        var follower = new RouteFollower(_ =>
        {
            stamp = stamp.AddMilliseconds(40);
            if (input.Walking && !crossed)
            {
                // Track an eight-degree drift even though the attack tolerance is 15°.
                if (Math.Abs(RouteFollower.ShortestYaw(input.Yaw - 8)) <= 4) crossed = true;
                aim = Goal(crossed ? 185 : 8);
            }
            return Task.FromResult(new RouteFollowPose(new(1, input.Starts >= 2 ? aim : default, stamp),
                new(input.Yaw, 10, stamp), false));
        }, input, dragOptions: Drag);
        await follower.ExecuteAsync(request, stop.Token);
        Check(crossed && restart <= 1 && input.Starts == 2 && !input.Right && !input.Walking &&
            input.Events.IndexOf("move") < input.Events.IndexOf("w-up"),
            $"side change smooth={smooth} restart={restart} starts={input.Starts}");
    }

    internal static async Task SafetyAsync()
    {
        foreach (var precise in new[] { false, true })
        {
            var input = new SimulatedInput(70, 10) { CameraNeedsRecovery = true, YawDegreesPerCount = 1 / 4.45 };
            var stamp = DateTimeOffset.UnixEpoch;
            var follower = new RouteFollower(_ =>
            {
                stamp = stamp.AddMilliseconds(32);
                return Task.FromResult(new RouteFollowPose(new(1, default, stamp), new(input.Yaw, 10, stamp), false));
            }, input, dragOptions: Drag);
            var ok = await follower.FaceAsync(Goal(0), CancellationToken.None, precise, precise ? null : 3);
            Check(ok && !input.Right && input.CursorMoves.Count == 3, $"recover face precise={precise}");
        }
        foreach (var mode in new[] { "reversed", "stale", "frozen", "corpse", "ordinary" })
            await RunAsync(mode != "ordinary", 1, mode);
    }

    private static async Task RunAsync(bool smooth, int angle, string mode)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var input = new SimulatedInput(173, 10) { YawDegreesPerCount = mode == "reversed" ? -1 / 4.45 : 1 / 4.45,
            AllowCursorReset = mode == "reversed", CameraNeedsRecovery = mode == "frozen" };
        var aim = Goal(0);
        var combat = mode is not ("corpse" or "ordinary");
        var request = new CoordinateRoute(1, default, [aim], 20).ToWalkRequest() with
        {
            CombatApproach = combat, SmoothPursuit = smooth, ChaseStartAngle = combat ? () => angle : null,
            MovingTarget = combat ? () => aim : null
        };
        var log = new InMemoryAppLogger();
        var stamp = DateTimeOffset.UnixEpoch;
        var clock = Stopwatch.StartNew();
        double? atStart = null;
        input.Walked += () =>
        {
            atStart = Math.Abs(RouteFollower.ShortestYaw(input.Yaw - (mode == "moving" ? 24 : 0)));
            Console.WriteLine($"chase {mode} smooth={smooth} angle={angle} ms={clock.ElapsedMilliseconds} error={atStart:F2}");
        };
        var follower = new RouteFollower(_ =>
        {
            if (mode == "moving" && input.Moves.Count > 0) aim = Goal(24);
            if (mode != "stale" || input.Moves.Count == 0) stamp = stamp.AddMilliseconds(30);
            return Task.FromResult(new RouteFollowPose(new(1, input.Walking ? aim : default, stamp),
                new(input.Yaw, 10, stamp), false));
        }, input, dragOptions: Drag, logger: log);
        Exception? failure = null;
        try { await follower.ExecuteAsync(request, stop.Token); }
        catch (Exception ex) when (ex is RouteHazardException or CameraFeedbackTimeoutException) { failure = ex; }
        Check(!input.Walking && !input.Right, "release " + mode);
        if (mode is "reversed" or "stale")
        {
            Check(input.Starts == 0 && failure != null, "unsafe W " + mode);
            return;
        }
        if (mode == "frozen") Check(input.CursorMoves.Count == 3, "recover combat chase");
        Check(failure == null && input.Starts == 1 && atStart <= (angle == 0 ? .5 : Math.Min(5, angle)),
            $"start bearing {mode} {angle} {atStart} {failure}");
        var passes = log.Entries.Where(e => e.EventName == "route.camera.turn").ToArray();
        Check(passes.Length > 0 && passes.All(e => Equals(e.Fields["combatTurn"], combat)), "turn scope " + mode);
    }
}
