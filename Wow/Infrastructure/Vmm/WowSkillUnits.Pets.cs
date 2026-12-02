using System.Collections.Immutable;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillUnits
{
    private readonly Dictionary<Guid, UnitRef> _petUnits = [];
    private WowPlayerManaLayout? _playerMana;

    private int? ObservePlayerMana(ulong player)
    {
        try { return (_playerMana ??= WowPlayerManaLayout.Resolve(memory.Relative)).Read(player, memory); }
        catch (Exception error) when (IsReadIssue(error)) { return null; }
    }

    private ImmutableArray<HuntPetCombat> ReadLocalPets(SkillGameSession session, ulong manager,
        WowPetCombatLayout layout, CancellationToken token, out bool hasActivePet)
    {
        var header = memory.Relative(layout.ActivePetsRva, 16);
        var count = BoundedCount(ReadUInt64LittleEndian(header.AsSpan(8)), 64);
        var address = count == 0 ? 0 : Pointer(header);
        var rows = count == 0 ? [] : memory.Read(address, count * 16);
        var seen = new HashSet<Guid>();
        var combat = ImmutableArray.CreateBuilder<HuntPetCombat>();
        hasActivePet = false;
        for (var index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            var id = new Guid(rows.AsSpan(index * 16, 16));
            Require(id != Guid.Empty && seen.Add(id), "活动宠物列表的 GUID 无效。");
            UnitRef? cached = _petUnits.GetValueOrDefault(id);
            if (Find(ref cached, manager, 0x88, id, token) is not { } pet)
            {
                _petUnits.Remove(id);
                // The active roster can register the pet before its scene object is loaded.
                hasActivePet = true;
                continue;
            }
            _petUnits[id] = pet;
            var owner = new Guid(memory.Read(pet.Object + layout.OwnerOffset, 16));
            var inCombat = IsInCombat(pet);
            if (owner == session.Player && Health(pet.Object).Alive)
            {
                hasActivePet = true;
                combat.Add(new(id, inCombat ? layout.ReadTarget(pet.Object, memory.Read) : Guid.Empty, inCombat));
            }
            Require(Valid(pet) && new Guid(memory.Read(pet.Object + layout.OwnerOffset, 16)) == owner &&
                IsInCombat(pet) == inCombat, "宠物身份或战斗状态在读取期间变化。");
        }
        Require(memory.Relative(layout.ActivePetsRva, 16).AsSpan().SequenceEqual(header) &&
            (count == 0 || memory.Read(address, rows.Length).AsSpan().SequenceEqual(rows)),
            "活动宠物列表在读取期间变化。");
        foreach (var id in _petUnits.Keys.Where(id => !seen.Contains(id)).ToArray())
            _petUnits.Remove(id);
        return combat.ToImmutable();

        bool IsInCombat(UnitRef pet) =>
            (ReadUInt32LittleEndian(memory.Read(pet.Object + layout.CombatFlagsOffset, 4)) & layout.InCombatMask) != 0;
    }

    private (SkillGameSession Session, Guid Target)? _defenseLock;

    private bool IsDefending(SkillGameSession session, UnitRef unit, WowPetCombatLayout? layout,
        IReadOnlyList<HuntPetCombat> pets) => layout is not null &&
        (_defenseLock == (session, unit.Guid) || HuntPetCombat.TargetsLocalSide(
            layout.ReadTarget(unit.Object, memory.Read), session.Player, pets));

    private void ConfirmDefenseLock(SkillGameSession session, Guid selected, bool defending)
    {
        if (defending) _defenseLock = (session, selected);
        else if (_defenseLock != (session, selected)) _defenseLock = null;
    }
}
