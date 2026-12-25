using Wow.Core.Hunting;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowPlayerManaLayout(uint ClassOffset, uint IndexTable, uint CurrentOffset, uint MaximumOffset,
    byte TypesPerClass)
{
    internal static WowPlayerManaLayout Resolve(Func<uint, int, byte[]> read)
    {
        const uint currentCode = 0x2FD79B9;
        const uint maximumCode = 0x2FD7ABD;
        var current = Match(currentCode, "E8 ?? ?? ?? ?? 83 F8 FF 74 0A 48 98 44 8B 8C 86 C0 1B 00 00");
        var maximum = Match(maximumCode,
            "E8 ?? ?? ?? ?? 83 F8 FF 74 15 8B C0 44 0F B6 C6 41 8B 8C 81 F0 20 00 00");
        var indexCode = (long)currentCode + 5 + ReadInt32LittleEndian(current.AsSpan(1));
        Require(indexCode is >= 0x1000 and < WowClientOffsets.ImageSize &&
            indexCode == (long)maximumCode + 5 + ReadInt32LittleEndian(maximum.AsSpan(1)), "当前与最大蓝量的索引函数不一致。");
        const int playerIndexBranch = 0x16;
        var index = Match((uint)indexCode + playerIndexBranch,
            "0F BE 81 1D 1E 00 00 FF C8 48 0F BE CA 4C 6B C0 1E 48 8B 05 ?? ?? ?? ?? 4C 03 C1 42 8B 04 80 C3");
        var table = indexCode + playerIndexBranch + 24 + ReadInt32LittleEndian(index.AsSpan(20));
        Require(table is >= 0x1000 and < WowClientOffsets.ImageSize, "蓝量索引表地址超出客户端模块范围。");
        return new(ReadUInt32LittleEndian(index.AsSpan(3)), (uint)table, ReadUInt32LittleEndian(current.AsSpan(16)),
            ReadUInt32LittleEndian(maximum.AsSpan(20)), index[16]);

        byte[] Match(uint rva, string pattern)
        {
            var bytes = read(rva, pattern.Split(' ').Length);
            Require(WowSkillSignatures.Matches(bytes, pattern),
                $"蓝量特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision} · RVA 0x{rva:X}。");
            return bytes;
        }
    }

    internal CareResource ReadPlayerMana(ulong player, WowSkillMemory memory) => ReadPower(player,memory,0);

    internal CombatPower? ActivePower(ulong player, WowSkillMemory memory)
    {
        // Keep native units (including rage). Never assume the visible resource is mana.
        var identity=memory.ReadUncached(player + ClassOffset,5);
        var type=identity[4];
        if (type >= TypesPerClass) return null;
        var value=ReadPower(player,memory,type,identity[0]);
        if (value.Maximum<=0) return null;
        var verified=memory.ReadUncached(player + ClassOffset,5);
        return verified[0]==identity[0] && verified[4]==type ? new(type,value.Current,value.Maximum) : null;
    }

    private CareResource ReadPower(ulong player, WowSkillMemory memory, byte powerType, byte? observedClass=null)
    {
        const int maxClassId = 13;
        const int powerSlots = 7;
        var classId = observedClass ?? memory.Read(player + ClassOffset, 1)[0];
        Require(classId is > 0 and <= maxClassId, "蓝量读取的角色职业无效。");
        var table = Pointer(memory.Relative(IndexTable, sizeof(ulong)));
        var entry = (uint)((classId - 1) * TypesPerClass + powerType);
        var index = ReadInt32LittleEndian(memory.Read(table + entry * sizeof(int), sizeof(int)));
        if (index == -1) return default;
        Require(index is >= 0 and < powerSlots, "该职业没有有效的蓝量索引。");
        var slot = (uint)index * sizeof(int);
        if(observedClass is null) return ReadSlot(player, memory, slot);
        var maximum=ReadInt32LittleEndian(memory.ReadUncached(player+MaximumOffset+slot,4));
        var current=ReadInt32LittleEndian(memory.ReadUncached(player+CurrentOffset+slot,4));
        return current>=0 && current<=maximum ? new(current,maximum) : default;
    }

    internal (int Energy, int Maximum, int Points)? ReadRogue(ulong player, WowSkillMemory memory)
    {
        if (memory.ReadUncached(player + ClassOffset, 1)[0] != 4) return null;
        var table = Pointer(memory.Relative(IndexTable, sizeof(ulong)));
        var slots = memory.Read(table + (3u * TypesPerClass + 3u) * sizeof(int), 8);
        Require(ReadInt32LittleEndian(slots) == 0 && ReadInt32LittleEndian(slots.AsSpan(4)) == 1,
            "盗贼能量或连击点资源槽不匹配。");
        var limits = memory.ReadUncached(player + MaximumOffset, 8);
        var current = memory.ReadUncached(player + CurrentOffset, 8);
        var energy = ReadInt32LittleEndian(current);
        var maximum = ReadInt32LittleEndian(limits);
        var points = ReadInt32LittleEndian(current.AsSpan(4));
        Require(maximum is > 0 and <= 1000 && energy >= 0 && energy <= maximum &&
            ReadInt32LittleEndian(limits.AsSpan(4)) == 5 && points is >= 0 and <= 5, "盗贼资源读数无效。");
        return (energy, maximum, points);
    }

    internal CareResource ReadPetMana(ulong pet, WowSkillMemory memory)
    {
        // UnitPowerType and the non-player slot mapping. The array bases are resolved from the current client code.
        var powerType = memory.Read(pet + ClassOffset + 4, 1)[0];
        Require(powerType < TypesPerClass, "宠物资源类型无效。");
        return powerType == 0 ? ReadSlot(pet, memory, 0) : default;
    }

    private CareResource ReadSlot(ulong unit, WowSkillMemory memory, uint slot)
    {
        var maximum = ReadInt32LittleEndian(memory.Read(unit + MaximumOffset + slot, sizeof(int)));
        var current = ReadInt32LittleEndian(memory.Read(unit + CurrentOffset + slot, sizeof(int)));
        Require(maximum >= 0 && current >= 0 && current <= maximum, "当前与最大蓝量不一致。");
        return new(current, maximum);
    }
}
