namespace Wow.Infrastructure.Vmm;

internal static class Wow70790WorldOffsets
{
    // world ? runtime-70790-20261105/offsets-70790.json
    // 这些字段对应 x64 wowf 1.60.1.70790。Module 表示当前 Wow.exe 模块基址。
    // World 与 ObjectManager 均由 ModuleRva 处的指针解析。GUID 类型取高 64 位右移 58 位。类型 2 的当前玩家在 PlayerTable 中按完整 GUID 查找。
    // ObjectTable 使用 uint64 容量及条目数组指针，每槽保存 GUID 和 Entity 指针。用 Object 的 GUID 和去掉最低标记位的 Entity 回链双向校验身份。
    // 正布局由 TypeTable 的两个 int32 偏移给出。Position 直接位于 Entity 加位置偏移处，Object 从 Entity 加对象槽偏移处读指针。样例布局值 0x28 与 0xD8 仅供核对。负布局路径未实测。
    private const ulong WorldPointerRva = 0x81F8508;
    private const ulong ObjectManagerPointerRva = 0x81F8588;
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

    // position ? runtime-70790-20261105/offsets-70790.json
    // 坐标与角度为小端 float32，角度使用弧度。读取世界 XYZ 时核对身份、有限值及缓存标志，世界位置脏位为 0 才使用缓存。
    // 仅在没有有效父对象且使用普通旋转表示时，把 LocalYaw 直接作为角色世界朝向。父引用是带标签的 16 字节结构。父对象和载具变换未实测。
    // 角色与相机联合采样 413 次全部通过。重启、切图及附着状态未动态验证。
    private const ulong PositionParentReferenceOffset = 0x10;
    private const ulong PositionFlagsOffset = 0x20;
    private const ulong LocalXOffset = 0x38;
    private const ulong LocalYOffset = 0x3C;
    private const ulong LocalZOffset = 0x40;
    private const ulong LocalYawOffset = 0x48;
    private const ulong WorldXOffset = 0x7C;
    private const ulong WorldYOffset = 0x80;
    private const ulong WorldZOffset = 0x84;
    private const ulong WorldRotationMatrixOffset = 0x8C;
    private const ulong WorldPositionDirtyMask = 0x40;
    private const ulong WorldRotationDirtyMask = 0x100;
    private const ulong AlternateRotationMask = 0x1;

    // camera ? runtime-70790-20261105/offsets-70790.json
    // 从 Module 读取 CameraRoot 指针，再从 CameraRoot 读取 Camera 指针。普通未附着相机取已确认正交的前向向量。yaw = atan2(y, x) 后归一到 [0, 2π)，pitchDown = -asin(clamp(z, -1, 1))。正 pitchDown 表示俯视，角度单位为弧度。
    // 基础 yaw 与 pitch 还有附加和跟随参考角参与。附着 GUID 的高类型非零时还涉及父变换，该场景未动态验证。
    // 有效视场角为 clamp(BaseFov + FovDelta, π/180, 179π/180)。本次未动态改变 FOV 增量，水平或垂直投影轴和像素投影未验证。
    // 有 1649 个有效受控相机样本。缩放目标距离和平滑距离是两项独立字段。
    private const ulong CameraRootPointerRva = 0x641BAA0;
    private const ulong CameraPointerOffset = 0x480;
    private const ulong CameraOriginXOffset = 0x10;
    private const ulong CameraOriginYOffset = 0x14;
    private const ulong CameraOriginZOffset = 0x18;
    private const ulong ForwardXOffset = 0x1C;
    private const ulong ForwardYOffset = 0x20;
    private const ulong ForwardZOffset = 0x24;
    private const ulong LateralVectorOffset = 0x28;
    private const ulong UpVectorOffset = 0x34;
    private const ulong BaseFovOffset = 0x40;
    private const ulong FollowedGuidOffset = 0x98;
    private const ulong AttachmentGuidHigh64Offset = 0xB8;
    private const ulong BaseYawOffset = 0x154;
    private const ulong BasePitchOffset = 0x158;
    private const ulong BaseRollOffset = 0x15C;
    private const ulong AdditionalYawOffset = 0x160;
    private const ulong AdditionalPitchOffset = 0x164;
    private const ulong FovDeltaOffset = 0x168;
    private const ulong FollowedPositionCacheOffset = 0x23C;
    private const ulong TargetHeightOffset = 0x250;
    private const ulong ReferenceYawOffset = 0x264;
    private const ulong TargetZoomOffset = 0x274;
    private const ulong SmoothedZoomOffset = 0x278;

