using Wow.Core.Accounts;
using Wow.Core.Paths;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowHuntLayout(uint ghostOffset, byte ghostMask, uint combatFlagsOffset,
    uint dynamicFlagsOffset, byte tapDeniedMask, byte lootableMask, uint corpseRva, int corpseX, int corpseZ)
{
    private Func<uint, int, byte[]>? _read;
    private uint? _combat;
    private (uint Offset, byte Tap, byte Loot)? _flags;
    private (uint Rva, int X, int Z)? _corpse;
    internal uint GhostOffset => ghostOffset;
    internal byte GhostMask => ghostMask;
    internal uint CombatFlagsOffset => _combat ??= _read is null ? combatFlagsOffset : ResolveCombat();
    private (uint Offset, byte Tap, byte Loot) Flags => _flags ??= _read is null
        ? (dynamicFlagsOffset, tapDeniedMask, lootableMask) : ResolveFlags();
    internal uint DynamicFlagsOffset => Flags.Offset;
    internal byte TapDeniedMask => Flags.Tap;
    internal byte LootableMask => Flags.Loot;
    private (uint Rva, int X, int Z) Corpse => _corpse ??= _read is null ? (corpseRva, corpseX, corpseZ) : ResolveCorpse();
    internal uint CorpseRva => Corpse.Rva;
    internal int CorpseX => Corpse.X;
    internal int CorpseZ => Corpse.Z;

    internal static WowHuntLayout Resolve(Func<uint, int, byte[]> readRelative)
    {
        var ghost = Match(readRelative, 0x1E3D364, "F6 84 8E ?? ?? ?? ?? 40 74 ?? F6 80 ?? ?? ?? ?? 10 74 ?? 40 0F B6 C7");
        return new(ReadUInt32LittleEndian(ghost.AsSpan(12)), ghost[16], 0, 0, 0, 0, 0, 0, 0) { _read = readRelative };
    }

    private uint ResolveCombat()
    {
        var unit = Match(_read!, 0x1E0AAFB, "48 85 C0 74 ?? F7 80 ?? ?? ?? ?? 00 00 08 00 74 ?? 40 0F B6 C7");
        return ReadUInt32LittleEndian(unit.AsSpan(7));
    }

    private (uint, byte, byte) ResolveFlags()
    {
        var tap = Match(_read!, 0x1E482DB, "48 85 C0 74 ?? F6 80 ?? ?? ?? ?? 10 74 ?? 40 0F B6 C7");
        var loot = Match(_read!, 0x276074D, "F6 81 ?? ?? ?? ?? 04 74 ?? B8 01 00 00 00 C3");
        var offset = ReadUInt32LittleEndian(tap.AsSpan(7));
        Require(offset == ReadUInt32LittleEndian(loot.AsSpan(2)), "挂机动态标志布局未通过校验。");
        return (offset, tap[11], loot[6]);
    }

    private (uint, int, int) ResolveCorpse()
    {
        const uint corpseCode = 0x10F4C53;
        const uint corpseCoordinatesCode = 0x28E8686;
        var corpse = Match(_read!, corpseCode, "48 8D 0D ?? ?? ?? ?? F3 0F 7F 45 E7 E8 ?? ?? ?? ?? F3 0F 10 6D 97");
        var coordinates = Match(_read!, corpseCoordinatesCode, "F2 0F 10 43 ?? F2 0F 11 07 8B 43 ?? 89 47 08 E9");
        var record = (long)corpseCode + 7 + ReadInt32LittleEndian(corpse.AsSpan(3));
        var coordinatesFunction = (long)corpseCode + 17 + ReadInt32LittleEndian(corpse.AsSpan(13));
        Require(record is > 0x1000 and < WowClientOffsets.ImageSize &&
            coordinatesFunction + 0x306 == corpseCoordinatesCode && coordinates[11] == coordinates[4] + 8,
            "尸体坐标布局未通过校验。");
        return ((uint)record, coordinates[4], coordinates[11]);
    }

    private static byte[] Match(Func<uint, int, byte[]> read, uint address, string signature)
    {
        var bytes = read(address, signature.Split(' ').Length);
        Require(WowSkillSignatures.Matches(bytes, signature),
            $"挂机特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision} · RVA 0x{address:X}。");
        return bytes;
    }

    internal RoutePosition? ReadCorpse(Func<uint, int, byte[]> readRelative)
    {
        var record = readRelative(CorpseRva, CorpseZ + 4);
        var map = ReadUInt32LittleEndian(record);
        // A transport-relative record can't be sent to the world-coordinate path follower.
        if (map == uint.MaxValue || record.AsSpan(0x28, 16).ContainsAnyExcept((byte)0)) return null;
        var point = ReadPoint(record.AsSpan(CorpseX));
        return point is { X: 0, Y: 0, Z: 0 } ? null : new(map, point, DateTimeOffset.UtcNow);
    }

    internal static HuntRoutePoint ReadPoint(ReadOnlySpan<byte> coordinates)
    {
        return new(Valid(ReadSingleLittleEndian(coordinates)), Valid(ReadSingleLittleEndian(coordinates[4..])),
            Valid(ReadSingleLittleEndian(coordinates[8..])));

        static decimal Valid(float value)
        {
            Require(float.IsFinite(value) && Math.Abs(value) <= 1_000_000f, "挂机世界坐标非法。");
            return (decimal)value;
        }
    }
}
