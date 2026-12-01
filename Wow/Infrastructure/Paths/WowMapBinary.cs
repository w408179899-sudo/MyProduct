using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Wow.Core.Localization;

namespace Wow.Infrastructure.Paths;

internal static class WowMapBinary
{
    public static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> bytes, int offset, int count)
    {
        if (offset < 0 || count < 0 || offset > bytes.Length || count > bytes.Length - offset)
            throw new InvalidDataException("客户端地图块的偏移或长度无效。");
        return bytes.Slice(offset, count);
    }

    public static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(Slice(bytes, offset, 4));
    public static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(Slice(bytes, offset, 2));
    public static float Float(ReadOnlySpan<byte> bytes, int offset) => BitConverter.UInt32BitsToSingle(U32(bytes, offset));
    public static Vector3 Vector(ReadOnlySpan<byte> bytes, int offset) =>
        new(Float(bytes, offset), Float(bytes, offset + 4), Float(bytes, offset + 8));

    public static Dictionary<string, ReadOnlyMemory<byte>> ReadChunks(ReadOnlyMemory<byte> bytes, int start = 0)
    {
        var result = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        foreach (var (kind, contents) in Chunks(bytes, start))
            if (kind != "MCNK") result.TryAdd(kind, contents);
        return result;
    }

    public static IEnumerable<(string Kind, ReadOnlyMemory<byte> Contents)> Chunks(ReadOnlyMemory<byte> bytes, int start = 0)
    {
        for (var offset = start; offset < bytes.Length;)
        {
            var kind = ReadChunkKind(bytes.Span, offset);
            var length = checked((int)U32(bytes.Span, offset + 4));
            offset += 8;
            if (length > bytes.Length - offset)
                throw new InvalidDataException(UiText.Format("客户端地图块 {0} 数据不完整。", kind));
            yield return (kind, bytes.Slice(offset, length));
            offset += length;
        }
    }

    public static ReadOnlyMemory<byte> Required(this Dictionary<string, ReadOnlyMemory<byte>> chunks, string kind) =>
        chunks.TryGetValue(kind, out var bytes) ? bytes : throw new InvalidDataException(UiText.Format("客户端文件缺少 {0} 地图块。", kind));

    private static string ReadChunkKind(ReadOnlySpan<byte> bytes, int offset)
    {
        Span<byte> name = stackalloc byte[4];
        Slice(bytes, offset, 4).CopyTo(name);
        name.Reverse();
        return Encoding.ASCII.GetString(name);
    }
}
