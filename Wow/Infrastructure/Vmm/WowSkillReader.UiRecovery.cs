using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record GameUiReloadState(SkillGameSession Session, (ulong State, ulong Globals) Identity,
    bool Foreground, bool Blocked, ulong ChatEditor);

internal interface IWowUiReloadObservationSource
{
    SkillObservation<GameUiReloadState> ObserveUiReload(SkillGameSession session, CancellationToken token);
}

internal sealed record HuntReloadSafety(SkillGameSession Session, bool Safe);

internal interface IWowHuntReloadSource
{
    SkillObservation<HuntReloadSafety> ObserveHuntReloadSafety(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillUnits
{
    internal HuntReloadSafety ReadReloadSafety(SkillGameSession session, WowHuntLayout hunt, WowPetCombatLayout combat,
        WowTaxiLayout? taxi, CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        bool Idle() => Life(player, hunt) == HuntLife.Alive && ReadTaxiFlag(player, taxi) == false &&
            (ReadUInt32LittleEndian(memory.Read(player.Object + combat.CombatFlagsOffset, 4)) & combat.InCombatMask) == 0 &&
            ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.CastSpellOffset, 4)) == 0 &&
            ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.ChannelSpellOffset, 4)) == 0;
        var safe = Idle() && !ReadLocalPets(session, manager, combat, token, out _).Any(pet => pet.InCombat) && Idle();
        Require(Valid(player) && Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "重载前角色已变化。");
        return new(session, safe);
    }
}

internal sealed partial class WowSkillReader : IWowHuntReloadSource
{
    public SkillObservation<HuntReloadSafety> ObserveHuntReloadSafety(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadReloadSafety(session, HuntLayout(session), _petCombat!, TaxiLayout(), token), true);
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
