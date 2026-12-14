using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowExitSnapshotProvider : IDisposable
{
    private readonly WowSkillReader _reader;
    private readonly WowSkillSnapshotProvider _snapshots;
    private readonly WowLoginWindows _windows;
    private readonly WowDesktopPointerProvider _pointer;
    private readonly WowDesktopSnapshotChannel<ExitScope, ExitFrame> _exit;
    private readonly WowDesktopSnapshotChannel<ExitScope, GameExitSnapshot> _close;
    private readonly string _characterName;
    private readonly GameLoginSnapshot? _original;
    private readonly Func<CancellationToken, Task<GameLoginSnapshot>>? _readLogin;
    private SkillGameSession? _actor;
    private DesktopProcessIdentity _process;
    private bool _exitRequested;

    internal WowExitSnapshotProvider(WowReadOnlyVmm vmm, WowSkillReader reader, WowSkillSnapshotProvider snapshots,
        string characterName, IAppLogger logger, GameLoginSnapshot? original = null,
        Func<CancellationToken, Task<GameLoginSnapshot>>? readLogin = null)
    {
        _reader = reader;
        _snapshots = snapshots;
        _characterName = characterName;
        _original = original;
        _readLogin = readLogin;
        _windows = new(vmm, logger);
        _pointer = new(_windows, logger);
        _exit = new("exit.ui", ReadScope, CaptureAsync, logger,
            frame =>
            {
                if (_original is null && _actor is null && frame.Scope.Actor is { } actor && frame.Character is { } name &&
                    GameAutoLogin.Matches(name, _characterName))
                {
                    _actor = actor;
                    _process = frame.Scope.Game;
                }
            });
        _close = new("exit.close_window", ReadScope, CaptureCloseAsync, logger);
    }

    internal async Task<GameExitSnapshot> ReadAsync(CancellationToken token) =>
        Decide(await _exit.ReadAsync(token).ConfigureAwait(false));
    internal Task<GameExitSnapshot> ReadCloseAsync(CancellationToken token) => _close.ReadAsync(token);
    internal Task<CursorSnapshot> ReadCursorAsync(CancellationToken token) => _pointer.ReadAsync(token);
    internal Task<bool> VerifyAsync(GameExitSnapshot expected, CancellationToken token) =>
        expected.Action == GameExitAction.CloseWindow
            ? _close.VerifyAsync(current => current == expected, token)
            : _exit.VerifyAsync(current => Decide(current) == expected, token);
    internal async Task<bool> VerifyPointerAsync(GameExitSnapshot expected, CancellationToken token) =>
        await _exit.VerifyAsync(current => Decide(current) == expected && current.GameCursor is { } cursor &&
            expected.Bounds.Contains(cursor), token).ConfigureAwait(false) &&
        await _pointer.VerifyAsync(expected.ProcessId, _original?.ForegroundProcessIdentity ?? _process.Process, expected.Bounds, token)
            .ConfigureAwait(false);
    internal void MarkExitRequested() => _exitRequested = true;

    private ExitScope ReadScope()
    {
        var (game, explorer, gameCount) = _windows.ReadGameProcesses();
        SkillGameSession? actor = null;
        if (game.Pid != 0)
        {
            actor = _reader.GetSession(out var issue);
            if (issue is { IsUnconfirmed: true } || actor is { } observed && observed.ProcessId != game.Pid)
                throw new IOException("Exit process identity has not been verified.");
        }
        return new(game, explorer, gameCount, actor);
    }

    private async Task<ExitFrame> CaptureAsync(ExitScope scope, Guid generation, CancellationToken token)
    {
        var game = scope.Game;
        var frame = new ExitFrame(scope, generation);
        if (scope.GameCount == 0)
        {
            await Task.Delay(100, token).ConfigureAwait(false);
            return frame;
        }
        if (scope.GameCount != 1 || TargetChanged(scope))
            return frame;
        if (await LoginCanResumeAsync(scope, token).ConfigureAwait(false)) return frame with { LoginReady = true };
        if (scope.Actor is not { } current || current.ProcessId != game.Pid) return frame;

        if (_original is null && _actor is null)
        {
            var identity = await _snapshots.ReadCharacterInSessionAsync(current, token).ConfigureAwait(false);
            if (identity?.Session != current) throw new IOException("Current character identity has not been published.");
            frame = frame with { Character = identity.Name };
        }

        if (_windows.ReadForeground(token) is not { } foreground || DesktopProcessIdentity.From(foreground.Owner) != game)
            return frame;
        var view = _reader.ObserveGameExit(foreground.Process, token);
        frame = frame with { View = view };
        if (view.Bounds.IsEmpty) return frame;

        var matching = _windows.ReadWindows(foreground, token, readTitles: false)
            .Where(window => window.Client.Size == view.Cursor.Bounds.Size).Take(2).ToArray();
        if (matching.Length != 1) return frame;
        var location = matching[0].Client.Location;
        var bounds = view.Bounds;
        bounds.Offset(location);
        var cursor = Point.Add(view.Cursor.Position, (Size)location);
        return frame with { Window = matching[0].Handle, Bounds = bounds, GameCursor = cursor };
    }

    private async Task<GameExitSnapshot> CaptureCloseAsync(ExitScope scope, Guid generation, CancellationToken token)
    {
        var stage = scope.GameCount switch
        {
            0 => GameExitStage.Exited,
            1 when _original is not null => GameExitStage.Waiting,
            _ => GameExitStage.Blocked
        };
        if (stage == GameExitStage.Waiting && (TargetChanged(scope) || await LoginCanResumeAsync(scope, token).ConfigureAwait(false)))
            stage = GameExitStage.RecheckLogin;
        var state = new GameExitSnapshot(stage, ProcessId: _original?.ProcessId ?? 0) { SessionGeneration = generation };
        if (stage == GameExitStage.Waiting && _windows.ReadForeground(token) is { } foreground &&
            DesktopProcessIdentity.From(foreground.Owner) == scope.Game &&
            _windows.ReadVerifiedForegroundWindow(foreground, token) is { UsableTopLevel: true } window)
            state = state with { Action = GameExitAction.CloseWindow, Window = window.Handle };
        return state;
    }

    private async Task<bool> LoginCanResumeAsync(ExitScope scope, CancellationToken token)
    {
        if (_original?.Stage != LoginStage.Disconnected || _readLogin is null) return false;
        var state = await _readLogin(token).ConfigureAwait(false);
        return state.Stage is LoginStage.CharacterSelection or LoginStage.InWorld &&
            state.ProcessId == scope.Game.Pid && state.ForegroundProcessIdentity == scope.Game.Process;
    }

    private bool TargetChanged(ExitScope scope)
    {
        if (_original is { } original)
            return original.ForegroundProcessIdentity == 0 || original.ProcessId != scope.Game.Pid ||
                original.ForegroundProcessIdentity != scope.Game.Process ||
                scope.Actor is { } actor && original.Actor != actor;
        return _actor is { } expected && (_process != scope.Game || scope.Actor is { } current && expected != current);
    }

    private GameExitSnapshot Decide(ExitFrame published)
    {
        var scope = published.Scope;
        var game = scope.Game;
        if (scope.GameCount == 0)
            return new(GameExitStage.Exited, ProcessId: _original?.ProcessId ?? _actor?.ProcessId ?? 0)
                { SessionGeneration = published.Generation };
        if (scope.GameCount != 1)
            return Decision(GameExitStage.Blocked, detail: "\u68c0\u6d4b\u5230\u591a\u4e2a\u9b54\u517d\u4e16\u754c\u8fdb\u7a0b\uff0c\u65e0\u6cd5\u786e\u8ba4\u8981\u9000\u51fa\u7684\u89d2\u8272\u3002");
        if (TargetChanged(scope))
        {
            if (_original is not null) return Decision(GameExitStage.RecheckLogin, detail: "原游戏进程或角色已更换，重新核对登录状态。");
            return Decision(GameExitStage.Blocked, detail: "待退出的游戏进程或角色会话已更换。");
        }
        if (published.LoginReady) return Decision(GameExitStage.RecheckLogin, detail: "游戏已恢复角色界面，重新核对登录状态。");
        if (scope.Actor is not { } current || current.ProcessId != game.Pid)
            return Waiting("\u7b49\u5f85\u6838\u5b9e\u6e38\u620f\u5185\u7684\u89d2\u8272\u3002");
        if (published.Character is { } name && !GameAutoLogin.Matches(name, _characterName))
            return Decision(GameExitStage.Blocked, detail: $"\u5f53\u524d\u89d2\u8272\u662f\u300c{name}\u300d\uff0c\u914d\u7f6e\u89d2\u8272\u662f\u300c{_characterName}\u300d\u3002");
        if (published.View is not { } view)
            return Waiting("\u7b49\u5f85\u9b54\u517d\u7a97\u53e3\u53d6\u5f97\u524d\u53f0\u7126\u70b9\u3002");
        if (view.Panel == ExitPanel.World) return Decision(GameExitStage.World, GameExitAction.OpenMenu);
        if (view.Panel == ExitPanel.OtherPopup)
            return Decision(GameExitStage.Waiting, detail: "\u6709\u5176\u4ed6\u6e38\u620f\u5f39\u7a97\uff0c\u7b49\u5f85\u9000\u51fa\u754c\u9762\u3002");
        var confirmation = view.Panel == ExitPanel.Confirmation;
        var stage = confirmation ? GameExitStage.Confirmation : GameExitStage.Menu;
        if (view.Bounds.IsEmpty)
            return Decision(stage, detail: confirmation ? "\u7b49\u5f85\u8bc6\u522b\u7acb\u523b\u9000\u51fa\u6309\u94ae\u3002" : "\u7b49\u5f85\u8bc6\u522b\u9000\u51fa\u6e38\u620f\u6309\u94ae\u3002");
        if (published.Window == 0 || !WowLoginWindows.DesktopBounds.Contains(published.Bounds))
            return Decision(GameExitStage.Waiting, detail: "\u7b49\u5f85\u6838\u5bf9\u6e38\u620f\u7a97\u53e3\u5ba2\u6237\u533a\u3002");
        return Decision(stage, confirmation ? GameExitAction.QuitNow : GameExitAction.ExitGame,
            frame: view.Frame, bounds: published.Bounds, window: published.Window);

        GameExitSnapshot Decision(GameExitStage stage, GameExitAction action = GameExitAction.None,
            string? detail = null, ulong frame = 0, Rectangle bounds = default, uint window = 0) =>
            new(stage, action, game.Pid, frame, bounds, detail, window) { SessionGeneration = published.Generation };

        GameExitSnapshot Waiting(string detail) => _exitRequested
            ? Decision(GameExitStage.Exiting, detail: "\u7b49\u5f85\u6e38\u620f\u8fdb\u7a0b\u7ed3\u675f\u3002")
            : Decision(GameExitStage.Waiting, detail: detail);
    }

    public void Dispose()
    {
        _exit.Dispose();
        _close.Dispose();
        _pointer.Dispose();
    }

    private readonly record struct ExitScope(DesktopProcessIdentity Game, DesktopProcessIdentity Explorer,
        int GameCount, SkillGameSession? Actor);
    private sealed record ExitFrame(ExitScope Scope, Guid Generation, string? Character = null, GameExitView? View = null,
        uint Window = 0, Rectangle Bounds = default, Point? GameCursor = null, bool LoginReady = false);
}
