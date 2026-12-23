namespace Wow.Infrastructure.Vmm;

internal static class Wow71619CodeSignatures
{
    internal const string SpellHistoryPattern = "F6 87 78 01 00 00 04 75 ?? 8B 55 38 48 8D 0D ?? ?? ?? ?? 45 8B C6 E8 ?? ?? ?? ?? E8";

    internal static WowCodeSignature[] Create() => Wow71542CodeSignatures.Create()
        .Select(signature => signature with
        {
            MatchRva = RelocatedRva(signature.Name),
            Pattern = signature.Name switch
            {
                "Quest目标结果字段" => "48 8D 55 28 48 8B CB E8 ?? ?? ?? ?? 48 8B 0B 4C 8D 05 ?? ?? ?? ?? 41 B9 04 00 00 00 8B D7 E8 ?? ?? ?? ?? 48 8D 55 50",
                "SpellHistory静态对象" => SpellHistoryPattern,
                _ => signature.Pattern
            }
        })
        .ToArray();

    private static uint RelocatedRva(string name) => name switch
    {
        "GameObject遍历" => 0x2FD6320,
        "NPC通用功能标志" => 0x6DC6D5,
        "修理NPC" => 0x2DDF919,
        "飞行管理员" => 0x2773DF6,
        "出租飞行状态" => 0x1E4EC6B,
        "FrameScript全局状态" => 0x6C42C0,
        "世界坐标" => 0x2F0110,
        "对象管理器" => 0x2083ADB,
        "威胁哈希查找" => 0x27A7D40,
        "Quest缓存和目标数组" => 0x2AAC1EB,
        "Quest目标结果字段" => 0x19E4BF2,
        "Quest缓存目标数量" => 0x2AAC1B6,
        "任务数量和数组" => 0x2ABC864,
        "任务记录大小" => 0x2ABC884,
        "Aura槽遍历" => 0x2797110,
        "角色名字" => 0x2777860,
        "背包GUID表" => 0x2C8F660,
        "下落状态" => 0x1E03F23,
        "装备实例快照" => 0x2E01918,
        "耐久度" => 0x25AA756,
        "背包统一槽映射" => 0x2C8F753,
        "活动宠物GUID数组" => 0x2B4CCE4,
        "图腾记录数组" => 0x1CE1D29,
        "Unit OwnerGUID" => 0x2B4CD5A,
        "攻击判定" => 0x2772930,
        "怪物遍历" => 0x2FD6309,
        "SpellHistory静态对象" => 0x25C3F4D,
        "冷却节点遍历" => 0x261EAC6,
        "拾取槽数组" => 0x2B40834,
        "拾取槽记录" => 0x2B40F3E,
        "尸体有无拾取物" => 0x2760730,
        "施法" => 0x2FD92D2,
        "引导" => 0x2FD9A3B,
        "对象类型表" => 0x2FD6309,
        "TargetGUID字段" => 0x2FACE40,
        "WorldFrame和相机" => 0x32859B,
        "相机位置和旋转矩阵" => 0x325A0C,
        "移动速度" => 0x2750F3E,
        "等级" => 0x287AC30,
        "物品槽解析" => 0x2853A88,
        "当前能量" => 0x2FD79C3,
        "最大能量" => 0x2FD7AC2,
        "装备GUID容器" => 0x2853A40,
        "队伍团队全局" => 0x2FAE9B4,
        "关系计算" => 0x2771500,
        "单位等级覆盖及原始等级" => 0x2793720,
        "怪物血量和存活" => 0x1E3A7F5,
        "怪物最大血量" => 0x2FD7A95,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };
}
