namespace Wow.Infrastructure.Vmm;

internal static class Wow71346CodeSignatures
{
    // The 71346 client matches the same instruction patterns at these RVAs.
    internal static WowCodeSignature[] Create() => Wow71309CodeSignatures.Create()
        .Select(signature => signature with { MatchRva = RelocatedRva(signature.Name) })
        .ToArray();

    private static uint RelocatedRva(string name) => name switch
    {
        "GameObject遍历" => 0x2EAB8D0,
        "NPC通用功能标志" => 0x6D3E45,
        "修理NPC" => 0x2CB74D9,
        "飞行管理员" => 0x2657196,
        "出租飞行状态" => 0x1D48C3B,
        "FrameScript全局状态" => 0x6BBA40,
        "世界坐标" => 0x2E72E0,
        "对象管理器" => 0x1F70F8B,
        "威胁哈希查找" => 0x268AB30,
        "Quest缓存和目标数组" => 0x2987BFB,
        "Quest目标结果字段" => 0x196E4B4,
        "Quest缓存目标数量" => 0x2987BC6,
        "任务数量和数组" => 0x29982B4,
        "任务记录大小" => 0x29982D4,
        "Aura槽遍历" => 0x2679E90,
        "角色名字" => 0x265AC00,
        "背包GUID表" => 0x2B68D80,
        "下落状态" => 0x1D01753,
        "装备实例快照" => 0x2CD95F8,
        "耐久度" => 0x24921E6,
        "背包统一槽映射" => 0x2B68E73,
        "活动宠物GUID数组" => 0x2A274F4,
        "图腾记录数组" => 0x1BECE79,
        "Unit OwnerGUID" => 0x2A2756A,
        "攻击判定" => 0x2655CC0,
        "怪物遍历" => 0x2EAB8B9,
        "SpellHistory静态对象" => 0x24AB92D,
        "冷却节点遍历" => 0x25042A6,
        "拾取槽数组" => 0x2A1B454,
        "拾取槽记录" => 0x2A1BB3E,
        "尸体有无拾取物" => 0x2643970,
        "施法" => 0x2EAE8A2,
        "引导" => 0x2EAF00B,
        "对象类型表" => 0x2EAB8B9,
        "TargetGUID字段" => 0x2E825C0,
        "WorldFrame和相机" => 0x31E9FB,
        "相机位置和旋转矩阵" => 0x31BE6C,
        "移动速度" => 0x263412E,
        "等级" => 0x275D960,
        "物品槽解析" => 0x2736728,
        "当前能量" => 0x2EACF73,
        "最大能量" => 0x2EAD072,
        "装备GUID容器" => 0x27366E0,
        "队伍团队全局" => 0x2E84134,
        "关系计算" => 0x2654890,
        "单位等级覆盖及原始等级" => 0x2676480,
        "怪物血量和存活" => 0x1D355E5,
        "怪物最大血量" => 0x2EAD045,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };
}
