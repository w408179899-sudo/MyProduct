namespace Wow.Infrastructure.Vmm;

internal static class Wow71427CodeSignatures
{
    // The 71427 client matches the same instruction patterns at these RVAs.
    internal static WowCodeSignature[] Create() => Wow71309CodeSignatures.Create()
        .Select(signature => signature with { MatchRva = RelocatedRva(signature.Name) })
        .ToArray();

    private static uint RelocatedRva(string name) => name switch
    {
        "GameObject遍历" => 0x3095200,
        "NPC通用功能标志" => 0x6E1BF5,
        "修理NPC" => 0x2E9CA39,
        "飞行管理员" => 0x2827EE6,
        "出租飞行状态" => 0x1EEFB8B,
        "FrameScript全局状态" => 0x6C97D0,
        "世界坐标" => 0x2EEBD0,
        "对象管理器" => 0x212CCDB,
        "威胁哈希查找" => 0x285C4A0,
        "Quest缓存和目标数组" => 0x2B6494B,
        "Quest目标结果字段" => 0x1AC5344,
        "Quest缓存目标数量" => 0x2B64916,
        "任务数量和数组" => 0x2B75484,
        "任务记录大小" => 0x2B754A4,
        "Aura槽遍历" => 0x284B080,
        "角色名字" => 0x282B971,
        "背包GUID表" => 0x2D4A470,
        "下落状态" => 0x1EA30C3,
        "装备实例快照" => 0x2EBEFD8,
        "耐久度" => 0x265A606,
        "背包统一槽映射" => 0x2D4A563,
        "活动宠物GUID数组" => 0x2C06904,
        "图腾记录数组" => 0x1D78F99,
        "Unit OwnerGUID" => 0x2C0697A,
        "攻击判定" => 0x2826A10,
        "怪物遍历" => 0x30951E9,
        "SpellHistory静态对象" => 0x2673F6A,
        "冷却节点遍历" => 0x26D0496,
        "拾取槽数组" => 0x2BF9E64,
        "拾取槽记录" => 0x2BFA4EE,
        "尸体有无拾取物" => 0x28147F0,
        "施法" => 0x30981B2,
        "引导" => 0x309891B,
        "对象类型表" => 0x30951E9,
        "TargetGUID字段" => 0x306B6D0,
        "WorldFrame和相机" => 0x327E33,
        "相机位置和旋转矩阵" => 0x32529C,
        "移动速度" => 0x2804F2E,
        "等级" => 0x292FE20,
        "物品槽解析" => 0x2908D48,
        "当前能量" => 0x30968A3,
        "最大能量" => 0x30969A2,
        "装备GUID容器" => 0x2908D00,
        "队伍团队全局" => 0x306D234,
        "关系计算" => 0x28255E0,
        "单位等级覆盖及原始等级" => 0x2847870,
        "怪物血量和存活" => 0x1EDAFB4,
        "怪物最大血量" => 0x3096975,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };
}
