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
    private readonly WowDesktopSnapshotChannel<LoginScope, GameLoginSnapshot> _login;
    private Guid _selectionGeneration;
    private bool _scannedDown;

    internal WowLoginSnapshotProvider(WowReadOnlyVmm vmm, WowSkillReader reader, WowSkillSnapshotProvider snapshots,
        string characterName, IAppLogger logger)
    {
        _vmm = vmm;
        _reader = reader;
        _snapshots = snapshots;
        _windows = new(vmm);
        _pointer = new(_windows, logger);
        _login = new("login.ui", ReadScope, (scope, generation, token) => CaptureAsync(scope, generation, characterName.Trim(), token), logger);
    }

    internal Task<CursorSnapshot> ReadCursorAsync(CancellationToken token) => _pointer.ReadAsync(token);
    internal Task<GameLoginSnapshot> ReadAsync(CancellationToken token) => _login.ReadAsync(token);
    internal Task<bool> VerifyAsync(GameLoginSnapshot expected, CancellationToken token) =>
        _login.VerifyAsync(current => current == expected, token);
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

    private async Task<GameLoginSnapshot> CaptureAsync(LoginScope scope, Guid generation, string characterName, CancellationToken token)
    {
        if (scope.Actor is { } actor)
        {
            var identity = await _snapshots.ReadCharacterInSessionAsync(actor, token).ConfigureAwait(false);
            if (identity?.Session != actor) throw new IOException("等待游戏发布当前角色名字。");
            return new(LoginStage.InWorld, ProcessId: actor.ProcessId, CharacterName: identity.Name) { SessionGeneration = generation };
        }
        var snapshot = scope.Wow.Pid != 0
            ? ReadCharacterSelection(_vmm.GetProcessByPID(scope.Wow.Pid), characterName, generation, token) with
            { ForegroundProcessIdentity = scope.Wow.Process }
            : ReadDesktop(characterName, token);
        return snapshot with { SessionGeneration = generation };
    }

    private GameLoginSnapshot ReadDesktop(string characterName, CancellationToken token)
    {
        if (characterName.Length == 0) return new(LoginStage.Blocked, Detail: GameAutoLogin.CharacterNameRequired);
        var foreground = _windows.ReadForeground(token);
        if (foreground is null) return new(LoginStage.Waiting, Detail: "等待目标机显示桌面或战网主窗口。");
        var open = _windows.ReadWindows(foreground, token);
        var processId = foreground.Owner.dwPID;
        if (foreground.Is("Battle.net.exe"))
        {
            var launcher = BattleNetLoginLayout.Read(_windows.ReadLauncherHeader(foreground), open);
            return launcher is { } ready
                ? new GameLoginSnapshot(LoginStage.Launcher, LoginAction.LaunchGame, processId, ready.Window, ready.PlayButton)
                    { ForegroundProcessIdentity = foreground.Owner.vaEPROCESS }
                : new(LoginStage.Launcher, ProcessId: processId, Detail: "等待战网显示已验证的进入游戏布局。");
        }
        if (foreground.Is("explorer.exe"))
        {
            var desktop = open.SingleOrDefault(window => window.Style == 0x96000000 && window.Title.Length == 0 &&
                window.Client == WowLoginWindows.DesktopBounds);
            if (desktop is not null)
                return new(LoginStage.Desktop, LoginAction.OpenBattleNet, processId, desktop.Handle, DesktopShortcut)
                    { ForegroundProcessIdentity = foreground.Owner.vaEPROCESS };
        }
        return new(LoginStage.Waiting, Detail: "等待目标机显示桌面或战网主窗口。");
    }

    private GameLoginSnapshot ReadCharacterSelection(VmmProcess process, string characterName, Guid generation, CancellationToken token)
    {
        if (_selectionGeneration != generation)
        {
            _selectionGeneration = generation;
            _scannedDown = false;
        }
        var selection = _reader.ObserveCharacterSelection(process, characterName, token);
        if (selection.Screen != "charselect")
            return new(LoginStage.Waiting, ProcessId: process.PID, Detail: "等待魔兽世界角色选择页。请在战网处理登录提示。");
        if (selection.Ambiguous)
            return new(LoginStage.Blocked, ProcessId: process.PID, Detail: $"角色选择页有多个名为「{characterName}」的角色。");
        if (_windows.ReadForeground(token)?.Owner.dwPID != process.PID)
            return new(LoginStage.CharacterSelection, ProcessId: process.PID, Detail: "魔兽世界角色选择页尚未取得前台焦点。");
        if (!selection.Target.IsEmpty)
            return new(LoginStage.CharacterSelection, LoginAction.EnterCharacter, process.PID, selection.Frame,
                selection.Target, characterName);
        if (!selection.ScrollArea.IsEmpty && selection.ScrollPosition is >= 0 and <= 1)
        {
            var position = selection.ScrollPosition.Value;
            if (position >= 0.999) _scannedDown = true;
            if (!_scannedDown || position > 0.001)
            {
                var index = 1UL + (ulong)Math.Round(position * 10000) + (_scannedDown ? 10001UL : 0UL);
                return new(LoginStage.CharacterSelection, LoginAction.ScrollCharacterList, process.PID, index,
                    selection.ScrollArea, Detail: $"正在角色列表查找「{characterName}」。", ScrollDirection: _scannedDown ? 1 : -1);
            }
        }
        return new(LoginStage.CharacterSelection, ProcessId: process.PID, Detail: $"角色列表尚未找到「{characterName}」。");
    }

    public void Dispose()
    {
        _login.Dispose();
        _pointer.Dispose();
    }

    private readonly record struct LoginScope(DesktopProcessIdentity Wow, DesktopProcessIdentity Explorer,
        DesktopProcessIdentity Launcher, SkillGameSession? Actor);
}
