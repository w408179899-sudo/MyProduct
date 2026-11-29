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

    public WowClientOffsetProfile(Version build, string executableSha256, IEnumerable<WowOffsetSection> sections)
    {
        Build = build;
        ExecutableSha256 = executableSha256;
        _sections = sections.ToFrozenDictionary(section => section.Name, StringComparer.Ordinal);
    }

    public Version Build { get; }
    public string ExecutableSha256 { get; }
    public IReadOnlyCollection<WowOffsetSection> Sections => _sections.Values;
    public WowOffsetSection? FindSection(string name) => _sections.GetValueOrDefault(name);
}

internal static class WowClientOffsets
{
    private static readonly WowClientOffsetProfile[] Profiles =
    [
        new(new Version(1, 60, 1, 70790), "7498ac61c0ce76a80fab800ae9238123bbf85293813354e056b4505fa06dc4c4",
            [.. Wow70790WorldOffsets.CreateSections(), .. Wow70790BusinessOffsets.CreateSections()]),
        new(new Version(1, 60, 1, 71037), "b48415b18ec7118af788dba5595814580d15a34323792644889ce2d0bb6b6b81",
            Wow71037BusinessOffsets.CreateSections())
    ];

    public static WowClientOffsetProfile? Match(Version build, string executableSha256) =>
        Profiles.SingleOrDefault(profile => profile.Build == build &&
            StringComparer.OrdinalIgnoreCase.Equals(profile.ExecutableSha256, executableSha256));
}
