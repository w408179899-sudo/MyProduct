using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillUnits
{
    private WowPlayerManaLayout? _playerMana;
    private bool _careAuraLayoutVerified;

    internal HuntCareSnapshot ReadCare(SkillGameSession session, WowHuntLayout hunt, WowPetCombatLayout petLayout,
        IReadOnlyList<CareRule> rules, CareRestSettings? rest, uint clock, CancellationToken token,
        out Guid? selectedLivingTarget, bool readStatusBuffs = false, bool readSelectedLivingTarget = true,
        bool recipientOnly = false)
    {
        selectedLivingTarget = Guid.Empty;
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var hp = Health(player.Object);
        var life = IsGhost(player.Object, hunt) ? HuntLife.Ghost : hp.Alive ? HuntLife.Alive : HuntLife.Dead;
        var carePlayer = new CareUnit(player.Guid, new(hp.Current, hp.Maximum), default(CareResource), []);
        if (life != HuntLife.Alive)
            return new(session, life, false, false, carePlayer, null, ImmutableDictionary<CareAction, string?>.Empty);

        var readPetVitals = rest is { IsConfigured: true, BelowPetHealth: > 0 } || rules.Any(rule => rule.TargetsPet);
        var playerInCombat = (ReadUInt32LittleEndian(memory.Read(player.Object + petLayout.CombatFlagsOffset, 4)) &
            petLayout.InCombatMask) != 0;
        var pets = readPetVitals || !playerInCombat
            ? ReadLocalPets(session, manager, petLayout, token, out _, readTarget: false) : [];
        var inCombat = playerInCombat || pets.Any(pet => pet.InCombat);
        if (!inCombat)
            selectedLivingTarget = readSelectedLivingTarget ? Observe<Guid?>(() => ReadLivingSelectedTarget(), null) : null;
        var observeMendPet = rules.Any(rule => rule.IsMendPet);
        var castSpell = ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.CastSpellOffset, 4));
        var channelSpell = castSpell == 0 || observeMendPet
            ? ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.ChannelSpellOffset, 4)) : 0;
        var channelTiming = observeMendPet && channelSpell == CareRule.MendPetSpellId
            ? Observe<CareChannelTiming?>(() => ReadMendPetTiming(player.Object), null) : null;

        carePlayer = carePlayer with
        {
            Mana = recipientOnly ? null : rest is { IsConfigured: true, BelowMana: > 0 } || rules.Any(rule => rule.Subject == CareSubject.PlayerMana)
                ? ObservePlayerMana(player.Object)
                : default(CareResource),
            Auras = recipientOnly ? null : readStatusBuffs || rules.Any(rule => rule.Subject == CareSubject.PlayerAura)
                ? Observe<ImmutableHashSet<uint>?>(() => ReadCareAuras(player.Object, clock, readStatusBuffs), null) : []
        };
        CareUnit? carePet = null;
        if (readPetVitals && !pets.IsEmpty && _petUnits.TryGetValue(pets[0].Pet, out var pet))
        {
            carePet = new(pet.Guid, Observe<CareResource?>(() =>
            {
                var health = Health(pet.Object);
                Require(health.Alive, "宠物生命状态在维护快照读取期间变化。");
                return new(health.Current, health.Maximum);
            }, null), recipientOnly ? null : rules.Any(rule => rule.Subject == CareSubject.PetMana)
                ? Observe<CareResource?>(() => ManaLayout.ReadPetMana(pet.Object, memory), null)
                : default(CareResource), recipientOnly ? null : rules.Any(rule => rule.Subject == CareSubject.PetAura)
                ? Observe<ImmutableHashSet<uint>?>(() => ReadCareAuras(pet.Object, clock), null) : []);
            Require(Valid(pet), "维护快照中的宠物对象已变化。");
        }
        Require(Valid(player) && Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "维护快照中的玩家对象已变化。");
        return new(session, life, inCombat, castSpell != 0 || channelSpell != 0, carePlayer, carePet,
            ImmutableDictionary<CareAction, string?>.Empty)
        {
            GameTick = clock, CastingSpell = castSpell, ChannelSpell = channelSpell, ChannelTiming = channelTiming
        };

    }

    private CareChannelTiming? ReadMendPetTiming(ulong player)
    {
        var times = memory.Read(player + 0x430, 8);
        var start = ReadUInt32LittleEndian(times);
        var end = ReadUInt32LittleEndian(times.AsSpan(4));
        return unchecked((int)(end - start)) > 0 &&
            ReadUInt32LittleEndian(memory.Read(player + memory.Layout.ChannelSpellOffset, 4)) == CareRule.MendPetSpellId
            ? new(start, end) : null;
    }

    private WowPlayerManaLayout ManaLayout => _playerMana ??= WowPlayerManaLayout.Resolve(memory.Relative);

    private CareResource? ObservePlayerMana(ulong player) =>
        Observe<CareResource?>(() => ManaLayout.ReadPlayerMana(player, memory), null);

    private ImmutableHashSet<uint> ReadCareAuras(ulong unit, uint clock, bool helpfulOnly = false, List<CombatAura>? details = null)
    {
        if (!_careAuraLayoutVerified)
        {
            var signature = WowClientOffsets.Current.CodeSignatures.Single(signature => signature.Name == "Aura槽遍历");
            Require(WowSkillSignatures.Matches(memory.Relative(signature.MatchRva, signature.Pattern.Split(' ').Length),
                signature.Pattern), $"维护光环特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision}。");
            _careAuraLayoutVerified = true;
        }
        return WowCareAuras.Read(unit, clock, memory.Read, helpfulOnly, details);
    }

    private static T Observe<T>(Func<T> read, T missing)
    {
        try { return read(); }
        catch (Exception error) when (IsReadIssue(error)) { return missing; }
    }
}

