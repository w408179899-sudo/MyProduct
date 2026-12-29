using Wow.Core.Accounts;
using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowCharacterObservationSource
{
    SkillObservation<CharacterIdentity> ObserveDeviceCharacterName(SkillGameSession session, CancellationToken token);

    SkillObservation<CharacterIdentity> ObserveCharacter(SkillGameSession session, CancellationToken token,
        CharacterIdentity? known = null, bool freshLookup = false);
}

internal sealed partial class WowSkillReader
{
    private WowCharacterNameLayout? _characterName;

    public SkillObservation<CharacterIdentity> ObserveDeviceCharacterName(SkillGameSession session, CancellationToken token)
    {
        // GetSession already verified the player GUID. The name cache needs no unit or skill layout.
        byte[] Relative(uint offset, int size) => Read(session.Module + offset, size);
        token.ThrowIfCancellationRequested();
        var layout = WowCharacterNameLayout.Resolve(Relative);
        token.ThrowIfCancellationRequested();
        return new(new(session, layout.Read(session.Player, Relative, Read)), true);
    }

    public SkillObservation<CharacterIdentity> ObserveCharacter(SkillGameSession session, CancellationToken token,
        CharacterIdentity? known = null, bool freshLookup = false)
    {
        // Probe the object table without disturbing the player reference used by normal reads.
        var units = freshLookup ? new WowSkillUnits(_memory) : _units;
        var character = units.ReadCharacter(session, _characterName ??= WowCharacterNameLayout.Resolve(_memory.Relative), token, known);
        return new(character, character.Level.HasValue && character.ClassId.HasValue);
    }
}

internal sealed partial class WowSkillUnits
{
    private WowUnitLevelLayout? _characterLevel;

    internal CharacterIdentity ReadCharacter(SkillGameSession session, WowCharacterNameLayout layout, CancellationToken token,
        CharacterIdentity? known)
    {
        var address = memory.Layout.World.ObjectManagerRva;
        var manager = Pointer(memory.Relative(address, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var name = known?.Name ?? layout.Read(player.Guid, memory.Relative, memory.Read);
        var level = Observe<int?>(() => (_characterLevel ??= WowUnitLevelLayout.Resolve(memory.Relative))
            .Read(player.Object, memory.Read), null);
        var classId = known?.ClassId ?? Observe<byte?>(() => memory.Read(player.Object + ManaLayout.ClassOffset, 1)[0], null);
        Require(Valid(player) && Pointer(memory.Relative(address, 8)) == manager, "读取角色资料期间当前角色已变化。");
        return new(session, name, level, classId is >= 1 and <= 13 ? classId : null);
    }
}
