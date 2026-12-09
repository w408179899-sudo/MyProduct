using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowPetCombatLayout(uint ActivePetsRva, uint OwnerOffset, uint TargetOffset,
    uint CombatFlagsOffset, uint InCombatMask)
{
    internal static WowPetCombatLayout Resolve(Func<uint, int, byte[]> readRelative)
    {
        const uint rosterCode = 0x2A274F4;
        var roster = Match(rosterCode,
            "48 39 1D ?? ?? ?? ?? 76 ?? 48 8B 05 ?? ?? ?? ?? 0F 10 00 0F 11 44 24 20");
        var count = (long)rosterCode + 7 + ReadInt32LittleEndian(roster.AsSpan(3));
        var rows = (long)rosterCode + 16 + ReadInt32LittleEndian(roster.AsSpan(12));
        Require(rows is > 0x1000 and < WowClientOffsets.ImageSize && count == rows + 8, "宠物 GUID 列表布局不一致。");
        var owner = Match(0x2A2756A, "48 8D 8F ?? ?? ?? ?? 41 B9 E5 5A 00 00 4C 8D 05 ?? ?? ?? ?? BA 40 00 00 00 E8");
        var target = Match(0x2E82617, "48 85 C0 74 52 0F 10 80 ?? ?? ?? ?? 0F 29 03 48 8B 43 08 48 C1 E8 3A");
        var combat = Match(0x1D07CC0, "F7 80 ?? ?? ?? ?? 00 00 08 00 74 ?? 40 0F B6 C7");
        var ownerOffset = ReadUInt32LittleEndian(owner.AsSpan(3));
        var targetOffset = ReadUInt32LittleEndian(target.AsSpan(8));
        var combatOffset = ReadUInt32LittleEndian(combat.AsSpan(2));
        Require(ownerOffset is >= 0x100 and < 0x10000 && targetOffset is >= 0x100 and < 0x10000 &&
            combatOffset is >= 0x100 and < 0x10000, "宠物对象字段偏移无效。");
        return new((uint)rows, ownerOffset, targetOffset, combatOffset, ReadUInt32LittleEndian(combat.AsSpan(6)));

        byte[] Match(uint rva, string signature)
        {
            var bytes = readRelative(rva, signature.Split(' ').Length);
            Require(WowSkillSignatures.Matches(bytes, signature),
                $"宠物战斗特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision} · RVA 0x{rva:X}。");
            return bytes;
        }
    }

    internal Guid ReadTarget(ulong unit, Func<ulong, int, byte[]> read)
    {
        var address = unit + TargetOffset;
        var target = read(address, 16);
        Require(target.Length == 16 && target.AsSpan().SequenceEqual(read(address, 16)),
            "单位战斗目标在读取期间变化。");
        return new(target);
    }
}
