using System.Drawing;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowLoginSnapshotProvider : IDisposable
{
    private static readonly Rectangle DesktopShortcut = new(31, 31, 9, 9);
    private readonly WowReadOnlyVmm _vmm;
    private readonly WowSkillReader _reader;
    private readonly WowSkillSnapshotProvider _snapshots;
    private readonly WowLoginWindows _windows;
    private readonly WowDesktopPointerProvider _pointer;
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
        _windows = new(vmm, logger);
        _pointer = new(_windows, logger);
        _login = new("login.ui", ReadScope, CaptureAsync, logger, frame => _selection.OnPublish(frame, _characterName));
        _recovery = new("login.recovery", ReadScope, CaptureRecoveryAsync, logger);
    }

    internal async Task<CursorSnapshot> ReadCursorAsync(GameLoginSnapshot expected, CancellationToken token)
    {
        if (expected.Stage != LoginStage.CharacterSelection)
            return await _pointer.ReadAsync(token).ConfigureAwait(false);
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
    internal async Task<bool> VerifyPointerAsync(GameLoginSnapshot expected, CancellationToken token) =>
        (expected.Stage == LoginStage.CharacterSelection || await VerifyAsync(expected, token).ConfigureAwait(false)) &&
        await VerifyForegroundPointerAsync(expected, token).ConfigureAwait(false);
    internal Task<bool> VerifyForegroundPointerAsync(GameLoginSnapshot expected, CancellationToken token) =>
        expected.Stage == LoginStage.CharacterSelection
            ? _login.VerifyAsync(frame => frame.MatchesPointer(expected, _characterName), token)
            : _pointer.VerifyAsync(expected.ProcessId, expected.ForegroundProcessIdentity, expected.Bounds, token);

    private LoginScope ReadScope()
    {
        var (wow, explorer, gameCount) = _windows.ReadGameProcesses();
        var launcher = gameCount == 0 ? DesktopProcessIdentity.From(_vmm.Process("Battle.net.exe")?.GetInfo()) : default;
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
            try { identity = await _snapshots.ReadCharacterInSessionAsync(actor, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw new LoginCharacterReadCanceledException(token);
            }
            if (identity?.Session != actor) throw new IOException("\u7b49\u5f85\u6e38\u620f\u53d1\u5e03\u5f53\u524d\u89d2\u8272\u540d\u5b57\u3002");
            return new(generation, scope.Wow, InWorldCharacter: identity.Name, Actor: actor);
        }
        if (scope.Wow.Pid == 0) return CaptureDesktop(generation, token);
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
            var identity = await _snapshots.ReadCharacterInSessionAsync(actor, token).ConfigureAwait(false);
            if (identity?.Session != actor) throw new IOException("尚未发布当前角色身份。");
            return State(LoginStage.InWorld, identity.Name);
        }
        var screen = _reader.ObserveLoginScreen(_vmm.GetProcessByPID(scope.Wow.Pid), token);
        return State(screen);

        GameLoginSnapshot State(LoginStage stage, string? name = null) =>
            new(stage, ProcessId: scope.Wow.Pid, CharacterName: name)
            { SessionGeneration = generation, ForegroundProcessIdentity = scope.Wow.Process, Actor = scope.Actor };
    }

    private LoginFrame CaptureDesktop(Guid generation, CancellationToken token)
    {
        var foreground = _windows.ReadForeground(token);
        if (foreground is null) return new(generation, default);
        var process = DesktopProcessIdentity.From(foreground.Owner);
        if (foreground.Is("Battle.net.exe"))
        {
            var active = _windows.ReadLauncherForegroundWindow(foreground, token);
            var launcher = active is null ? null : BattleNetLoginLayout.Read(_windows.ReadLauncherHeader(foreground), [active]);
            return new(generation, process, Launcher: true, Play: launcher);
        }
        if (foreground.Is("explorer.exe"))
        {
            var candidates = _windows.ReadWindows(foreground, token, desktopOnly: true);
            return ResolveDesktop(generation, process, candidates, () =>
                _windows.ReadVerifiedForegroundWindow(foreground, token, readTitles: candidates.Count > 1));
        }
        return new(generation, process);
    }

    internal static LoginFrame ResolveDesktop(Guid generation, DesktopProcessIdentity process,
        IReadOnlyList<LoginWindow> candidates, Func<LoginWindow?> readActive)
    {
        if (candidates.Count == 1) return new(generation, process, Desktop: candidates[0].Handle, DesktopCandidates: 1);
        var active = readActive();
        // Full-screen Explorer windows may share a title and layout. Match the verified active window.
        if (active is { Handle: > 0 } && candidates.Contains(active))
            return new(generation, process, Desktop: active.Handle, DesktopCandidates: candidates.Count);
        return new(generation, process, ExplorerActive: active, DesktopCandidates: candidates.Count);
    }

    public void Dispose()
    {
        _login.Dispose();
        _recovery.Dispose();
        _pointer.Dispose();
    }

    private readonly record struct LoginScope(DesktopProcessIdentity Wow, DesktopProcessIdentity Explorer,
        DesktopProcessIdentity Launcher, SkillGameSession? Actor, int GameCount);

    internal sealed record LoginFrame(Guid Generation, DesktopProcessIdentity Process, string? InWorldCharacter = null,
        CharacterSelectionView? Selection = null, bool PreviouslyScannedDown = false,
        bool Launcher = false, BattleNetLaunchButton? Play = null, uint Desktop = 0, SkillGameSession? Actor = null,
        bool MultipleGames = false, LoginWindow? ExplorerActive = null, int DesktopCandidates = 0)
    {
        internal CursorSnapshot? CursorFor(GameLoginSnapshot expected, string characterName) =>
            Selection is { Cursor: { } cursor } &&
            expected.Action is LoginAction.EnterCharacter or LoginAction.ScrollCharacterList &&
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
            if (Launcher)
                return Play is { } play
                    ? DecisionFor(LoginStage.Launcher, LoginAction.LaunchGame, play.Window, play.PlayButton)
                    : DecisionFor(LoginStage.Launcher, detail: "\u7b49\u5f85\u6218\u7f51\u663e\u793a\u5df2\u9a8c\u8bc1\u7684\u8fdb\u5165\u6e38\u620f\u5e03\u5c40\u3002");
            if (Desktop != 0) return DecisionFor(LoginStage.Desktop, LoginAction.OpenBattleNet, Desktop, DesktopShortcut);
            if (ExplorerActive is { Handle: > 0, Style: 0x96000000 } bar && bar.Client == new Rectangle(0, 680, 1280, 40))
                return DecisionFor(LoginStage.Desktop, LoginAction.ShowDesktop, bar.Handle, new Rectangle(1275, 695, 5, 10));
            if (DesktopCandidates > 1)
                return DecisionFor(LoginStage.AmbiguousDesktop,
                    detail: $"检测到 {DesktopCandidates} 个桌面候选，未匹配激活窗口（句柄 {ExplorerActive?.Handle ?? 0}），等待桌面或战网前台。");
            return DecisionFor(LoginStage.Waiting, detail: "\u7b49\u5f85\u76ee\u6807\u673a\u663e\u793a\u684c\u9762\u6216\u6218\u7f51\u4e3b\u7a97\u53e3\u3002");

            GameLoginSnapshot DecisionFor(LoginStage stage, LoginAction action = LoginAction.None, ulong id = 0,
                Rectangle bounds = default, string? name = null, string? detail = null, int scrollDirection = 0) =>
                new(stage, action, Process.Pid, id, bounds, name, detail, scrollDirection)
                { SessionGeneration = Generation, ForegroundProcessIdentity = Process.Process, Actor = Actor,
                    DesktopCandidates = this.DesktopCandidates };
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
