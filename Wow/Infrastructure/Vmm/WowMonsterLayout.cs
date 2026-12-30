using Wow.Core.Localization;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Infrastructure.Vmm;

internal interface IUnitLayout
{
    uint ObjectManagerRva { get; }
    uint TypeTableRva { get; }
    uint HealthOffset { get; }
    uint MaxHealthOffset { get; }
    uint DeathFlagsOffset { get; }
    uint DeadMask { get; }
    uint NpcFlagsOffset { get; }
}

internal sealed record WowMonsterLayout(uint ObjectManagerRva, uint TypeTableRva, uint HealthOffset,
    uint MaxHealthOffset, uint DeathFlagsOffset, uint DeadMask, uint NpcFlagsOffset) : IUnitLayout
{
    public static WowMonsterLayout Resolve(ulong module, Func<ulong, int, byte[]> read)
    {
        var fields = Bind(module, read);
        return new(fields.ObjectManagerRva, fields.TypeTableRva, fields.HealthOffset, fields.MaxHealthOffset,
            fields.DeathFlagsOffset, fields.DeadMask, fields.NpcFlagsOffset);
    }

    internal static IUnitLayout Bind(ulong module, Func<ulong, int, byte[]> read)
    {
        var header = read(module, 0x1000).AsSpan();
        if (header.Length != 0x1000) throw new IOException("客户端版本头读取不完整。");
        var pe = ReadInt32LittleEndian(header[0x3C..]);
        if (!header[..2].SequenceEqual("MZ"u8) || pe is < 0x40 or > 0xF00 ||
            !header.Slice(pe, 4).SequenceEqual("PE\0\0"u8) ||
            ReadUInt32LittleEndian(header[(pe + 8)..]) != WowClientOffsets.TimeDateStamp ||
            ReadUInt32LittleEndian(header[(pe + 80)..]) != WowClientOffsets.ImageSize)
            throw new InvalidOperationException(UiText.Format("怪物读取当前支持 {0}，请核对游戏版本。", WowClientOffsets.Current.SourceBuild));

        return new Fields(module, read);
    }

    private sealed class Fields(ulong module, Func<ulong, int, byte[]> read) : IUnitLayout
    {
        private uint? _manager, _types, _npc;
        private (uint Health, uint Maximum, uint Death, uint Mask)? _life;
        public uint ObjectManagerRva => _manager ??= Target(Match("对象管理器"), 10);
        public uint TypeTableRva => _types ??= Target(Match("怪物遍历"), 6);
        public uint NpcFlagsOffset => _npc ??= ReadUInt32LittleEndian(Match("NPC通用功能标志").Bytes.AsSpan(2));
        public uint HealthOffset => Life.Health;
        public uint MaxHealthOffset => Life.Maximum;
        public uint DeathFlagsOffset => Life.Death;
        public uint DeadMask => Life.Mask;
        private (uint Health, uint Maximum, uint Death, uint Mask) Life => _life ??= ResolveLife();

        private (uint, uint, uint, uint) ResolveLife()
        {
            var life = Match("怪物血量和存活").Bytes;
            var health = ReadUInt32LittleEndian(life.AsSpan(8));
            var maximum = ReadUInt32LittleEndian(Match("怪物最大血量").Bytes.AsSpan(3));
            if (maximum != health + 8) throw new InvalidDataException("怪物生命字段间距无效。");
            return (health, maximum, ReadUInt32LittleEndian(life.AsSpan(16)), ReadUInt32LittleEndian(life.AsSpan(20)));
        }

        (uint Rva, byte[] Bytes) Match(string name)
        {
            var definition = WowClientOffsets.Current.CodeSignatures.Single(signature => signature.Name == name);
            var pattern = definition.Pattern.Split(' ');
            var bytes = read(module + definition.MatchRva, pattern.Length);
            if (bytes.Length != pattern.Length) throw new IOException("怪物特征码读取不完整。");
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
