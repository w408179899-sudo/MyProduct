using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowLoginSnapshotProvider : IDisposable
{
    private static readonly Rectangle PlayButton = new(63, 567, 176, 36);
    private readonly WowReadOnlyVmm _vmm;
    private readonly WowSkillReader _reader;
    private readonly WowSkillSnapshotProvider _snapshots;
    private readonly WowLoginWindows _windows;
    private readonly WowDesktopSnapshotChannel<LoginScope, LoginFrame> _login;
    private readonly WowDesktopSnapshotChannel<LoginScope, GameLoginSnapshot> _recovery;
    private readonly CharacterListProgress _selection = new();
    private readonly string _characterName;

    internal WowLoginSnapshotProvider(WowReadOnlyVmm vmm, WowSkillReader reader, WowSkillSnapshotProvider snapshots,
        string characterName, IAppLogger logger)
    {
        _vmm = vmm;
        _reader = reader;
        _snapshots = snapshots;
        _characterName = characterName.Trim();
        _windows = new(vmm);
        _login = new("login.ui", ReadScope, CaptureAsync, logger, frame => _selection.OnPublish(frame, _characterName));
        _recovery = new("login.recovery", ReadScope, CaptureRecoveryAsync, logger);
    }

    internal async Task<CursorSnapshot> ReadCursorAsync(GameLoginSnapshot expected, CancellationToken token)
    {
        CursorSnapshot? cursor = null;
        if (!await _login.VerifyAsync(frame => (cursor = frame.CursorFor(expected, _characterName)) is not null,
            token).ConfigureAwait(false))
            throw new IOException("选角页面或游戏光标已变化。");
        return cursor!;
    }
    internal async Task<GameLoginSnapshot> ReadAsync(CancellationToken token) =>
        (await _login.ReadAsync(token).ConfigureAwait(false)).Decision(_characterName);
    internal Task<GameLoginSnapshot> ReadRecoveryAsync(CancellationToken token) => _recovery.ReadAsync(token);
    internal Task<bool> VerifyAsync(GameLoginSnapshot expected, CancellationToken token) =>
        _login.VerifyAsync(current => current.Decision(_characterName) == expected, token);
    internal Task<bool> VerifyPointerAsync(GameLoginSnapshot expected, CancellationToken token) =>
        _login.VerifyAsync(frame => frame.MatchesPointer(expected, _characterName), token);

    private LoginScope ReadScope()
    {
        var (wow, explorer, gameCount) = _windows.ReadGameProcesses();
        DesktopProcessIdentity launcher = default;
        if (gameCount == 0 && _vmm.Process("Battle.net.exe") is { } process)
        {
            var info = process.GetInfo();
            launcher = DesktopProcessIdentity.From(info);
            if (launcher.Pid == 0 || launcher.Process == 0 ||
                !string.Equals(info.sName, "Battle.net.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("等待确认战网进程身份。");
        }
        SkillGameSession? actor = null;
        if (wow.Pid != 0)
        {
            actor = _reader.GetSession(out var issue);
            if (issue is { IsUnconfirmed: true } || actor is { } observed && observed.ProcessId != wow.Pid)
                throw new IOException("Login process identity has not been verified.");
        }
        return new(wow, explorer, launcher, actor, gameCount);
    }

    private async Task<LoginFrame> CaptureAsync(LoginScope scope, Guid generation, CancellationToken token)
    {
        if (scope.GameCount > 1) return new(generation, default, MultipleGames: true);
        if (scope.Actor is { } actor)
        {
            CharacterIdentity? identity;
            try { identity = await _snapshots.ReadCharacterNameInSessionAsync(actor, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw new LoginCharacterReadCanceledException(token);
            }
            if (identity?.Session != actor) throw new IOException("\u7b49\u5f85\u6e38\u620f\u53d1\u5e03\u5f53\u524d\u89d2\u8272\u540d\u5b57\u3002");
            return new(generation, scope.Wow, InWorldCharacter: identity.Name, Actor: actor);
        }
        if (scope.Wow.Pid == 0)
            return scope.Launcher.Pid != 0
                ? new(generation, scope.Launcher, Launcher: true)
                : new(generation, scope.Explorer, Desktop: true);
        var selection = _reader.ObserveCharacterSelection(_vmm.GetProcessByPID(scope.Wow.Pid), token);
        return new(generation, scope.Wow, Selection: selection,
            PreviouslyScannedDown: _selection.ScannedDown(generation));
    }

    private async Task<GameLoginSnapshot> CaptureRecoveryAsync(LoginScope scope, Guid generation, CancellationToken token)
    {
        if (scope.GameCount == 0) return State(LoginStage.GameClosed);
        if (scope.GameCount != 1) return State(LoginStage.Blocked);
        if (scope.Actor is { } actor)
        {
            var identity = await _snapshots.ReadCharacterNameInSessionAsync(actor, token).ConfigureAwait(false);
            if (identity?.Session != actor) throw new IOException("尚未发布当前角色身份。");
            return State(LoginStage.InWorld, identity.Name);
        }
        var screen = _reader.ObserveLoginScreen(_vmm.GetProcessByPID(scope.Wow.Pid), token);
        return State(screen.Stage) with { Action = ActionFor(screen.Button) };

        GameLoginSnapshot State(LoginStage stage, string? name = null) =>
            new(stage, ProcessId: scope.Wow.Pid, CharacterName: name)
            { SessionGeneration = generation, ProcessIdentity = scope.Wow.Process, Actor = scope.Actor };
    }

    private static LoginAction ActionFor(LoginButtonKind? button) => button switch
    {
        LoginButtonKind.DisconnectOkay => LoginAction.DismissDisconnect,
        LoginButtonKind.Reconnect => LoginAction.Reconnect,
        _ => LoginAction.None
    };

    public void Dispose()
    {
        _login.Dispose();
        _recovery.Dispose();
    }

    private readonly record struct LoginScope(DesktopProcessIdentity Wow, DesktopProcessIdentity Explorer,
        DesktopProcessIdentity Launcher, SkillGameSession? Actor, int GameCount);

    internal sealed record LoginFrame(Guid Generation, DesktopProcessIdentity Process, string? InWorldCharacter = null,
        CharacterSelectionView? Selection = null, bool PreviouslyScannedDown = false,
        bool Launcher = false, bool Desktop = false, SkillGameSession? Actor = null, bool MultipleGames = false)
    {
        internal CursorSnapshot? CursorFor(GameLoginSnapshot expected, string characterName) =>
            Selection is { Cursor: { } cursor } &&
            expected.Action is LoginAction.EnterCharacter or LoginAction.ScrollCharacterList or
                LoginAction.DismissDisconnect or LoginAction.Reconnect &&
            Decision(characterName) == expected && cursor.Bounds.Contains(expected.Bounds) &&
            cursor.Bounds.Contains(cursor.Position) ? cursor : null;

        internal bool MatchesPointer(GameLoginSnapshot expected, string characterName) =>
            CursorFor(expected, characterName) is { } cursor && expected.Bounds.Contains(cursor.Position);

        internal GameLoginSnapshot Decision(string characterName)
        {
            if (MultipleGames) return DecisionFor(LoginStage.Blocked, detail: "检测到多个魔兽世界进程。");
            if (InWorldCharacter is { } active)
                return DecisionFor(LoginStage.InWorld, name: active);
            if (Selection is { } selection)
            {
                if (selection.Screen == "login" && selection.Button is { } button)
                    return DecisionFor(LoginStage.Disconnected, ActionFor(button.Kind), button.Frame, button.Bounds,
                        detail: button.Kind == LoginButtonKind.DisconnectOkay ? "确认服务器断开提示。" : "重新连接服务器。");
                if (selection.Screen != "charselect")
                    return DecisionFor(LoginStage.Waiting, detail: "\u7b49\u5f85\u9b54\u517d\u4e16\u754c\u89d2\u8272\u9009\u62e9\u9875\u3002\u8bf7\u5728\u6218\u7f51\u5904\u7406\u767b\u5f55\u63d0\u793a\u3002");
                var rows = (selection.Rows ?? []).Where(row => GameAutoLogin.Matches(row.Name, characterName)).Take(2).ToArray();
                if (rows.Length > 1)
                    return DecisionFor(LoginStage.Blocked, detail: $"\u89d2\u8272\u9009\u62e9\u9875\u6709\u591a\u4e2a\u540d\u4e3a\u300c{characterName}\u300d\u7684\u89d2\u8272\u3002");
                if (rows is [var match])
                    return DecisionFor(LoginStage.CharacterSelection, LoginAction.EnterCharacter, match.Frame, match.Bounds, characterName);
                if (!selection.ScrollArea.IsEmpty && selection.ScrollPosition is >= 0 and <= 1)
                {
                    var position = selection.ScrollPosition.Value;
                    var scannedDown = PreviouslyScannedDown || position >= 0.999;
                    if (!scannedDown || position > 0.001)
                        return DecisionFor(LoginStage.CharacterSelection, LoginAction.ScrollCharacterList,
                           1UL + (ulong)Math.Round(position * 10000) + (scannedDown ? 10001UL : 0UL), selection.ScrollArea,
                           detail: $"\u6b63\u5728\u89d2\u8272\u5217\u8868\u67e5\u627e\u300c{characterName}\u300d\u3002", scrollDirection: scannedDown ? 1 : -1);
                }
                return DecisionFor(LoginStage.CharacterSelection, detail: $"\u89d2\u8272\u5217\u8868\u5c1a\u672a\u627e\u5230\u300c{characterName}\u300d\u3002");
            }
            if (characterName.Length == 0) return DecisionFor(LoginStage.Blocked, detail: GameAutoLogin.CharacterNameRequired);
            if (Process.Pid == 0 || Process.Process == 0)
                return DecisionFor(LoginStage.Waiting, detail: "等待确认进程身份。");
            if (Launcher)
                return DecisionFor(LoginStage.Launcher, LoginAction.LaunchGame, Process.Process, PlayButton,
                    detail: "等待魔兽启动，请确认战网已最大化并停在魔兽页面。");
            if (Desktop)
                return DecisionFor(LoginStage.Desktop, LoginAction.OpenBattleNet, Process.Process,
                    detail: "等待战网进程，请确认启动快捷键 Ctrl+Alt+B。");
            return DecisionFor(LoginStage.Waiting);

            GameLoginSnapshot DecisionFor(LoginStage stage, LoginAction action = LoginAction.None, ulong id = 0,
                Rectangle bounds = default, string? name = null, string? detail = null, int scrollDirection = 0) =>
                new(stage, action, Process.Pid, id, bounds, name, detail, scrollDirection)
                { SessionGeneration = Generation, ProcessIdentity = Process.Process, Actor = Actor };
        }
    }

    internal sealed class CharacterListProgress
    {
        private Guid _generation;
        private bool _scannedDown;

        internal bool ScannedDown(Guid generation) => generation == _generation && _scannedDown;

        internal void OnPublish(LoginFrame frame, string characterName)
        {
            var generation = frame.Generation;
            _scannedDown = ScannedDown(generation) || frame.Selection is { Screen: "charselect", ScrollPosition: >= 0.999 } &&
                !frame.Selection.ScrollArea.IsEmpty && !(frame.Selection.Rows ?? []).Any(row => GameAutoLogin.Matches(row.Name, characterName));
            _generation = generation;
        }
    }
}
