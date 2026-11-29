namespace Wow.Infrastructure.Vmm;

internal static class Wow70790BusinessOffsets
{
    // actions ? runtime-70790-20261105/ui-business/actions-spells/actions-spells-findings.json
    // 动作槽以零为起始索引。普通技能与物品由高四位区分，条目低三十二位为 ID。宏、覆盖和替换有额外解析。
    // 普通页和奖励栏索引均为读出的原始值加一。现场读到原始值，分页切换及特殊栏位映射未实测。
    // 可用前提与资源不足分别读取。它们不能判定冷却、距离、视线或最终施法结果。
    private const ulong ActionSlotsRva = 0x8216CE0;
    private const int ActionSlotCount = 0x198;
    private const int ActionSlotStride = 0x8;
    private const ulong ActionTypeShift = 0x3C;
    private const ulong ActionIdMask = 0xFFFFFFFF;
    private const ulong SpellActionTag = 0x0;
    private const ulong ItemActionTag = 0x8;
    private const ulong MacroActionTag = 0x4;
    private const ulong ActionUsabilityPrerequisiteRva = 0x8218000;
    private const ulong ActionLackingResourcesRva = 0x82181A0;
    private const int ActionUsabilityStride = 0x1;
    private const ulong NormalActionPageRva = 0x8218338;
    private const ulong BonusActionPageRva = 0x5DCA100;

    // spellbook ? runtime-70790-20261105/ui-business/actions-spells/actions-spells-findings.json
    // 法术管理器是一段内联结构。这里的桶结构对应角色 bank 0，成员可以是被动、隐藏或工具类法术。宠物法术、学习状态变化及可施放条件未实测。
    private const ulong PlayerSpellbookManagerRva = 0x844CA50;
    private const ulong SpellbookBucketCountOffset = 0x58;
    private const ulong SpellbookBucketsOffset = 0x60;
    private const int SpellbookBucketStride = 0x8;
    private const ulong SpellbookNodeNextOffset = 0x0;
    private const ulong KnownSpellIdOffset = 0x8;

    // casting ? runtime-70790-20261105/ui-business/actions-spells/actions-spells-findings.json
    // 普通读条技能 ID 和起止时间有状态转换实测。引导法术和引导附加时间仅有代码证据。
    // 时间使用同一个 32 位游戏毫秒时钟。技能 ID 非零不能单独判定正在施法。
    private const ulong CurrentGameTickRva = 0x63CE55C;
    private const ulong CastingSpellIdOffset = 0x3EC;
    private const ulong CastingStartTickOffset = 0x418;
    private const ulong CastingEndTickOffset = 0x41C;
    private const ulong ChannelSpellIdOffset = 0x424;
    private const ulong ChannelStartTickOffset = 0x430;
    private const ulong ChannelEndTickOffset = 0x434;
    private const ulong ChannelExtraDurationOffset = 0x454;

    // cooldowns ? runtime-70790-20261105/ui-business/actions-spells/actions-spells-findings.json
    // 动态证据覆盖普通角色冷却节点和 1500 毫秒公共冷却。独立法术非零冷却、特殊类别、充能和覆盖条件未实测。
    // 过期节点可能保留。终止条件包括空指针或低位标记哨兵。冷却结束按 32 位游戏 tick 的同一时钟域判断。
    private const ulong CooldownHistoryRva = 0x5D9BC70;
    private const ulong CooldownSecondaryHistoryOffset = 0xB8;
    private const ulong CooldownListHeadOffset = 0x10;
    private const ulong CooldownNodeNextOffset = 0x8;
    private const ulong CooldownNextSentinelMask = 0x1;
    private const ulong CooldownSpellIdOffset = 0x10;
    private const ulong CooldownItemIdOffset = 0x14;
    private const ulong CooldownModRateOffset = 0x18;
    private const ulong SpellCooldownStartTickOffset = 0x1C;
    private const ulong SpellCooldownDurationOffset = 0x20;
    private const ulong CooldownCategoryOffset = 0x24;
    private const ulong CategoryCooldownStartTickOffset = 0x28;
    private const ulong CategoryCooldownDurationOffset = 0x2C;
    private const ulong CooldownHeldStateOffset = 0x30;
    private const ulong RecoveryStartTickOffset = 0x34;
    private const ulong RecoveryCategoryOffset = 0x38;
    private const ulong RecoveryDurationOffset = 0x3C;
    private const ulong ChargeListHeadRva = 0x5D9BCB0;
    private const ulong ChargeNodeNextOffset = 0x8;
    private const ulong ChargeCategoryOffset = 0x10;
    private const ulong ConsumedChargeCountOffset = 0x14;
    private const ulong ChargeModRateOffset = 0x18;
    private const ulong ChargeRecoveryTickOffset = 0x1C;

