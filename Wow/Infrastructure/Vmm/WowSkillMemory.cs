using System.Text;
using Vmmsharp;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowSkillMemory(ulong module, IWowSkillLayout layout, Func<ulong, int, byte[]> capture,
    Func<ulong, int, byte[]>? captureUncached = null)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal IWowSkillLayout Layout { get; } = layout;
    internal UiFlagDiagnostics? UiDiagnostics { get; init; }
    internal ulong ModuleAddress(uint rva) => module + rva;
    internal byte[] Relative(uint rva, int length) => Read(ModuleAddress(rva), length);
    internal ulong UInt64(ulong address) => ReadUInt64LittleEndian(Read(address, 8));

    internal byte[] Read(ulong address, int length) => Read(address, length, capture);
    internal byte[] ReadUncached(ulong address, int length) => Read(address, length, captureUncached ?? capture);

    private static byte[] Read(ulong address, int length, Func<ulong, int, byte[]> read)
    {
        if (length == 0) return [];
        Require(IsPointer(address) && length is > 0 and <= 16 * 1024 * 1024, "技能读取地址或长度无效。");
        var bytes = read(address, length);
        Require(bytes.Length == length, "技能读取数据不完整。");
        return bytes;
    }

    internal string String(ulong address, int maximum)
    {
        Span<byte> bytes = stackalloc byte[maximum];
        var count = 0;
        while (count < maximum)
        {
            var start = address + (uint)count;
            var size = Math.Min(maximum - count, (int)(0x1000 - (start & 0xFFF)));
            var chunk = Read(start, size);
            var end = Array.IndexOf(chunk, (byte)0);
            chunk.AsSpan(0, end < 0 ? size : end).CopyTo(bytes[count..]);
            if (end >= 0) return Utf8.GetString(bytes[..(count + end)]);
            count += size;
        }
        throw new InvalidDataException("技能文字超出读取边界。");
    }

    internal static ulong Pointer(ReadOnlySpan<byte> bytes)
    {
        var pointer = ReadUInt64LittleEndian(bytes);
        Require(IsPointer(pointer), "技能读取指针无效。");
        return pointer;
    }

    internal static bool IsPointer(ulong value) => value is >= 0x10000 and < 0x800000000000;

    internal static int BoundedCount(ulong count, int limit)
    {
        Require(count <= (uint)limit, "技能读取容器数量超出上限。");
        return (int)count;
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    internal static bool IsReadIssue(Exception error) =>
        error is IOException or InvalidDataException or VmmException or DecoderFallbackException;

    internal static ulong Mix(ulong id)
    {
        id = (id ^ (id >> 33)) * 0xff51afd7ed558ccd;
        id = (id ^ (id >> 33)) * 0xc4ceb9fe1a85ec53;
        return id ^ (id >> 33);
    }
}
