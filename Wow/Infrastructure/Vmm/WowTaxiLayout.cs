using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowTaxiLayout(uint FlightOffset, uint FlightMask, uint NpcOffset, uint NpcMask)
{
    internal static WowTaxiLayout Resolve(Func<uint, int, byte[]> read)
    {
        var signatures = WowClientOffsets.Current.CodeSignatures;
        var flight = Match("出租飞行状态");
        var npc = Match("飞行管理员");
        return new(ReadUInt32LittleEndian(flight.AsSpan(7)), ReadUInt32LittleEndian(flight.AsSpan(11)),
            ReadUInt32LittleEndian(npc.AsSpan(2)), ReadUInt32LittleEndian(npc.AsSpan(6)));

        byte[] Match(string name)
        {
            var signature = signatures.Single(item => item.Name == name);
            var bytes = read(signature.MatchRva, signature.Pattern.Split(' ').Length);
            Require(WowSkillSignatures.Matches(bytes, signature.Pattern), $"出租飞行特征码不匹配 · {name}。");
            return bytes;
        }
    }
}
