using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowGameLoginSession(WowLoginSnapshotProvider snapshots,
    IKeyboardInput input, Func<bool> authorized, PointMouseMovementMode pointMouseMovement,
    Wow.Core.Diagnostics.IAppLogger? logger = null, bool offlineRest = false) : IGameLoginSession
{
    private bool _shortcutSent;

    public Task<GameLoginSnapshot> ReadAsync(string characterName, CancellationToken token) =>
        snapshots.ReadAsync(token);

    public async Task<bool> TryPerformAsync(GameLoginSnapshot expected, string characterName, CancellationToken token)
    {
        CheckAuthorization(token);
        if (expected.Action == LoginAction.None ||
            !await snapshots.VerifyAsync(expected, token).ConfigureAwait(false)) return false;
        if (expected.Action is LoginAction.OpenBattleNet or LoginAction.LaunchGame)
        {
            // The shortcut also brings an existing tray instance back to the desktop.
            if (!_shortcutSent && (!offlineRest || expected.Action == LoginAction.OpenBattleNet))
            {
                CheckAuthorization(token);
                await OpenLauncherAsync(input, token).ConfigureAwait(false);
                _shortcutSent = true;
            }
            if (expected.Action == LoginAction.OpenBattleNet) return true;
            await Task.Delay(TimeSpan.FromSeconds(offlineRest ? 12 : 8), token).ConfigureAwait(false);
            return await LaunchAsync(input, expected.Bounds, ct => snapshots.VerifyAsync(expected, ct),
                CheckAuthorization, token, offlineRest).ConfigureAwait(false);
        }
        if (expected.Bounds.IsEmpty) return false;
        var bounds = expected.Bounds;
        var point = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var mover = new FeedbackMouseMover(input, ct => snapshots.ReadCursorAsync(expected, ct), movementMode: pointMouseMovement, logger: logger, context: "login");
        try { await mover.MoveAsync(point, token, arrivalTolerance: 3, targetSize: bounds.Size).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or MouseMovementTimeoutException) { return false; }
        if (!await snapshots.VerifyPointerAsync(expected, token).ConfigureAwait(false))
            return false;
        CheckAuthorization(token);
        if (expected.Action == LoginAction.ScrollCharacterList)
        {
            var result = await input.ScrollMouseAsync(expected.ScrollDirection, token).ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException("角色列表滚动未获得设备确认。");
            return true;
        }

        await ClickAsync(input, token).ConfigureAwait(false);
        if (expected.Action == LoginAction.EnterCharacter)
        {
            // The character-selection double-click threshold belongs to the game UI.
            await Task.Delay(65, token).ConfigureAwait(false);
            if (await snapshots.VerifyPointerAsync(expected, token).ConfigureAwait(false))
            {
                CheckAuthorization(token);
                await ClickAsync(input, token).ConfigureAwait(false);
            }
        }
        return true;
    }

    internal static async Task OpenLauncherAsync(IKeyboardInput input, CancellationToken token)
    {
        try
        {
            if (!(await input.KeyDownAsync("ControlKey", token).ConfigureAwait(false)).Success ||
                !(await input.PressKeyAsync("Alt+B", TimeSpan.FromMilliseconds(75), token).ConfigureAwait(false)).Success)
                throw new InvalidOperationException("战网启动快捷键 Ctrl+Alt+B 未获得设备确认。");
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (!(await input.KeyUpAsync("ControlKey", release.Token).ConfigureAwait(false)).Success)
                throw new InvalidOperationException("战网启动快捷键 Ctrl 松键未获得设备确认。");
        }
    }

    internal static async Task<bool> LaunchAsync(IKeyboardInput input, Rectangle bounds,
        Func<CancellationToken, Task<bool>> verify, Action<CancellationToken> authorize, CancellationToken token, bool offlineRest = false)
    {
        if (bounds.IsEmpty || !new Rectangle(0, 0, 1280, 720).Contains(bounds)) return false;
        // Single display, 1:1 pointer speed, acceleration off. Recheck the same launcher before each input.
        var target = offlineRest ? new Point(151, 572) : new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        if (!bounds.Contains(target)) return false;
        var steps = offlineRest ? RestLaunchSteps(target) : new[] { (-1280, -720), (target.X, target.Y) };
        foreach (var (dx, dy) in steps)
        {
            if (!await verify(token).ConfigureAwait(false)) return false;
            authorize(token);
            if (!(await input.MoveMouseRelativeAsync(dx, dy, token).ConfigureAwait(false)).Success)
                throw new InvalidOperationException("战网鼠标定位未获得设备确认。");
            await Task.Delay(offlineRest ? 25 : 100, token).ConfigureAwait(false);
        }
        if (!await verify(token).ConfigureAwait(false)) return false;
        authorize(token);
        await ClickAsync(input, token).ConfigureAwait(false);
        return true;
    }

    private static IEnumerable<(int, int)> RestLaunchSteps(Point target)
    {
        // Anchor at the lower left of the calibrated 1280 x 720 desktop.
        for (int i = 0; i < 24; i++) yield return (-80, 80);
        int x = target.X, y = target.Y - 719;
        for (int i = 1; i <= 20; i++)
            yield return (x * i / 20 - x * (i - 1) / 20, y * i / 20 - y * (i - 1) / 20);
    }

    private static async Task ClickAsync(IKeyboardInput input, CancellationToken token)
    {
        try
        {
            var down = await input.MouseDownAsync(InputMouseButton.Left, token).ConfigureAwait(false);
            if (!down.Success) throw new InvalidOperationException("自动登录点击未获得设备确认。");
            await Task.Delay(45, token).ConfigureAwait(false);
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var up = await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false);
            if (!up.Success) throw new InvalidOperationException("自动登录鼠标松键未获得设备确认。");
        }
    }

    private void CheckAuthorization(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!authorized()) throw new InvalidOperationException("授权会话已结束，自动登录已停止。");
    }
}
