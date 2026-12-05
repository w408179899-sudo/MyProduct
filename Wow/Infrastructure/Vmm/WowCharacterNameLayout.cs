using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowCharacterNameLayout(uint Table, uint Active, uint NameOffset, byte ActiveMask)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static WowCharacterNameLayout Resolve(Func<uint, int, byte[]> read)
    {
        const uint playerName = 0x2700216;
        var unit = Match(playerName,
            "48 8D 53 10 48 89 6C 24 20 4C 8D 0D ?? ?? ?? ?? 41 B8 0D 00 00 00 E8 ?? ?? ?? ??");
        var name = Match(0x2700290, "48 8D 43 ?? E9 ?? ?? ?? ??");
        var rootCode = RelativeTarget(playerName, unit, 23) + 0x36;
        var root = Match(rootCode, "41 B0 01 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ??");
        var entryCode = RelativeTarget(rootCode, root, 11) + 0x13;
        var entry = Match(entryCode, "48 8D 71 ?? 4C 8B C2 48 8B DA 48 8D 54 24 20 48 8B CE E8 ?? ?? ?? ?? " +
            "48 8B 44 24 20 48 85 C0 0F 95 C2 48 85 C0 74 ?? F6 80 ?? ?? ?? ?? 01 74 ?? 48 83 C0 ??");
        var hash = RelativeTarget(entryCode, entry, 19);
        Match(hash + 0x3A, "48 BE CD 8C 55 ED D7 AF 51 FF 48 89 7C 24 18 48 BF 53 EC 85 1A FE B9 CE C4");
        Match(hash + 0xB1, "48 03 C8 48 8D 43 FF 48 23 C8 49 8B 04 CA 49 8D 14 CA 48 8B CA 48 85 C0 74 ?? " +
            "0F 1F 44 00 00 4C 3B 58 08 75 ?? 4C 3B 40 10 74 ?? 48 8B C8 48 8B 00");
        return new(RelativeTarget(rootCode, root, 6) + entry[3], ReadUInt32LittleEndian(entry.AsSpan(41)),
            (uint)(entry[51] + name[3]), entry[45]);

        byte[] Match(uint address, string pattern)
        {
            var bytes = read(address, pattern.Split(' ').Length);
            Require(WowSkillSignatures.Matches(bytes, pattern), $"角色名称特征码未匹配 · RVA 0x{address:X}。");
            return bytes;
        }
    }

    internal string Read(Guid player, Func<uint, int, byte[]> relative, Func<ulong, int, byte[]> read)
    {
        const int maximumNameBytes = 49;
        var header = relative(Table, 16);
        var bucketCount = ReadUInt64LittleEndian(header);
        Require(bucketCount is > 0 and <= 1_048_576 && (bucketCount & (bucketCount - 1)) == 0, "角色名缓存桶数量无效。");
        Span<byte> guid = stackalloc byte[16];
        player.TryWriteBytes(guid);
        var low = ReadUInt64LittleEndian(guid);
        var high = ReadUInt64LittleEndian(guid[8..]);
        var bucket = Pointer(header.AsSpan(8)) + (Hash(low, high) & (bucketCount - 1)) * 8;
        var first = ReadUInt64LittleEndian(read(bucket, 8));
        var node = first;
        for (var remaining = 256; node != 0 && remaining > 0; remaining--)
        {
            Require(IsPointer(node), "角色名缓存节点指针无效。");
            var entry = read(node, 24);
            if (entry.AsSpan(8).SequenceEqual(guid))
            {
                Require((read(node + Active, 1)[0] & ActiveMask) != 0, "当前角色的名字尚未进入缓存。");
                var bytes = read(node + NameOffset, maximumNameBytes);
                var end = Array.IndexOf(bytes, (byte)0);
                Require(end > 0, "角色名字为空或缺少结束标志。");
                var name = Utf8.GetString(bytes, 0, end).Trim();
                Require(name.Length > 0 && !name.Any(char.IsControl), "角色名字无效。");
                Require(relative(Table, 16).AsSpan().SequenceEqual(header) && ReadUInt64LittleEndian(read(bucket, 8)) == first &&
                    read(node, 24).AsSpan().SequenceEqual(entry) && (read(node + Active, 1)[0] & ActiveMask) != 0 &&
                    read(node + NameOffset, maximumNameBytes).AsSpan().SequenceEqual(bytes), "角色名缓存在读取期间变化。");
                return name;
            }
            var next = ReadUInt64LittleEndian(entry);
            Require(next != node, "角色名缓存链无效。");
            node = next;
        }
        throw new InvalidDataException("当前角色的名字尚未进入缓存。");
    }

    private static ulong Hash(ulong low, ulong high) => unchecked(Mix(low + high) + Mix(low + high + high));

    private static uint RelativeTarget(uint instruction, byte[] code, int displacement)
    {
        var rva = instruction + (long)displacement + 4 + ReadInt32LittleEndian(code.AsSpan(displacement));
        Require(rva is > 0x1000 and < WowClientOffsets.ImageSize, "角色名缓存特征码的相对地址无效。");
        return (uint)rva;
    }
}
