using System.Reflection;

namespace Wow.Core.Accounts;

internal enum PanelKey { M, L, P, O, U, C, J, K }
internal enum BehaviorGroup { Movement, Panels, Bags, Rest, Selection, Combat }

// Keep IDs and enum names stable: IPC uses IDs, seeded model streams use names.
internal enum BehaviorSocket
{
    [Slider(BehaviorGroup.Movement, "跳跃频率", "Jump frequency", "activity", .50)]
    JumpFrequency = 1,
    [Slider(BehaviorGroup.Movement, "连续跳跃倾向", "Repeat jump preference", "activity", .30)]
    RepeatJump = 2,
    [Slider(BehaviorGroup.Movement, "单组跳跃次数", "Jumps per group")]
    JumpCount = 3,
    [Slider(BehaviorGroup.Movement, "首跳距离", "First jump distance")]
    FirstJumpDistance = 4,
    [Slider(BehaviorGroup.Movement, "普通跳跃距离间隔", "Jump spacing")]
    JumpSpacing = 5,
    [Slider(BehaviorGroup.Movement, "普通跳跃时间间隔", "Jump interval", "activity", -.25)]
    JumpInterval = 6,

    [Slider(BehaviorGroup.Panels, "面板查看频率", "Panel frequency", "browsing", .40)]
    PanelFrequency = 7,
    [Slider(BehaviorGroup.Panels, "面板停留时长", "Panel duration")]
    PanelDuration = 8,
    [Slider(BehaviorGroup.Panels, "地图权重 · M", "Map weight · M", PanelKey.M)]
    PanelM = 9,
    [Slider(BehaviorGroup.Panels, "任务权重 · L", "Quest log weight · L", PanelKey.L)]
    PanelL = 10,
    [Slider(BehaviorGroup.Panels, "技能权重 · P", "Spellbook weight · P", PanelKey.P)]
    PanelP = 11,
    [Slider(BehaviorGroup.Panels, "社交权重 · O", "Social weight · O", PanelKey.O)]
    PanelO = 12,
    [Slider(BehaviorGroup.Panels, "角色窗口权重 · U", "Character weight · U", PanelKey.U)]
    PanelU = 13,
    [Slider(BehaviorGroup.Panels, "角色窗口权重 · C", "Character weight · C", PanelKey.C)]
    PanelC = 14,
    [Slider(BehaviorGroup.Panels, "公会权重 · J", "Guild weight · J", PanelKey.J)]
    PanelJ = 15,
    [Slider(BehaviorGroup.Panels, "专业权重 · K", "Professions weight · K", PanelKey.K)]
    PanelK = 16,

    [Slider(BehaviorGroup.Bags, "背包抽取权重", "Bag weight")]
    BagPreference = 17,
    [Slider(BehaviorGroup.Bags, "拾取后查看背包频率", "Bag checks after loot", "browsing", .35)]
    AfterLootFrequency = 18,
    [Slider(BehaviorGroup.Bags, "背包停留时长", "Bag duration")]
    BagDuration = 19,
    [Slider(BehaviorGroup.Bags, "重复查看背包间隔", "Bag cooldown", "browsing", -.25)]
    BagCooldown = 20,

    [Slider(BehaviorGroup.Rest, "休息频率", "Break frequency", "rest", .40)]
    RestFrequency = 21,
    [Slider(BehaviorGroup.Rest, "休息时长", "Break duration", "rest", .30)]
    RestDuration = 22,

    [Slider(BehaviorGroup.Selection, "混合选怪鼠标偏好", "Mouse preference in mixed mode")]
    MousePreference = 23,

