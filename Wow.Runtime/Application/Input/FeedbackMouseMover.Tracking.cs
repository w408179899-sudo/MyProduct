using System.Diagnostics;
using System.Drawing;
using System.Text;
using Wow.Core.Common;

namespace Wow.Application.Input;

public sealed record PointerTargetSnapshot(CursorSnapshot Cursor, Point Target, bool Complete = false);

public sealed partial class FeedbackMouseMover
{
    private sealed record TrackingSample(PointerTargetSnapshot Value, double At, double LastMiss);

    public async Task TrackAsync(Func<CancellationToken, Task<PointerTargetSnapshot>> readTarget,
        TimeSpan timeout, CancellationToken cancellationToken = default, int arrivalTolerance = 5,
        bool followUntilComplete = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeout.TotalMilliseconds);
        ArgumentOutOfRangeException.ThrowIfLessThan(arrivalTolerance, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(arrivalTolerance, 20);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var token = deadline.Token;
        var stats = new MotionMetrics();
        var clock = Stopwatch.StartNew();
        var retargets = 0;
        var trajectory = new StringBuilder();
        Task? observer = null;
        try
        {
            async Task<PointerTargetSnapshot> Read()
            {
                PointerTargetSnapshot value;
                using (stats.Read()) value = await readTarget(stop.Token).WaitAsync(stop.Token).ConfigureAwait(false);
                if (value.Complete) return value;
                if (!value.Cursor.Bounds.Contains(value.Cursor.Position) || !value.Cursor.Bounds.Contains(value.Target))
                    throw new MouseMovementTimeoutException("动态吸附目标或光标已离开视口。");
                stats.Origin ??= value.Cursor.Position;
                stats.Last = value.Cursor.Position;
                if (trajectory.Length < 4096)
                    trajectory.Append($"{clock.ElapsedMilliseconds}:{value.Cursor.Position.X},{value.Cursor.Position.Y}>{value.Target.X},{value.Target.Y};");
                return value;
            }
            var initial = await Read().ConfigureAwait(false);
            if (initial.Complete) return;
            var bounds = initial.Cursor.Bounds;
            while (Arrived(initial.Cursor.Position, initial.Target, arrivalTolerance))
            {
                if (!followUntilComplete) return;
                var before = clock.Elapsed.TotalMilliseconds;
                initial = await Read().ConfigureAwait(false);
                if (initial.Complete) return;
                if (initial.Cursor.Bounds != bounds)
                    throw new MouseMovementTimeoutException("动态吸附期间视口已变化。");
                if (clock.Elapsed.TotalMilliseconds - before < TickMs) await Task.Delay(1, token).ConfigureAwait(false);
            }
            var path = new NaturalPath(initial.Cursor.Position, initial.Target, bounds, false, Motion);
            stats.PlannedMs = path.Duration;
            var started = clock.Elapsed.TotalMilliseconds;
            var latest = new TrackingSample(initial, started, started);
            async Task Observe()
            {
                var lastMiss = started;
                while (true)
                {
                    var before = clock.Elapsed.TotalMilliseconds;
                    var value = await Read().ConfigureAwait(false);
                    if (value.Complete) return;
                    if (value.Cursor.Bounds != bounds)
                        throw new MouseMovementTimeoutException("动态吸附期间视口已变化。");
                    var at = clock.Elapsed.TotalMilliseconds;
                    if (!Arrived(value.Cursor.Position, value.Target, arrivalTolerance)) lastMiss = at;
                    Volatile.Write(ref latest, new(value, at, lastMiss));
                    if (at - before < TickMs) await Task.Delay(1, stop.Token).ConfigureAwait(false);
                }
            }
            observer = Task.Run(Observe, stop.Token);
            var stability = new ArrivalStability();
            var lastTarget = initial.Target;
            Point? correctionPosition = null;
            Point lastCorrectionObservation = default;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (observer.IsCompleted) { await observer.ConfigureAwait(false); return; }
                var sample = Volatile.Read(ref latest);
                var now = clock.Elapsed.TotalMilliseconds;
                var age = now - sample.At;
                // Use the same feedback window and trajectory clock as fixed-target natural movement.
                if (age > Motion.FeedbackMs)
                {
                    stats.Pause();
                    stats.Stage = "wait_tracking";
                    var paused = now;
                    do
                    {
                        token.ThrowIfCancellationRequested();
                        if (observer.IsCompleted) { await observer.ConfigureAwait(false); return; }
                        await Task.Delay(1, token).ConfigureAwait(false);
                    } while (ReferenceEquals(sample, Volatile.Read(ref latest)));
                    started += clock.Elapsed.TotalMilliseconds - paused;
                    stats.Resume();
                    continue;
                }
                var ms = now - started;
                var position = sample.Value.Cursor.Position;
                if (lastTarget != sample.Value.Target)
                {
                    if (path.Retarget(sample.Value.Target, ms)) retargets++;
                    lastTarget = sample.Value.Target;
                }
                Point step;
                if (Arrived(position, lastTarget, arrivalTolerance))
                {
                    if (!followUntilComplete && stability.Confirm(sample.At, sample.LastMiss, Motion.StableMs)) break;
                    step = default;
                }
                else if (ms < path.Duration)
                {
                    correctionPosition = null;
                    step = path.Advance(ms, age, position);
                }
                else
                {
                    if (correctionPosition is null || position != lastCorrectionObservation)
                    {
                        correctionPosition = position;
                        lastCorrectionObservation = position;
                    }
                    var projected = correctionPosition.Value;
                    step = BoundedStep(Motion.Step, bounds, projected,
                        lastTarget.X - projected.X, lastTarget.Y - projected.Y);
                    projected.Offset(step);
                    correctionPosition = projected;
                    if (!step.IsEmpty) stats.Corrections++;
                }
                if (!step.IsEmpty)
                {
                    stats.Stage = "tracking_send";
                    OperationResult result;
                    using (stats.Send(step.X, step.Y))
                        result = await _input.MoveMouseRelativeAsync(step.X, step.Y, token).WaitAsync(token).ConfigureAwait(false);
                    CheckMove(result, stats);
                }
                while (clock.Elapsed.TotalMilliseconds - now < TickMs) Thread.SpinWait(20);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            stats.Outcome = "deadline";
            throw new MouseMovementTimeoutException("动态吸附等待对准超时。") { DeadlineExpired = true };
        }
        catch (Exception error)
        {
            stats.Outcome = error is OperationCanceledException ? "cancelled" : error.GetType().Name;
            throw;
        }
        finally
        {
            stop.Cancel();
            if (observer is not null)
            {
                try { await observer.ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch { if (stats.Outcome == "arrived") stats.Outcome = "tracking_read_failed"; }
            }
            stats.Publish(_logger, "mouse.track", stats.Outcome == "arrived", new()
            {
                ["context"] = _context, ["retargets"] = retargets,
                ["fromX"] = stats.Origin?.X, ["fromY"] = stats.Origin?.Y,
                ["lastX"] = stats.Last?.X, ["lastY"] = stats.Last?.Y,
                ["tolerancePx"] = arrivalTolerance, ["model"] = "NaturalPath",
                ["trajectory"] = trajectory.ToString()
            });
        }
    }
}