    // entities ? runtime-70790-20261105/ui-business/entity-70790/entity-offsets-70790.json
    // 用 OrdinaryUnitTable 的容量和槽格式遍历客户端已加载的类型 8、9、10 普通单位，跳过非活跃 Entity。留存快照观察到类型 8 和 10。Unit 使用 world 节说明的 Object 布局。
    // NPC 条目从 GUID 高 64 位按 (high >> 6) & 0x7FFFFF 提取，与 Unit 的条目和 TemplateRecord 编号交叉核验。45 个有效单位的三方编号、模板名称和坐标均一致。
    // 基础 UTF-8 零结尾模板名要有界读取。完整显示名还可能来自女性模板、宠物自定义名、覆盖身份等路径。
    // 普通单位表含友方、宠物和尸体。归属、玩家控制、目标、阵营和可攻击规则各有独立语义。TapDenied 未置位不足以确认可攻击或可拾取。
    private const ulong OrdinaryUnitTableOffset = 0x88;
    private const ulong OrdinaryUnitGuidType8 = 0x8;
    private const ulong OrdinaryUnitGuidType9 = 0x9;
    private const ulong OrdinaryUnitGuidType10 = 0xA;
    private const ulong EntityInactiveOffset = 0x14;
    private const ulong NpcEntryGuidShift = 0x6;
    private const ulong NpcEntryGuidMask = 0x7FFFFF;
    private const ulong UnitNpcEntryOffset = 0x90;
    private const ulong DynamicUnitFlagsOffset = 0x94;
    private const ulong TapDeniedMask = 0x10;
    private const ulong TemplateRecordPointerOffset = 0x120;
    private const ulong TemplateBaseNamePointerOffset = 0x170;
    private const ulong TemplateBaseNameLengthRawOffset = 0x178;
    private const ulong TemplateFemaleNamePointerOffset = 0x210;
    private const ulong TemplateFemaleNameLengthRawOffset = 0x218;
    private const ulong TemplateNpcEntryOffset = 0x2B0;
    private const ulong DirectOverrideNamePointerOffset = 0x238;
    private const ulong UnitGenderOffset = 0x1E1F;
    private const ulong CreatureTypeIdOffset = 0x1E20;
    private const ulong FactionTemplateIdOffset = 0x1E54;
    private const ulong PlayerControlledMask = 0x8;
    private const ulong PossessedMask = 0x1000000;
    private const ulong UninteractableFlagMask = 0x2000000;
    private const ulong CharmerGuidOffset = 0x1D68;
    private const ulong OwnerOrControllerGuidFirstOffset = 0x1D78;
    private const ulong OwnerOrControllerGuidSecondOffset = 0x1D88;
    private const ulong FamilyOverrideIdOffset = 0x1E7C;
    private const ulong TemplateFamilyIdOffset = 0x7C;
    private const ulong TemplateClassificationRawOffset = 0x80;

