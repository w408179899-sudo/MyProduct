using System.Drawing;
using Vmmsharp;
using Wow.Application.Accounts;
using Wow.Application.Input;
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
        _pointer = new(_windows, logger);
        _login = new("login.ui", ReadScope, CaptureAsync, logger, _selection.OnPublish);
    }

    internal Task<CursorSnapshot> ReadCursorAsync(CancellationToken token) => _pointer.ReadAsync(token);
    internal async Task<GameLoginSnapshot> ReadAsync(CancellationToken token) =>
        (await _login.ReadAsync(token).ConfigureAwait(false)).Decision(_characterName);
    internal Task<bool> VerifyAsync(GameLoginSnapshot expected, CancellationToken token) =>
        _login.VerifyAsync(current => current.Decision(_characterName) == expected, token);
    internal async Task<bool> VerifyPointerAsync(GameLoginSnapshot expected, CancellationToken token) =>
        await VerifyAsync(expected, token).ConfigureAwait(false) && await VerifyForegroundPointerAsync(expected, token).ConfigureAwait(false);
    internal Task<bool> VerifyForegroundPointerAsync(GameLoginSnapshot expected, CancellationToken token) =>
        _pointer.VerifyAsync(expected.ProcessId, expected.ForegroundProcessIdentity, expected.Bounds, token);

    private LoginScope ReadScope()
    {
        var wow = DesktopProcessIdentity.From(_vmm.Process("Wow.exe")?.GetInfo());
        var explorer = DesktopProcessIdentity.From(_vmm.Process("explorer.exe")?.GetInfo());
        var launcher = wow.Pid == 0 ? DesktopProcessIdentity.From(_vmm.Process("Battle.net.exe")?.GetInfo()) : default;
        var actor = wow.Pid == 0 ? null : _reader.GetSession();
        return new(wow, explorer, launcher, actor);
    }

    private async Task<LoginFrame> CaptureAsync(LoginScope scope, Guid generation, CancellationToken token)
    {
        if (scope.Actor is { } actor)
        {
            var identity = await _snapshots.ReadCharacterInSessionAsync(actor, token).ConfigureAwait(false);
            if (identity?.Session != actor) throw new IOException("等待游戏发布当前角色名字。");
            return new(new GameLoginSnapshot(LoginStage.InWorld, ProcessId: actor.ProcessId, CharacterName: identity.Name)
                { SessionGeneration = generation });
        }
        if (scope.Wow.Pid == 0) return new(ReadDesktop(_characterName, token) with { SessionGeneration = generation });
        var frame = ReadCharacterSelection(_vmm.GetProcessByPID(scope.Wow.Pid), generation, token);
        return frame with
        {
            Snapshot = frame.Snapshot with { ForegroundProcessIdentity = scope.Wow.Process, SessionGeneration = generation }
        };
    }

    private GameLoginSnapshot ReadDesktop(string characterName, CancellationToken token)
    {
        if (characterName.Length == 0) return new(LoginStage.Blocked, Detail: GameAutoLogin.CharacterNameRequired);
        var foreground = _windows.ReadForeground(token);
        if (foreground is null) return new(LoginStage.Waiting, Detail: "等待目标机显示桌面或战网主窗口。");
        var processId = foreground.Owner.dwPID;
        if (foreground.Is("Battle.net.exe"))
        {
            var active = _windows.ReadLauncherForegroundWindow(foreground, token);
            var launcher = active is null ? null : BattleNetLoginLayout.Read(_windows.ReadLauncherHeader(foreground), [active]);
            return launcher is { } ready
                ? new GameLoginSnapshot(LoginStage.Launcher, LoginAction.LaunchGame, processId, ready.Window, ready.PlayButton)
                    { ForegroundProcessIdentity = foreground.Owner.vaEPROCESS }
                : new(LoginStage.Launcher, ProcessId: processId, Detail: "等待战网显示已验证的进入游戏布局。");
        }
        if (foreground.Is("explorer.exe"))
        {
            var desktop = _windows.ReadWindows(foreground, token).SingleOrDefault(window => window.Style == 0x96000000 && window.Title.Length == 0 &&
                window.Client == WowLoginWindows.DesktopBounds);
            if (desktop is not null)
                return new(LoginStage.Desktop, LoginAction.OpenBattleNet, processId, desktop.Handle, DesktopShortcut)
                    { ForegroundProcessIdentity = foreground.Owner.vaEPROCESS };
        }
        return new(LoginStage.Waiting, Detail: "等待目标机显示桌面或战网主窗口。");
    }

    private LoginFrame ReadCharacterSelection(VmmProcess process, Guid generation, CancellationToken token)
    {
        var selection = _reader.ObserveCharacterSelection(process, _characterName, token);
        if (selection.Screen != "charselect")
            return new(new(LoginStage.Waiting, ProcessId: process.PID, Detail: "等待魔兽世界角色选择页。请在战网处理登录提示。"));
        if (selection.Ambiguous)
            return new(new(LoginStage.Blocked, ProcessId: process.PID, Detail: $"角色选择页有多个名为「{_characterName}」的角色。"));
        if (_windows.ReadForeground(token)?.Owner.dwPID != process.PID)
            return new(new(LoginStage.CharacterSelection, ProcessId: process.PID, Detail: "魔兽世界角色选择页尚未取得前台焦点。"));
        if (!selection.Target.IsEmpty)
            return new(new(LoginStage.CharacterSelection, LoginAction.EnterCharacter, process.PID, selection.Frame,
                selection.Target, _characterName));
        var unmatched = new GameLoginSnapshot(LoginStage.CharacterSelection, ProcessId: process.PID,
            Detail: $"角色列表尚未找到「{_characterName}」。");
        return !selection.ScrollArea.IsEmpty && selection.ScrollPosition is >= 0 and <= 1
            ? new(unmatched, new(selection.ScrollArea, selection.ScrollPosition.Value, _selection.ScannedDown(generation)))
            : new(unmatched);
    }

    public void Dispose()
    {
        _login.Dispose();
        _pointer.Dispose();
    }

    private readonly record struct LoginScope(DesktopProcessIdentity Wow, DesktopProcessIdentity Explorer,
        DesktopProcessIdentity Launcher, SkillGameSession? Actor);

    internal sealed record LoginFrame(GameLoginSnapshot Snapshot, CharacterListScroll? Scroll = null)
    {
        internal GameLoginSnapshot Decision(string characterName)
        {
            if (Scroll is not { } scroll) return Snapshot;
            var scannedDown = scroll.PreviouslyScannedDown || scroll.Position >= 0.999;
            if (scannedDown && scroll.Position <= 0.001) return Snapshot;
            var index = 1UL + (ulong)Math.Round(scroll.Position * 10000) + (scannedDown ? 10001UL : 0UL);
            return Snapshot with
            {
                Action = LoginAction.ScrollCharacterList, Identity = index, Bounds = scroll.Bounds,
                Detail = $"正在角色列表查找「{characterName}」。", ScrollDirection = scannedDown ? 1 : -1
            };
        }
    }

    internal sealed record CharacterListScroll(Rectangle Bounds, double Position, bool PreviouslyScannedDown);

    internal sealed class CharacterListProgress
    {
        private Guid _generation;
        private bool _scannedDown;

        internal bool ScannedDown(Guid generation) => generation == _generation && _scannedDown;

        internal void OnPublish(LoginFrame frame)
        {
            var generation = frame.Snapshot.SessionGeneration;
            _scannedDown = ScannedDown(generation) || frame.Scroll is { Position: >= 0.999 };
            _generation = generation;
        }
    }
}
