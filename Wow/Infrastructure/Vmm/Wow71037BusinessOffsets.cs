namespace Wow.Infrastructure.Vmm;

internal static class Wow71037BusinessOffsets
{
    // actions ? runtime-71037-20261123/action-bar/???.md
    // ??????????????????22 ??????? 18 ???? 4 ????
    // ??????????????????????????????????????????
    private const ulong ActionSlotsRva = 0x84AC760;
    private const int ActionSlotCount = 408;
    private const int ActionSlotStride = 8;
    private const ulong ActionTypeShift = 60;
    private const ulong ActionIdMask = 0xFFFFFFFF;
    private const ulong SpellActionTag = 0;
    private const ulong ItemActionTag = 8;
    private const ulong NormalActionPageRva = 0x84ADDB8;
    private const ulong ActionUsabilityPrerequisiteRva = 0x84ADA80;
    private const ulong ActionLackingResourcesRva = 0x84ADC20;

    // inventory ? runtime-71037-20261123/inventory/???????.md
    // ?????? GUID ???????? GUID ????????????? 0x23 ?????? 1?
    // ??????????????????????????????????????????????????
    private const ulong BackpackCapacityOffset = 0x7D04;
    private const ulong PlayerInventorySlotsOffset = 0x9460;
    private const ulong BackpackFirstSlotIndex = 0x23;
    private const ulong EquippedBagGuidArrayRva = 0x84AF7A0;
    private const ulong BagInventorySlotsOffset = 0xAC0;
    private const ulong InventorySlotCountOffset = 0;
    private const ulong InventorySlotGuidArrayOffset = 8;
    private const int InventorySlotGuidStride = 0x10;
    private const ulong ItemObjectTableOffset = 0x1A0;
    private const ulong ItemIdOffset = 0x90;
    private const ulong ItemQuantityOffset = 0x190;
    private const ulong ItemFlagsOffset = 0x198;
    private const ulong ItemLockAuxiliaryOffset = 0x148;
    private const ulong ItemLockedMask = 0x800;
    private const ulong ItemDurabilitySuppressedMask = 8;
    private const ulong ItemDurabilityOffset = 0x19C;
    private const ulong ItemMaximumDurabilityOffset = 0x1A0;
    private const ulong ItemDescriptorOffset = 0x108;
    private const ulong ItemQualityCacheCapacityRva = 0x602B6E0;
    private const ulong ItemQualityCacheEntriesRva = 0x602B6E8;
    private const ulong ItemRecordNamePointerOffset = 0x40;
    private const ulong ItemBaseQualityOffset = 0x17C;
    private const ulong ItemModifierHeaderOffset = 0x1C8;
    private const ulong ItemModifierArrayOffset = 0x1D0;
    private const ulong MoneyOffset = 0x67E8;

    // pet-actions ? runtime-71037-20261123/pet-action/???????.md
    // ??? 1 ???UI ??? 10 ????????? 18??????? GUID ?????????????????
    // ?????????????????????????????????????
    private const ulong PetActionSlotsRva = 0x65AB140;
    private const int PetDisplayedSlotCount = 10;
    private const int PetNativeSlotCount = 18;
    private const int PetActionSlotStride = 4;
    private const ulong PetActionTypeShift = 24;
    private const ulong PetActionTypeMask = 0x3F;
    private const ulong PetActionIdMask = 0xFFFFFF;
    private const ulong PetSpellTag = 1;
    private const ulong PetStanceTag = 6;
    private const ulong PetCommandTag = 7;
    private const ulong PetAutoCastAllowedMask = 0x80000000;
    private const ulong PetAutoCastEnabledMask = 0x40000000;
    private const ulong PetGuidArrayRva = 0x84A7808;
    private const ulong PetGuidCountRva = 0x84A7810;
    private const ulong PetStateFlagsRva = 0x62A7208;
    private const ulong PetCommandStateRva = 0x62A7209;
    private const ulong PetAttackStateRva = 0x62A720A;
    private const ulong PetStanceRva = 0x62A6EFF;
    private const ulong PetDefaultStanceMask = 4;
    private const ulong PetSpellNameTableRva = 0x6460790;