    // unit-state ? runtime-70790-20261105/ui-business/unit-state/unit-state-offsets.json
    // 普通状态实验 2751 条全部通过身份与结构校验。原始生命、预测生命和上限是独立字段。普通生命显示还取决于缩放及覆盖分支。
    // 玩家资源槽索引为 ClassPowerIndexTable[(ClassId - 1) * 30 + PowerType]，每项为 int32。普通 NPC 默认资源在槽 0。资源显示值还可能应用资源类型的显示除数。
    // 选中目标模式为 4 时目标为空，即便全局 GUID 非零。UnitTargetGuid 则是单位当前指向的目标。焦点和正向鬼魂状态没有动态确认。
    // 普通死亡条件观察为原始生命不大于 0。特殊检查标志仅表示要进入另一段判定。角色名称、种族和特殊载具资源未由此证据动态验证。
    private const ulong ClassIdOffset = 0x1E1D;
    private const ulong PowerTypeOffset = 0x1E21;
    private const ulong LevelRawOffset = 0x1E38;
    private const ulong LevelOverrideOffset = 0x1E3C;
    private const ulong HealthRawOffset = 0x1E28;
    private const ulong HealthPredictedRawOffset = 0x1BB8;
    private const ulong HealthMaxRawOffset = 0x1E30;
    private const ulong HealthOverrideGuidOffset = 0x1DC8;
    private const ulong ScalingRecordIdOffset = 0x1E40;
    private const ulong ClassPowerIndexTablePointerRva = 0x820A758;
    private const int PowerTypesPerClass = 0x1E;
    private const ulong PowerCurrentArrayOffset = 0x1BC0;
    private const ulong PowerMaxArrayOffset = 0x20F0;
    private const int PowerElementStride = 0x4;
    private const ulong UnitFlagsOffset = 0x1E58;
    private const ulong CombatMask = 0x80000;
    private const ulong UnitFlags2Offset = 0x1E60;
    private const ulong SpecialDeathCheckMask = 0x2000;
    private const ulong PlayerGhostFlagsOffset = 0x26D8;
    private const ulong PlayerGhostMask = 0x10;
    private const ulong UnitTargetGuidOffset = 0x1DB8;
    private const ulong SelectedTargetGuidRva = 0x7FF6008;
    private const ulong SelectedTargetModeRva = 0x7FF6018;
    private const ulong EmptyTargetMode = 0x4;
    private const ulong FocusGuidRva = 0x7FF6070;
    private const ulong MovementPointerOffset = 0xA8;
    private const ulong CurrentSpeedOffset = 0x234;
    private const ulong RunSpeedOffset = 0x23C;
    private const ulong SwimSpeedOffset = 0x244;
    private const ulong FlightSpeedOffset = 0x250;

