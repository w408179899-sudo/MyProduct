using System.Collections.Immutable;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillUnits
{
    private readonly Dictionary<Guid, UnitRef> _petUnits = [];

    private enum PetReadScope { World, Care, CombatOnly }

    private bool HasPetInCombat(SkillGameSession session, ulong manager, WowPetCombatLayout layout, CancellationToken token) =>
        !ReadLocalPets(session, manager, layout, token, out _, out _, out _, PetReadScope.CombatOnly).IsEmpty;

    private ImmutableArray<HuntPetCombat> ReadLocalPets(SkillGameSession session, ulong manager,
        WowPetCombatLayout layout, CancellationToken token, out bool hasActivePet, out PetVitals? observedPets,
        out CareResource? firstLivingHealth, PetReadScope scope = PetReadScope.World)
    {
        firstLivingHealth = null;
        var unresolved = false;
        var dead = 0;
        double? lowest = null;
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
                unresolved = true;
                // The active roster can register the pet before its scene object is loaded.
                hasActivePet = true;
                continue;
            }
            _petUnits[id] = pet;
            var owner = new Guid(memory.Read(pet.Object + layout.OwnerOffset, 16));
            var inCombat = owner == session.Player && IsInCombat(pet);
            if (owner == session.Player && (scope != PetReadScope.CombatOnly || inCombat))
            {
                var hp = Health(pet.Object);
                if (!hp.Alive) dead++;
                else
                {
                    firstLivingHealth ??= new(hp.Current, hp.Maximum);
                    lowest = Math.Min(lowest ?? 100,100d*hp.Current/hp.Maximum);
                    hasActivePet = true;
                    combat.Add(new(id, scope == PetReadScope.World && inCombat ? layout.ReadTarget(pet.Object, memory.Read) : Guid.Empty, inCombat));
                }
            }
            Require(Valid(pet) && new Guid(memory.Read(pet.Object + layout.OwnerOffset, 16)) == owner &&
                (owner != session.Player || IsInCombat(pet) == inCombat), "宠物身份或战斗状态在读取期间变化。");
        }
        Require(memory.Relative(layout.ActivePetsRva, 16).AsSpan().SequenceEqual(header) &&
            (count == 0 || memory.Read(address, rows.Length).AsSpan().SequenceEqual(rows)),
            "活动宠物列表在读取期间变化。");
        foreach (var id in _petUnits.Keys.Where(id => !seen.Contains(id)).ToArray())
            _petUnits.Remove(id);
        observedPets = unresolved || scope != PetReadScope.World ? null : new(combat.Count, dead, lowest);
        return combat.ToImmutable();

        bool IsInCombat(UnitRef pet) =>
            (ReadUInt32LittleEndian(memory.Read(pet.Object + layout.CombatFlagsOffset, 4)) & layout.InCombatMask) != 0;
    }

    private Guid ReadLivingSelectedTarget() =>
        _target is { } target &&
        new Guid(memory.Relative(memory.Layout.SelectedTarget, 16)) == target.Guid &&
        Valid(target) && Health(target.Object).Alive ? target.Guid : Guid.Empty;
}
