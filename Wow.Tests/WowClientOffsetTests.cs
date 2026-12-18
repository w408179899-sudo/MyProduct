using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class WowClientOffsetTests
{
    private static readonly Version WorldBuild = new(1, 60, 1, 70790);
    private static readonly Version BusinessBuild = new(1, 60, 1, 71037);
    private static readonly Version NavigationBuild = new(1, 60, 1, 71542);
    private const string WorldSha256 = "7498ac61c0ce76a80fab800ae9238123bbf85293813354e056b4505fa06dc4c4";
    private const string BusinessSha256 = "b48415b18ec7118af788dba5595814580d15a34323792644889ce2d0bb6b6b81";
    private const string NavigationSha256 = "406624cfad1002a54521a6851c05d59a6f45b778b1f3af1dcf71822afc869305";

    public static void CurrentOffsetsAreAvailableDirectly()
    {
        var world = Reference(WorldBuild);
        var business = Reference(BusinessBuild);
        var navigation = WowClientOffsets.Current;
        Require(WowClientOffsets.ReferenceProfiles.Count == 5
            && world.SourceExecutableSha256 == WorldSha256
            && business.SourceExecutableSha256 == BusinessSha256
            && Reference(new Version(1, 60, 1, 71309)).CodeSignatures.Count == 48
            && Reference(new Version(1, 60, 1, 71346)).CodeSignatures.Count == 48
            && Reference(new Version(1, 60, 1, 71427)).CodeSignatures.Count == 48);
        Require(navigation.SourceBuild == NavigationBuild && navigation.SourceExecutableSha256 == NavigationSha256);
        Require(world.CodeSignatures.Count == 0 && business.CodeSignatures.Count == 0);
        Require(WowClientOffsets.TimeDateStamp == 0x6B23368A && WowClientOffsets.ImageSize == 0x8A73000);
        Require(navigation.CodeSignatures.Count == 48
            && navigation.CodeSignatures.Count(signature => signature.SourceLine.HasValue) == 45
            && navigation.CodeSignatures.Select(signature => signature.Pattern).Distinct(StringComparer.Ordinal).Count() == 48);
        var previous = Reference(new Version(1, 60, 1, 71427));
        CheckPattern("Quest目标结果字段", 0x1B0AC87, "488D5528488BCBE86D07EEFE488B0B4C8D059F4EA90341B9040000008BD7E856517302488D5550");
        CheckPattern("SpellHistory静态对象", 0x26C9574, "F687780100000475128B5530488D0D691A8A03458BC6E8E1AE0500E8");

        void CheckPattern(string name, uint rva, string hex)
        {
            var bytes = Convert.FromHexString(hex);
            var current = navigation.CodeSignatures.Single(signature => signature.Name == name);
            Require(current.MatchRva == rva && WowSkillSignatures.Matches(bytes, current.Pattern));
            Require(!WowSkillSignatures.Matches(bytes, previous.CodeSignatures.Single(signature => signature.Name == name).Pattern));
        }

        Require(business.FindSection("world") is null && business.FindSection("position") is null
            && business.FindSection("camera") is null && business.FindSection("entities") is null);
        Require(navigation.FindSection("actions") is null && navigation.FindSection("inventory") is null);
    }

    public static void VerifiedFields()
    {
        var world = Reference(WorldBuild);
        var business = Reference(BusinessBuild);
        var navigation = WowClientOffsets.Current;
        Require(world.Sections.Count == 13 && world.Sections.Sum(group => group.Fields.Count) == 262);
        Require(business.Sections.Count == 3 && business.Sections.Sum(group => group.Fields.Count) == 55);

        Field(world, "world", "WorldPointerRva", "Module", 0x81F8508, WowOffsetType.Pointer64);
        Field(world, "world", "LocalPlayerGuidOffset", "World", 0x10, WowOffsetType.Guid128);
        Field(world, "unit-state", "HealthRawOffset", "Object", 0x1E28, WowOffsetType.Int64);
        Field(world, "position", "WorldXOffset", "Position", 0x7C, WowOffsetType.Float32);
        Field(world, "position", "WorldYOffset", "Position", 0x80, WowOffsetType.Float32);
        Field(world, "position", "WorldZOffset", "Position", 0x84, WowOffsetType.Float32);
        Field(world, "camera", "ForwardXOffset", "Camera", 0x1C, WowOffsetType.Float32);
        Field(world, "camera", "ForwardZOffset", "Camera", 0x24, WowOffsetType.Float32);
        Field(world, "entities", "OrdinaryUnitTableOffset", "ObjectManager", 0x88, WowOffsetType.ObjectTable);
        Field(world, "entities", "TemplateNpcEntryOffset", "TemplateRecord", 0x2B0, WowOffsetType.UInt32);
        Field(world, "actions", "ActionSlotsRva", "Module", 0x8216CE0, WowOffsetType.UInt64);
        Field(business, "actions", "ActionSlotsRva", "Module", 0x84AC760, WowOffsetType.UInt64);
        Field(business, "inventory", "MoneyOffset", "PlayerObject", 0x67E8, WowOffsetType.UInt64);
        Field(business, "pet-actions", "PetActionSlotsRva", "Module", 0x65AB140, WowOffsetType.UInt32);

        Field(navigation, "world", "WorldPointerRva", "Module", 0x83CB048, WowOffsetType.Pointer64);
        Field(navigation, "world", "ObjectManagerPointerRva", "Module", 0x83CB0C8, WowOffsetType.Pointer64);
        Field(navigation, "camera", "CameraRootPointerRva", "Module", 0x61E8680, WowOffsetType.Pointer64);
        Field(navigation, "world", "PlayerTableOffset", "ObjectManager", 0x60, WowOffsetType.ObjectTable);
        Field(navigation, "world", "ObjectGuidOffset", "Object", 0x10, WowOffsetType.Guid128);
        Field(navigation, "position", "WorldXOffset", "Position", 0x7C, WowOffsetType.Float32);
        Field(navigation, "position", "WorldYOffset", "Position", 0x80, WowOffsetType.Float32);
        Field(navigation, "position", "WorldZOffset", "Position", 0x84, WowOffsetType.Float32);
        Field(navigation, "camera", "CameraPointerOffset", "CameraRoot", 0x480, WowOffsetType.Pointer64);
        Field(navigation, "camera", "FollowedGuidOffset", "Camera", 0x98, WowOffsetType.Guid128);
        Field(navigation, "camera", "ForwardXOffset", "Camera", 0x1C, WowOffsetType.Float32);
        Field(navigation, "camera", "ForwardYOffset", "Camera", 0x20, WowOffsetType.Float32);
        Field(navigation, "camera", "ForwardZOffset", "Camera", 0x24, WowOffsetType.Float32);
        Field(navigation, "entities", "OrdinaryUnitTableOffset", "ObjectManager", 0x88, WowOffsetType.ObjectTable);

        Expect<NotSupportedException>(() => world.FindSection("unit-state")!.RequireObserved("PlayerGhostMask"));
        Expect<NotSupportedException>(() => business.FindSection("pet-actions")!.RequireObserved("PetAutoCastEnabledMask"));
        Expect<KeyNotFoundException>(() => world.FindSection("entities")!.RequireObserved("CanAttackOffset"));
        Expect<NotSupportedException>(() => navigation.FindSection("position")!.RequireObserved("WorldPositionDirtyMask"));
        Require(new[] { world, business, navigation }.SelectMany(profile => profile.Sections).SelectMany(section => section.Fields)
            .All(field => (field.Kind == WowOffsetKind.ModuleRva) == (field.Anchor == "Module")));
    }

    private static void Field(WowClientOffsetProfile profile, string group, string name, string anchor,
        ulong value, WowOffsetType type)
    {
        var field = profile.FindSection(group)?.RequireObserved(name);
        if (field is null || field.Anchor != anchor || field.Value != value || field.Type != type)
            throw new InvalidOperationException($"Unexpected definition for {profile.SourceBuild} {group}.{name}.");
    }

    private static WowClientOffsetProfile Reference(Version sourceBuild) =>
        WowClientOffsets.ReferenceProfiles.Single(profile => profile.SourceBuild == sourceBuild);

    private static void Expect<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Unexpected WoW offset profile or client identity.");
    }
}
