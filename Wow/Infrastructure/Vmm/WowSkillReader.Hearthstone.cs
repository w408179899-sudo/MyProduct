using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillReader : IWowHearthstoneBindingSource, IWowHearthstoneCooldownSource
{
    public SkillObservation<HearthstoneCooldown> ObserveHearthstoneCooldown(SkillGameSession session, CancellationToken token)
    {
        var rows = ReadCooldowns(token);
        var tick = ReadUInt32LittleEndian(_memory.Relative(_memory.Layout.GameClock, 4));
        return new(new(session, tick, rows), true);
    }

    public SkillObservation<HearthstoneBinding> ObserveHearthstoneBinding(SkillGameSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var binding = ReadHearthstoneBinding(session, _memory.Relative,
            (rva, size) => ReadUncached(_memory.ModuleAddress(rva), size, "hearthstone_binding"));
        return new(binding, true);
    }

    internal static HearthstoneBinding ReadHearthstoneBinding(SkillGameSession session, Func<uint, int, byte[]> read,
        Func<uint, int, byte[]> verify)
    {
        // The client's bind-area name lookup passes the last field of this record to AreaTable.
        const uint areaLookup = 0x2FCFE60;
        const string signature = "48 83 EC 38 8B 15 ?? ?? ?? ?? 4C 8D 4C 24 40 45 33 C0 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ??";
        const int areaOffset = 0x14;
        const int recordSize = 0x18;
        var code = read(areaLookup, signature.Split(' ').Length);
        Require(WowSkillSignatures.Matches(code, signature), "炉石绑定区域特征码不匹配。");
        var start = (long)areaLookup + 10 + ReadInt32LittleEndian(code.AsSpan(6)) - areaOffset;
        Require(start >= 0x1000 && start + recordSize <= WowClientOffsets.ImageSize, "炉石绑定记录地址超出客户端模块。");
        var bytes = read((uint)start, recordSize);
        Require(bytes.Length == recordSize && bytes.AsSpan().SequenceEqual(verify((uint)start, recordSize)),
            "炉石绑定记录在读取期间无法核实。");
        var map = ReadUInt32LittleEndian(bytes);
        var x = ReadSingleLittleEndian(bytes.AsSpan(8));
        var y = ReadSingleLittleEndian(bytes.AsSpan(12));
        var z = ReadSingleLittleEndian(bytes.AsSpan(16));
        var area = ReadUInt32LittleEndian(bytes.AsSpan(areaOffset));
        Require(map <= int.MaxValue && area is > 0 and <= int.MaxValue &&
            ValidCoordinate(x) && ValidCoordinate(y) && ValidCoordinate(z), "炉石绑定地图、区域或坐标无效。");
        return new(session, map, new((decimal)x, (decimal)y, (decimal)z), area);
    }

    private static bool ValidCoordinate(float value) => float.IsFinite(value) && Math.Abs(value) <= 1_000_000;
}
