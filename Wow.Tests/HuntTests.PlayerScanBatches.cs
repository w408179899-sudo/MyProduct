using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void ObjectPageLookup()
    {
        var fixture = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        fixture.SplitTargets(false);
        Check(fixture.ObserveWorld().Value.Target.Id == fixture.Monster, "无关缺页不能阻断目标和宠物。");
        fixture.FailPetTarget = true;
        Check(fixture.ReadCareVitals(new()).InCombat, "恢复判断不依赖宠物目标。");
        fixture.SetPlayerCombat(true);
        fixture.RejectPetList = true;
        Check(fixture.CityBuffsDuringCombat() is { InCombat: true, Auras: null }, "进战时不检查主城光环。");
        Check(fixture.ReadCareVitals(new()).InCombat, "角色已进战时不再依赖宠物表。");
        fixture.RejectPetList = false;
        Check(fixture.ReadCareVitals(new() { Enabled = true, BelowPetHealth = 30 }).Pet is not null,
            "宠物恢复仍需核实宠物血量。");
        fixture.DieWithoutSelection();
        Check(fixture.ObserveWorld().Value.Life == Wow.Core.Hunting.HuntLife.Dead, "死亡状态独立发布。");
        var missing = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        missing.SplitTargets(true);
        try { missing.ObserveWorld(); }
        catch (IOException) { return; }
        throw new InvalidOperationException("查找不完整不能作为无目标发布。");
    }

    internal static void SkinningBuckets()
    {
        var layout = new WowSkillLayout(new(8, 0x20, 0, 0, 0, 0, 0),
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var header = new byte[24];
        WriteUInt64LittleEndian(header, 4096);
        WriteUInt64LittleEndian(header.AsSpan(8), 0x20000);
        WriteUInt64LittleEndian(header.AsSpan(16), 1);
        ulong Slot(uint id) => 0x20000 + (WowSkillMemory.Mix(id) & 4095) * 8;
        var missing = false;
        var learned = true;
        var book = new WowSkillBook(new WowSkillMemory(0x10000, layout, (address, length) =>
        {
            if (address == 0x10058 && length == 24) return header;
            if (address == Slot(8613) && length == 8)
                return missing ? throw new IOException("bucket") : BitConverter.GetBytes(learned ? 0x30000UL : 0UL);
            if (address == Slot(1240952) && length == 8) return new byte[8];
            if (address == 0x30000 && length == 12)
            {
                var row = new byte[12];
                WriteUInt32LittleEndian(row.AsSpan(8), 8613);
                return row;
            }
            throw new InvalidOperationException("剥皮不需要其他技能或宠物技能簿。");
        }));
        Check(book.HasSkinning(default), "已学剥皮");
        learned = false;
        Check(!book.HasSkinning(default), "两桶均无匹配");
        missing = true;
        try { book.HasSkinning(default); }
        catch (IOException) { return; }
        throw new InvalidOperationException("缺失关键桶不能判未学习。");
    }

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

        // Self lookup must cross an unreadable page and stop before the unrelated tail.
        var blocked = rows + 4096;
        var reads = new List<(ulong Address, int Length)>();
        byte[] ReadSelf(ulong address, int length)
        {
            if (address >= rows)
            {
                reads.Add((address, length));
                if (address < blocked + 4096 && address + (uint)length > blocked)
                    throw new IOException("unreadable player page");
            }
            return At(address)[..length].ToArray();
        }
        var lookup = new WowSkillUnits(new WowSkillMemory(module, layout, ReadSelf, ReadSelf));
        var hunt = new WowHuntLayout(0x40, 1, 0, 0, 0, 0, 0, 0, 0);
        At(0x31340)[0] = At(0x30340)[0] = 1;
        bool Located(Guid id) => lookup.ReadPlayerLife(session with { Player = id }, hunt, default) == Wow.Core.Hunting.HuntLife.Ghost;
        Check(Located(b) && reads.All(r => r.Address < second + 4096 && r.Length <= 4096),
            "自身定位应跳过无关短读并在命中后停止。");
        reads.Clear();
        Check(Located(b) && reads.Count > 0 && reads.All(r => r.Address == second && r.Length == rowSize),
            "复用自身槽位时不能扫描其他玩家。");
        Check(Located(a) && reads.Any(r => r.Address == first), "换角色后必须核验新角色槽位。");
        blocked = rows;
        try
        {
            Located(a);
            throw new InvalidOperationException("自身槽位不可读时不能复用旧对象。");
        }
        catch (IOException ex) when (ex.Message == "unreadable player page") { }

        // A table starting at page offset 0x110 has a row split across two pages.
        var locator = new LocalPlayerSlot();
        const ulong start = rows + 0x110, crossing = rows + 4096 - 16;
        blocked = rows + 8192;
        var saved = At(crossing)[..rowSize].ToArray();
        session.Player.TryWriteBytes(At(crossing));
        reads.Clear();
        var found = locator.Locate(manager + 0x60, start, 1024, session.Player, ReadSelf, default);
        Check(found.Address == crossing && reads.Last() == (crossing, rowSize) && reads.Count == 2,
            "未对齐的玩家表不能遗漏跨页槽位，也不能提前读取后续页。");
        saved.CopyTo(At(crossing));
        var moved = start + 512 * rowSize;
        session.Player.TryWriteBytes(At(moved));
        Check(locator.Locate(manager + 0x60, start, 1024, session.Player, ReadSelf, default).Address == moved,
            "同一角色换槽后应跳过不可读页并重新定位。");
        At(moved)[..16].Clear();

        reads.Clear();
        blocked = second;
        var partial = new WowSkillUnits(new WowSkillMemory(module, layout, ReadSelf, ReadSelf)).ReadPlayers(session, default);
        Check(!partial.Complete && partial.Value.Distances.Keys.SequenceEqual([a]) &&
            partial.SlotReadIssue?.Address == second, "附近玩家缺页时保留可读页和实际故障位置。");
        blocked = end - 3 * rowSize;
        try
        {
            new WowSkillUnits(new WowSkillMemory(module, layout, ReadSelf, ReadSelf)).ReadPlayers(session, default);
            throw new InvalidOperationException("自身所在页缺失时，不可计算距离。");
        }
        catch (IOException ex) when (ex.Message == "unreadable player page") { }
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
