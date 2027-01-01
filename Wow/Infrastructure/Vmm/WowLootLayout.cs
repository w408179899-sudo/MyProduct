using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowCorpseLayout(uint UnitFlags, uint UnitFlags3, uint DynamicFlags, uint SkinFlag,
    uint SkinBlockedFlag, byte SkinReadyFlag)
{
    internal static WowCorpseLayout Resolve(Func<uint, int, byte[]> read)
    {
        const string signature = "F7 81 ?? ?? ?? ?? 00 00 00 04 74 ?? F7 81 ?? ?? ?? ?? 00 00 02 00 75 ?? F6 81 ?? ?? ?? ?? 40 74 ?? B0 01 C3";
        var skin = read(0x2795820, signature.Split(' ').Length);
        Require(WowSkillSignatures.Matches(skin, signature),
            $"剥皮特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision}。");
        return new(ReadUInt32LittleEndian(skin.AsSpan(2)), ReadUInt32LittleEndian(skin.AsSpan(14)),
            ReadUInt32LittleEndian(skin.AsSpan(26)), ReadUInt32LittleEndian(skin.AsSpan(6)),
            ReadUInt32LittleEndian(skin.AsSpan(18)), skin[30]);
    }
}

internal sealed record WowLootLayout(uint SoftInteract, uint Sources, uint SourceSelector, uint Slots, uint SlotSelector,
    WowCorpseLayout Corpse)
{
    internal static WowLootLayout Resolve(Func<uint, int, byte[]> read, WowCorpseLayout? corpse = null, uint? soft = null)
    {
        var softId = soft ?? ResolveSoftInteract(read);
        const uint sourceCode = 0x2B3FA92;
        const uint slotCode = 0x2B40834;
        var source = Match(sourceCode, "48 8B 05 ?? ?? ?? ?? 0F B6 FA 4C 8B C9 83 F8 FF 75 ?? 4C 8B 05 ?? ?? ?? ?? 8B 05 ?? ?? ?? ?? EB ?? 4C 8D 05 ?? ?? ?? ?? 8B C0 48 6B C8 78");
        var slot = Match(slotCode, "48 8B 05 ?? ?? ?? ?? 83 F8 FF 0F 44 05 ?? ?? ?? ?? 66 0F 6E C8");
        var sources = Rip(sourceCode, source, 27);
        var slots = Rip(slotCode, slot, 13);
        var sourceSelector = Rip(sourceCode, source, 3);
        var slotSelector = Rip(slotCode, slot, 3);
        Require(Rip(sourceCode, source, 21) == sources + 8 && Rip(sourceCode, source, 36) == sources &&
            sourceSelector == sources + 16 * 0x78 && slotSelector == slots + 16 * 0xC0,
            "拾取容器布局未通过校验。");
        return new(softId, sources, sourceSelector, slots, slotSelector, corpse ?? WowCorpseLayout.Resolve(read));

        byte[] Match(uint address, string signature)
        {
            var bytes = read(address, signature.Split(' ').Length);
            Require(WowSkillSignatures.Matches(bytes, signature),
                $"拾取特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision} · RVA 0x{address:X}。");
            return bytes;
        }
    }

    internal static uint ResolveSoftInteract(Func<uint, int, byte[]> read)
    {
        const uint softCode = 0x2FAF890;
        const string signature = "48 8B 0D ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 49 3B CC";
        var soft = read(softCode, signature.Split(' ').Length);
        Require(WowSkillSignatures.Matches(soft, signature), "软交互特征码未通过校验。");
        var id = Rip(softCode, soft, 3);
        Require(Rip(softCode, soft, 10) == id + 8, "软交互目标布局未通过校验。");
        return id;
    }

    internal static uint RemainingItem(ReadOnlySpan<byte> slots) =>
        slots.Length % 0xC0 == 0 ? RemainingItem(slots, slots.Length / 0xC0) : 0;

    private static uint RemainingItem(ReadOnlySpan<byte> slots, int count)
    {
        uint remaining = 0;
        for (var i = 0; i < count; i++)
        {
            var row = slots.Slice(i * 0xC0, 20);
            if (row[0] != 0 || row[1] != 0) return 0;
            var entry = ReadUInt32LittleEndian(row[0x10..]);
            var quantity = ReadUInt32LittleEndian(row[4..]);
            if (entry == 0 && quantity == 0) continue;
            if (entry == 0 || quantity == 0 || remaining != 0 && remaining != entry) return 0;
            remaining = entry;
        }
        return remaining;
    }

    internal (bool Open, bool OwnSource, uint Remaining) ReadWindow(WowSkillMemory memory, Guid id,
        bool checkRemaining = true)
    {
        var (sources, count) = ReadArray(Sources, SourceSelector, 0x78, 16, 16);
        if (count == 0)
            return (ReadArray(Slots, SlotSelector, 0xC0, 0, 0).Count != 0, false, 0);

        for (var i = 0; i < count; i++)
        {
            if (new Guid(sources.AsSpan(i * 0x78, 16)) != id) continue;
            if (!checkRemaining || count != 1) return (true, true, 0);
            var slots = ReadArray(Slots, SlotSelector, 0xC0, 0, 20);
            return (true, true, RemainingItem(slots.Rows, slots.Count));
        }
        return (true, false, 0);

        // One contiguous read, bounded by the first and last fields actually used.
        (byte[] Rows, int Count) ReadArray(uint inline, uint selector, int stride, uint offset, int width)
        {
            var state = memory.Relative(selector, 4);
            var raw = ReadUInt32LittleEndian(state);
            var heap = raw == uint.MaxValue ? memory.Relative(inline, 16) : null;
            var length = heap is null ? BoundedCount(raw, 16) : BoundedCount(ReadUInt32LittleEndian(heap), 256);
            byte[] rows = [];
            if (length > 0 && width > 0)
            {
                var address = heap is null ? memory.ModuleAddress(inline) : Pointer(heap.AsSpan(8));
                rows = memory.Read(address + offset, (length - 1) * stride + width);
            }
            if (heap is not null)
                Require(memory.Relative(inline, 16).AsSpan().SequenceEqual(heap), "拾取动态数组在读取期间变化。");
            Require(memory.Relative(selector, 4).AsSpan().SequenceEqual(state), "拾取数组在读取期间变化。");
            return (rows, length);
        }
    }

    private static uint Rip(uint code, byte[] bytes, int displacement)
    {
        var address = (long)code + displacement + 4 + ReadInt32LittleEndian(bytes.AsSpan(displacement));
        Require(address is > 0x1000 and < WowClientOffsets.ImageSize, "拾取数据地址超出客户端模块。");
        return (uint)address;
    }
}
