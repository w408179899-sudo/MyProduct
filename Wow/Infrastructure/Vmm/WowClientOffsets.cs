using System.Collections.Frozen;

namespace Wow.Infrastructure.Vmm;

internal enum WowOffsetKind
{
    ModuleRva,
    FieldOffset,
    Stride,
    Mask,
    Count,
    Value
}

internal enum WowOffsetType
{
    UInt8,
    UInt16,
    UInt32,
    UInt64,
    Int32,
    Int64,
    Float32,
    Float32Array3,
    Float32Array9,
    Int32Array,
    Pointer64,
    Guid128,
    Bytes16,
    ObjectTable
}

internal enum WowOffsetEvidence
{
    Observed,
    StaticOnly
}

internal sealed record WowOffsetField(
    string Name, string Anchor, WowOffsetKind Kind, ulong Value, WowOffsetType Type, WowOffsetEvidence Evidence);

internal sealed record WowCodeSignature(string Name, uint MatchRva, string Pattern, string SourceFile, int? SourceLine);

internal sealed class WowOffsetSection
{
    private readonly FrozenDictionary<string, WowOffsetField> _fields;

    public WowOffsetSection(string name, WowOffsetField[] fields)
    {
        Name = name;
        _fields = fields.ToFrozenDictionary(field => field.Name, StringComparer.Ordinal);
    }

    public string Name { get; }
    public IReadOnlyCollection<WowOffsetField> Fields => _fields.Values;

    public WowOffsetField RequireObserved(string name)
    {
        if (!_fields.TryGetValue(name, out var field))
            throw new KeyNotFoundException($"偏移组 {Name} 缺少字段 {name}。");
        if (field.Evidence != WowOffsetEvidence.Observed)
            throw new NotSupportedException($"偏移字段 {Name}.{name} 仅有静态证据。");
        return field;
    }
}

internal sealed class WowClientOffsetProfile
{
    private readonly FrozenDictionary<string, WowOffsetSection> _sections;

    public WowClientOffsetProfile(Version sourceBuild, string sourceExecutableSha256,
        IEnumerable<WowOffsetSection> sections, IEnumerable<WowCodeSignature>? codeSignatures = null)
    {
        SourceBuild = sourceBuild;
        SourceExecutableSha256 = sourceExecutableSha256;
        _sections = sections.ToFrozenDictionary(section => section.Name, StringComparer.Ordinal);
        CodeSignatures = codeSignatures is null ? [] : Array.AsReadOnly(codeSignatures.ToArray());
    }

    public Version SourceBuild { get; }
    public string SourceExecutableSha256 { get; }
    public IReadOnlyCollection<WowOffsetSection> Sections => _sections.Values;
    public IReadOnlyList<WowCodeSignature> CodeSignatures { get; }
    public WowOffsetSection? FindSection(string name) => _sections.GetValueOrDefault(name);
}

internal static class WowClientOffsets
{
    public const uint TimeDateStamp = 0x6B29E40E;
    public const uint ImageSize = 0x8943000;

    // The current definitions can be probed directly. The provider validates the pointer chain and observations.
    public static WowClientOffsetProfile Current { get; } = new(new Version(1, 60, 1, 71619),
        "bd8296da7c215b2d7c397563510215027ee1c5d6ecf9f4267e1f26fd01119d55",
        WowWorldOffsets.CreateSections(0x829C108, 0x829C188, 0x60B9740), Wow71619CodeSignatures.Create());

    public static IReadOnlyList<WowClientOffsetProfile> ReferenceProfiles { get; } = Array.AsReadOnly<WowClientOffsetProfile>(
    [
        new(new Version(1, 60, 1, 70790), "7498ac61c0ce76a80fab800ae9238123bbf85293813354e056b4505fa06dc4c4",
            [.. Wow70790WorldOffsets.CreateSections(), .. Wow70790BusinessOffsets.CreateSections()]),
        new(new Version(1, 60, 1, 71037), "b48415b18ec7118af788dba5595814580d15a34323792644889ce2d0bb6b6b81",
            Wow71037BusinessOffsets.CreateSections()),
        new(new Version(1, 60, 1, 71309), "8730397fd00864d539a9a45e967be1bd68f077c4f225b4e25c1946c8105d5370",
            WowWorldOffsets.CreateSections(0x8244088, 0x8244108, 0x60616B0), Wow71309CodeSignatures.Create()),
        new(new Version(1, 60, 1, 71346), "ecd25301a90dddd8cc9fcbab32b222a9eb8d8f4d466c94f6de3ac2abb61d2a9a",
            WowWorldOffsets.CreateSections(0x80F2208, 0x80F2288, 0x5F0F750), Wow71346CodeSignatures.Create()),
        new(new Version(1, 60, 1, 71427), "c30e1b3dbf991e37cc6e0d6482e52416f0c0620ba3f40bfbae74cae3786da795",
            WowWorldOffsets.CreateSections(0x8382048, 0x83820C8, 0x619F680), Wow71427CodeSignatures.Create()),
        new(new Version(1, 60, 1, 71542), "406624cfad1002a54521a6851c05d59a6f45b778b1f3af1dcf71822afc869305",
            WowWorldOffsets.CreateSections(0x83CB048, 0x83CB0C8, 0x61E8680), Wow71542CodeSignatures.Create())
    ]);
}
