using Wow.Core.Accounts;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowMonsterRankLayout(uint TemplateOffset, uint OverrideOffset, uint RankOffset)
{
    internal static WowMonsterRankLayout Resolve(Func<uint, int, byte[]> read)
    {
        // 71139 UnitClassification calls this reader for ordinary Units, then indexes the name table by its result.
        var entry = Match(0x27746BF, "488B8120010000488BD94885C00F842701000083B9AC1E0000000F851A010000");
        var fallback = Match(0x27747DB, "488B83200100000FB68080000000");
        var template = ReadUInt32LittleEndian(entry.AsSpan(3));
        Require(template == ReadUInt32LittleEndian(fallback.AsSpan(3)), "怪物分类的模板指针不一致。");
        return new(template, ReadUInt32LittleEndian(entry.AsSpan(21)), ReadUInt32LittleEndian(fallback.AsSpan(10)));

        byte[] Match(uint rva, string hex)
        {
            var signature = Convert.FromHexString(hex);
            var actual = read(rva, signature.Length);
            Require(actual.AsSpan().SequenceEqual(signature), "怪物分类特征码未匹配 71139。");
            return actual;
        }
    }

    internal MonsterRank? Read(ulong unit, ulong template, Func<ulong, int, byte[]> read)
    {
        var special = read(unit + OverrideOffset, 4);
        var raw = read(template + RankOffset, 1)[0];
        Require(ReadUInt64LittleEndian(read(unit + TemplateOffset, 8)) == template &&
            read(unit + OverrideOffset, 4).AsSpan().SequenceEqual(special), "读取怪物分类时模板或覆盖状态发生变化。");
        if (ReadUInt32LittleEndian(special) != 0) return MonsterRank.Normal;
        // Instance difficulty may reduce rare elite to elite or rare to normal. Neither changes elite avoidance.
        return raw <= (byte)MonsterRank.Minus ? (MonsterRank)raw : null;
    }
}
