namespace Wow.Infrastructure.Vmm;

internal static class Wow71542CodeSignatures
{
    internal const string SpellHistoryPattern = "F6 87 78 01 00 00 04 75 ?? 8B 55 30 48 8D 0D ?? ?? ?? ?? 45 8B C6 E8 ?? ?? ?? ?? E8";

    internal static WowCodeSignature[] Create() => Wow71309CodeSignatures.Create()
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
        "GameObject遍历" => 0x30DF9D0,
        "NPC通用功能标志" => 0x6D25F5,
        "修理NPC" => 0x2EE75F9,
        "飞行管理员" => 0x2876BB6,
        "出租飞行状态" => 0x1F4AA4B,
        "FrameScript全局状态" => 0x6BA1D0,
        "世界坐标" => 0x2E56D0,
        "对象管理器" => 0x218DA2B,
        "威胁哈希查找" => 0x28A9E60,
        "Quest缓存和目标数组" => 0x2BB110B,
        "Quest目标结果字段" => 0x1B0AC87,
        "Quest缓存目标数量" => 0x2BB10D6,
        "任务数量和数组" => 0x2BC17B4,
        "任务记录大小" => 0x2BC17D4,
        "Aura槽遍历" => 0x2899870,
        "角色名字" => 0x287A620,
        "背包GUID表" => 0x2D964F0,
        "下落状态" => 0x1EFCEF3,
        "装备实例快照" => 0x2F09788,
        "耐久度" => 0x26B0406,
        "背包统一槽映射" => 0x2D965E3,
        "活动宠物GUID数组" => 0x2C52894,
        "图腾记录数组" => 0x1DCCCB9,
        "Unit OwnerGUID" => 0x2C5290A,
        "攻击判定" => 0x28756F0,
        "怪物遍历" => 0x30DF9B9,
        "SpellHistory静态对象" => 0x26C9574,
        "冷却节点遍历" => 0x2724636,
        "拾取槽数组" => 0x2C46044,
        "拾取槽记录" => 0x2C4677E,
        "尸体有无拾取物" => 0x2863370,
        "施法" => 0x30E2862,
        "引导" => 0x30E2FCB,
        "对象类型表" => 0x30DF9B9,
        "TargetGUID字段" => 0x30B5E20,
        "WorldFrame和相机" => 0x31D1DB,
        "相机位置和旋转矩阵" => 0x31A64C,
        "移动速度" => 0x2853B4E,
        "等级" => 0x297BD50,
        "物品槽解析" => 0x2954DD8,
        "当前能量" => 0x30E0F63,
        "最大能量" => 0x30E1062,
        "装备GUID容器" => 0x2954D90,
        "队伍团队全局" => 0x30B7984,
        "关系计算" => 0x28742C0,
        "单位等级覆盖及原始等级" => 0x2896250,
        "怪物血量和存活" => 0x1F35B34,
        "怪物最大血量" => 0x30E1035,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };
}
