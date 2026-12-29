using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void PlayerScanBoundedReads()
    {
        const ulong module = 0x10000, manager = 0x20000, rows = 0x40000;
        const int rowSize = 32, count = 4099;
        const ulong end = rows + count * rowSize;
        const ulong first = rows + rowSize, second = rows + 2048 * rowSize, self = end - rowSize;
        var bytes = new byte[end];
        var layout = new WowSkillLayout(new(8, 0x20, 0, 0, 0, 0, 0),
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        WriteUInt64LittleEndian(At(module + layout.World.ObjectManagerRva), manager);
        WriteUInt64LittleEndian(At(manager + 0x60), count);
        WriteUInt64LittleEndian(At(manager + 0x68), rows);
        var a = Player(first, 0x30000, 13, 24);
        var b = Player(second, 0x31000, 10, 27);
        var session = new SkillGameSession(123, module, 0x18000, Player(self, 0x32000, 10, 20), 1);

        var normal = Scan();
        Check(normal.Complete && normal.Value.Session == session && normal.Value.Distances.Count == 2 &&
            normal.Value.Distances[a] == 5 && normal.Value.Distances[b] == 7,
            "应按末段本地玩家的位置计算跨段玩家距离，且不计自己。");
        var changed = Scan(second);
        Check(!changed.Complete && changed.Value.Distances.Count == 1 && changed.Value.Distances.ContainsKey(a) &&
            !changed.Value.Positions.ContainsKey(b), "读取后身份变化的玩家不能混入本次结果。");
        try { Scan(self); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("本地玩家表项在读取后发生变化时必须拒绝整份扫描。");

        SkillObservation<NearbyPlayers> Scan(ulong replace = 0)
        {
            var next = rows;
            var units = new WowSkillUnits(new WowSkillMemory(module, layout, Read, Read));
            var result = units.ReadPlayers(session, default);
            Check(next == end, "玩家表必须完整读取，包括不足一块的尾部。");
            return result;

            byte[] Read(ulong address, int length)
            {
                Check(length <= 64 * 1024, $"玩家表单次读取不能超过 64 KiB，实际为 {length} 字节。");
                var data = At(address)[..length].ToArray();
                if (address < rows || address >= end) return data;
                // A single row can be reread to verify its identity after resolving the object.
                if (address < next && length == rowSize && (address == self || address == first || address == second))
                {
                    if (replace == address) data[0] ^= 1;
                    return data;
                }
                Check(address == next, "定位自己和扫描附近玩家只能顺序遍历一次玩家表。");
                next += (uint)length;
                return data;
            }
        }

        Span<byte> At(ulong address) => bytes.AsSpan(checked((int)address));

        Guid Player(ulong row, ulong entity, float x, float y)
        {
            var archetype = entity + 0x200;
            var obj = entity + 0x300;
            WriteUInt64LittleEndian(At(row), entity);
            WriteUInt64LittleEndian(At(row + 8), 2UL << 58);
            WriteUInt64LittleEndian(At(row + 24), entity);
            WriteUInt64LittleEndian(At(entity + 8), archetype);
            WriteUInt64LittleEndian(At(entity + 0xD8), obj);
            WriteInt32LittleEndian(At(archetype + 0x30), 0x100);
            WriteInt32LittleEndian(At(archetype + 0x34), 0xD8);
            WriteUInt64LittleEndian(At(obj + 8), entity);
            At(row)[..16].CopyTo(At(obj + 16));
            WriteSingleLittleEndian(At(entity + 0x17C), x);
            WriteSingleLittleEndian(At(entity + 0x180), y);
            return new Guid(At(row)[..16]);
        }
    }
}
