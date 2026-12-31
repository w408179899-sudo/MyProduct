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
            (_, _) => { clicks++; return Task.CompletedTask; }, default);

        Check(await Try(), "脱战、有确认的空槽和在原背包格的灰装可以发一次右键。");
        source.Items = baseline with { Candidates = [item with { Quality = ItemQuality.Common }] };
        Check(await Try(upgrade with { Item = source.Items.Candidates[0] }), "白装走同一个直接穿戴分支。");
        source.Items = baseline with { Candidates = [item with { Quality = ItemQuality.Uncommon }] };
        Check(!await Try(upgrade with { Item = source.Items.Candidates[0] }), "缺少绑定类型的绿装留在背包中。");
        var bindStats = AutoEquipRules.ReadTooltip(item.Name, item.Kind, [.. lines, new("Binds when equipped")])!;
        Check(AutoEquipRules.CanUse(item with { Quality = ItemQuality.Rare }, bindStats, 29),
            "已识别装备后绑定的蓝装也走绑定确认流程。");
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

    internal static async Task StartsBindOnEquipPants()
    {
        var scope = new SkillGameSession(5, 0x10000, 0x24000, Guid.NewGuid(), 1);
        var pants = new BagGear(Guid.NewGuid(), "测试皮裤", 0, 11, ItemQuality.Uncommon, HunterGearKind.Leather);
        GearTooltipLine[] lines = [new(pants.Name), new("装备后绑定"), new("腿部", "皮甲"), new("35点护甲"), new("+3 敏捷")];
        var inventory = new EquipmentInventory(scope, 21, true, [pants], []);
        var bag = new Rectangle(10, 20, 36, 36);
        var ui = new EquipmentUi(scope, new(new Point(28, 38), new Rectangle(0, 0, 320, 220)), false,
            [new(pants.Bag, pants.Slot, 1, bag)], false, new Dictionary<HunterGearSlot, Rectangle>(), lines);
        var source = new Source(scope, inventory, ui);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var input = new HuntTests.RecordingInput { OnRightUp = () => source.Ui = ui with { Blocked = true } };
        var session = new DmaHuntSession(provider, input, input);
        var world = new HuntWorld(scope, new(scope.Map, default, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, 21);
        var settings = new AutoEquipSettings { Enabled = true };

        Check(await session.TryUpgradeEquipmentAsync(world, settings, default) &&
            input.CameraButtons.SequenceEqual(["down", "up"]), "满足条件的装绑绿裤应右键一次，等待绑定弹窗。");
        Check(input.LeftButtons.Count == 0, "只知道界面被挡住时不应点击确认。");
    }

    internal static Task BindsGreenPants() => TestGreenPantsBinding(BindScenario.Equipped);

    internal static async Task BindConfirmationGuards()
    {
        await TestGreenPantsBinding(BindScenario.AlreadyOpen);
        await TestGreenPantsBinding(BindScenario.WrongPendingSlot);
        await TestGreenPantsBinding(BindScenario.WrongBagSlot);
        await TestGreenPantsBinding(BindScenario.ChangedPopup);
        await TestGreenPantsBinding(BindScenario.EnteredCombat);
        await TestGreenPantsBinding(BindScenario.WrongEquippedSlot);
        await TestGreenPantsBinding(BindScenario.ConfirmationUnresolved);
    }

    private enum BindScenario
    {
        Equipped, AlreadyOpen, WrongPendingSlot, WrongBagSlot, ChangedPopup, EnteredCombat, WrongEquippedSlot, ConfirmationUnresolved
    }

    private static async Task TestGreenPantsBinding(BindScenario scenario)
    {
        var scope = new SkillGameSession(5, 0x10000, 0x24000, Guid.NewGuid(), 1);
        var pants = new BagGear(Guid.NewGuid(), "凶猛护腿", 0, 11, ItemQuality.Uncommon, HunterGearKind.Leather);
        var oldPants = new EquippedGear(Guid.NewGuid(), "旧皮裤", HunterGearSlot.Legs);
        GearTooltipLine[] candidateTooltip = [new("耐力之凶猛护腿"), new("装备后绑定"), new("腿部", "皮甲"), new("66点护甲"), new("+5 耐力")];
        GearTooltipLine[] wornTooltip = [new(oldPants.Name!), new("腿部", "皮甲"), new("28点护甲")];
        var bag = new Rectangle(10, 20, 36, 36);
        var legs = new Rectangle(60, 70, 36, 36);
        var confirm = new EquipmentBindConfirmation(0x27000, pants.Bag,
            scenario == BindScenario.WrongBagSlot ? pants.Slot + 1 : pants.Slot,
            scenario == BindScenario.WrongPendingSlot ? HunterGearSlot.Feet : null, new(115, 110, 70, 32));
        var inventory = new EquipmentInventory(scope, 21, true, [pants], [oldPants]);
        var ui = new EquipmentUi(scope, new(new Point(28, 38), new Rectangle(0, 0, 320, 220)), false,
            [new(pants.Bag, pants.Slot, 1, bag)], true, new Dictionary<HunterGearSlot, Rectangle> { [HunterGearSlot.Legs] = legs },
            candidateTooltip);
        var source = new Source(scope, inventory, scenario == BindScenario.AlreadyOpen ?
            ui with { Blocked = true, BindConfirmation = confirm } : ui);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var input = new HuntTests.RecordingInput();
        input.OnMouseMove = (x, y) =>
        {
            var position = source.Ui.Cursor.Position + new Size(x, y);
            source.Ui = source.Ui with
            {
                Cursor = source.Ui.Cursor with { Position = position },
                Tooltip = legs.Contains(position) ? wornTooltip : candidateTooltip
            };
            if (source.Ui.BindConfirmation is not null)
            {
                if (scenario == BindScenario.ChangedPopup)
                    source.Ui = source.Ui with { BindConfirmation = confirm with { Dialog = 0x28000 } };
                if (scenario == BindScenario.EnteredCombat) source.Items = inventory with { CanEquip = false };
            }
        };
        input.OnRightUp = () =>
        {
            Check(bag.Contains(source.Ui.Cursor.Position), "必须先右键裤子的背包格。");
            source.Ui = source.Ui with { Blocked = true, BindConfirmation = confirm };
        };
        input.OnLeftDown = () =>
        {
            Check(input.CameraButtons.SequenceEqual(["down", "up"]) && confirm.Bounds.Contains(source.Ui.Cursor.Position),
                "右键发完后才可左键确认按钮。");
            if (scenario == BindScenario.ConfirmationUnresolved) return;
            source.Ui = source.Ui with { Blocked = false, BindConfirmation = null };
            source.Items = inventory with
            {
                Candidates = [],
                Equipped = [new(pants.Id, pants.Name, scenario == BindScenario.WrongEquippedSlot ? HunterGearSlot.Feet : HunterGearSlot.Legs)]
            };
        };
        var log = new InMemoryAppLogger();
        var session = new DmaHuntSession(provider, input, input, logger: log);
        var world = new HuntWorld(scope, new(scope.Map, default, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, 21);
        var settings = new AutoEquipSettings { Enabled = true };

        var submitted = await session.TryUpgradeEquipmentAsync(world, settings, default);
        var shouldRightClick = scenario != BindScenario.AlreadyOpen;
        var shouldConfirm = scenario is BindScenario.Equipped or BindScenario.WrongEquippedSlot or BindScenario.ConfirmationUnresolved;
        Check(submitted == shouldRightClick && input.CameraButtons.SequenceEqual(shouldRightClick ? ["down", "up"] : []),
            $"{scenario} 的右键次数不符。");
        Check(input.LeftButtons.SequenceEqual(shouldConfirm ? ["down", "up"] : []), $"{scenario} 的左键次数不符。");
        Check(log.Entries.Any(entry => entry.EventName == "hunt.equipment.confirmed") == (scenario == BindScenario.Equipped),
            "只有目标实例进入腿部槽才应记录穿装成功。");

        if (shouldRightClick)
        {
            source.Ui = ui;
            source.Items = inventory;
            Check(!await session.TryUpgradeEquipmentAsync(world, settings, default) &&
                input.CameraButtons.SequenceEqual(["down", "up"]) && input.LeftButtons.Count == (shouldConfirm ? 2 : 0),
                "已提交的右键或确认不得重复发送。");
        }
    }

    internal static async Task OnlyInspectAdditions()
    {
        var scope = new SkillGameSession(5, 0x10000, 0x24000, Guid.NewGuid(), 1);
        var boots = new BagGear(Guid.NewGuid(), "粗糙的皮靴", 0, 11, ItemQuality.Poor, HunterGearKind.Leather);
        var extra = boots with { Id = Guid.NewGuid(), Slot = 10 };
        var worn = new EquippedGear(Guid.NewGuid(), boots.Name, HunterGearSlot.Feet);
        var inventory = new EquipmentInventory(scope, 2, true, [boots], [worn]);
        var left = new Rectangle(10, 20, 36, 36);
        var right = new Rectangle(210, 20, 36, 36);
        var feet = new Rectangle(110, 20, 36, 36);
        var ui = new EquipmentUi(scope, new(new Point(128, 38), new Rectangle(0, 0, 320, 220)), false,
            [new(0, 11, 1, left), new(0, 10, 1, right)], true,
            new Dictionary<HunterGearSlot, Rectangle> { [HunterGearSlot.Feet] = feet },
            [new(boots.Name), new("脚", "皮甲"), new("16点护甲")]);
        var source = new Source(scope, inventory, ui);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var input = new HuntTests.RecordingInput();
        var positions = new List<Point>();
        input.OnMouseMove = (x, y) =>
        {
            var position = source.Ui.Cursor.Position + new Size(x, y);
            positions.Add(position);
            source.Ui = source.Ui with { Cursor = source.Ui.Cursor with { Position = position } };
        };
        var session = new DmaHuntSession(provider, input, input);
        var world = new HuntWorld(scope, new(scope.Map, default, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, 2);
        var settings = new AutoEquipSettings { Enabled = true };
        Check(!await session.TryUpgradeEquipmentAsync(world, settings, default) && positions.Any(left.Contains),
            "首次比较背包中的旧鞋。");
        positions.Clear();
        source.Items = inventory with { Candidates = [extra, boots] };
        Check(!await session.TryUpgradeEquipmentAsync(world, settings, default) &&
            positions.Any(right.Contains) && !positions.Any(left.Contains), "同名新鞋入包时只比较新鞋。");
        positions.Clear();
        Check(!await session.TryUpgradeEquipmentAsync(world, settings, default) && positions.Count == 0,
            "比较完成后整批跳过。");
        source.Items = source.Items with { Level = 3 };
        Check(!await session.TryUpgradeEquipmentAsync(world with { PlayerLevel = 3 }, settings, default) &&
            positions.Any(left.Contains) && positions.Any(right.Contains), "升级后仍按原逻辑重新比较。");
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
        var log = new InMemoryAppLogger();
        var session = new DmaHuntSession(provider, input, input, logger: log);
        var world = new HuntWorld(scope, new(scope.Map, default, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, 2);
        var settings = new AutoEquipSettings { Enabled = true };
        Check(await session.TryUpgradeEquipmentAsync(world, settings, default), "空槽先发一次穿装指令。");
        Check(!await session.TryUpgradeEquipmentAsync(world, settings, default), "弹窗出现后应停止。");
        source.Ui = ui;
        Check(!await session.TryUpgradeEquipmentAsync(world, settings, default) &&
            input.CameraButtons.SequenceEqual(["down", "up"]) && input.LeftButtons.Count == 0 && input.Keys.Count == 0,
            "结果未知时不重复穿装。全程没有弹窗确认输入。");

        source.Items = inventory with { Candidates = [], Equipped = [new(boots.Id, boots.Name, HunterGearSlot.Feet)] };
        source.Complete = false;
        await session.TryUpgradeEquipmentAsync(world, settings, default);
        Check(log.Entries.All(entry => entry.EventName != "hunt.equipment.confirmed"), "不完整的装备观察不确认穿装。");
        source.Complete = true;
        await session.TryUpgradeEquipmentAsync(world, settings, default);
        await session.TryUpgradeEquipmentAsync(world, settings, default);
        Check(log.Entries.Count(entry => entry.EventName == "hunt.equipment.confirmed") == 1 &&
            input.CameraButtons.SequenceEqual(["down", "up"]), "下一轮的正式穿戴快照补确认一次，原右键不会重发。");
    }

    internal static async Task EquipmentColdStartAllowsMaintenance(bool expand = false)
    {
        var scope = new SkillGameSession(5, 0x10000, 0x24000, Guid.NewGuid(), 0);
        var inventory = new EquipmentInventory(scope, 9, true, [], []);
        var source = new Source(scope, inventory, null!) { FailIndex = true };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var input = new HuntTests.RecordingInput();
        var session = new DmaHuntSession(provider, input, input);
        var world = new HuntWorld(scope, new(0, default, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, 9);
        await provider.RunHuntStepAsync(async token =>
        {
            if (expand)
                Check(await session.TryExpandBagsAsync(world, token) == BagExpansionResult.Skipped && source.ExpansionReads == 1,
                    "首次背包短读只检查一次，不得阻塞挂机或发键");
            else
                Check(!await session.TryUpgradeEquipmentAsync(world, new() { Enabled = true }, token), "缺少装备数据不能发键");
            Check((await session.ReadSuppliesAsync(token)).NeedsRepair, "同一轮仍能获取独立的低耐久快照");
        }, deadline.Token);
        Check(input.CameraButtons.Count == 0 && input.LeftButtons.Count == 0, "短读时不能尝试换装");
        source.FailIndex = false;
        if (expand)
            Check((await provider.TryReadBagExpansionPublicationAsync(scope, deadline.Token))?.Value.CanEquip == true,
                "恢复后可发布背包快照");
        else
            Check((await provider.TryReadEquipmentPublicationAsync(scope, deadline.Token))?.Value == inventory,
                "恢复后可发布装备快照");
    }

    private sealed class Source(SkillGameSession scope, EquipmentInventory items, EquipmentUi ui)
        : IWowSkillObservationSource, IWowEquipmentObservationSource, IWowMaintenanceSuppliesSource,
          IWowBagExpansionObservationSource, IWowInventoryObservationSource
    {
        internal bool FailIndex;
        internal int ExpansionReads;
        public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token) =>
            FailIndex ? throw new IOException("WowInventoryCatalog.ReadIndex") : new(new([]), true);
        public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) =>
            throw new NotSupportedException();
        public SkillObservation<BagExpansionInventory> ObserveBagExpansion(SkillGameSession session, CancellationToken token)
        {
            ExpansionReads++;
            return FailIndex ? throw new IOException("WowInventoryCatalog.ReadIndex") : new(new(session, true, 16, [], []), true);
        }
        public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session, CancellationToken token) =>
            new(new(session, new(16, 5), new(100, 4, 2), true, false), true);
        internal SkillGameSession Scope = scope;
        internal EquipmentInventory Items = items;
        internal EquipmentUi Ui = ui;
        internal bool Complete = true;
        public SkillGameSession? GetSession() => Scope;
        public void PrepareSession(SkillGameSession session) { }
        public SkillObservation<EquipmentInventory> ObserveEquipmentInventory(SkillGameSession session, CancellationToken token) =>
            FailIndex ? throw new IOException("WowInventoryCatalog.ReadIndex") : new(Items, Complete);
        public SkillObservation<EquipmentUi> ObserveBagUi(SkillGameSession session, CancellationToken token) =>
            ObserveEquipmentUi(session, token);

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
