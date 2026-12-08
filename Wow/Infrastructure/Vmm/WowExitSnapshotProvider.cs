using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowExitSnapshotProvider : IDisposable
{
    private readonly WowReadOnlyVmm _vmm;
    private readonly WowSkillReader _reader;
    private readonly WowSkillSnapshotProvider _snapshots;
    private readonly WowLoginWindows _windows;
    private readonly WowDesktopPointerProvider _pointer;
    private readonly WowDesktopSnapshotChannel<ExitScope, ExitFrame> _exit;
    private SkillGameSession? _actor;
    private DesktopProcessIdentity _process;
    private bool _exitRequested;

    internal WowExitSnapshotProvider(WowReadOnlyVmm vmm, WowSkillReader reader, WowSkillSnapshotProvider snapshots,
        string characterName, IAppLogger logger)
    {
        _vmm = vmm;
        _reader = reader;
        _snapshots = snapshots;
        _windows = new(vmm);
        _pointer = new(_windows, logger);
        _exit = new("exit.ui", ReadScope, (scope, generation, token) => CaptureAsync(scope, generation, characterName, token), logger,
            frame =>
            {
                if (_actor is null && frame.Actor is { } actor)
                {
                    _actor = actor;
                    _process = frame.Process;
                }
            });
    }

    internal async Task<GameExitSnapshot> ReadAsync(CancellationToken token) =>
        (await _exit.ReadAsync(token).ConfigureAwait(false)).Snapshot;
    internal Task<CursorSnapshot> ReadCursorAsync(CancellationToken token) => _pointer.ReadAsync(token);
    internal Task<bool> VerifyAsync(GameExitSnapshot expected, CancellationToken token) =>
        _exit.VerifyAsync(current => current.Snapshot == expected, token);
    internal async Task<bool> VerifyPointerAsync(GameExitSnapshot expected, CancellationToken token) =>
        await _exit.VerifyAsync(current => current.Snapshot == expected && current.GameCursor is { } cursor &&
            expected.Bounds.Contains(cursor), token).ConfigureAwait(false) &&
        await _pointer.VerifyAsync(expected.ProcessId, _process.Process, expected.Bounds, token).ConfigureAwait(false);
    internal void MarkExitRequested() => _exitRequested = true;

    private ExitScope ReadScope()
    {
        var processes = _vmm.Processes.Select(process => process.GetInfo()).Where(info => info.fValid && info.dwState == 0).ToArray();
        var games = processes.Where(info => info.sName.Equals("Wow.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        var explorer = processes.FirstOrDefault(info => info.sName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase));
        if (games.Length == 0 && !explorer.fValid) throw new IOException("尚未核实目标 Windows 的活动进程。");
        var game = DesktopProcessIdentity.From(games.Length == 1 ? games[0] : null);
        return new(game, DesktopProcessIdentity.From(explorer), games.Length, game.Pid != 0 ? _reader.GetSession() : null);
    }

    private async Task<ExitFrame> CaptureAsync(ExitScope scope, Guid generation, string characterName, CancellationToken token)
    {
        var game = scope.Game;
        if (scope.GameCount == 0)
        {
            await Task.Delay(100, token).ConfigureAwait(false);
            return Frame(new(GameExitStage.Exited, ProcessId: _actor?.ProcessId ?? 0));
        }
        if (scope.GameCount != 1)
            return Frame(new(GameExitStage.Blocked, Detail: "检测到多个魔兽世界进程，无法确认要退出的角色。"));
        if (_actor is not null && _process != game)
            return Frame(new(GameExitStage.Blocked, ProcessId: game.Pid, Detail: "待退出的游戏进程已更换。"));
        if (scope.Actor is not { } current || current.ProcessId != game.Pid)
            return Waiting("等待核实游戏内的角色。");
        if (_actor != current)
        {
            if (_actor is not null)
                return Frame(new(GameExitStage.Blocked, ProcessId: game.Pid, Detail: "待退出的角色会话已更换。"));
            var identity = await _snapshots.ReadCharacterInSessionAsync(current, token).ConfigureAwait(false);
            if (identity?.Session != current) throw new IOException("等待游戏发布当前角色名字。");
            if (!GameAutoLogin.Matches(identity.Name, characterName))
                return Frame(new(GameExitStage.Blocked, ProcessId: game.Pid,
                    Detail: $"当前角色是「{identity.Name}」，配置角色是「{characterName}」。"));
        }

        if (_windows.ReadForeground(token) is not { } foreground || DesktopProcessIdentity.From(foreground.Owner) != game)
            return Waiting("等待魔兽窗口取得前台焦点。", current);
        var ui = _reader.ObserveGameExit(foreground.Process, token);
        if (ui.Bounds.IsEmpty)
            return Frame(new(ui.Stage, ui.Action, game.Pid, Detail: ui.Detail), actor: current);

        var matching = _windows.ReadWindows(foreground, token, readTitles: false)
            .Where(window => window.Client.Size == ui.Cursor.Bounds.Size).Take(2).ToArray();
        if (matching.Length != 1)
            return Frame(new(GameExitStage.Waiting, ProcessId: game.Pid, Detail: "等待核对游戏窗口客户区。"), actor: current);
        var location = matching[0].Client.Location;
        var bounds = ui.Bounds;
        bounds.Offset(location);
        if (!WowLoginWindows.DesktopBounds.Contains(bounds))
            return Frame(new(GameExitStage.Waiting, ProcessId: game.Pid, Detail: "退出按钮不在目标桌面区域内。"), actor: current);
        var cursor = Point.Add(ui.Cursor.Position, (Size)location);
        return Frame(new(ui.Stage, ui.Action, game.Pid, ui.Frame, bounds, Window: matching[0].Handle), cursor, current);

        ExitFrame Frame(GameExitSnapshot value, Point? pointer = null, SkillGameSession? actor = null) =>
            new(value with { SessionGeneration = generation }, pointer, actor, game);

        ExitFrame Waiting(string detail, SkillGameSession? actor = null) => Frame(new(_exitRequested ? GameExitStage.Exiting : GameExitStage.Waiting,
            ProcessId: game.Pid, Detail: _exitRequested ? "等待游戏进程结束。" : detail), actor: actor);
    }

    public void Dispose()
    {
        _exit.Dispose();
        _pointer.Dispose();
    }

    private readonly record struct ExitScope(DesktopProcessIdentity Game, DesktopProcessIdentity Explorer,
        int GameCount, SkillGameSession? Actor);
    private sealed record ExitFrame(GameExitSnapshot Snapshot, Point? GameCursor, SkillGameSession? Actor, DesktopProcessIdentity Process);
}
