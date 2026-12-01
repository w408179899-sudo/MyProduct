using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record WowUnitLevelLayout(uint BaseOffset, uint OverrideOffset)
{
    internal static WowUnitLevelLayout Resolve(Func<uint, int, byte[]> read)
    {
        var getter = WowClientOffsets.Current.CodeSignatures.Single(signature => signature.Name == "等级");
        var fallback = WowClientOffsets.Current.CodeSignatures.Single(signature => signature.Name == "单位等级覆盖及原始等级");
        var getterBytes = Match(getter);
        var fallbackBytes = Match(fallback);
        var levelOverride = ReadUInt32LittleEndian(fallbackBytes.AsSpan(2));
        var baseLevel = ReadUInt32LittleEndian(fallbackBytes.AsSpan(12));
        Require(levelOverride == ReadUInt32LittleEndian(getterBytes.AsSpan(3)) && levelOverride == baseLevel + sizeof(int),
            "单位等级特征码的字段位置不一致。");
        return new(baseLevel, levelOverride);

        byte[] Match(WowCodeSignature signature)
        {
            var expected = Convert.FromHexString(signature.Pattern.Replace(" ", "", StringComparison.Ordinal));
            var actual = read(signature.MatchRva, expected.Length);
            Require(actual.AsSpan().SequenceEqual(expected), $"单位等级特征码不匹配 · {signature.Name}。");
            return actual;
        }
    }

    internal int Read(ulong unit, Func<ulong, int, byte[]> read)
    {
        var fields = read(unit + BaseOffset, 2 * sizeof(int));
        Require(fields.Length == 2 * sizeof(int), "单位等级字段没有读完整。");
        var baseLevel = ReadInt32LittleEndian(fields);
        var levelOverride = ReadInt32LittleEndian(fields.AsSpan(sizeof(int)));
        var level = levelOverride == 0 ? baseLevel : levelOverride;
        Require(level is > 0 and <= byte.MaxValue, "单位等级超出有效范围。");
        return level;
    }

    internal int? Observe(ulong unit, Func<ulong, int, byte[]> read)
    {
        try { return Read(unit, read); }
        catch (Exception error) when (IsReadIssue(error)) { return null; }
    }
}
