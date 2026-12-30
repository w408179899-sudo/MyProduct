using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record GameUiReloadState(SkillGameSession Session, (ulong State, ulong Globals) Identity,
    bool Blocked, ulong ChatEditor);

internal interface IWowUiReloadObservationSource
{
    SkillObservation<GameUiReloadState> ObserveUiReload(SkillGameSession session, CancellationToken token);
}

internal sealed record HuntReloadSafety(SkillGameSession Session, bool Safe, string? BlockReason = null);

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
        var player = ReloadPlayer(manager, session.Player, token);
        string? BlockReason()
        {
            if (Life(player, hunt) != HuntLife.Alive) return "not_alive";
            var flight = ReadTaxiFlag(player, taxi);
            if (flight != false) return flight is null ? "taxi_unknown" : "on_taxi";
            if ((ReadUInt32LittleEndian(memory.Read(player.Object + combat.CombatFlagsOffset, 4)) & combat.InCombatMask) != 0)
                return "player_combat";
            if (ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.CastSpellOffset, 4)) != 0) return "casting";
            return ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.ChannelSpellOffset, 4)) != 0
                ? "channeling" : null;
        }
        var reason = BlockReason() ?? (ReadLocalPets(session, manager, combat, token, out _, readTarget: false).Any(pet => pet.InCombat)
            ? "pet_combat" : BlockReason());
        Require(Valid(player) && Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "重载前角色已变化。");
        return new(session, reason is null, reason);
    }

    // Recovery needs only the current actor. Never publish a partial roster or cache a partial search.
    private UnitRef ReloadPlayer(ulong manager, Guid id, CancellationToken token)
    {
        Require(id != Guid.Empty, "重载前缺少角色身份。");
        var table = manager + 0x60;
        var header = memory.Read(table, 16);
        var count = BoundedCount(ReadUInt64LittleEndian(header), 524288);
        var rows = Pointer(header.AsSpan(8));
        const int stride = 32;
        byte[]? match = null;
        ulong slot = 0;
        for (var offset = 0; offset < count * stride;)
        {
            token.ThrowIfCancellationRequested();
            var address = rows + (uint)offset;
            var room = 4096 - (int)(address & 4095);
            var size = Math.Min(count * stride - offset, Math.Max(stride, room / stride * stride));
            offset += size;
            byte[] page;
            try { page = memory.ReadUncached(address, size); }
            catch (WowDmaShortReadException) { continue; }
            for (var index = 0; index < size; index += stride)
            {
                if (new Guid(page.AsSpan(index, 16)) != id) continue;
                Require(match is null, "重载前角色 GUID 重复。");
                slot = address + (uint)index;
                match = page.AsSpan(index, stride).ToArray();
            }
        }
        if (match is null) throw new IOException("重载前无法核实当前角色槽位。");
        var player = ResolveEntity(manager, id, match);
        Require(Valid(player) && memory.ReadUncached(table, 16).AsSpan().SequenceEqual(header) &&
            memory.ReadUncached(slot, stride).AsSpan().SequenceEqual(match), "重载前角色槽位已变化。");
        return player;
    }
}

internal sealed partial class WowSkillReader : IWowHuntReloadSource
{
    public SkillObservation<HuntReloadSafety> ObserveHuntReloadSafety(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadReloadSafety(session, HuntLayout(session), PetCombat(), TaxiLayout(), token), true);
}

internal sealed partial class WowSkillReader : IWowUiReloadObservationSource
{
    public SkillObservation<GameUiReloadState> ObserveUiReload(SkillGameSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ui = (_recoveryUi ??= new(_memory)).ReadUiReload(session);
        return new(ui, true);
    }
}

internal sealed partial class WowRecoveryUi
{
    internal GameUiReloadState ReadUiReload(SkillGameSession session)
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
        return new(session, identity, dialogs.Length != 0 || menuOpen, chat.Kind == TableType ? chat.Address : 0);

        bool MenuShown((byte Kind, ulong Address) value) =>
            value.Kind == TableType && FrameShown(Native(Table(value)), "GameMenuFrame");
    }
}
