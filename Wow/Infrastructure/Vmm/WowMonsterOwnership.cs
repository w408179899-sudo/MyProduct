using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct WowMonsterOwnership(Guid Controller, Guid LinkedOwner, Guid Owner)
{
    private const uint ControllerOffset = 0x1D68;
    private const int GuidSize = 16;
    internal const uint OwnerOffset = ControllerOffset + 2 * GuidSize;

    internal bool IsWild => this == default;
    internal bool IsNpcSummon => Controller == Guid.Empty && IsCreature(Owner) &&
        (LinkedOwner == Guid.Empty || IsCreature(LinkedOwner));

    internal static WowMonsterOwnership Read(ulong unit, Func<ulong, int, byte[]> read)
    {
        var fields = read(unit + ControllerOffset, 3 * GuidSize).AsSpan();
        Require(fields.Length == 3 * GuidSize, "怪物归属字段读取不完整。");
        // The 71346 Unit OwnerGUID signature identifies the last GUID at Unit+0x1D88.
        return new(new(fields[..GuidSize]), new(fields.Slice(GuidSize, GuidSize)), new(fields[(2 * GuidSize)..]));
    }

    private static bool IsCreature(Guid guid)
    {
        Span<byte> bytes = stackalloc byte[GuidSize];
        guid.TryWriteBytes(bytes);
        var high = ReadUInt64LittleEndian(bytes[8..]);
        return high >> 58 == 8 && ((high >> 6) & 0x7FFFFF) != 0;
    }
}
