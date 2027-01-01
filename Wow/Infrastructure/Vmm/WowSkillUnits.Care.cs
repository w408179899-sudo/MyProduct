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
        CareResource? petHealth = null;
        var pets = readPetVitals
            ? ReadLocalPets(session, manager, petLayout, token, out _, out _, out petHealth, PetReadScope.Care) : [];
        var inCombat = playerInCombat || (readPetVitals
            ? pets.Any(pet => pet.InCombat) : HasPetInCombat(session, manager, petLayout, token));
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
            carePet = new(pet.Guid, petHealth, recipientOnly ? null : rules.Any(rule => rule.Subject == CareSubject.PetMana)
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

    private ImmutableHashSet<uint> ReadCareAuras(ulong unit, uint clock, bool helpfulOnly = false) =>
        ReadCareAuras(unit, clock, helpfulOnly, null, out _);

    private ImmutableHashSet<uint> ReadCareAuras(ulong unit, uint clock, bool helpfulOnly,
        List<CombatAura>? details, out bool detailsAvailable)
    {
        if (!_careAuraLayoutVerified)
        {
            var signature = WowClientOffsets.Current.CodeSignatures.Single(signature => signature.Name == "Aura槽遍历");
            Require(WowSkillSignatures.Matches(memory.Relative(signature.MatchRva, signature.Pattern.Split(' ').Length),
                signature.Pattern), $"维护光环特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision}。");
            _careAuraLayoutVerified = true;
        }
        return WowCareAuras.Read(unit, clock, memory.Read, helpfulOnly, details, out detailsAvailable);
    }

    private static T Observe<T>(Func<T> read, T missing)
    {
        try { return read(); }
        catch (Exception error) when (IsReadIssue(error)) { return missing; }
    }
}

internal static class WowCareAuras
{
    internal static ImmutableHashSet<uint> Read(ulong unit, uint clock, Func<ulong, int, byte[]> read, bool helpfulOnly = false, List<CombatAura>? details = null) =>
        Read(unit, clock, read, helpfulOnly, details, out _);

    internal static ImmutableHashSet<uint> Read(ulong unit, uint clock, Func<ulong, int, byte[]> read,
        bool helpfulOnly, List<CombatAura>? details, out bool detailsAvailable)
    {
        const int stride = 0x128;
        var header = read(unit + 0x5F0, 12);
        Require(header.Length == 12, "维护光环表头不完整。");
        // Optional training must not fetch a large aura pool just to discard it.
        var count = BoundedCount(ReadUInt32LittleEndian(header.AsSpan(8)), details is null || helpfulOnly ? 1024 : 128);
        detailsAvailable = details is not null && count <= 128;
        if (!detailsAvailable) details = null;
        var active = ImmutableHashSet.CreateBuilder<uint>();
        var indices = new List<int>();
        var checks = new List<(ulong Address, byte[] Bytes)>();
        if (count > 0)
        {
            CollectSlots(0x1888);
            CollectSlots(0x1910);
        }
        if (indices.Count > 0)
        {
            const int start = 0xE8;
            var needFlags = helpfulOnly || details is not null;
            var length = (needFlags ? 0x102 : 0xFC) - start;
            var pool = Pointer(header);
            var sorted = indices.Distinct().Order().ToArray();
            var records = new Dictionary<int, ReadOnlyMemory<byte>>();
            // Batch adjacent rows, then replay both slot groups in their original order.
            for (var first = 0; first < sorted.Length;)
            {
                var end = first + 1;
                while (end < sorted.Length && sorted[end] == sorted[end - 1] + 1) end++;
                var size = (end - first - 1) * stride + length;
                var data = read(checked(pool + (ulong)(sorted[first] * stride + start)), size);
                Require(data.Length == size, "维护光环记录不完整。");
                for (var i = first; i < end; i++)
                    records.Add(sorted[i], data.AsMemory((i - first) * stride, length));
                first = end;
            }
            foreach (var index in indices)
            {
                var row = records[index].Span;
                var spell = ReadUInt32LittleEndian(row);
                var duration = ReadUInt32LittleEndian(row[(0xF4 - start)..]);
                var expiration = ReadUInt32LittleEndian(row[(0xF8 - start)..]);
                if (spell == 0 || (duration != 0 && unchecked((int)(expiration - clock)) <= 0)) continue;
                var harmful = needFlags && (ReadUInt16LittleEndian(row[(0x100 - start)..]) & 0x10) != 0;
                if (!helpfulOnly || !harmful) active.Add(spell);
                if (details is not null && details.Count < 65)
                    details.Add(new(spell, harmful, duration == 0 ? null : unchecked(expiration - clock)));
            }
        }
        foreach (var (address, bytes) in checks)
            Require(read(address, bytes.Length).AsSpan().SequenceEqual(bytes), "维护光环槽在读取期间变化。");
        Require(read(unit + 0x5F0, 12).AsSpan().SequenceEqual(header), "维护光环数组在读取期间变化。");
        return active.ToImmutable();

        void CollectSlots(uint offset)
        {
            const int inlineSlots = 16;
            const int slotStride = 8;
            const int marker = inlineSlots * slotStride;
            var table = read(unit + offset, marker + sizeof(uint));
            Require(table.Length == marker + sizeof(uint), "维护光环槽不完整。");
            var indirect = ReadUInt32LittleEndian(table.AsSpan(marker)) == uint.MaxValue;
            var length = indirect ? count : Math.Min(inlineSlots, count);
            checks.Add((unit + offset, table));
            var slots = table;
            if (indirect)
            {
                var address = Pointer(table.AsSpan(8));
                slots = read(address, length * slotStride);
                Require(slots.Length == length * slotStride, "维护光环槽索引不完整。");
                checks.Add((address, slots.ToArray()));
            }
            for (var slot = 0; slot < length; slot++)
            {
                var index = ReadUInt32LittleEndian(slots.AsSpan(slot * slotStride));
                if (index < count) indices.Add((int)index);
            }
        }
    }
}
