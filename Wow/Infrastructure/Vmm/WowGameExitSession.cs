using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowGameExitSession(WowExitSnapshotProvider snapshots,
    IKeyboardInput input, Func<bool> authorized, PointMouseMovementMode pointMouseMovement,
    Wow.Core.Diagnostics.IAppLogger? logger = null) : IGameExitSession
{
    public Task<GameExitSnapshot> ReadAsync(CancellationToken token) => snapshots.ReadAsync(token);
    public Task<GameExitSnapshot> ReadCloseAsync(CancellationToken token) => snapshots.ReadCloseAsync(token);

    public async Task<bool> TryPerformAsync(GameExitSnapshot expected, CancellationToken token, Action? onExitDispatched = null)
    {
        CheckAuthorization(token);
        if (expected.Action == GameExitAction.None || !await snapshots.VerifyAsync(expected, token).ConfigureAwait(false)) return false;
        if (expected.Action == GameExitAction.CloseWindow)
        {
            CheckAuthorization(token);
            onExitDispatched?.Invoke();
            var result = await input.PressKeyAsync("Alt+F4", TimeSpan.FromMilliseconds(75), token).ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException("未确认 Alt+F4，等待人工核对游戏窗口。");
            return true;
        }
        if (expected.Action == GameExitAction.OpenMenu)
        {
            CheckAuthorization(token);
            var result = await input.PressKeyAsync("Escape", InputTiming.ExitEscapeHold(), token).ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException("退出游戏的 Esc 输入未获得设备确认。");
            return true;
        }

        var bounds = expected.Bounds;
        var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var mover = new FeedbackMouseMover(input, cancel => snapshots.ReadCursorAsync(expected, cancel), movementMode: pointMouseMovement, logger: logger, context: "exit");
        try
        {
            await mover.MoveAsync(center, token, arrivalTolerance: 2, targetSize: bounds.Size).ConfigureAwait(false);
            if (!await snapshots.VerifyPointerAsync(expected, token).ConfigureAwait(false)) return false;
        }
        catch (Exception error) when (error is IOException or MouseMovementTimeoutException) { return false; }

        CheckAuthorization(token);
        onExitDispatched?.Invoke();
        try
        {
            var down = await input.MouseDownAsync(InputMouseButton.Left, token).ConfigureAwait(false);
            if (!down.Success) throw new InvalidOperationException("退出游戏点击未获得设备确认。");
            snapshots.MarkExitRequested();
            await Task.Delay(InputTiming.ExitMouseHold(), token).ConfigureAwait(false);
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (!(await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                throw new InvalidOperationException("退出游戏鼠标松键未获得设备确认。");
        }
        return true;
    }

    private void CheckAuthorization(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!authorized()) throw new InvalidOperationException("授权会话已结束，自动退出已停止。");
    }
}
