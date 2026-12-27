using System.Diagnostics;
using System.Drawing;
using Wow.Core.Common;
using Wow.Core.Input;

namespace Wow.Application.Input;

public sealed partial class FeedbackMouseMover
{
    private double TickMs => Motion.Tick / 10d;
    internal bool SegmentNaturalMotion { get; init; }
    internal bool AuctionWindowFeedback { get; init; }
    private sealed record PointerSample(Point Position, double At, double LastMiss);

    internal struct ArrivalStability
    {
        private double? _first;

        public bool Confirm(double at, double lastMiss, int stableMs = 28)
        {
            if (_first is null || lastMiss >= _first) _first = at;
            return at - _first.Value >= stableMs;
        }
    }

    private async Task MoveNaturallyAsync(CursorSnapshot origin, Point target, Func<Point, bool> arrived, MotionMetrics stats,
        CancellationToken token, bool reaimed = false)
    {
        if (SegmentNaturalMotion)
        {
            await MoveInArcsAsync(origin, target, arrived, stats, token).ConfigureAwait(false);
            return;
        }
        var bounds = origin.Bounds;
        var path = new NaturalPath(origin.Position, target, bounds, AuctionWindowFeedback, Motion);
        stats.Stage = "trajectory";
        stats.PlannedMs = (stats.PlannedMs ?? 0) + path.Duration;
        var clock = Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var latest = new PointerSample(origin.Position, 0, 0);

        // Read only through the caller's session-bound snapshot callback. Never queue reads or moves.
        async Task ObserveAsync()
        {
            double lastMiss = 0;
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested();
                var before = clock.Elapsed.TotalMilliseconds;
                var sample = await ReadAsync(target, stats, stop.Token).ConfigureAwait(false);
                if (sample.Bounds != bounds || !bounds.Contains(sample.Position))
                {
                    stats.ReadFailure = "surface_changed";
                    throw new MouseMovementTimeoutException("鼠标移动期间视口已变化。");
                }
                var at = clock.Elapsed.TotalMilliseconds;
                // Preserve even a brief departure between two motion ticks.
                if (!arrived(sample.Position)) lastMiss = at;
                Volatile.Write(ref latest, new PointerSample(sample.Position, at, lastMiss));
                if (at - before < TickMs)
                    await Task.Delay(1, stop.Token).ConfigureAwait(false);
            }
        }