    internal static WowOffsetSection[] CreateSections() =>
    [
        new("world",
        [
            new(nameof(WorldPointerRva), "Module", WowOffsetKind.ModuleRva, WorldPointerRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(ObjectManagerPointerRva), "Module", WowOffsetKind.ModuleRva, ObjectManagerPointerRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(LocalPlayerGuidOffset), "World", WowOffsetKind.FieldOffset, LocalPlayerGuidOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(MapIdOffset), "World", WowOffsetKind.FieldOffset, MapIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(GuidTypeShift), "GuidHigh64", WowOffsetKind.Value, GuidTypeShift, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PlayerGuidType), "GuidType", WowOffsetKind.Value, PlayerGuidType, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PlayerTableOffset), "ObjectManager", WowOffsetKind.FieldOffset, PlayerTableOffset, WowOffsetType.ObjectTable, WowOffsetEvidence.Observed),
            new(nameof(ObjectTableCapacityOffset), "ObjectTable", WowOffsetKind.FieldOffset, ObjectTableCapacityOffset, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(ObjectTableEntriesPointerOffset), "ObjectTable", WowOffsetKind.FieldOffset, ObjectTableEntriesPointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(ObjectTableSlotStride), "ObjectTableEntries", WowOffsetKind.Stride, ObjectTableSlotStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ObjectTableSlotGuidOffset), "ObjectTableSlot", WowOffsetKind.FieldOffset, ObjectTableSlotGuidOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(ObjectTableSlotEntityPointerOffset), "ObjectTableSlot", WowOffsetKind.FieldOffset, ObjectTableSlotEntityPointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(TypeTablePointerOffset), "Entity", WowOffsetKind.FieldOffset, TypeTablePointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(PositionComponentLayoutOffset), "TypeTable", WowOffsetKind.FieldOffset, PositionComponentLayoutOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(ObjectPointerSlotLayoutOffset), "TypeTable", WowOffsetKind.FieldOffset, ObjectPointerSlotLayoutOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(ObjectEntityTaggedPointerOffset), "Object", WowOffsetKind.FieldOffset, ObjectEntityTaggedPointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(ObjectEntityPointerTagMask), "ObjectEntityTaggedPointer", WowOffsetKind.Mask, ObjectEntityPointerTagMask, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(ObjectGuidOffset), "Object", WowOffsetKind.FieldOffset, ObjectGuidOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
        ]),
        new("position",
        [
            new(nameof(PositionParentReferenceOffset), "Position", WowOffsetKind.FieldOffset, PositionParentReferenceOffset, WowOffsetType.Bytes16, WowOffsetEvidence.Observed),
            new(nameof(PositionFlagsOffset), "Position", WowOffsetKind.FieldOffset, PositionFlagsOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(LocalXOffset), "Position", WowOffsetKind.FieldOffset, LocalXOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(LocalYOffset), "Position", WowOffsetKind.FieldOffset, LocalYOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(LocalZOffset), "Position", WowOffsetKind.FieldOffset, LocalZOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(LocalYawOffset), "Position", WowOffsetKind.FieldOffset, LocalYawOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(WorldXOffset), "Position", WowOffsetKind.FieldOffset, WorldXOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(WorldYOffset), "Position", WowOffsetKind.FieldOffset, WorldYOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(WorldZOffset), "Position", WowOffsetKind.FieldOffset, WorldZOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(WorldRotationMatrixOffset), "Position", WowOffsetKind.FieldOffset, WorldRotationMatrixOffset, WowOffsetType.Float32Array9, WowOffsetEvidence.Observed),
            new(nameof(WorldPositionDirtyMask), "PositionFlags", WowOffsetKind.Mask, WorldPositionDirtyMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(WorldRotationDirtyMask), "PositionFlags", WowOffsetKind.Mask, WorldRotationDirtyMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(AlternateRotationMask), "PositionFlags", WowOffsetKind.Mask, AlternateRotationMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
        ]),
        new("camera",
        [
            new(nameof(CameraRootPointerRva), "Module", WowOffsetKind.ModuleRva, CameraRootPointerRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(CameraPointerOffset), "CameraRoot", WowOffsetKind.FieldOffset, CameraPointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(CameraOriginXOffset), "Camera", WowOffsetKind.FieldOffset, CameraOriginXOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(CameraOriginYOffset), "Camera", WowOffsetKind.FieldOffset, CameraOriginYOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(CameraOriginZOffset), "Camera", WowOffsetKind.FieldOffset, CameraOriginZOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(ForwardXOffset), "Camera", WowOffsetKind.FieldOffset, ForwardXOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(ForwardYOffset), "Camera", WowOffsetKind.FieldOffset, ForwardYOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(ForwardZOffset), "Camera", WowOffsetKind.FieldOffset, ForwardZOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(LateralVectorOffset), "Camera", WowOffsetKind.FieldOffset, LateralVectorOffset, WowOffsetType.Float32Array3, WowOffsetEvidence.Observed),
            new(nameof(UpVectorOffset), "Camera", WowOffsetKind.FieldOffset, UpVectorOffset, WowOffsetType.Float32Array3, WowOffsetEvidence.Observed),
            new(nameof(BaseFovOffset), "Camera", WowOffsetKind.FieldOffset, BaseFovOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(FollowedGuidOffset), "Camera", WowOffsetKind.FieldOffset, FollowedGuidOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(AttachmentGuidHigh64Offset), "Camera", WowOffsetKind.FieldOffset, AttachmentGuidHigh64Offset, WowOffsetType.UInt64, WowOffsetEvidence.StaticOnly),
            new(nameof(BaseYawOffset), "Camera", WowOffsetKind.FieldOffset, BaseYawOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(BasePitchOffset), "Camera", WowOffsetKind.FieldOffset, BasePitchOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(BaseRollOffset), "Camera", WowOffsetKind.FieldOffset, BaseRollOffset, WowOffsetType.Float32, WowOffsetEvidence.StaticOnly),
            new(nameof(AdditionalYawOffset), "Camera", WowOffsetKind.FieldOffset, AdditionalYawOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(AdditionalPitchOffset), "Camera", WowOffsetKind.FieldOffset, AdditionalPitchOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(FovDeltaOffset), "Camera", WowOffsetKind.FieldOffset, FovDeltaOffset, WowOffsetType.Float32, WowOffsetEvidence.StaticOnly),
            new(nameof(FollowedPositionCacheOffset), "Camera", WowOffsetKind.FieldOffset, FollowedPositionCacheOffset, WowOffsetType.Float32Array3, WowOffsetEvidence.Observed),
            new(nameof(TargetHeightOffset), "Camera", WowOffsetKind.FieldOffset, TargetHeightOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(ReferenceYawOffset), "Camera", WowOffsetKind.FieldOffset, ReferenceYawOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(TargetZoomOffset), "Camera", WowOffsetKind.FieldOffset, TargetZoomOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(SmoothedZoomOffset), "Camera", WowOffsetKind.FieldOffset, SmoothedZoomOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
        ]),
        new("entities",
        [
            new(nameof(OrdinaryUnitTableOffset), "ObjectManager", WowOffsetKind.FieldOffset, OrdinaryUnitTableOffset, WowOffsetType.ObjectTable, WowOffsetEvidence.Observed),
            new(nameof(OrdinaryUnitGuidType8), "GuidType", WowOffsetKind.Value, OrdinaryUnitGuidType8, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(OrdinaryUnitGuidType9), "GuidType", WowOffsetKind.Value, OrdinaryUnitGuidType9, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(OrdinaryUnitGuidType10), "GuidType", WowOffsetKind.Value, OrdinaryUnitGuidType10, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(EntityInactiveOffset), "Entity", WowOffsetKind.FieldOffset, EntityInactiveOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(NpcEntryGuidShift), "GuidHigh64", WowOffsetKind.Value, NpcEntryGuidShift, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(NpcEntryGuidMask), "GuidHigh64", WowOffsetKind.Mask, NpcEntryGuidMask, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(UnitNpcEntryOffset), "Unit", WowOffsetKind.FieldOffset, UnitNpcEntryOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(DynamicUnitFlagsOffset), "Unit", WowOffsetKind.FieldOffset, DynamicUnitFlagsOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(TapDeniedMask), "DynamicUnitFlags", WowOffsetKind.Mask, TapDeniedMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(TemplateRecordPointerOffset), "Unit", WowOffsetKind.FieldOffset, TemplateRecordPointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(TemplateBaseNamePointerOffset), "TemplateRecord", WowOffsetKind.FieldOffset, TemplateBaseNamePointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(TemplateBaseNameLengthRawOffset), "TemplateRecord", WowOffsetKind.FieldOffset, TemplateBaseNameLengthRawOffset, WowOffsetType.UInt64, WowOffsetEvidence.Observed),
            new(nameof(TemplateFemaleNamePointerOffset), "TemplateRecord", WowOffsetKind.FieldOffset, TemplateFemaleNamePointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.StaticOnly),
            new(nameof(TemplateFemaleNameLengthRawOffset), "TemplateRecord", WowOffsetKind.FieldOffset, TemplateFemaleNameLengthRawOffset, WowOffsetType.UInt64, WowOffsetEvidence.StaticOnly),
            new(nameof(TemplateNpcEntryOffset), "TemplateRecord", WowOffsetKind.FieldOffset, TemplateNpcEntryOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(DirectOverrideNamePointerOffset), "Unit", WowOffsetKind.FieldOffset, DirectOverrideNamePointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.StaticOnly),
            new(nameof(UnitGenderOffset), "Unit", WowOffsetKind.FieldOffset, UnitGenderOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(CreatureTypeIdOffset), "Unit", WowOffsetKind.FieldOffset, CreatureTypeIdOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(FactionTemplateIdOffset), "Unit", WowOffsetKind.FieldOffset, FactionTemplateIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PlayerControlledMask), "UnitFlags", WowOffsetKind.Mask, PlayerControlledMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(PossessedMask), "UnitFlags", WowOffsetKind.Mask, PossessedMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(UninteractableFlagMask), "UnitFlags", WowOffsetKind.Mask, UninteractableFlagMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(CharmerGuidOffset), "Unit", WowOffsetKind.FieldOffset, CharmerGuidOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(OwnerOrControllerGuidFirstOffset), "Unit", WowOffsetKind.FieldOffset, OwnerOrControllerGuidFirstOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(OwnerOrControllerGuidSecondOffset), "Unit", WowOffsetKind.FieldOffset, OwnerOrControllerGuidSecondOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(FamilyOverrideIdOffset), "Unit", WowOffsetKind.FieldOffset, FamilyOverrideIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(TemplateFamilyIdOffset), "TemplateRecord", WowOffsetKind.FieldOffset, TemplateFamilyIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(TemplateClassificationRawOffset), "TemplateRecord", WowOffsetKind.FieldOffset, TemplateClassificationRawOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
        ]),
        new("unit-state",
        [
            new(nameof(ClassIdOffset), "Object", WowOffsetKind.FieldOffset, ClassIdOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(PowerTypeOffset), "Object", WowOffsetKind.FieldOffset, PowerTypeOffset, WowOffsetType.UInt8, WowOffsetEvidence.Observed),
            new(nameof(LevelRawOffset), "Object", WowOffsetKind.FieldOffset, LevelRawOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(LevelOverrideOffset), "Object", WowOffsetKind.FieldOffset, LevelOverrideOffset, WowOffsetType.Int32, WowOffsetEvidence.Observed),
            new(nameof(HealthRawOffset), "Object", WowOffsetKind.FieldOffset, HealthRawOffset, WowOffsetType.Int64, WowOffsetEvidence.Observed),
            new(nameof(HealthPredictedRawOffset), "Object", WowOffsetKind.FieldOffset, HealthPredictedRawOffset, WowOffsetType.Int64, WowOffsetEvidence.Observed),
            new(nameof(HealthMaxRawOffset), "Object", WowOffsetKind.FieldOffset, HealthMaxRawOffset, WowOffsetType.Int64, WowOffsetEvidence.Observed),
            new(nameof(HealthOverrideGuidOffset), "Object", WowOffsetKind.FieldOffset, HealthOverrideGuidOffset, WowOffsetType.Guid128, WowOffsetEvidence.StaticOnly),
            new(nameof(ScalingRecordIdOffset), "Object", WowOffsetKind.FieldOffset, ScalingRecordIdOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(ClassPowerIndexTablePointerRva), "Module", WowOffsetKind.ModuleRva, ClassPowerIndexTablePointerRva, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(PowerTypesPerClass), "ClassPowerIndexTable", WowOffsetKind.Count, PowerTypesPerClass, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(PowerCurrentArrayOffset), "Object", WowOffsetKind.FieldOffset, PowerCurrentArrayOffset, WowOffsetType.Int32Array, WowOffsetEvidence.Observed),
            new(nameof(PowerMaxArrayOffset), "Object", WowOffsetKind.FieldOffset, PowerMaxArrayOffset, WowOffsetType.Int32Array, WowOffsetEvidence.Observed),
            new(nameof(PowerElementStride), "PowerArray", WowOffsetKind.Stride, PowerElementStride, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UnitFlagsOffset), "Object", WowOffsetKind.FieldOffset, UnitFlagsOffset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(CombatMask), "UnitFlags", WowOffsetKind.Mask, CombatMask, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(UnitFlags2Offset), "Object", WowOffsetKind.FieldOffset, UnitFlags2Offset, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(SpecialDeathCheckMask), "UnitFlags2", WowOffsetKind.Mask, SpecialDeathCheckMask, WowOffsetType.UInt32, WowOffsetEvidence.StaticOnly),
            new(nameof(PlayerGhostFlagsOffset), "PlayerObject", WowOffsetKind.FieldOffset, PlayerGhostFlagsOffset, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(PlayerGhostMask), "PlayerGhostFlags", WowOffsetKind.Mask, PlayerGhostMask, WowOffsetType.UInt8, WowOffsetEvidence.StaticOnly),
            new(nameof(UnitTargetGuidOffset), "Object", WowOffsetKind.FieldOffset, UnitTargetGuidOffset, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(SelectedTargetGuidRva), "Module", WowOffsetKind.ModuleRva, SelectedTargetGuidRva, WowOffsetType.Guid128, WowOffsetEvidence.Observed),
            new(nameof(SelectedTargetModeRva), "Module", WowOffsetKind.ModuleRva, SelectedTargetModeRva, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(EmptyTargetMode), "SelectedTargetMode", WowOffsetKind.Value, EmptyTargetMode, WowOffsetType.UInt32, WowOffsetEvidence.Observed),
            new(nameof(FocusGuidRva), "Module", WowOffsetKind.ModuleRva, FocusGuidRva, WowOffsetType.Guid128, WowOffsetEvidence.StaticOnly),
            new(nameof(MovementPointerOffset), "Object", WowOffsetKind.FieldOffset, MovementPointerOffset, WowOffsetType.Pointer64, WowOffsetEvidence.Observed),
            new(nameof(CurrentSpeedOffset), "Movement", WowOffsetKind.FieldOffset, CurrentSpeedOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(RunSpeedOffset), "Movement", WowOffsetKind.FieldOffset, RunSpeedOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(SwimSpeedOffset), "Movement", WowOffsetKind.FieldOffset, SwimSpeedOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
            new(nameof(FlightSpeedOffset), "Movement", WowOffsetKind.FieldOffset, FlightSpeedOffset, WowOffsetType.Float32, WowOffsetEvidence.Observed),
        ]),
    ];
}
