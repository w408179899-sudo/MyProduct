using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowGameLoginSession(WowReadOnlyVmm vmm, WowSkillReader reader, WowSkillSnapshotProvider snapshots,
    IKeyboardInput input, Func<bool> authorized) : IGameLoginSession
{
    private readonly WowLoginSnapshotProvider _observations = new(vmm, reader, snapshots);

    public Task<GameLoginSnapshot> ReadAsync(string characterName, CancellationToken token) =>
        _observations.ReadAsync(characterName, token);

    public async Task<bool> TryPerformAsync(GameLoginSnapshot expected, string characterName, CancellationToken token)
    {
        CheckAuthorization(token);
        if (expected.Action == LoginAction.None || expected.Bounds.IsEmpty ||
            await ReadAsync(characterName, token).ConfigureAwait(false) != expected) return false;
        var bounds = expected.Bounds;
        var point = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var mover = new FeedbackMouseMover(input, cancellation =>
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(_observations.ReadCursor());
        });
        try { await mover.MoveAsync(point, token, arrivalTolerance: 3).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or MouseMovementTimeoutException) { return false; }
        if (await ReadAsync(characterName, token).ConfigureAwait(false) != expected || !bounds.Contains(_observations.ReadCursor().Position))
            return false;
        CheckAuthorization(token);
        if (expected.Action == LoginAction.ScrollCharacterList)
        {
            var result = await input.ScrollMouseAsync(expected.ScrollDirection, token).ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException("角色列表滚动未获得设备确认。");
            return true;
        }

        await ClickAsync(token).ConfigureAwait(false);
        if (expected.Action is LoginAction.OpenBattleNet or LoginAction.EnterCharacter)
        {
            // The character-selection double-click threshold belongs to the game UI.
            await Task.Delay(65, token).ConfigureAwait(false);
            var sameTarget = false;
            try
            {
                sameTarget = _observations.IsForeground(expected.ProcessId, token) && bounds.Contains(_observations.ReadCursor().Position);
            }
            catch (IOException) { /* A click was already sent; the next snapshot verifies its outcome. */ }
            if (sameTarget)
            {
                CheckAuthorization(token);
                await ClickAsync(token).ConfigureAwait(false);
            }
        }
        return true;
    }

    private async Task ClickAsync(CancellationToken token)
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
