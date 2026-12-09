using System.Drawing;
using Wow.Core.Common;
using Wow.Core.Input;
using Wow.Core.Localization;

namespace Wow.Application.Input;

public sealed class MouseMovementTimeoutException(string message) : TimeoutException(message);

public sealed record CursorSnapshot(Point Position, Rectangle Bounds);

/// <summary>Positions a relative pointer using observations of its current surface and location.</summary>
public sealed class FeedbackMouseMover
{
    private const int MaximumCommands = 60;
    private const int MaximumStep = 70;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan SettleInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(15);
    private readonly IKeyboardInput _input;
    private readonly Func<CancellationToken, Task<CursorSnapshot>> _readCursor;
    private readonly TimeSpan _confirmationTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly PointMouseMovementMode _movementMode;

    public FeedbackMouseMover(IKeyboardInput input, Func<CancellationToken, Task<CursorSnapshot>> readCursor,
        TimeSpan? confirmationTimeout = null, TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, PointMouseMovementMode movementMode = PointMouseMovementMode.Standard)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _readCursor = readCursor ?? throw new ArgumentNullException(nameof(readCursor));
        _confirmationTimeout = confirmationTimeout ?? ConfirmationTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_confirmationTimeout, TimeSpan.Zero);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, _timeProvider, token));
        _movementMode = movementMode;
    }

    public Task MoveAsync(Point target, CancellationToken cancellationToken = default, int arrivalTolerance = 1,
        Size targetSize = default) =>
        MoveAsync(target, cancellationToken, arrivalTolerance, targetSize, targetBounds: null, OverallTimeout);

    public Task MoveIntoAsync(Rectangle targetBounds, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetBounds.Width, nameof(targetBounds));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetBounds.Height, nameof(targetBounds));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        var center = new Point(targetBounds.Left + targetBounds.Width / 2, targetBounds.Top + targetBounds.Height / 2);
        return MoveAsync(center, cancellationToken, arrivalTolerance: 1, targetBounds.Size, targetBounds, timeout);
    }

    private async Task MoveAsync(Point target, CancellationToken cancellationToken, int arrivalTolerance, Size targetSize,
        Rectangle? targetBounds, TimeSpan timeout)
    {
        if (arrivalTolerance is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(arrivalTolerance));
        Func<Point, bool> atDestination = targetBounds is { } bounds ? bounds.Contains : point => Arrived(point, target, arrivalTolerance);
        using var timer = new CancellationTokenSource(timeout, _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        using var readScope = OperationBudget.EnterCancellation(deadline.Token);
        Point? last = null;
        var commands = 0;
        try
        {
            var initial = await ReadAsync(target, deadline.Token).ConfigureAwait(false);
            var position = initial.Position;
            if (atDestination(position)) return;
            var initialDistance = LargestAxisDistance(position, target);
            var segmented = _movementMode == PointMouseMovementMode.Segmented && initialDistance > MaximumStep;
            MouseMovementCurve? curve = segmented && initial.Bounds.Contains(position)
                ? MouseMovementCurve.Create(position, target, initial.Bounds, targetSize) : null;
            if (curve is { } planned && initialDistance <= short.MaxValue && _input is ITimedMouseCurveInput timed)
            {
                last = position;
                commands++;
                position = await SendCurveAsync(timed, planned, sizeScale: 1, arrivalTolerance, atDestination, deadline.Token)
                    .ConfigureAwait(false);
                if (!atDestination(position) && LargestAxisDistance(position, target) > MaximumStep / 2)
                {
                    last = position;
                    commands++;
                    var correction = new MouseMovementCurve(position, Interpolate(position, target, 0.12),
                        Interpolate(position, target, 0.90), target, DurationMs: 85);
                    var scale = CorrectionScale(planned.Origin, target, position);
                    position = await SendCurveAsync(timed, correction, scale, arrivalTolerance, atDestination, deadline.Token)
                        .ConfigureAwait(false);
                }
                curve = null;
            }

            var started = curve.HasValue ? _timeProvider.GetTimestamp() : 0;
            var segmentCount = (int)Math.Clamp(Math.Ceiling(initialDistance * 1.45 / MaximumStep), 4, 40);
            var segment = 1;
            while (true)
            {
                last = position;
                if (atDestination(position)) return;
                if (commands == MaximumCommands)
                    throw new MouseMovementTimeoutException(UiText.Format("鼠标未到达目标 {0}，最后位置 {1}，已发送 {2} 步。", target, last, commands));

                var waypoint = target;
                if (curve is { } path)
                {
                    while (segment < segmentCount)
                    {
                        waypoint = path.At((double)segment++ / segmentCount);
                        if (!Arrived(position, waypoint, arrivalTolerance)) break;
                        waypoint = target;
                    }
                }
                var (dx, dy) = segmented ? LimitStep(position, waypoint) :
                    ((int)Math.Clamp((long)target.X - position.X, -MaximumStep, MaximumStep),
                     (int)Math.Clamp((long)target.Y - position.Y, -MaximumStep, MaximumStep));
                deadline.Token.ThrowIfCancellationRequested();
                var result = await _input.MoveMouseRelativeAsync(dx, dy, deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
                if (!result.Success) throw new InvalidOperationException(result.Error ?? "鼠标移动失败。");
                commands++;
                position = await ConfirmMoveAsync(position, new Point(position.X + dx, position.Y + dy),
                    target, arrivalTolerance, atDestination, deadline.Token).ConfigureAwait(false);
                if (curve is { } timedPath && !atDestination(position))
                {
                    var elapsedFraction = (double)(segment - 1) / segmentCount;
                    var remainingDelay = TimeSpan.FromMilliseconds(timedPath.DurationMs * elapsedFraction) - _timeProvider.GetElapsedTime(started);
                    if (remainingDelay > TimeSpan.Zero)
                        await _delay(remainingDelay, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timer.IsCancellationRequested)
        {
            throw new MouseMovementTimeoutException(UiText.Format("鼠标移动超时，目标 {0}，最后位置 {1}，已发送 {2} 步。", target, last, commands));
        }
        finally { deadline.Cancel(); }
    }

    private async Task<Point> SendCurveAsync(ITimedMouseCurveInput input, MouseMovementCurve curve, double sizeScale,
        int tolerance, Func<Point, bool> atDestination, CancellationToken token)
    {
        var started = _timeProvider.GetTimestamp();
        var result = await input.MoveMouseCurveAsync(Offset(curve.Target), Offset(curve.FirstControl),
            Offset(curve.SecondControl), curve.DurationMs, token).WaitAsync(token).ConfigureAwait(false);
        if (!result.Success) throw new InvalidOperationException(result.Error ?? "鼠标移动失败。");
        var wait = TimeSpan.FromMilliseconds(curve.DurationMs) - _timeProvider.GetElapsedTime(started);
        if (wait > TimeSpan.Zero) await _delay(wait, token).WaitAsync(token).ConfigureAwait(false);
        return await ConfirmMoveAsync(curve.Origin, curve.Target, curve.Target, tolerance, atDestination, token).ConfigureAwait(false);

        Point Offset(Point point) => new(
            (int)Math.Clamp(Math.Round(((long)point.X - curve.Origin.X) * sizeScale), short.MinValue, short.MaxValue),
            (int)Math.Clamp(Math.Round(((long)point.Y - curve.Origin.Y) * sizeScale), short.MinValue, short.MaxValue));
    }

    private static double CorrectionScale(Point origin, Point target, Point observed)
    {
        var dx = (double)target.X - origin.X;
        var dy = (double)target.Y - origin.Y;
        var gain = (dx * ((double)observed.X - origin.X) + dy * ((double)observed.Y - origin.Y)) / (dx * dx + dy * dy);
        return gain > 0 ? Math.Clamp(1 / gain, 0.5, 2.5) : 1;
    }

    private static Point Interpolate(Point origin, Point target, double fraction) => new(
        (int)Math.Round(origin.X + ((long)target.X - origin.X) * fraction),
        (int)Math.Round(origin.Y + ((long)target.Y - origin.Y) * fraction));

    private static (int X, int Y) LimitStep(Point position, Point target)
    {
        var remaining = LargestAxisDistance(position, target);
        var scale = Math.Min(1, (double)MaximumStep / remaining);
        return ((int)Math.Round(((long)target.X - position.X) * scale),
                (int)Math.Round(((long)target.Y - position.Y) * scale));
    }

    private static long LargestAxisDistance(Point position, Point target) =>
        Math.Max(Math.Abs((long)target.X - position.X), Math.Abs((long)target.Y - position.Y));

    private async Task<Point> ConfirmMoveAsync(Point origin, Point expected, Point target, int tolerance,
        Func<Point, bool> atDestination, CancellationToken token)
    {
        using var timer = new CancellationTokenSource(_confirmationTimeout, _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token);
        using var readScope = OperationBudget.EnterCancellation(deadline.Token);
        var last = origin;
        var lastMovement = _timeProvider.GetTimestamp();
        try
        {
            while (true)
            {
                await _delay(PollInterval, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
                var position = (await ReadAsync(target, deadline.Token).ConfigureAwait(false)).Position;
                if (atDestination(position) || Arrived(position, expected, tolerance)) return position;
                if (position != last)
                {
                    last = position;
                    lastMovement = _timeProvider.GetTimestamp();
                }
                else if (last != origin && _timeProvider.GetElapsedTime(lastMovement) >= SettleInterval)
                    return position;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timer.IsCancellationRequested)
        {
            throw new MouseMovementTimeoutException(UiText.Format("鼠标移动响应超时，起点 {0}，本步目标 {1}，最后位置 {2}。", origin, expected, last));
        }
        finally { deadline.Cancel(); }
    }

    private async Task<CursorSnapshot> ReadAsync(Point target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var observation = await _readCursor(token).WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!observation.Bounds.Contains(target))
            throw new InvalidOperationException("鼠标目标不在可用区域内。");
        return observation;
    }

    private static bool Arrived(Point actual, Point target, int tolerance) =>
        Math.Abs((long)actual.X - target.X) <= tolerance && Math.Abs((long)actual.Y - target.Y) <= tolerance;
}
