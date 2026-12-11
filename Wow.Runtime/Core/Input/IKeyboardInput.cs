using System.Drawing;
using Wow.Core.Common;

namespace Wow.Core.Input;

public interface IKeyboardInput
{
    Task<OperationResult> PressKeyAsync(
        string key,
        TimeSpan holdDuration,
        CancellationToken cancellationToken = default);

    Task<OperationResult> KeyDownAsync(
        string key,
        CancellationToken cancellationToken = default);

    Task<OperationResult> KeyUpAsync(
        string key,
        CancellationToken cancellationToken = default);

    Task<OperationResult> MouseDownAsync(
        InputMouseButton button,
        CancellationToken cancellationToken = default);

    Task<OperationResult> MouseUpAsync(
        InputMouseButton button,
        CancellationToken cancellationToken = default);

    Task<OperationResult> MoveMouseRelativeAsync(
        int deltaX,
        int deltaY,
        CancellationToken cancellationToken = default);

    Task<OperationResult> ScrollMouseAsync(
        int wheelDelta,
        CancellationToken cancellationToken = default);
}

public interface IInputStateReset
{
    Task<OperationResult> ReleaseAllAsync(
        CancellationToken cancellationToken = default);
}

public interface ITextInput
{
    Task<OperationResult> TypeTextAsync(string text, CancellationToken cancellationToken = default);
}

public interface ITimedMouseCurveInput
{
    Task<OperationResult> MoveMouseCurveAsync(Point offset, Point firstControl, Point secondControl, int durationMs,
        CancellationToken cancellationToken = default);
}

public enum InputMouseButton
{
    Left,
    Right,
    Middle,
    Side1,
    Side2
}
