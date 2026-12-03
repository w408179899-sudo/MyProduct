using Wow.Core.Accounts;
using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowCharacterObservationSource
{
    SkillObservation<CharacterIdentity> ObserveCharacter(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader
{
    private WowCharacterNameLayout? _characterName;

    public SkillObservation<CharacterIdentity> ObserveCharacter(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadCharacter(session, _characterName ??= WowCharacterNameLayout.Resolve(_memory.Relative), token), true);
}

internal sealed partial class WowSkillUnits
{
    internal CharacterIdentity ReadCharacter(SkillGameSession session, WowCharacterNameLayout layout, CancellationToken token)
    {
        var address = memory.Layout.World.ObjectManagerRva;
        var manager = Pointer(memory.Relative(address, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var name = layout.Read(player.Guid, memory.Relative, memory.Read);
        Require(Valid(player) && Pointer(memory.Relative(address, 8)) == manager, "读取名字期间当前角色已变化。");
        return new(session, name);
    }
}
