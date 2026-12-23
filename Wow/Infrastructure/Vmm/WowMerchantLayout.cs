using Wow.Core.Inventory;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record MerchantArrowOffer(uint EntryId, int Copper, int Stock);

internal sealed class MerchantGoodsItemReadException(uint entryId, int row, Exception inner) : IOException(inner.Message, inner)
{
    internal uint EntryId { get; } = entryId;
    internal int Row { get; } = row;
}

internal sealed record WowMerchantLayout(uint Goods, uint EnabledOffset, byte EnabledMask)
{
    private const int RowSize = 0x98;

    internal static WowMerchantLayout Resolve(Func<uint, int, byte[]> read)
    {
        const uint vector = 0x2DE1180;
        var code = Match(vector, "48 39 1D ?? ?? ?? ?? 76 ?? 48 8B C3 0F 1F 40 00 48 69 C8 98 00 00 00 48 03 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 84 C0 75 ?? FF 05 ?? ?? ?? ??");
        var goods = Rip(0x1A);
        Require(Rip(3) == goods + 8 && Rip(0x29) == goods + 0x18, "商人货物表指针和计数不匹配。");
        Match(0x2DE2673, "48 85 C0 74 DE 83 78 0C 01 75 D8 8B 50 28 85 D2 74 D1");
        Match(0x2DE03CD, "45 8B 66 10 4C 8B E8 48 89 7C 24 78");
        Match(0x2DE05CC, "49 8B 0E 0F 57 C0 48 85 C9");
        Match(0x2DE0602, "41 8B 46 14 89 86 B4 00 00 00 41 8B 56 18 E8 ?? ?? ?? ??");
        var (enabledOffset, enabledMask) = ResolveButtonEnabled(read);
        return new(goods, enabledOffset, enabledMask);

        uint Rip(int displacement) => checked((uint)((long)vector + displacement + 4 + ReadInt32LittleEndian(code.AsSpan(displacement))));

        byte[] Match(uint rva, string pattern)
        {
            var parts = pattern.Split(' ');
            var bytes = read(rva, parts.Length);
            for (var i = 0; i < parts.Length; i++)
                Require(parts[i] == "??" || bytes[i] == Convert.ToByte(parts[i], 16),
                    $"商人特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision} ({rva:X})。");
            return bytes;
        }
    }

    internal static (uint Offset, byte Mask) ResolveButtonEnabled(Func<uint, int, byte[]> read)
    {
        var signature = Convert.FromHexString("488B5D40F683580200000F0F954530");
        var code = read(0xB4144C, signature.Length);
        Require(code.AsSpan().SequenceEqual(signature), $"按钮启用状态特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision}。");
        return (ReadUInt32LittleEndian(code.AsSpan(6)), code[10]);
    }

    internal MerchantArrowOffer[] ReadArrowOffers(WowSkillMemory memory, WowInventoryCatalog? catalog)
    {
        var header = memory.Relative(Goods, 0x20);
        var count = BoundedCount(ReadUInt64LittleEndian(header.AsSpan(8)), 1000);
        Require((ulong)count <= ReadUInt64LittleEndian(header.AsSpan(16)) &&
            ReadUInt32LittleEndian(header.AsSpan(24)) <= (uint)count, "商人货物表计数无效。");
        var pointer = count == 0 ? 0 : Pointer(header);
        var rows = memory.Read(pointer, count * RowSize);
        var offers = DecodeArrowOffers(rows, catalog is null ? null : catalog.Kind);
        Require(memory.Relative(Goods, header.Length).AsSpan().SequenceEqual(header) &&
            memory.Read(pointer, rows.Length).AsSpan().SequenceEqual(rows), "商人货物表在读取期间变化。");
        catalog?.Validate();
        return offers;
    }

    internal static MerchantArrowOffer[] DecodeArrowOffers(ReadOnlySpan<byte> rows, Func<uint, (uint Class, uint Subclass)>? itemKind)
    {
        Require(rows.Length % RowSize == 0, "商人货物表行不完整。");
        List<MerchantArrowOffer> offers = [];
        for (var offset = 0; offset < rows.Length; offset += RowSize)
        {
            var row = rows.Slice(offset, RowSize);
            if (ReadUInt32LittleEndian(row[0x0C..]) != 1 ||
                ReadUInt32LittleEndian(row[0x18..]) != 0) continue;
            var id = ReadUInt32LittleEndian(row[0x28..]);
            var price = ReadUInt64LittleEndian(row);
            var stock = ReadInt32LittleEndian(row[0x14..]);
            var quantity = ReadUInt32LittleEndian(row[0x10..]);
            if (itemKind is null)
            {
                if (id != 7005) continue;
                if (quantity == 1 && price <= int.MaxValue && (stock == -1 || stock > 0))
                    offers.Add(new(id, (int)price, stock));
                continue;
            }
            if (quantity != QuiverArrowStock.StackSize) continue;
            if (id == 0 || price > int.MaxValue || stock != -1 && stock < QuiverArrowStock.StackSize) continue;
            try
            {
                if (itemKind(id) == (6u, id == QuiverArrowStock.LightShot ? 3u : 2u)) offers.Add(new(id, (int)price, stock));
            }
            catch (Exception error) when (IsReadIssue(error))
            {
                throw new MerchantGoodsItemReadException(id, offset / RowSize + 1, error);
            }
        }
        return offers.Distinct().ToArray();
    }
}
