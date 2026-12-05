using Wow.Core.Localization;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowMonsterLayout(uint ObjectManagerRva, uint TypeTableRva, uint HealthOffset,
    uint MaxHealthOffset, uint DeathFlagsOffset, uint DeadMask, uint NpcFlagsOffset)
{
    public static WowMonsterLayout Resolve(ulong module, Func<ulong, int, byte[]> read)
    {
        var header = read(module, 0x1000).AsSpan();
        var pe = ReadInt32LittleEndian(header[0x3C..]);
        if (!header[..2].SequenceEqual("MZ"u8) || pe is < 0x40 or > 0xF00 ||
            !header.Slice(pe, 4).SequenceEqual("PE\0\0"u8) ||
            ReadUInt32LittleEndian(header[(pe + 8)..]) != WowClientOffsets.TimeDateStamp ||
            ReadUInt32LittleEndian(header[(pe + 80)..]) != WowClientOffsets.ImageSize)
            throw new InvalidOperationException(UiText.Format("怪物读取当前支持 {0}，请核对游戏版本。", WowClientOffsets.Current.SourceBuild));

        var manager = Match("对象管理器");
        var typeTable = Match("怪物遍历");
        var life = Match("怪物血量和存活");
        var maximum = Match("怪物最大血量");
        var npcFlags = Match("NPC通用功能标志");
        var layout = new WowMonsterLayout(Target(manager, 10), Target(typeTable, 6),
            ReadUInt32LittleEndian(life.Bytes.AsSpan(8)), ReadUInt32LittleEndian(maximum.Bytes.AsSpan(3)),
            ReadUInt32LittleEndian(life.Bytes.AsSpan(16)), ReadUInt32LittleEndian(life.Bytes.AsSpan(20)),
            ReadUInt32LittleEndian(npcFlags.Bytes.AsSpan(2)));
        if (layout.MaxHealthOffset != layout.HealthOffset + 8)
            throw new InvalidDataException("怪物生命字段间距无效。");
        return layout;

        (uint Rva, byte[] Bytes) Match(string name)
        {
            var definition = WowClientOffsets.Current.CodeSignatures.Single(signature => signature.Name == name);
            var pattern = definition.Pattern.Split(' ');
            var bytes = read(module + definition.MatchRva, pattern.Length);
            for (var index = 0; index < bytes.Length; index++)
                if (pattern[index] != "??" && bytes[index] != Convert.ToByte(pattern[index], 16))
                    throw new InvalidDataException($"怪物读取特征码不匹配 · {name}。");
            return (definition.MatchRva, bytes);
        }

        static uint Target((uint Rva, byte[] Bytes) match, int displacement)
        {
            var target = (long)match.Rva + displacement + sizeof(int) +
                ReadInt32LittleEndian(match.Bytes.AsSpan(displacement));
            return target is >= 0x1000 and < WowClientOffsets.ImageSize
                ? (uint)target : throw new InvalidDataException("怪物读取全局地址超出模块。");
        }
    }
}