    [Slider(BehaviorGroup.Combat, "偏好近处目标", "Prefer nearby targets", "positioning", .35)]
    CombatDistance = 24,
    [Slider(BehaviorGroup.Combat, "偏好朝向内目标", "Prefer targets ahead", "positioning", .35)]
    CombatDirection = 25,
    [Slider(BehaviorGroup.Combat, "偏好区域中心", "Prefer area center")]
    CombatCenter = 26,
    [Slider(BehaviorGroup.Combat, "提前接敌倾向", "Early engagement")]
    CombatEngage = 27,
    [Slider(BehaviorGroup.Combat, "猎人起手冷却替补", "Hunter opener on cooldown")]
    CombatOpener = 28,
    [Slider(BehaviorGroup.Combat, "节省能量倾向", "Conserve energy")]
    CombatResource = 29,
    [Slider(BehaviorGroup.Combat, "提前终结倾向", "Early finisher", "sustained", -.35)]
    CombatFinisher = 30,
    [Slider(BehaviorGroup.Combat, "切割收益偏好", "Slice and Dice preference", "sustained", .35)]
    CombatSustain = 31,
    [Slider(BehaviorGroup.Combat, "长战倾向", "Long fights", "sustained", .40)]
    CombatDuration = 32,
}

[AttributeUsage(AttributeTargets.Field)]
internal sealed class SliderAttribute(BehaviorGroup group, string zh, string en,
    string? trait = null, double weight = 0) : Attribute
{
    private readonly PanelKey? _shortcut;

    public SliderAttribute(BehaviorGroup group, string zh, string en, PanelKey shortcut)
        : this(group, zh, en) => _shortcut = shortcut;

    internal BehaviorDefinition Describe(BehaviorSocket socket) =>
        new(socket, group, zh, en, trait, weight, _shortcut);
}

internal sealed record BehaviorDefinition(BehaviorSocket Socket, BehaviorGroup Group,
    string Zh, string En, string? Trait, double Weight, PanelKey? Shortcut)
{
    internal string Key { get; } = "wow." + Socket;
    internal bool IsPanelWeight => Shortcut.HasValue || Socket == BehaviorSocket.BagPreference;
    internal string Name(bool english) => english ? En : Zh;
    internal string GroupName(bool english) => Group switch
    {
        BehaviorGroup.Movement => english ? "Movement" : "移动",
        BehaviorGroup.Panels => english ? "Panels" : "面板",
        BehaviorGroup.Bags => english ? "Bags" : "背包",
        BehaviorGroup.Rest => english ? "Rest" : "休息",
        BehaviorGroup.Selection => english ? "Selection" : "选怪",
        BehaviorGroup.Combat => english ? "Combat" : "战斗",
        _ => throw new InvalidOperationException($"Unknown behavior group {Group}")
    };
}

internal static class BehaviorCatalog
{
    internal static IReadOnlyList<BehaviorDefinition> All { get; }
    private static readonly BehaviorSocket[] Weights;
    internal static ReadOnlySpan<BehaviorSocket> PanelSockets => Weights;

    static BehaviorCatalog()
    {
        var definitions = new List<BehaviorDefinition>();
        var ids = new HashSet<BehaviorSocket>();
        foreach (var field in typeof(BehaviorSocket).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var socket = (BehaviorSocket)field.GetValue(null)!;
            var definition = field.GetCustomAttribute<SliderAttribute>()?.Describe(socket);
            if ((int)socket <= 0 || !ids.Add(socket) || definition is null ||
                string.IsNullOrWhiteSpace(definition.Zh) || string.IsNullOrWhiteSpace(definition.En) ||
                !Enum.IsDefined(definition.Group) || !(Math.Abs(definition.Weight) <= 1) ||
                (definition.Trait is null ? definition.Weight != 0 : string.IsNullOrWhiteSpace(definition.Trait)))
                throw new InvalidOperationException($"Invalid behavior registration: {field.Name}");
            definitions.Add(definition);
        }
        All = Array.AsReadOnly(definitions.OrderBy(d => d.Group).ThenBy(d => d.Socket).ToArray());
        // Keep shortcut mapping independent of display order and non-contiguous socket IDs.
        var shortcuts = definitions.Where(d => d.Shortcut.HasValue).ToDictionary(d => d.Shortcut!.Value);
        if (shortcuts.Count != Enum.GetValues<PanelKey>().Length || shortcuts.Values.Any(d => d.Socket == BehaviorSocket.BagPreference))
            throw new InvalidOperationException("Invalid shortcut registration");
        Weights = Enum.GetValues<PanelKey>().Select(key => shortcuts[key].Socket)
            .Append(BehaviorSocket.BagPreference).ToArray();
    }
}
