using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Input;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowGameExitSession(WowReadOnlyVmm vmm, WowSkillReader reader, WowSkillSnapshotProvider snapshots,
    IKeyboardInput input, string characterName, Func<bool> authorized) : IGameExitSession
{
    private readonly WowLoginWindows _windows = new(vmm);
    private SkillGameSession? _actor;
    private ulong _processIdentity;
    private int _absentReads;
    private bool _exitRequested;

    public async Task<GameExitSnapshot> ReadAsync(CancellationToken token) =>
        (await ObserveAsync(token).ConfigureAwait(false)).Snapshot;

    private async Task<(GameExitSnapshot Snapshot, Point? GameCursor)> ObserveAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var processes = vmm.Processes.Select(process => process.GetInfo()).Where(info => info.fValid && info.dwState == 0).ToArray();
            var games = processes.Where(info => info.sName.Equals("Wow.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (games.Length == 0)
            {
                _absentReads = processes.Any(info => info.sName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                    ? _absentReads + 1 : 0;
                return (new(_absentReads >= 2 ? GameExitStage.Exited : GameExitStage.Waiting,
                    ProcessId: _actor?.ProcessId ?? 0, Detail: _absentReads is < 2 ? "等待复核魔兽进程已退出。" : null), null);
            }
            _absentReads = 0;
            if (games.Length != 1)
                return (new(GameExitStage.Blocked, Detail: "检测到多个魔兽世界进程，无法确认要退出的角色。"), null);

            var game = games[0];
            if (_actor is { } previous && (previous.ProcessId != game.dwPID || _processIdentity != game.vaEPROCESS))
                return (new(GameExitStage.Blocked, ProcessId: game.dwPID, Detail: "待退出的游戏进程已更换。"), null);
            var current = reader.GetSession();
            if (current is null || current.Value.ProcessId != game.dwPID)
                return (new(_exitRequested ? GameExitStage.Exiting : GameExitStage.Waiting, ProcessId: game.dwPID,
                    Detail: _exitRequested ? "等待游戏进程结束。" : "等待核实游戏内的角色。"), null);
            if (_actor != current)
            {
                if (_actor is not null)
                    return (new(GameExitStage.Blocked, ProcessId: game.dwPID, Detail: "待退出的角色会话已更换。"), null);
                var identity = await snapshots.TryReadCharacterAsync(token, requireCurrent: true).ConfigureAwait(false);
                if (identity is null || identity.Session != current.Value)
                    return (new(GameExitStage.Waiting, ProcessId: game.dwPID, Detail: "等待核实游戏内的角色。"), null);
                if (!GameAutoLogin.Matches(identity.Name, characterName))
                    return (new(GameExitStage.Blocked, ProcessId: game.dwPID,
                        Detail: $"当前角色是「{identity.Name}」，配置角色是「{characterName}」。"), null);
                _actor = current;
                _processIdentity = game.vaEPROCESS;
            }

            if (_windows.ReadForeground(token) is not { } foreground || foreground.Owner.dwPID != game.dwPID ||
                foreground.Owner.vaEPROCESS != _processIdentity)
                return (new(_exitRequested ? GameExitStage.Exiting : GameExitStage.Waiting, ProcessId: game.dwPID,
                    Detail: _exitRequested ? "等待游戏进程结束。" : "等待魔兽窗口取得前台焦点。"), null);
            var ui = reader.ObserveGameExit(foreground.Process, token);
            if (ui.Bounds.IsEmpty)
                return (new(ui.Stage, ui.Action, game.dwPID, Detail: ui.Detail), null);

            var matching = _windows.ReadWindows(foreground, token, readTitles: false)
                .Where(window => window.Client.Size == ui.Cursor.Bounds.Size).Take(2).ToArray();
            if (matching.Length != 1)
                return (new(GameExitStage.Waiting, ProcessId: game.dwPID, Detail: "等待核对游戏窗口客户区。"), null);
            var location = matching[0].Client.Location;
            var bounds = ui.Bounds;
            bounds.Offset(location);
            if (!WowLoginWindows.DesktopBounds.Contains(bounds))
                return (new(GameExitStage.Waiting, ProcessId: game.dwPID, Detail: "退出按钮不在目标桌面区域内。"), null);
            var cursor = Point.Add(ui.Cursor.Position, (Size)location);
            return (new(ui.Stage, ui.Action, game.dwPID, ui.Frame, bounds, Window: matching[0].Handle), cursor);
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
        {
            _absentReads = 0;
            return (new(GameExitStage.Waiting, ProcessId: _actor?.ProcessId ?? 0, Detail: error.Message), null);
        }
    }

    public async Task<bool> TryPerformAsync(GameExitSnapshot expected, CancellationToken token)
    {
        CheckAuthorization(token);
        if (expected.Action == GameExitAction.None || await ReadAsync(token).ConfigureAwait(false) != expected) return false;
        if (expected.Action == GameExitAction.OpenMenu)
        {
            CheckAuthorization(token);
            var result = await input.PressKeyAsync("Escape", TimeSpan.FromMilliseconds(75), token).ConfigureAwait(false);
            if (!result.Success) throw new InvalidOperationException("退出游戏的 Esc 输入未获得设备确认。");
            return true;
        }

        var bounds = expected.Bounds;
        var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var mover = new FeedbackMouseMover(input, cancellation =>
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(_windows.ReadCursor());
        });
        try
        {
            await mover.MoveAsync(center, token, arrivalTolerance: 2).ConfigureAwait(false);
            var current = await ObserveAsync(token).ConfigureAwait(false);
            if (current.Snapshot != expected || current.GameCursor is not { } cursor || !bounds.Contains(cursor) ||
                !bounds.Contains(_windows.ReadCursor().Position)) return false;
        }
        catch (Exception error) when (error is IOException or MouseMovementTimeoutException) { return false; }

        CheckAuthorization(token);
        try
        {
            var down = await input.MouseDownAsync(InputMouseButton.Left, token).ConfigureAwait(false);
            if (!down.Success) throw new InvalidOperationException("退出游戏点击未获得设备确认。");
            _exitRequested = true;
            await Task.Delay(110, token).ConfigureAwait(false);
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
