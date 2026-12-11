using System.Collections.Immutable;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record HawkSummonReadings(bool InCombat, ImmutableArray<Guid>? LivingIds);

internal sealed partial class WowSkillUnits
{
    private const uint HawkEntry = 264850;
    private const uint OwnerOffset = 0x1D88;

    internal HawkSummonReadings ReadHawkSummons(SkillGameSession session, CancellationToken token)
    {
        const uint combatFlagsOffset = 0x1E58;
        const uint inCombatMask = 0x80000;
        var player = _player ?? throw new InvalidDataException("未核实召唤雄鹰的当前角色。");
        var inCombat = PlayerInCombat();
        var living = inCombat ? ReadLivingHawkIds() : (ImmutableArray<Guid>?)null;
        Require(player.Guid == session.Player && Valid(player) && inCombat == PlayerInCombat() &&
            Pointer(memory.ReadUncached(memory.ModuleAddress(memory.Layout.World.ObjectManagerRva), 8)) == player.Manager,
            "召唤雄鹰读取期间角色身份或战斗状态变化。");
        return new(inCombat, living);

        bool PlayerInCombat() =>
            (ReadUInt32LittleEndian(memory.ReadUncached(player.Object + combatFlagsOffset, 4)) & inCombatMask) != 0;

        ImmutableArray<Guid> ReadLivingHawkIds()
        {
            var table = player.Manager + 0x88;
            var roster = ReadHawkRows(table, token);
            var living = ImmutableArray.CreateBuilder<Guid>(roster.Count);
            foreach (var (id, entity) in roster)
            {
                var unit = ResolveEntity(player.Manager, id, entity);
                var owner = ReadOwner(unit);
                var alive = owner == session.Player && Health(unit.Object, uncached: true).Alive;
                Require(Valid(unit) && new Guid(memory.ReadUncached(unit.Object + 0x10, 16)) == id &&
                    ReadUInt32LittleEndian(memory.ReadUncached(unit.Object + 0x90, 4)) == HawkEntry &&
                    owner == ReadOwner(unit) && (owner != session.Player || Health(unit.Object, uncached: true).Alive == alive),
                    "雄鹰身份、归属或存活状态在读取期间变化。");
                if (alive) living.Add(id);
            }
            Require(roster.SequenceEqual(ReadHawkRows(table, token)), "场景雄鹰名单在读取期间变化。");
            return living.ToImmutable();
        }

        Guid ReadOwner(UnitRef unit) => new(memory.ReadUncached(unit.Object + OwnerOffset, 16));
    }

    private List<(Guid Id, ulong Entity)> ReadHawkRows(ulong table, CancellationToken token)
    {
        var header = memory.ReadUncached(table, 16);
        var count = BoundedCount(ReadUInt64LittleEndian(header), 524288);
        Require(count > 0, "场景对象表尚未初始化。");
        var rows = memory.ReadUncached(Pointer(header.AsSpan(8)), count * 32);
        var hawks = new List<(Guid, ulong)>();
        var seen = new HashSet<Guid>();
        for (var index = 0; index < rows.Length; index += 32)
        {
            if ((index & 0xFFF) == 0) token.ThrowIfCancellationRequested();
            var row = rows.AsSpan(index, 32);
            var high = ReadUInt64LittleEndian(row[8..]);
            if (high >> 58 is not (8 or 10) || ((high >> 6) & 0x7FFFFF) != HawkEntry) continue;
            var id = new Guid(row[..16]);
            Require(seen.Add(id), "场景对象表出现重复的雄鹰。");
            hawks.Add((id, Pointer(row[24..])));
        }
        Require(memory.ReadUncached(table, 16).AsSpan().SequenceEqual(header), "场景对象表在读取期间变化。");
        return hawks;
    }
}
