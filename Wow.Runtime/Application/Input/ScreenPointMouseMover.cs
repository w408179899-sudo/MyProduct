using Wow.Core.Common;
using Wow.Core.Input;

namespace Wow.Application.Input;

/// <summary>Positions a relative-input device whose pointer is clamped at the surface origin.</summary>
public static class ScreenPointMouseMover
{
    public const int AbsoluteMouseResetDelta = -2000;
    public const int DefaultResetCount = 2;
    public const int DefaultStepDelayMs = 10;

    public static async Task<OperationResult> MoveToAsync(
        IKeyboardInput input,
        int x,
        int y,
        int resetCount = DefaultResetCount,
        TimeSpan? stepDelay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();
        if (x < 0 || y < 0 || x > short.MaxValue || y > short.MaxValue)
            return OperationResult.Fail("Absolute mouse target must be between 0 and 32767.");

        var resets = Math.Clamp(resetCount, 1, 10);
        var delay = stepDelay ?? TimeSpan.FromMilliseconds(DefaultStepDelayMs);
        for (var index = 0; index < resets; index++)
        {
            var reset = await MoveAsync(AbsoluteMouseResetDelta, AbsoluteMouseResetDelta).ConfigureAwait(false);
            if (!reset.Success) return OperationResult.Fail("Absolute mouse reset failed. " + reset.Error);
        }

        var move = await MoveAsync(x, y).ConfigureAwait(false);
        return move.Success ? move : OperationResult.Fail("Absolute mouse target move failed. " + move.Error);

        async Task<OperationResult> MoveAsync(int dx, int dy)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await input.MoveMouseRelativeAsync(dx, dy, cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (result.Success && delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }
}