        var reader = Task.Run(ObserveAsync, stop.Token);
        try
        {
            var started = clock.Elapsed.TotalMilliseconds;
            var settleAfter = path.Duration + Motion.SettleMs;
            var feedbackWindowMs = AuctionWindowFeedback ? Motion.AuctionMs : Motion.FeedbackMs;
            var stability = new ArrivalStability();
            Point correction = default, projected = default;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (reader.IsCompleted) await reader.ConfigureAwait(false);
                var sample = Volatile.Read(ref latest);
                var now = clock.Elapsed.TotalMilliseconds;
                var age = now - sample.At;
                if (age > feedbackWindowMs)
                {
                    stats.Stage = "wait_cursor";
                    stats.Pause();
                    // Pause the trajectory too. Do not catch up with a burst after a delayed read.
                    do
                    {
                        if (reader.IsCompleted) await reader.ConfigureAwait(false);
                        if (clock.Elapsed.TotalMilliseconds - now > Motion.WaitMs)
                            throw new MouseMovementTimeoutException("自然移动等待光标回读超时。");
                        await Task.Delay(1, token).ConfigureAwait(false);
                    } while (ReferenceEquals(sample, Volatile.Read(ref latest)));
                    stats.Resume();
                    stats.BeginBatch();
                    stats.Stage = "trajectory";
                    started += clock.Elapsed.TotalMilliseconds - now;
                    // Waiting pauses the trajectory, but only an observed miss breaks stability.
                    continue;
                }

                var ms = now - started;
                if (ms >= path.Duration) stats.Stage = "settle";
                var position = sample.Position;
                Point step = default;
                var beginCorrection = false;
                if (ms < path.Duration)
                    step = path.Advance(ms, age, position);
                else if (!correction.IsEmpty)
                {
                    step = BoundedStep(Motion.Step, bounds, projected, correction.X, correction.Y);
                    projected.Offset(step);
                    correction.Offset(-step.X, -step.Y);
                    settleAfter = ms + Motion.RetryMs;
                }
                else if (ms >= settleAfter && sample.At >= started + settleAfter)
                {
                    if (arrived(position))
                    {
                        if (stability.Confirm(sample.At, sample.LastMiss, Motion.StableMs)) break;
                    }
                    else
                    {
                        beginCorrection = true;
                        var dx = target.X - position.X;
                        var dy = target.Y - position.Y;
                        if (AuctionWindowFeedback && Math.Max(Math.Abs(dx), Math.Abs(dy)) > Motion.GapThreshold)
                        {
                            // Cover most of the observed gap at the normal tick rate, then recheck.
                            projected = position;
                            correction = new((int)Math.Round(dx * Motion.GapPercent / 100d), (int)Math.Round(dy * Motion.GapPercent / 100d));
                            step = BoundedStep(Motion.Step, bounds, projected, correction.X, correction.Y);
                            projected.Offset(step);
                            correction.Offset(-step.X, -step.Y);
                        }
                        else step = BoundedStep(Motion.Step, bounds, position, dx * 1.12, dy * 1.12);
                        settleAfter = ms + Motion.RetryMs;
                    }
                }
                if (!step.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    if (beginCorrection)
                    {
                        stats.Corrections++;
                        stats.BeginBatch();
                    }
                    stats.Stage = "relative_send";
                    OperationResult result;
                    using (stats.Send(step.X, step.Y))
                        result = await _input.MoveMouseRelativeAsync(step.X, step.Y, token)
                            .WaitAsync(token).ConfigureAwait(false);
                    CheckMove(result, stats);
                    stats.Stage = "trajectory";
                }
                // Spin only for the remainder of this tick.
                while (clock.Elapsed.TotalMilliseconds - now < TickMs)
                    Thread.SpinWait(20);
            }
        }
        finally
        {
            stop.Cancel();
            try { await reader.ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        stats.Stage = "final_read";
        var final = await ReadAsync(target, stats, token).ConfigureAwait(false);
        if (AuctionWindowFeedback && !reaimed && final.Bounds == bounds && bounds.Contains(final.Position) &&
            !arrived(final.Position))
        {
            // A delayed movement can land after settling. Retry only positioning,
            // under the original deadline and before the caller authorizes any click.
            stats.BeginBatch();
            stats.Corrections++;
            await MoveNaturallyAsync(final, target, arrived, stats, token, reaimed: true).ConfigureAwait(false);
            return;
        }
        if (final.Bounds != bounds || !arrived(final.Position))
            throw new MouseMovementTimeoutException("自然移动结束时光标位置已变化。");
    }

    // Static UI targets only. Re-anchor every arc to a published cursor reading.
    private async Task MoveInArcsAsync(CursorSnapshot origin, Point target, Func<Point, bool> arrived,
        MotionMetrics stats, CancellationToken token)
    {
        var position = origin.Position;
        async Task<Point> ObserveAsync()
        {
            var sample = await ReadAsync(target, stats, token).ConfigureAwait(false);
            if (sample.Bounds != origin.Bounds || !origin.Bounds.Contains(sample.Position))
            {
                stats.ReadFailure = "surface_changed";
                throw new MouseMovementTimeoutException("鼠标移动期间视口已变化。");
            }
            return sample.Position;
        }

        for (var pass = 0; ; pass++)
        {
            token.ThrowIfCancellationRequested();
            if (arrived(position))
            {
                stats.Stage = "final_read";
                await Task.Delay(Motion.StableMs, token).ConfigureAwait(false);
                position = await ObserveAsync().ConfigureAwait(false);
                if (arrived(position)) return;
            }
            if (pass > 0) stats.Corrections++;
            stats.BeginBatch();
            stats.Stage = "trajectory";
            var dx = target.X - position.X;
            var dy = target.Y - position.Y;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var fraction = distance <= 64 ? 1 : Math.Min(.85, 400 / distance);
            var end = new Point(position.X + (int)Math.Round(dx * fraction),
                position.Y + (int)Math.Round(dy * fraction));
            var path = new NaturalPath(position, end, origin.Bounds, false, Motion);
            stats.PlannedMs = (stats.PlannedMs ?? 0) + path.Duration;
            var projected = position;
            var clock = Stopwatch.StartNew();
            while (projected != end)
            {
                token.ThrowIfCancellationRequested();
                var now = clock.Elapsed.TotalMilliseconds;
                var (x, y) = path.At(now);
                var step = BoundedStep(Motion.Step, origin.Bounds, projected, x - projected.X, y - projected.Y);
                if (!step.IsEmpty)
                {
                    OperationResult result;
                    using (stats.Send(step.X, step.Y))
                        result = await _input.MoveMouseRelativeAsync(step.X, step.Y, token)
                            .WaitAsync(token).ConfigureAwait(false);
                    CheckMove(result, stats);
                    projected.Offset(step);
                }
                while (clock.Elapsed.TotalMilliseconds - now < TickMs) Thread.SpinWait(20);
            }
            stats.Stage = "wait_cursor";
            await Task.Delay(Motion.SettleMs, token).ConfigureAwait(false);
            var previous = position;
            var waiting = Stopwatch.StartNew();
            position = await ObserveAsync().ConfigureAwait(false);
            // A stationary observation may predate the commands. Never repeat a whole arc blindly.
            while (previous == position)
            {
                if (waiting.ElapsedMilliseconds >= Motion.WaitMs)
                    throw new MouseMovementTimeoutException("自然移动等待光标变化超时。");
                await Task.Delay(Motion.RetryMs, token).ConfigureAwait(false);
                position = await ObserveAsync().ConfigureAwait(false);
            }
        }
    }

    private static int Limited(double delta, int limit) => (int)Math.Clamp(Math.Round(delta), -limit, limit);

    private static Point BoundedStep(int limit, Rectangle bounds, Point from, double dx, double dy) =>
        new(Math.Clamp(Limited(dx, limit), bounds.Left - from.X, bounds.Right - 1 - from.X),
            Math.Clamp(Limited(dy, limit), bounds.Top - from.Y, bounds.Bottom - 1 - from.Y));

    internal sealed class NaturalPath
    {
        private readonly Point _origin;
        private readonly Rectangle _bounds;
        private readonly bool _auction;
        private readonly MouseMotionSettings _settings;
        private readonly double _dx, _dy, _bendX, _bendY;
        private double _x, _y, _nextCorrection;
        private Point _last, _projected;
        public double Duration { get; private set; }
        private readonly double _initialDuration;
        private Point _target;
        private readonly List<TargetSegment> _segments = [];

        public NaturalPath(Point origin, Point target, Rectangle bounds, bool auction, MouseMotionSettings settings)
        {
            _settings = settings;
            _auction = auction;
            _origin = _last = _projected = origin;
            _bounds = bounds;
            _x = origin.X;
            _y = origin.Y;
            _target = target;
            _dx = target.X - _x;
            _dy = target.Y - _y;
            var distance = Math.Sqrt(_dx * _dx + _dy * _dy);
            var duration = NaturalMotion.PointDurationMs(distance, Random.Shared, settings);
            Duration = Math.Max(duration, NaturalMotion.Ticks((int)Math.Ceiling(distance), settings.Step) * settings.Tick / 10d);
            _initialDuration = Duration;
            var bend = NaturalMotion.PointBend(distance, Random.Shared, settings) * (Random.Shared.Next(2) == 0 ? -1 : 1);
            _bendX = -_dy / distance * bend;
            _bendY = _dx / distance * bend;
        }

        internal (double X, double Y) At(double ms)
        {
            var segment = _segments.LastOrDefault(value => value.Start <= ms);
            if (segment is not null) return segment.At(ms);
            var t = Math.Clamp(ms / _initialDuration, 0, 1);
            var ease = (_settings.EaseIn * (1 - t) + _settings.EaseOut * t) / 100;
            var s = t + (NaturalMotion.Progress(t) - t) * ease;
            var arc = 3 * s * (1 - s);
            return (Math.Clamp(_origin.X + _dx * s + _bendX * arc, _bounds.Left, _bounds.Right - 1),
                Math.Clamp(_origin.Y + _dy * s + _bendY * arc, _bounds.Top, _bounds.Bottom - 1));
        }

        internal bool Retarget(Point target, double ms)
        {
            if (target == _target) return false;
            var origin = At(ms);
            var previous = At(Math.Max(0, ms - .01));
            var velocity = ((origin.X - previous.X) / .01, (origin.Y - previous.Y) / .01);
            var dx = target.X - origin.X;
            var dy = target.Y - origin.Y;
            var distance = Math.Sqrt(dx * dx + dy * dy);
            var speed = Math.Sqrt(velocity.Item1 * velocity.Item1 + velocity.Item2 * velocity.Item2);
            var normal = NaturalMotion.PointDurationMs(distance, Random.Shared, _settings);
            var duration = Math.Clamp(distance / Math.Max(.1, speed), 30, Math.Max(30, Math.Min(180, normal)));
            _segments.Add(new(ms, duration, origin, velocity, target));
            Duration = ms + duration;
            _target = target;
            return true;
        }

        private sealed record TargetSegment(double Start, double Duration, (double X, double Y) Origin,
            (double X, double Y) Velocity, Point Target)
        {
            internal (double X, double Y) At(double ms)
            {
                var t = Math.Clamp((ms - Start) / Duration, 0, 1);
                var h0 = 2*t*t*t-3*t*t+1;
                var h1 = t*t*t-2*t*t+t;
                var h2 = -2*t*t*t+3*t*t;
                return (h0*Origin.X+h1*Duration*Velocity.X+h2*Target.X,
                    h0*Origin.Y+h1*Duration*Velocity.Y+h2*Target.Y);
            }
        }

        public Point Advance(double ms, double age, Point observed)
        {
            // Game coordinates often repeat for several ticks. Correct the estimate only once per change.
            if (observed != _last && ms >= _nextCorrection)
            {
                var expected = At(ms - age - _settings.LagMs);
                _x += Math.Clamp((observed.X - expected.X) * _settings.Strength / 100, -_settings.CorrectionCap, _settings.CorrectionCap);
                _y += Math.Clamp((observed.Y - expected.Y) * _settings.Strength / 100, -_settings.CorrectionCap, _settings.CorrectionCap);
                _nextCorrection = ms + _settings.IntervalMs;
            }
            if (observed != _last) _projected = observed;
            _last = observed;
            var next = At(ms);
            // The smoothed estimate assumes subpixel travel. Also bound cumulative
            // commands at 1:1 gain until the pointer reports a changed position.
            var gain = (_auction ? _settings.AuctionGain : _settings.Gain) / 100d;
            var step = BoundedStep(_settings.Step, _bounds, _projected, (next.X - _x) * gain, (next.Y - _y) * gain);
            _projected.Offset(step);
            // Discounting every sent unit compounds error between observations.
            _x += _auction ? step.X : Estimate(step.X);
            _y += _auction ? step.Y : Estimate(step.Y);
            return step;
        }

        private static double Estimate(int units) =>
            units * (Math.Abs(units) switch { <= 1 => .60, <= 3 => .74, _ => .85 });
    }
}
