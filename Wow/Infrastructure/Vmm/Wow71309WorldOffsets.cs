namespace Wow.Infrastructure.Vmm;

internal static class Wow71309WorldOffsets
{
    private const ulong WorldPointerRva = 0x8244088;
    private const ulong ObjectManagerPointerRva = 0x8244108;
    private const ulong CameraRootPointerRva = 0x60616B0;

    // Local observations matched the world GUID, the player table slot and the object backlink.
    private const ulong LocalPlayerGuidOffset = 0x10;
    private const ulong MapIdOffset = 0x20;
    private const ulong GuidTypeShift = 0x3A;
    private const ulong PlayerGuidType = 0x2;
    private const ulong PlayerTableOffset = 0x60;
    private const ulong ObjectTableCapacityOffset = 0x0;
    private const ulong ObjectTableEntriesPointerOffset = 0x8;
    private const int ObjectTableSlotStride = 0x20;
    private const ulong ObjectTableSlotGuidOffset = 0x0;
    private const ulong ObjectTableSlotEntityPointerOffset = 0x18;
    private const ulong TypeTablePointerOffset = 0x8;
    private const ulong PositionComponentLayoutOffset = 0x30;
    private const ulong ObjectPointerSlotLayoutOffset = 0x34;
    private const ulong ObjectEntityTaggedPointerOffset = 0x8;
    private const ulong ObjectEntityPointerTagMask = 0x1;
    private const ulong ObjectGuidOffset = 0x10;

    // World coordinates are float32 values in the verified direct position component.
    private const ulong PositionFlagsOffset = 0x20;
    private const ulong WorldPositionDirtyMask = 0x40;
    private const ulong WorldXOffset = 0x7C;
    private const ulong WorldYOffset = 0x80;
    private const ulong WorldZOffset = 0x84;

    // The observed camera followed the local player's GUID. Yaw and pitch come from the forward vector.
    private const ulong CameraPointerOffset = 0x480;
    private const ulong ForwardXOffset = 0x1C;
    private const ulong ForwardYOffset = 0x20;
    private const ulong ForwardZOffset = 0x24;
    private const ulong LateralVectorOffset = 0x28;
    private const ulong UpVectorOffset = 0x34;
    private const ulong FollowedGuidOffset = 0x98;

    // Ordinary unit slots may lack a verified object. Each accepted unit matched its GUID, backlink and template ID.
    private const ulong OrdinaryUnitTableOffset = 0x88;
    private const ulong OrdinaryUnitGuidType8 = 0x8;
    private const ulong OrdinaryUnitGuidType10 = 0xA;
    private const ulong EntityInactiveOffset = 0x14;
    private const ulong NpcEntryGuidShift = 0x6;
    private const ulong NpcEntryGuidMask = 0x7FFFFF;
    private const ulong UnitNpcEntryOffset = 0x90;
    private const ulong TemplateRecordPointerOffset = 0x120;
    private const ulong TemplateBaseNamePointerOffset = 0x170;
    private const ulong TemplateNpcEntryOffset = 0x2B0;
    private const ulong HealthRawOffset = 0x1E28;
    private const ulong HealthMaxRawOffset = 0x1E30;