    // auras ? runtime-70790-20261105/ui-business/unit-state/aura-offsets.json
    // 原始数组记录以 UnitObject 为基址。记录数不代表可见增益或减益数量。
    // 到期字段为零表示无倒计时。倍速为 1 且时钟未回绕时，可用到期 tick 减当前 tick 并限制到总时长。
    // 增减益过滤、层数、驱散类型、刷新移除以及其他倍速的语义待验证。
    private const ulong AuraArrayOffset = 0x5F0;
    private const ulong AuraCountOffset = 0x5F8;
    private const int AuraStride = 0x128;
    private const ulong AuraSpellIdOffset = 0xE8;
    private const ulong AuraDurationOffset = 0xF4;
    private const ulong AuraExpirationTickOffset = 0xF8;
    private const ulong AuraModRateOffset = 0x108;

    // ui ? runtime-70790-20261105/ui-business/ui-native/ui-offsets-70790.json
    // 控件链节点位于 Frame 加 0x160 处。遍历到的节点地址减去该偏移得到 Frame。链表枚举不是原子快照。
    // 矩形为原生坐标。换算依赖有效且无需重新布局的矩形、当前根控件尺寸和当前窗口客户区几何。可见标志不代表可点击。
    // 状态条类型标记为 1 时才使用普通浮点值。界面缓存可能滞后于单位数据。
    private const ulong UiManagerPointerRva = 0x6413BE0;
    private const ulong UiParentPointerRva = 0x820AB98;
    private const ulong UiGraphicsStatePointerRva = 0x64111D8;
    private const ulong UiNativeWidthRva = 0x5CEBB1C;
    private const ulong UiNativeHeightRva = 0x5CEBB20;
    private const ulong UiCoordinateScaleRva = 0x5CEBB24;
    private const ulong UiFrameListSentinelOffset = 0xF40;
    private const ulong UiFrameNameOffset = 0x30;
    private const ulong UiFrameBottomOffset = 0x40;
    private const ulong UiFrameLeftOffset = 0x44;
    private const ulong UiFrameTopOffset = 0x48;
    private const ulong UiFrameRightOffset = 0x4C;
    private const ulong UiFrameEffectiveScaleOffset = 0x110;
    private const ulong UiFrameLayoutFlagsOffset = 0x118;
    private const ulong UiFrameShownFlagsOffset = 0x11C;
    private const ulong UiFrameParentOffset = 0x120;
    private const ulong UiFrameIdOffset = 0x148;
    private const ulong UiFrameListNextOffset = 0x160;
    private const ulong UiFrameLevelOffset = 0x21A;
    private const ulong UiFrameStrataFlagsOffset = 0x220;
    private const ulong UiFrameShownMask = 0x1;
    private const ulong UiFrameVisibleMask = 0x2;
    private const ulong UiFrameValidLayoutMask = 0x1;
    private const ulong UiFrameDirtyLayoutMask = 0x2;
    private const ulong UiFrameStrataShift = 0x8;
    private const ulong UiFrameStrataIndexMask = 0xF;
    private const ulong UiStatusBarMinOffset = 0x248;
    private const ulong UiStatusBarMaxOffset = 0x24C;
    private const ulong UiStatusBarCurrentOffset = 0x250;
    private const ulong UiStatusBarHasCurrentOffset = 0x254;
    private const ulong UiStatusBarTypeTagOffset = 0x258;
    private const ulong UiStatusBarFloatTypeTag = 0x1;

