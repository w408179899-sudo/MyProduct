using System.Drawing;
using System.Text.Json;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class AutoEquipTests
{
    internal static void SettingsRoundTrip()
    {
        var legacy = JsonSerializer.Deserialize<AccountAutomationSettings>("{}")!;
        Check(legacy.AutoEquip is { Enabled: false, LevelLimit: 30 } && !legacy.AutoEquip.Allows(29),
            "旧配置默认关闭，等级上限为 30。");
        var changed = JsonSerializer.Deserialize<AccountAutomationSettings>("""{"AutoEquip":{"Enabled":true,"LevelLimit":20}}""")!;
        var reopened = JsonSerializer.Deserialize<AccountAutomationSettings>(JsonSerializer.Serialize(changed.Normalize()))!;
        Check(reopened.AutoEquip is { Enabled: true, LevelLimit: 20 }, "保存和重开保留自定义设置。");
        Check(reopened.AutoEquip.Allows(19) && !reopened.AutoEquip.Allows(20) && !reopened.AutoEquip.Allows(21) &&
            !reopened.AutoEquip.Allows(null), "恰好达到上限、超过上限和等级未知时都应拦截。");
        Check((reopened.AutoEquip with { LevelLimit = 30 }).Allows(29) && !(reopened.AutoEquip with { LevelLimit = 30 }).Allows(30),
            "默认上限使用严格小于。");
    }

    internal static void SingleHitUpgrade()
    {
        Check(AutoEquipRules.GetKind(2, 2) == HunterGearKind.Bow && AutoEquipRules.GetKind(4, 2) == HunterGearKind.Leather,
            "猎人允许弓和皮甲。");
        foreach (var (itemClass, subclass) in new (uint, uint)[] { (2, 15), (2, 3), (2, 18), (4, 1), (4, 3), (4, 0) })
            Check(AutoEquipRules.GetKind(itemClass, subclass) is null, "匕首、枪、弩、布甲、锁甲及饰品应跳过。");

        var slower = AutoEquipRules.ReadTooltip("慢弓", HunterGearKind.Bow, [new("慢弓"), new("远程", "弓"), new("10 - 20 伤害"), new("每秒伤害 6.0")])!;
        var faster = AutoEquipRules.ReadTooltip("快弓", HunterGearKind.Bow, [new("快弓"), new("Ranged", "Bow"), new("8 - 14 Damage"), new("(9.0 damage per second)")])!;
        Check(slower.SingleHit == 15 && faster.SingleHit == 11 && AutoEquipRules.Improves(slower, faster) &&
            !AutoEquipRules.Improves(faster, slower) && !AutoEquipRules.Improves(slower, slower), "弓优先单次平均伤害，等值和退步跳过。");

        GearTooltipLine[] boots = [new("粗糙的皮靴"), new("脚", "皮甲"), new("16点护甲"), new("耐久度 20 / 20")];
        var plain = AutoEquipRules.ReadTooltip("粗糙的皮靴", HunterGearKind.Leather, boots);
        var agile = AutoEquipRules.ReadTooltip("迅捷靴", HunterGearKind.Leather, [new("迅捷靴"), new("脚", "皮甲"), new("11点护甲"), new("+3 敏捷")]);
        Check(plain is { Slot: HunterGearSlot.Feet } && agile is { Agility: 3 } &&
            AutoEquipRules.Improves(plain, null) && AutoEquipRules.Improves(agile, plain) && !AutoEquipRules.Improves(plain, agile),
            "实机灰色鞋样本能识别脚槽。鞋槽为空直接穿，鞋槽有装备时优先敏捷带来的输出。");
        Check(AutoEquipRules.ReadTooltip("同名外观", HunterGearKind.Leather, boots) is null, "提示名称与实例不符时拒绝比较。");
    }

    internal static void ArmorBreaksOutputTies()
    {
        var worn = ReadGloves("粗糙的皮手套", "17点护甲");
        var higherArmor = ReadGloves("磨损的皮手套", "21点护甲");
        var equalArmor = ReadGloves("同护甲手套", "17 Armor");
        var lowerArmor = ReadGloves("较低护甲手套", "16 点护甲");
        var higherOutput = ReadGloves("敏捷手套", "12 Armor", new GearTooltipLine("+1 敏捷"));
        var unknownArmor = AutoEquipRules.ReadTooltip("缺少护甲的皮手套", HunterGearKind.Leather,
            [new("缺少护甲的皮手套"), new("手", "皮甲"), new("耐久度 16 / 16")])!;

        Check(AutoEquipRules.Improves(higherArmor, worn) && !AutoEquipRules.Improves(worn, higherArmor),
            "同输出时，包里的 21 护甲白手套应替换身上的 17 护甲灰手套。");
        Check(!AutoEquipRules.Improves(equalArmor, worn) && !AutoEquipRules.Improves(lowerArmor, worn),
            "输出持平时，护甲持平或下降都不换。");
        Check(AutoEquipRules.Improves(higherOutput, higherArmor) && !AutoEquipRules.Improves(higherArmor, higherOutput),
            "比较仍以输出为先，护甲无法抵消输出下降。");
        Check(!AutoEquipRules.Improves(higherArmor, unknownArmor) && !AutoEquipRules.Improves(unknownArmor, worn),
            "任一件装备的护甲未知时，不能按护甲判定为提升。");
        Check(new[] { worn, equalArmor, higherArmor }.MaxBy(AutoEquipRules.Score) == higherArmor,
            "同槽多个候选输出相同时挑选护甲最高的一件。");
        Check(new[] { worn, higherArmor, higherOutput }.MaxBy(AutoEquipRules.Score) == higherOutput,
            "有输出提升的候选排在高护甲候选之前。");

        static GearStats ReadGloves(string name, string armor, params GearTooltipLine[] stats) =>
            AutoEquipRules.ReadTooltip(name, HunterGearKind.Leather, [new(name), new("手", "皮甲"), new(armor), .. stats])!;
    }

    internal static async Task DispatchRequiresFreshData()
    {
        var scope = new SkillGameSession(5, 0x10000, 0x24000, Guid.NewGuid(), 1);
        var item = new BagGear(Guid.NewGuid(), "粗糙的皮靴", 0, 11, ItemQuality.Poor, HunterGearKind.Leather);
        var lines = new GearTooltipLine[] { new(item.Name), new("脚", "皮甲"), new("16点护甲") };
        var stats = AutoEquipRules.ReadTooltip(item.Name, item.Kind, lines)!;
        var upgrade = new EquipmentUpgrade(item, stats, null);
        var settings = new AutoEquipSettings { Enabled = true };
        var hit = new Rectangle(10, 20, 36, 36);
        var baseline = new EquipmentInventory(scope, 29, true, [item], []);
        var originalUi = new EquipmentUi(scope, new(new Point(28, 38), new Rectangle(0, 0, 320, 220)), false,
            [new(item.Bag, item.Slot, 1, hit)], false, new Dictionary<HunterGearSlot, Rectangle>(), lines);
        var source = new Source(scope, baseline, originalUi);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var clicks = 0;
        Task<bool> Try(EquipmentUpgrade? requested = null) => provider.TryEquipAsync(baseline, requested ?? upgrade, null, hit, settings,
            _ => { clicks++; return Task.CompletedTask; }, default);

        Check(await Try(), "脱战、有确认的空槽和在原背包格的灰装可以发一次右键。");
        source.Items = baseline with { Candidates = [item with { Quality = ItemQuality.Common }] };
        Check(await Try(upgrade with { Item = source.Items.Candidates[0] }), "白装走同一个直接穿戴分支。");
        source.Items = baseline with { Candidates = [item with { Quality = ItemQuality.Uncommon }] };
        Check(!await Try(upgrade with { Item = source.Items.Candidates[0] }), "待绑定绿装留在背包中。");
        source.Items = baseline;
        source.Ui = originalUi with { Tooltip = [new(item.Name), new("脚", "皮甲"), new("15点护甲")] };
        Check(!await Try(), "同一件装备的护甲读数在点击前变化时，应重新比较。");
        source.Ui = originalUi with { Blocked = true };
        Check(!await Try(), "任意弹窗拦截穿戴点击。");
        source.Ui = originalUi with { Cursor = originalUi.Cursor with { Position = Point.Empty } };
        Check(!await Try(), "指针不在背包格时不点击。");
        source.Ui = originalUi;
        source.Items = baseline with { Level = 30 };
        Check(!await Try(), "点击前升级到限制等级时拦截。");
        source.Items = baseline with { CanEquip = false };
        Check(!await Try(), "新进入战斗时拦截。");
        source.Items = baseline with { Candidates = [item with { Slot = 13 }] };
        Check(!await Try(), "同名物品换到其他格时拦截。");
        source.Items = baseline with { Equipped = [new(Guid.NewGuid(), "其他鞋", HunterGearSlot.Feet)] };
        Check(!await Try(), "目标槽已变化时拦截。");
        source.Items = baseline;
        source.Complete = false;
        Check(!await Try(), "短读时不能用上次的空装备槽发键。");
        source.Complete = true;
        source.Scope = scope with { Player = Guid.NewGuid() };
        Check(!await Try() && clicks == 2, "切换角色后不能沿用旧的穿戴请求。");
        Check(!AutoEquipRules.CanUse(item, stats with { RequiredLevel = 30 }, 29) &&
            !AutoEquipRules.CanUse(item, stats with { HasOtherRequirement = true }, 29), "等级和其他穿戴要求生效。");
    }

    internal static async Task DoesNotReplayUnconfirmedInput()
    {
        var scope = new SkillGameSession(5, 0x10000, 0x24000, Guid.NewGuid(), 1);
        var boots = new BagGear(Guid.NewGuid(), "粗糙的皮靴", 0, 11, ItemQuality.Poor, HunterGearKind.Leather);
        var lines = new GearTooltipLine[] { new(boots.Name), new("脚", "皮甲") };
        var hit = new Rectangle(10, 20, 36, 36);
        var inventory = new EquipmentInventory(scope, 2, true, [boots], []);
        var ui = new EquipmentUi(scope, new(new Point(28, 38), new Rectangle(0, 0, 320, 220)), false,
            [new(boots.Bag, boots.Slot, 1, hit)], false, new Dictionary<HunterGearSlot, Rectangle>(), lines);
        var source = new Source(scope, inventory, ui);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var input = new HuntTests.RecordingInput { OnRightUp = () => source.Ui = ui with { Blocked = true } };
        var session = new DmaHuntSession(provider, input, input);
        var world = new HuntWorld(scope, new(scope.Map, default, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, null, null, 2);
        var settings = new AutoEquipSettings { Enabled = true };
        Check(await session.TryUpgradeEquipmentAsync(world, settings, default), "空槽先发一次穿装指令。");
        Check(!await session.TryUpgradeEquipmentAsync(world, settings, default), "弹窗出现后应停止。");
        source.Ui = ui;
        Check(!await session.TryUpgradeEquipmentAsync(world, settings, default) &&
            input.CameraButtons.SequenceEqual(["down", "up"]) && input.LeftButtons.Count == 0 && input.Keys.Count == 0,
            "结果未知时不重复穿装。全程没有弹窗确认输入。");
    }

    private sealed class Source(SkillGameSession scope, EquipmentInventory items, EquipmentUi ui)
        : IWowSkillObservationSource, IWowEquipmentObservationSource
    {
        internal SkillGameSession Scope = scope;
        internal EquipmentInventory Items = items;
        internal EquipmentUi Ui = ui;
        internal bool Complete = true;
        public SkillGameSession? GetSession() => Scope;
        public void PrepareSession(SkillGameSession session) { }
        public SkillObservation<EquipmentInventory> ObserveEquipmentInventory(SkillGameSession session, CancellationToken token) => new(Items, Complete);
        public SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token) => new(Ui, true);
        public SkillObservation<EquipmentPointer> ObserveEquipmentPointer(SkillGameSession session, CancellationToken token) =>
            new(new(Ui.Session, Ui.Cursor), true);
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
