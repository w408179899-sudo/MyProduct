using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record GameUiReloadState(SkillGameSession Session, (ulong State, ulong Globals) Identity,
    bool Foreground, bool Blocked, ulong ChatEditor);

internal interface IWowUiReloadObservationSource
{
    SkillObservation<GameUiReloadState> ObserveUiReload(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader : IWowUiReloadObservationSource
{
    private WowLoginWindows? _reloadWindows;

    public SkillObservation<GameUiReloadState> ObserveUiReload(SkillGameSession session, CancellationToken token)
    {
        _reloadWindows ??= new(vmm, vmm.Diagnostics);
        var foreground = _reloadWindows.ReadForeground(token);
        var inForeground = foreground is not null && foreground.Owner.dwPID == session.ProcessId && foreground.Is("Wow.exe");
        var ui = (_recoveryUi ??= new(_memory)).ReadUiReload(session, inForeground);
        Require(!inForeground || DesktopProcessIdentity.From(_reloadWindows.ReadForeground(token)?.Owner) ==
            DesktopProcessIdentity.From(foreground?.Owner), "核对界面重载时前台窗口发生变化。");
        return new(ui, true);
    }
}

internal sealed partial class WowRecoveryUi
{
    internal GameUiReloadState ReadUiReload(SkillGameSession session, bool foreground)
    {
        var identity = ReadFrameScript();
        var globals = identity.Globals;
        var chat = Get(globals, "ACTIVE_CHAT_EDIT_BOX");
        var menu = Get(globals, "GameMenuFrame");
        var dialogs = ShownDialogs(globals);
        var menuOpen = MenuShown(menu);
        Require(chat.Kind is Nil or TableType && ReadFrameScript() == identity &&
            Get(globals, "ACTIVE_CHAT_EDIT_BOX") == chat && Get(globals, "GameMenuFrame") == menu &&
            MenuShown(menu) == menuOpen && ShownDialogs(globals).AsSpan().SequenceEqual(dialogs),
            "核对界面重载时聊天框或游戏菜单发生变化。");
        return new(session, identity, foreground, dialogs.Length != 0 || menuOpen, chat.Kind == TableType ? chat.Address : 0);

        bool MenuShown((byte Kind, ulong Address) value) =>
            value.Kind == TableType && FrameShown(Native(Table(value)));
    }
}