    // loot ? runtime-70790-20261105/ui-business/loot-interaction-20261105/static-source/source-offsets.json
    // 有效样本覆盖单来源的普通物品、来源 GUID、逐槽映射和清空。loot-validation-summary.json 记录了 694 次有效读和 1 次失败。
    // 来源和聚合槽各有选择器。选择器为 -1 时，原内联起点改读为 int32 计数，并通过动态数组指针访问。实测仅覆盖内联分支。
    // 交互 GUID 可以早于来源和窗口出现。每槽须检查物品内容。有效计数为零时弃用内联残留，窗口关闭无法单独证明物品已入包。
    // 动态堆、多来源、货币、延迟关闭和完整拾取权限未实测。
    private const ulong CurrentLootInteractionGuidRva = 0x8211D50;
    private const ulong LootSourcesSelectorRva = 0x671AA80;
    private const ulong LootSourcesInlineBaseRva = 0x671A300;
    private const ulong LootSourcesDynamicArrayRva = 0x671A308;
    private const int LootSourceStride = 0x78;
    private const int LootSourcesInlineCapacity = 0x10;
    private const ulong LootSourceInternalKeyOffset = 0x0;
    private const ulong LootSourceObjectGuidOffset = 0x10;
    private const ulong LootSourceMoneyQuantityOffset = 0x24;
    private const ulong LootSourceMoneySlotOffset = 0x2A;
    private const ulong LootSourceMapInlineBaseOffset = 0x38;
    private const ulong LootSourceMapDynamicArrayOffset = 0x40;
    private const ulong LootSourceMapSelectorOffset = 0x68;
    private const int LootSourceMapStride = 0xC;
    private const int LootSourceMapInlineCapacity = 0x4;
    private const ulong LootSourceMapQuantityOffset = 0x4;
    private const ulong LootSourceMapLocalSlotOffset = 0x8;
    private const ulong LootSourceMapAggregateSlotOffset = 0xA;
    private const ulong LootAggregateSelectorRva = 0x671B688;
    private const ulong LootAggregateInlineBaseRva = 0x671AA88;
    private const ulong LootAggregateDynamicArrayRva = 0x671AA90;
    private const int LootAggregateStride = 0xC0;
    private const ulong LootCurrencyFlagOffset = 0x0;
    private const ulong LootMoneyFlagOffset = 0x1;
    private const ulong LootQuantityOffset = 0x4;
    private const ulong LootSlotLockStateOffset = 0x8;
    private const ulong LootSlotItemIdOffset = 0x10;
    private const ulong LootSlotQualityOffset = 0x80;
    private const ulong LootSlotQuestStateOffset = 0x81;
    private const ulong LootSlotQuestIdOffset = 0x88;
    private const ulong LootSlotIconIdOffset = 0x90;
    private const ulong LootSlotNameOffset = 0x98;
    private const ulong LootDeferredCloseGateRva = 0x8211D80;

    // inventory ? runtime-70790-20261105/ui-business/inventory/inventory-offsets.json
    // 自带背包以 PlayerObject 内的 GUID 槽表为基础，索引为 0x23 加零基背包槽号。槽为空依赖有效 GUID 状态，对象解析失败与空槽含义不同。
    // 额外装备背包的 GUID 表和子槽表仅有静态证据。不能把表中的所有项当作随身背包。
    // 锁定规则是标志掩码 0x800 或辅助字段非零，只有否定样本。耐久被抑制或最大值为零时，API 不给出有效耐久。
    // 品质字段只覆盖已匹配缓存记录的基础值，完整结果还取决于物品描述符、记录标志和修正值。金钱使用最小货币单位。
    private const ulong PlayerInventorySlotsOffset = 0x9460;
    private const ulong InventorySlotCountOffset = 0x0;
    private const ulong InventorySlotGuidArrayOffset = 0x8;
    private const ulong InventorySlotIsPlayerListOffset = 0x20;
    private const int InventorySlotGuidStride = 0x10;
    private const ulong BackpackCapacityOffset = 0x7D04;
    private const ulong BackpackFirstSlotIndex = 0x23;
    private const ulong EquippedBagGuidArrayRva = 0x8219D20;
    private const int EquippedBagGuidCapacity = 0x17;
    private const int EquippedBagGuidStride = 0x10;
    private const ulong BagInventorySlotsOffset = 0xAC0;
    private const ulong ItemIdOffset = 0x90;
    private const ulong ItemQuantityOffset = 0x190;
    private const ulong ItemFlagsOffset = 0x198;
    private const ulong ItemLockAuxiliaryOffset = 0x148;
    private const ulong ItemLockedMask = 0x800;
    private const ulong ItemDurabilitySuppressedMask = 0x8;
    private const ulong ItemDurabilityOffset = 0x19C;
    private const ulong ItemMaximumDurabilityOffset = 0x1A0;
    private const ulong ItemDescriptorOffset = 0x108;
    private const ulong ItemQualityCacheCapacityRva = 0x5D994D0;
    private const ulong ItemQualityCacheEntriesRva = 0x5D994D8;
    private const int ItemQualityCacheEntryStride = 0x48;
    private const ulong ItemQualityRecordPointerOffset = 0x40;
    private const ulong ItemBaseQualityOffset = 0x17C;
    private const ulong MoneyOffset = 0x67E8;

