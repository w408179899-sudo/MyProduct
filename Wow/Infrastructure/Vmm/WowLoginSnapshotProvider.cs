using System.Drawing;
using Vmmsharp;
using Wow.Application.Accounts;
using Wow.Application.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowLoginSnapshotProvider(WowReadOnlyVmm vmm, WowSkillReader reader, WowSkillSnapshotProvider snapshots)
{
    private static readonly Rectangle DesktopShortcut = new(31, 31, 9, 9);
    private readonly WowLoginWindows _windows = new(vmm);
    private uint _selectionProcess;
    private bool _scannedDown;

    internal CursorSnapshot ReadCursor() => _windows.ReadCursor();

    internal bool IsForeground(uint processId, CancellationToken token) =>
        _windows.ReadForeground(token)?.Owner.dwPID == processId;

    public async Task<GameLoginSnapshot> ReadAsync(string characterName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var wow = vmm.Process("Wow.exe");
            if (wow is { IsValid: true })
            {
                if (reader.GetSession() is { } actor)
                {
                    var identity = await snapshots.TryReadCharacterAsync(token, requireCurrent: true).ConfigureAwait(false);
                    return identity?.Session == actor
                        ? new(LoginStage.InWorld, ProcessId: actor.ProcessId, CharacterName: identity.Name)
                        : new(LoginStage.Waiting, ProcessId: wow.PID, Detail: "等待游戏发布当前角色名字。");
                }
                return ReadCharacterSelection(wow, characterName, token);
            }

            if (characterName.Length == 0) return new(LoginStage.Blocked, Detail: GameAutoLogin.CharacterNameRequired);

            var foreground = _windows.ReadForeground(token);
            if (foreground is null)
                return new(LoginStage.Waiting, Detail: "等待目标机显示桌面或战网主窗口。");
            var open = _windows.ReadWindows(foreground, token);
            var processId = foreground.Owner.dwPID;
            if (foreground.Is("Battle.net.exe"))
            {
                var launcher = BattleNetLoginLayout.Read(_windows.ReadLauncherHeader(foreground), open);
                return launcher is { } ready
                    ? new(LoginStage.Launcher, LoginAction.LaunchGame, processId, ready.Window, ready.PlayButton)
                    : new(LoginStage.Launcher, ProcessId: processId, Detail: "等待战网显示已验证的进入游戏布局。");
            }
            if (foreground.Is("explorer.exe"))
            {
                var desktop = open.SingleOrDefault(window => window.Style == 0x96000000 && window.Title.Length == 0 &&
                    window.Client == WowLoginWindows.DesktopBounds);
                if (desktop is not null)
                    return new(LoginStage.Desktop, LoginAction.OpenBattleNet, processId, desktop.Handle, DesktopShortcut);
            }
            return new(LoginStage.Waiting, Detail: "等待目标机显示桌面或战网主窗口。");
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
        {
            return new(LoginStage.Waiting, Detail: error.Message);
        }
    }

    private GameLoginSnapshot ReadCharacterSelection(VmmProcess process, string characterName, CancellationToken token)
    {
        if (_selectionProcess != process.PID)
        {
            _selectionProcess = process.PID;
            _scannedDown = false;
        }
        var selection = reader.ObserveCharacterSelection(process, characterName, token);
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

}