    internal static WowOffsetSection[] CreateSections() =>
    [
        new("world",
        [
            ModulePointer(nameof(WorldPointerRva), WorldPointerRva),
            ModulePointer(nameof(ObjectManagerPointerRva), ObjectManagerPointerRva),
            Offset(nameof(LocalPlayerGuidOffset), "World", LocalPlayerGuidOffset, WowOffsetType.Guid128),
            Offset(nameof(MapIdOffset), "World", MapIdOffset, WowOffsetType.UInt32),
            new(nameof(GuidTypeShift), "GuidHigh64", WowOffsetKind.Value, GuidTypeShift, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PlayerGuidType), "GuidType", WowOffsetKind.Value, PlayerGuidType, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            Offset(nameof(PlayerTableOffset), "ObjectManager", PlayerTableOffset, WowOffsetType.ObjectTable),
            Offset(nameof(ObjectTableCapacityOffset), "ObjectTable", ObjectTableCapacityOffset, WowOffsetType.UInt64),
            Offset(nameof(ObjectTableEntriesPointerOffset), "ObjectTable", ObjectTableEntriesPointerOffset, WowOffsetType.Pointer64),
            new(nameof(ObjectTableSlotStride), "ObjectTableEntries", WowOffsetKind.Stride, ObjectTableSlotStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            Offset(nameof(ObjectTableSlotGuidOffset), "ObjectTableSlot", ObjectTableSlotGuidOffset, WowOffsetType.Guid128),
            Offset(nameof(ObjectTableSlotEntityPointerOffset), "ObjectTableSlot", ObjectTableSlotEntityPointerOffset, WowOffsetType.Pointer64),
            Offset(nameof(TypeTablePointerOffset), "Entity", TypeTablePointerOffset, WowOffsetType.Pointer64),
            Offset(nameof(PositionComponentLayoutOffset), "TypeTable", PositionComponentLayoutOffset, WowOffsetType.Int32),
            Offset(nameof(ObjectPointerSlotLayoutOffset), "TypeTable", ObjectPointerSlotLayoutOffset, WowOffsetType.Int32),
            Offset(nameof(ObjectEntityTaggedPointerOffset), "Object", ObjectEntityTaggedPointerOffset, WowOffsetType.Pointer64),
            new(nameof(ObjectEntityPointerTagMask), "ObjectEntityTaggedPointer", WowOffsetKind.Mask, ObjectEntityPointerTagMask, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            Offset(nameof(ObjectGuidOffset), "Object", ObjectGuidOffset, WowOffsetType.Guid128),
        ]),
        new("position",
        [
            Offset(nameof(PositionFlagsOffset), "Position", PositionFlagsOffset, WowOffsetType.UInt32),
            new(nameof(WorldPositionDirtyMask), "PositionFlags", WowOffsetKind.Mask, WorldPositionDirtyMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            Offset(nameof(WorldXOffset), "Position", WorldXOffset, WowOffsetType.Float32),
            Offset(nameof(WorldYOffset), "Position", WorldYOffset, WowOffsetType.Float32),
            Offset(nameof(WorldZOffset), "Position", WorldZOffset, WowOffsetType.Float32),
        ]),
        new("camera",
        [
            ModulePointer(nameof(CameraRootPointerRva), CameraRootPointerRva),
            Offset(nameof(CameraPointerOffset), "CameraRoot", CameraPointerOffset, WowOffsetType.Pointer64),
            Offset(nameof(ForwardXOffset), "Camera", ForwardXOffset, WowOffsetType.Float32),
            Offset(nameof(ForwardYOffset), "Camera", ForwardYOffset, WowOffsetType.Float32),
            Offset(nameof(ForwardZOffset), "Camera", ForwardZOffset, WowOffsetType.Float32),
            Offset(nameof(LateralVectorOffset), "Camera", LateralVectorOffset, WowOffsetType.Float32Array3),
            Offset(nameof(UpVectorOffset), "Camera", UpVectorOffset, WowOffsetType.Float32Array3),
            Offset(nameof(FollowedGuidOffset), "Camera", FollowedGuidOffset, WowOffsetType.Guid128),
        ]),
        new("entities",
        [
            Offset(nameof(OrdinaryUnitTableOffset), "ObjectManager", OrdinaryUnitTableOffset, WowOffsetType.ObjectTable),
            new(nameof(OrdinaryUnitGuidType8), "GuidType", WowOffsetKind.Value, OrdinaryUnitGuidType8, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(OrdinaryUnitGuidType10), "GuidType", WowOffsetKind.Value, OrdinaryUnitGuidType10, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            Offset(nameof(EntityInactiveOffset), "Entity", EntityInactiveOffset, WowOffsetType.UInt8),
            new(nameof(NpcEntryGuidShift), "GuidHigh64", WowOffsetKind.Value, NpcEntryGuidShift, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(NpcEntryGuidMask), "GuidHigh64", WowOffsetKind.Mask, NpcEntryGuidMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            Offset(nameof(UnitNpcEntryOffset), "UnitObject", UnitNpcEntryOffset, WowOffsetType.UInt32),
            Offset(nameof(TemplateRecordPointerOffset), "UnitObject", TemplateRecordPointerOffset, WowOffsetType.Pointer64),
            Offset(nameof(TemplateBaseNamePointerOffset), "TemplateRecord", TemplateBaseNamePointerOffset, WowOffsetType.Pointer64),
            Offset(nameof(TemplateNpcEntryOffset), "TemplateRecord", TemplateNpcEntryOffset, WowOffsetType.UInt32),
        ]),
        new("unit-state",
        [
            Offset(nameof(HealthRawOffset), "Object", HealthRawOffset, WowOffsetType.Int64),
            Offset(nameof(HealthMaxRawOffset), "Object", HealthMaxRawOffset, WowOffsetType.Int64),
        ]),
    ];

    private static WowOffsetField ModulePointer(string name, ulong value) =>
        new(name, "Module", WowOffsetKind.ModuleRva, value, WowOffsetType.Pointer64, WowOffsetEvidence.Observed);

    private static WowOffsetField Offset(string name, string anchor, ulong value, WowOffsetType type) =>
        new(name, anchor, WowOffsetKind.FieldOffset, value, type, WowOffsetEvidence.Observed);
}