    internal static WowOffsetSection[] CreateSections() =>
    [
        new("actions",
        [
            new(nameof(ActionSlotsRva), "Module", WowOffsetKind.ModuleRva, ActionSlotsRva, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(ActionSlotCount), "ActionSlotArray", WowOffsetKind.Count, ActionSlotCount, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ActionSlotStride), "ActionSlotArray", WowOffsetKind.Stride, ActionSlotStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ActionTypeShift), "ActionSlotRow", WowOffsetKind.Value, ActionTypeShift, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ActionIdMask), "ActionSlotRow", WowOffsetKind.Mask, ActionIdMask, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(SpellActionTag), "ActionSlotRow", WowOffsetKind.Value, SpellActionTag, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(ItemActionTag), "ActionSlotRow", WowOffsetKind.Value, ItemActionTag, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(MacroActionTag), "ActionSlotRow", WowOffsetKind.Value, MacroActionTag, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(ActionUsabilityPrerequisiteRva), "Module", WowOffsetKind.ModuleRva, ActionUsabilityPrerequisiteRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(ActionLackingResourcesRva), "Module", WowOffsetKind.ModuleRva, ActionLackingResourcesRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(ActionUsabilityStride), "ActionUsabilityArray", WowOffsetKind.Stride, ActionUsabilityStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(NormalActionPageRva), "Module", WowOffsetKind.ModuleRva, NormalActionPageRva, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(BonusActionPageRva), "Module", WowOffsetKind.ModuleRva, BonusActionPageRva, WowOffsetType.Int32, WowOffsetEvidence.Observed),
        ]),
        new("spellbook",
        [
            new(nameof(PlayerSpellbookManagerRva), "Module", WowOffsetKind.ModuleRva, PlayerSpellbookManagerRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(SpellbookBucketCountOffset), "SpellbookManager", WowOffsetKind.FieldOffset, SpellbookBucketCountOffset, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(SpellbookBucketsOffset), "SpellbookManager", WowOffsetKind.FieldOffset, SpellbookBucketsOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(SpellbookBucketStride), "SpellbookBucketArray", WowOffsetKind.Stride, SpellbookBucketStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(SpellbookNodeNextOffset), "SpellbookNode", WowOffsetKind.FieldOffset, SpellbookNodeNextOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(KnownSpellIdOffset), "SpellbookNode", WowOffsetKind.FieldOffset, KnownSpellIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
        ]),
        new("casting",
        [
            new(nameof(CurrentGameTickRva), "Module", WowOffsetKind.ModuleRva, CurrentGameTickRva, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(CastingSpellIdOffset), "UnitObject", WowOffsetKind.FieldOffset, CastingSpellIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(CastingStartTickOffset), "UnitObject", WowOffsetKind.FieldOffset, CastingStartTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(CastingEndTickOffset), "UnitObject", WowOffsetKind.FieldOffset, CastingEndTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ChannelSpellIdOffset), "UnitObject", WowOffsetKind.FieldOffset, ChannelSpellIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(ChannelStartTickOffset), "UnitObject", WowOffsetKind.FieldOffset, ChannelStartTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(ChannelEndTickOffset), "UnitObject", WowOffsetKind.FieldOffset, ChannelEndTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(ChannelExtraDurationOffset), "UnitObject", WowOffsetKind.FieldOffset, ChannelExtraDurationOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
        ]),
        new("cooldowns",
        [
            new(nameof(CooldownHistoryRva), "Module", WowOffsetKind.ModuleRva, CooldownHistoryRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(CooldownSecondaryHistoryOffset), "CooldownHistory", WowOffsetKind.FieldOffset, CooldownSecondaryHistoryOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(CooldownListHeadOffset), "CooldownHistory", WowOffsetKind.FieldOffset, CooldownListHeadOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(CooldownNodeNextOffset), "CooldownNode", WowOffsetKind.FieldOffset, CooldownNodeNextOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(CooldownNextSentinelMask), "CooldownNode", WowOffsetKind.Mask, CooldownNextSentinelMask, WowOffsetType.UInt64, WowOffsetEvidence.StaticOnly),
            new(nameof(CooldownSpellIdOffset), "CooldownNode", WowOffsetKind.FieldOffset, CooldownSpellIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(CooldownItemIdOffset), "CooldownNode", WowOffsetKind.FieldOffset, CooldownItemIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(CooldownModRateOffset), "CooldownNode", WowOffsetKind.FieldOffset, CooldownModRateOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(SpellCooldownStartTickOffset), "CooldownNode", WowOffsetKind.FieldOffset, SpellCooldownStartTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(SpellCooldownDurationOffset), "CooldownNode", WowOffsetKind.FieldOffset, SpellCooldownDurationOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(CooldownCategoryOffset), "CooldownNode", WowOffsetKind.FieldOffset, CooldownCategoryOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(CategoryCooldownStartTickOffset), "CooldownNode", WowOffsetKind.FieldOffset, CategoryCooldownStartTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(CategoryCooldownDurationOffset), "CooldownNode", WowOffsetKind.FieldOffset, CategoryCooldownDurationOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(CooldownHeldStateOffset), "CooldownNode", WowOffsetKind.FieldOffset, CooldownHeldStateOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(RecoveryStartTickOffset), "CooldownNode", WowOffsetKind.FieldOffset, RecoveryStartTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(RecoveryCategoryOffset), "CooldownNode", WowOffsetKind.FieldOffset, RecoveryCategoryOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(RecoveryDurationOffset), "CooldownNode", WowOffsetKind.FieldOffset, RecoveryDurationOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ChargeListHeadRva), "Module", WowOffsetKind.ModuleRva, ChargeListHeadRva, WowOffsetType.Pointer64, WowOffsetEvidence.StaticOnly),
            new(nameof(ChargeNodeNextOffset), "ChargeNode", WowOffsetKind.FieldOffset, ChargeNodeNextOffset, WowOffsetType.Pointer64, WowOffsetEvidence.StaticOnly),
            new(nameof(ChargeCategoryOffset), "ChargeNode", WowOffsetKind.FieldOffset, ChargeCategoryOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(ConsumedChargeCountOffset), "ChargeNode", WowOffsetKind.FieldOffset, ConsumedChargeCountOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(ChargeModRateOffset), "ChargeNode", WowOffsetKind.FieldOffset, ChargeModRateOffset, WowOffsetType.Float32, WowOffsetEvidence.StaticOnly),
            new(nameof(ChargeRecoveryTickOffset), "ChargeNode", WowOffsetKind.FieldOffset, ChargeRecoveryTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
        ]),
        new("auras",
        [
            new(nameof(AuraArrayOffset), "UnitObject", WowOffsetKind.FieldOffset, AuraArrayOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(AuraCountOffset), "UnitObject", WowOffsetKind.FieldOffset, AuraCountOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(AuraStride), "AuraArray", WowOffsetKind.Stride, AuraStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(AuraSpellIdOffset), "AuraRow", WowOffsetKind.FieldOffset, AuraSpellIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(AuraDurationOffset), "AuraRow", WowOffsetKind.FieldOffset, AuraDurationOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(AuraExpirationTickOffset), "AuraRow", WowOffsetKind.FieldOffset, AuraExpirationTickOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(AuraModRateOffset), "AuraRow", WowOffsetKind.FieldOffset, AuraModRateOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
        ]),
        new("ui",
        [
            new(nameof(UiManagerPointerRva), "Module", WowOffsetKind.ModuleRva, UiManagerPointerRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(UiParentPointerRva), "Module", WowOffsetKind.ModuleRva, UiParentPointerRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(UiGraphicsStatePointerRva), "Module", WowOffsetKind.ModuleRva, UiGraphicsStatePointerRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(UiNativeWidthRva), "Module", WowOffsetKind.ModuleRva, UiNativeWidthRva, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiNativeHeightRva), "Module", WowOffsetKind.ModuleRva, UiNativeHeightRva, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiCoordinateScaleRva), "Module", WowOffsetKind.ModuleRva, UiCoordinateScaleRva, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameListSentinelOffset), "UiManager", WowOffsetKind.FieldOffset, UiFrameListSentinelOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(UiFrameNameOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameNameOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(UiFrameBottomOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameBottomOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameLeftOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameLeftOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameTopOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameTopOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameRightOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameRightOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameEffectiveScaleOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameEffectiveScaleOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameLayoutFlagsOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameLayoutFlagsOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameShownFlagsOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameShownFlagsOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameParentOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameParentOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(UiFrameIdOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameIdOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameListNextOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameListNextOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(UiFrameLevelOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameLevelOffset, WowOffsetType.UInt16, WowOffsetEvidence.Observed),
            new(nameof(UiFrameStrataFlagsOffset), "UiFrame", WowOffsetKind.FieldOffset, UiFrameStrataFlagsOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameShownMask), "UiFrameShownFlags", WowOffsetKind.Mask, UiFrameShownMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameVisibleMask), "UiFrameShownFlags", WowOffsetKind.Mask, UiFrameVisibleMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameValidLayoutMask), "UiFrameLayoutFlags", WowOffsetKind.Mask, UiFrameValidLayoutMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameDirtyLayoutMask), "UiFrameLayoutFlags", WowOffsetKind.Mask, UiFrameDirtyLayoutMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameStrataShift), "UiFrameStrataFlags", WowOffsetKind.Value, UiFrameStrataShift, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiFrameStrataIndexMask), "UiFrameStrataFlags", WowOffsetKind.Mask, UiFrameStrataIndexMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UiStatusBarMinOffset), "UiFrame", WowOffsetKind.FieldOffset, UiStatusBarMinOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiStatusBarMaxOffset), "UiFrame", WowOffsetKind.FieldOffset, UiStatusBarMaxOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiStatusBarCurrentOffset), "UiFrame", WowOffsetKind.FieldOffset, UiStatusBarCurrentOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(UiStatusBarHasCurrentOffset), "UiFrame", WowOffsetKind.FieldOffset, UiStatusBarHasCurrentOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(UiStatusBarTypeTagOffset), "UiFrame", WowOffsetKind.FieldOffset, UiStatusBarTypeTagOffset, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(UiStatusBarFloatTypeTag), "UiStatusBarTypeTag", WowOffsetKind.Value, UiStatusBarFloatTypeTag, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
        ]),
        new("loot",
        [
            new(nameof(CurrentLootInteractionGuidRva), "Module", WowOffsetKind.ModuleRva, CurrentLootInteractionGuidRva, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(LootSourcesSelectorRva), "Module", WowOffsetKind.ModuleRva, LootSourcesSelectorRva, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(LootSourcesInlineBaseRva), "Module", WowOffsetKind.ModuleRva, LootSourcesInlineBaseRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(LootSourcesDynamicArrayRva), "Module", WowOffsetKind.ModuleRva, LootSourcesDynamicArrayRva, WowOffsetType.Pointer64, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSourceStride), "LootSourceArray", WowOffsetKind.Stride, LootSourceStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(LootSourcesInlineCapacity), "LootSourceArray", WowOffsetKind.Count, LootSourcesInlineCapacity, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSourceInternalKeyOffset), "LootSourceRow", WowOffsetKind.FieldOffset, LootSourceInternalKeyOffset, WowOffsetType.Guid128, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSourceObjectGuidOffset), "LootSourceRow", WowOffsetKind.FieldOffset, LootSourceObjectGuidOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(LootSourceMoneyQuantityOffset), "LootSourceRow", WowOffsetKind.FieldOffset, LootSourceMoneyQuantityOffset, WowOffsetType.Int32, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSourceMoneySlotOffset), "LootSourceRow", WowOffsetKind.FieldOffset, LootSourceMoneySlotOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSourceMapInlineBaseOffset), "LootSourceRow", WowOffsetKind.FieldOffset, LootSourceMapInlineBaseOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(LootSourceMapDynamicArrayOffset), "LootSourceRow", WowOffsetKind.FieldOffset, LootSourceMapDynamicArrayOffset, WowOffsetType.Pointer64, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSourceMapSelectorOffset), "LootSourceRow", WowOffsetKind.FieldOffset, LootSourceMapSelectorOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(LootSourceMapStride), "LootSourceMapArray", WowOffsetKind.Stride, LootSourceMapStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(LootSourceMapInlineCapacity), "LootSourceMapArray", WowOffsetKind.Count, LootSourceMapInlineCapacity, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSourceMapQuantityOffset), "LootSourceMapRow", WowOffsetKind.FieldOffset, LootSourceMapQuantityOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(LootSourceMapLocalSlotOffset), "LootSourceMapRow", WowOffsetKind.FieldOffset, LootSourceMapLocalSlotOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(LootSourceMapAggregateSlotOffset), "LootSourceMapRow", WowOffsetKind.FieldOffset, LootSourceMapAggregateSlotOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(LootAggregateSelectorRva), "Module", WowOffsetKind.ModuleRva, LootAggregateSelectorRva, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(LootAggregateInlineBaseRva), "Module", WowOffsetKind.ModuleRva, LootAggregateInlineBaseRva, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(LootAggregateDynamicArrayRva), "Module", WowOffsetKind.ModuleRva, LootAggregateDynamicArrayRva, WowOffsetType.Pointer64, WowOffsetEvidence.StaticOnly),
            new(nameof(LootAggregateStride), "LootAggregateArray", WowOffsetKind.Stride, LootAggregateStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(LootCurrencyFlagOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootCurrencyFlagOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(LootMoneyFlagOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootMoneyFlagOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(LootQuantityOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootQuantityOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(LootSlotLockStateOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootSlotLockStateOffset, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSlotItemIdOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootSlotItemIdOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(LootSlotQualityOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootSlotQualityOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(LootSlotQuestStateOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootSlotQuestStateOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSlotQuestIdOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootSlotQuestIdOffset, WowOffsetType.Int32, WowOffsetEvidence.StaticOnly),
            new(nameof(LootSlotIconIdOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootSlotIconIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(LootSlotNameOffset), "LootAggregateRow", WowOffsetKind.FieldOffset, LootSlotNameOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(LootDeferredCloseGateRva), "Module", WowOffsetKind.ModuleRva, LootDeferredCloseGateRva, WowOffsetType.UInt64, WowOffsetEvidence.StaticOnly),
        ]),
        new("inventory",
        [
            new(nameof(PlayerInventorySlotsOffset), "PlayerObject", WowOffsetKind.FieldOffset, PlayerInventorySlotsOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(InventorySlotCountOffset), "GuidSlotList", WowOffsetKind.FieldOffset, InventorySlotCountOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(InventorySlotGuidArrayOffset), "GuidSlotList", WowOffsetKind.FieldOffset, InventorySlotGuidArrayOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(InventorySlotIsPlayerListOffset), "GuidSlotList", WowOffsetKind.FieldOffset, InventorySlotIsPlayerListOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(InventorySlotGuidStride), "InventorySlotGuidArray", WowOffsetKind.Stride, InventorySlotGuidStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(BackpackCapacityOffset), "PlayerObject", WowOffsetKind.FieldOffset, BackpackCapacityOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(BackpackFirstSlotIndex), "GuidSlotList", WowOffsetKind.Value, BackpackFirstSlotIndex, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(EquippedBagGuidArrayRva), "Module", WowOffsetKind.ModuleRva, EquippedBagGuidArrayRva, WowOffsetType.Guid128, WowOffsetEvidence.StaticOnly),
            new(nameof(EquippedBagGuidCapacity), "EquippedBagGuidArray", WowOffsetKind.Count, EquippedBagGuidCapacity, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(EquippedBagGuidStride), "EquippedBagGuidArray", WowOffsetKind.Stride, EquippedBagGuidStride, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(BagInventorySlotsOffset), "BagObject", WowOffsetKind.FieldOffset, BagInventorySlotsOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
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
            new(nameof(ItemQualityCacheEntryStride), "ItemQualityCacheArray", WowOffsetKind.Stride, ItemQualityCacheEntryStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ItemQualityRecordPointerOffset), "ItemQualityCacheRow", WowOffsetKind.FieldOffset, ItemQualityRecordPointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(ItemBaseQualityOffset), "MatchedItemRecord", WowOffsetKind.FieldOffset, ItemBaseQualityOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(MoneyOffset), "PlayerObject", WowOffsetKind.FieldOffset, MoneyOffset, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
        ]),
    ];
}