internal static class WowCareAuras
{
    internal static ImmutableHashSet<uint> Read(ulong unit, uint clock, Func<ulong, int, byte[]> read, bool helpfulOnly = false, List<CombatAura>? details = null)
    {
        const int stride = 0x128;
        var header = read(unit + 0x5F0, 12);
        Require(header.Length == 12, "维护光环表头不完整。");
        // Optional training must not fetch a large aura pool just to discard it.
        var count = BoundedCount(ReadUInt32LittleEndian(header.AsSpan(8)), details is null ? 1024 : 128);
        var rows = count == 0 ? [] : read(Pointer(header), count * stride);
        Require(rows.Length == count * stride, "维护光环记录不完整。");
        var active = ImmutableHashSet.CreateBuilder<uint>();
        if (count > 0)
        {
            AddSlots(0x1888);
            AddSlots(0x1910);
        }
        Require(read(unit + 0x5F0, 12).AsSpan().SequenceEqual(header), "维护光环数组在读取期间变化。");
        return active.ToImmutable();

        void AddSlots(uint offset)
        {
            const int inlineSlots = 16;
            const int slotStride = 8;
            const int marker = inlineSlots * slotStride;
            var table = read(unit + offset, marker + sizeof(uint));
            Require(table.Length == marker + sizeof(uint), "维护光环槽不完整。");
            var indirect = ReadUInt32LittleEndian(table.AsSpan(marker)) == uint.MaxValue;
            var length = indirect ? count : Math.Min(inlineSlots, count);
            var slots = indirect ? read(Pointer(table.AsSpan(8)), length * slotStride) : table;
            Require(slots.Length >= length * slotStride, "维护光环槽索引不完整。");
            for (var slot = 0; slot < length; slot++)
            {
                var index = ReadUInt32LittleEndian(slots.AsSpan(slot * slotStride));
                if (index >= count) continue;
                var row = rows.AsSpan((int)index * stride);
                var spell = ReadUInt32LittleEndian(row[0xE8..]);
                var duration = ReadUInt32LittleEndian(row[0xF4..]);
                var expiration = ReadUInt32LittleEndian(row[0xF8..]);
                if (spell != 0 && (duration == 0 || unchecked((int)(expiration - clock)) > 0) &&
                    (!helpfulOnly || (ReadUInt16LittleEndian(row[0x100..]) & 0x10) == 0))
                {
                    active.Add(spell);
                    if (details is not null && details.Count < 65)
                        details.Add(new(spell,(ReadUInt16LittleEndian(row[0x100..]) & 0x10)!=0,
                            duration==0 ? null : unchecked(expiration-clock)));
                }
            }
            Require(read(unit + offset, table.Length).AsSpan().SequenceEqual(table),
                "维护光环槽在读取期间变化。");
        }
    }
}