    internal static WowOffsetSection[] CreateSections() =>
    [
        new("actions",
        [
            new(nameof(ActionSlotsRva), "Module", WowOffsetKind.ModuleRva, ActionSlotsRva, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(ActionSlotCount), "ActionSlotArray", WowOffsetKind.Count, ActionSlotCount, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ActionSlotStride), "ActionSlotArray", WowOffsetKind.Stride, ActionSlotStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ActionTypeShift), "ActionSlotRow", WowOffsetKind.Value, ActionTypeShift, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ActionIdMask), "ActionSlotRow", WowOffsetKind.Mask, ActionIdMask, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(SpellActionTag), "ActionType", WowOffsetKind.Value, SpellActionTag, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(ItemActionTag), "ActionType", WowOffsetKind.Value, ItemActionTag, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(NormalActionPageRva), "Module", WowOffsetKind.ModuleRva, NormalActionPageRva, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ActionUsabilityPrerequisiteRva), "Module", WowOffsetKind.ModuleRva, ActionUsabilityPrerequisiteRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(ActionLackingResourcesRva), "Module", WowOffsetKind.ModuleRva, ActionLackingResourcesRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
        ]),
        new("inventory",
        [
            new(nameof(BackpackCapacityOffset), "PlayerObject", WowOffsetKind.FieldOffset, BackpackCapacityOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(PlayerInventorySlotsOffset), "PlayerObject", WowOffsetKind.FieldOffset, PlayerInventorySlotsOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(BackpackFirstSlotIndex), "PlayerInventorySlots", WowOffsetKind.Value, BackpackFirstSlotIndex, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(EquippedBagGuidArrayRva), "Module", WowOffsetKind.ModuleRva, EquippedBagGuidArrayRva, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(BagInventorySlotsOffset), "BagObject", WowOffsetKind.FieldOffset, BagInventorySlotsOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(InventorySlotCountOffset), "GuidSlotList", WowOffsetKind.FieldOffset, InventorySlotCountOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(InventorySlotGuidArrayOffset), "GuidSlotList", WowOffsetKind.FieldOffset, InventorySlotGuidArrayOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(InventorySlotGuidStride), "GuidSlotArray", WowOffsetKind.Stride, InventorySlotGuidStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ItemObjectTableOffset), "ObjectManager", WowOffsetKind.FieldOffset, ItemObjectTableOffset, WowOffsetType.ObjectTable, WowOffsetEvidence.Observed),
            new(nameof(ItemIdOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ItemQuantityOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemQuantityOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ItemFlagsOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemFlagsOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ItemLockAuxiliaryOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemLockAuxiliaryOffset, WowOffsetType.UInt16, WowOffsetEvidence.Observed),
            new(nameof(ItemLockedMask), "ItemFlags", WowOffsetKind.Mask, ItemLockedMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(ItemDurabilitySuppressedMask), "ItemFlags", WowOffsetKind.Mask, ItemDurabilitySuppressedMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(ItemDurabilityOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemDurabilityOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ItemMaximumDurabilityOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemMaximumDurabilityOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ItemDescriptorOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemDescriptorOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(ItemQualityCacheCapacityRva), "Module", WowOffsetKind.ModuleRva, ItemQualityCacheCapacityRva, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(ItemQualityCacheEntriesRva), "Module", WowOffsetKind.ModuleRva, ItemQualityCacheEntriesRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(ItemRecordNamePointerOffset), "MatchedItemRecord", WowOffsetKind.FieldOffset, ItemRecordNamePointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(ItemBaseQualityOffset), "MatchedItemRecord", WowOffsetKind.FieldOffset, ItemBaseQualityOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(ItemModifierHeaderOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemModifierHeaderOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(ItemModifierArrayOffset), "ItemObject", WowOffsetKind.FieldOffset, ItemModifierArrayOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(MoneyOffset), "PlayerObject", WowOffsetKind.FieldOffset, MoneyOffset, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
        ]),
        new("pet-actions",
        [
            new(nameof(PetActionSlotsRva), "Module", WowOffsetKind.ModuleRva, PetActionSlotsRva, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PetDisplayedSlotCount), "PetActionSlotArray", WowOffsetKind.Count, PetDisplayedSlotCount, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PetNativeSlotCount), "PetActionSlotArray", WowOffsetKind.Count, PetNativeSlotCount, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(PetActionSlotStride), "PetActionSlotArray", WowOffsetKind.Stride, PetActionSlotStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PetActionTypeShift), "PetActionSlot", WowOffsetKind.Value, PetActionTypeShift, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PetActionTypeMask), "PetActionType", WowOffsetKind.Mask, PetActionTypeMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PetActionIdMask), "PetActionSlot", WowOffsetKind.Mask, PetActionIdMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PetSpellTag), "PetActionType", WowOffsetKind.Value, PetSpellTag, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(PetStanceTag), "PetActionType", WowOffsetKind.Value, PetStanceTag, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(PetCommandTag), "PetActionType", WowOffsetKind.Value, PetCommandTag, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(PetAutoCastAllowedMask), "PetActionSlot", WowOffsetKind.Mask, PetAutoCastAllowedMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(PetAutoCastEnabledMask), "PetActionSlot", WowOffsetKind.Mask, PetAutoCastEnabledMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(PetGuidArrayRva), "Module", WowOffsetKind.ModuleRva, PetGuidArrayRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(PetGuidCountRva), "Module", WowOffsetKind.ModuleRva, PetGuidCountRva, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(PetStateFlagsRva), "Module", WowOffsetKind.ModuleRva, PetStateFlagsRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(PetCommandStateRva), "Module", WowOffsetKind.ModuleRva, PetCommandStateRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(PetAttackStateRva), "Module", WowOffsetKind.ModuleRva, PetAttackStateRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(PetStanceRva), "Module", WowOffsetKind.ModuleRva, PetStanceRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(PetDefaultStanceMask), "PetStateFlags", WowOffsetKind.Mask, PetDefaultStanceMask, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(PetSpellNameTableRva), "Module", WowOffsetKind.ModuleRva, PetSpellNameTableRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
        ]),
    ];
}
