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
    private static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(15);
    private readonly IKeyboardInput _input;
    private readonly Func<CancellationToken, Task<CursorSnapshot>> _readCursor;
    private readonly TimeSpan _confirmationTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public FeedbackMouseMover(IKeyboardInput input, Func<CancellationToken, Task<CursorSnapshot>> readCursor,
        TimeSpan? confirmationTimeout = null, TimeProvider? timeProvider = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _readCursor = readCursor ?? throw new ArgumentNullException(nameof(readCursor));
        _confirmationTimeout = confirmationTimeout ?? TimeSpan.FromSeconds(1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_confirmationTimeout, TimeSpan.Zero);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _delay = delay ?? ((duration, token) => Task.Delay(duration, _timeProvider, token));
    }

    public async Task MoveAsync(Point target, CancellationToken cancellationToken = default, int arrivalTolerance = 1)
    {
        if (arrivalTolerance is < 1 or > 3) throw new ArgumentOutOfRangeException(nameof(arrivalTolerance));
        using var timer = new CancellationTokenSource(OverallTimeout, _timeProvider);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
        using var readScope = OperationBudget.EnterCancellation(deadline.Token);
        Point? last = null;
        var commands = 0;
        try
        {
            var position = await ReadAsync(target, deadline.Token).ConfigureAwait(false);
            while (true)
            {
                last = position;
                if (Arrived(position, target, arrivalTolerance)) return;
                if (commands == MaximumCommands)
                    throw new MouseMovementTimeoutException(UiText.Format("鼠标未到达目标 {0}，最后位置 {1}，已发送 {2} 步。", target, last, commands));

                var dx = (int)Math.Clamp((long)target.X - position.X, -MaximumStep, MaximumStep);
                var dy = (int)Math.Clamp((long)target.Y - position.Y, -MaximumStep, MaximumStep);
                deadline.Token.ThrowIfCancellationRequested();
                var result = await _input.MoveMouseRelativeAsync(dx, dy, deadline.Token)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
                if (!result.Success) throw new InvalidOperationException(result.Error ?? "鼠标移动失败。");
                commands++;
                position = await ConfirmMoveAsync(position, new Point(position.X + dx, position.Y + dy),
                    target, arrivalTolerance, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timer.IsCancellationRequested)
        {
            throw new MouseMovementTimeoutException(UiText.Format("鼠标移动超时，目标 {0}，最后位置 {1}，已发送 {2} 步。", target, last, commands));
        }
        finally { deadline.Cancel(); }
    }

    private async Task<Point> ConfirmMoveAsync(Point origin, Point expected, Point target, int tolerance, CancellationToken token)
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
                var position = await ReadAsync(target, deadline.Token).ConfigureAwait(false);
                if (Arrived(position, expected, tolerance) || Arrived(position, target, tolerance)) return position;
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

    private async Task<Point> ReadAsync(Point target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var observation = await _readCursor(token).WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!observation.Bounds.Contains(target))
            throw new InvalidOperationException("鼠标目标不在可用区域内。");
        return observation.Position;
    }

    private static bool Arrived(Point actual, Point target, int tolerance) =>
        Math.Abs((long)actual.X - target.X) <= tolerance && Math.Abs((long)actual.Y - target.Y) <= tolerance;
}
