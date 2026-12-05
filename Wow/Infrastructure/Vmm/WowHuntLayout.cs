using Wow.Core.Accounts;
using Wow.Core.Paths;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowHuntLayout(uint GhostOffset, byte GhostMask, uint CombatFlagsOffset,
    uint DynamicFlagsOffset, byte TapDeniedMask, byte LootableMask, uint CorpseRva, int CorpseX, int CorpseZ)
{
    // UnitIsGhost, UnitIsTapDenied, corpse lootability and C_Map.GetCorpseMapPosition.
    internal static WowHuntLayout Resolve(Func<uint, int, byte[]> readRelative)
    {
        var ghost = Match(0x1DCF134, "F6 84 8E ?? ?? ?? ?? 40 74 ?? F6 80 ?? ?? ?? ?? 10 74 ?? 40 0F B6 C7");
        var unit = Match(0x1D9DB9B, "48 85 C0 74 ?? F7 80 ?? ?? ?? ?? 00 00 08 00 74 ?? 40 0F B6 C7");
        var tap = Match(0x1DD9D1B, "48 85 C0 74 ?? F6 80 ?? ?? ?? ?? 10 74 ?? 40 0F B6 C7");
        var loot = Match(0x26E922D, "F6 81 ?? ?? ?? ?? 04 74 ?? B8 01 00 00 00 C3");
        const uint corpseCode = 0x10C4CF3;
        const uint corpseCoordinatesCode = 0x2871876;
        var corpse = Match(corpseCode, "48 8D 0D ?? ?? ?? ?? F3 0F 7F 45 E7 E8 ?? ?? ?? ?? F3 0F 10 6D 97");
        var coordinates = Match(corpseCoordinatesCode, "F2 0F 10 43 ?? F2 0F 11 07 8B 43 ?? 89 47 08 E9");
        var record = (long)corpseCode + 7 + ReadInt32LittleEndian(corpse.AsSpan(3));
        var coordinatesFunction = (long)corpseCode + 17 + ReadInt32LittleEndian(corpse.AsSpan(13));
        Require(ReadUInt32LittleEndian(tap.AsSpan(7)) == ReadUInt32LittleEndian(loot.AsSpan(2)) &&
            record is > 0x1000 and < WowClientOffsets.ImageSize &&
            coordinatesFunction + 0x306 == corpseCoordinatesCode && coordinates[11] == coordinates[4] + 8,
            "挂机字段布局未通过校验。");
        return new(ReadUInt32LittleEndian(ghost.AsSpan(12)), ghost[16], ReadUInt32LittleEndian(unit.AsSpan(7)),
            ReadUInt32LittleEndian(tap.AsSpan(7)), tap[11], loot[6], (uint)record, coordinates[4], coordinates[11]);

        byte[] Match(uint address, string signature)
        {
            var pattern = signature.Split(' ');
            var bytes = readRelative(address, pattern.Length);
            Require(bytes.Length == pattern.Length, "挂机特征码读取长度不匹配。");
            for (var i = 0; i < pattern.Length; i++)
                Require(pattern[i] == "??" || Convert.ToByte(pattern[i], 16) == bytes[i],
                    $"挂机特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision} · RVA 0x{address:X}。");
            return bytes;
        }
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
