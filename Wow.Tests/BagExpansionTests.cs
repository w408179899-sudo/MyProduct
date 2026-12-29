using System.Drawing;
using Wow.Core.Common;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class BagExpansionTests
{
    internal static async Task DiscardGuardsAsync()
    {
        await PoorItemsAsync();
        var unrestricted = new Wow.Core.Accounts.BagFilterSettings { DiscardMinLevelEnabled = false };
        Check(unrestricted.CanDiscard(1) && !unrestricted.CanDiscard(null), "取消等级限制后仍需已知角色等级。");
        var fixture = Bag(1, "历史书", 0, 1, 0);
        var source = new Source([fixture]);
        var item = source.Carried = new BagItem(fixture.Item.Id, 1, "历史书", 0, null, 1, 1);
        var bounds = Source.Bounds(fixture.Item);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var candidates = await provider.ReadDiscardCandidatesAsync(source.Scope, timeout.Token);
        Check(candidates?.SequenceEqual([item]) == true, "其他物品缺名称不影响已知物品。");
        var sends = 0;
        WowSnapshotStamp sent = default, drag = default;
        Task<bool> Drag(int? level = 4, int? minimum = null) => provider.TryDiscardStepAsync(source.Scope,
            minimum.HasValue ? new() { Discard = ["历史书"], DiscardMinLevel = minimum.Value } : new() { Discard = ["历史书"] },
            item, bounds, null, (view, stamp, _) =>
            {
                drag = view;
                sends++;
                sent = stamp;
                return Task.CompletedTask;
            }, timeout.Token, level);
        Check(!await Drag(null) && !await Drag(1) && !await Drag(2) && !await Drag(3) && !await Drag(4, 5) && sends == 0,
            "等级未知或未达到账号丢弃等级时禁止拖动。");
        source.Busy = true;
        Check(!await Drag(), "战斗中跳过。");
        source.Busy = false;
        source.Carried = item with { Slot = 2 };
        Check(!await Drag(), "移格后不能拖拽。");
        source.Carried = item;
        source.Complete = false;
        Check(!await Drag(), "实例未核实不能拖拽。");
        source.Complete = true;
        source.Carried = item with { Quantity = 3 };
        var hover = await provider.ReadDiscardUiAsync(source.Scope, null, timeout.Token);
        Check(hover is not null && hover.Value.IsHovering(source.Carried, bounds, forDiscard: true) &&
            !hover.Value.IsHovering(source.Carried, bounds), "只有丢弃允许背包格显示数量与记录不同。");
        Check(await Drag() && sends == 1 && source.InventoryReads == 0, "拖动时忽略同一实例的数量变化。");
        source.Carried = item;
        var ordinary = new DiscardPrompt(1, "DELETE_ITEM", "是", bounds);
        var fish = item with { Name = "新鲜的斑点黄尾鱼", Quantity = 2 };
        Check(ordinary.CanConfirm && (ordinary with { Label = "Yes" }).CanConfirm &&
            !(ordinary with { Label = "否" }).CanConfirm && !(ordinary with { Kind = "OTHER" }).CanConfirm,
            "只确认销毁弹窗的肯定按钮，无需正文。");
        source.Carried = fish;
        source.Prompt = ordinary;
        var stacked = await provider.ReadDiscardUiAsync(source.Scope, drag, timeout.Token);
        var clicks = 0;
        Task<bool> ConfirmFish() => provider.TryConfirmDiscardAsync(source.Scope, stacked!.Stamp,
            _ => { clicks++; return Task.CompletedTask; }, timeout.Token);
        source.Prompt = ordinary with { Label = "否" };
        Check(!await ConfirmFish(), "没有是按钮时不点击。");
        source.Prompt = ordinary;
        source.Carried = fish with { Quantity = 5 };
        var reads = source.TransactionReads;
        source.Complete = false;
        Check(await ConfirmFish() && clicks == 1 && source.TransactionReads == reads,
            "看到是直接点一次，点击前不重新读取物品。");
        source.Complete = true;
        source.Carried = item;
        source.Prompt = ordinary;
        var shown = await provider.ReadDiscardUiAsync(source.Scope, drag, timeout.Token);
        Check(shown is not null && shown.Stamp.IsAfter(drag), "弹窗必须来自拖动后的新版本。");
        Task<bool> Confirm(WowSnapshotStamp after) => provider.TryConfirmDiscardAsync(source.Scope, after,
            _ => { sends++; return Task.CompletedTask; }, timeout.Token);
        source.Prompt = ordinary with { Bounds = new(400, 400, 50, 20) };
        Check(!await Confirm(shown!.Stamp), "鼠标不在是按钮上，拒绝点击。");
        source.Prompt = ordinary;
        Check(!await Confirm(shown.Stamp with { Generation = Guid.NewGuid() }), "不能跨会话确认。");
        Check(await Confirm(shown.Stamp) && sends == 2, "同一销毁弹窗可以确认一次。");
        var same = await provider.ReadDiscardInventoryAsync(source.Scope, sent, timeout.Token);
        Check(same?.Value.Item?.Id == item.Id, "原物品仍在。");
        source.Carried = null;
        var gone = await provider.ReadDiscardInventoryAsync(source.Scope, same!.Stamp, timeout.Token);
        Check(gone is not null && gone.Stamp.IsAfter(same.Stamp) && gone.Value.Item is null, "新版本确认物品消失。");
        source.Carried = item;
        source.Prompt = ordinary with { Kind = "DELETE_QUEST_ITEM" };
        var quest = await provider.ReadDiscardUiAsync(source.Scope, shown.Stamp, timeout.Token);
        Check(await provider.TryConfirmDiscardAsync(source.Scope, quest!.Stamp, _ => { sends++; return Task.CompletedTask; },
            timeout.Token) && sends == 3, "名单里的任务物品同样点是。");
    }

    internal static void RecognizesOrdinaryBagCapacity()
    {
        Check(Read("绿色小包", new("绿色小包"), new("6格容器")) == 6, "识别绿色小包的 6 格提示。");
        Check(Read("其他背包", new("其他背包"), new("10 格容器")) == 10 &&
            Read("Small Green Pouch", new("Small Green Pouch"), new("6 Slot Bag")) == 6, "支持其他普通背包和英文容量。");
        Check(Read("描述", new("描述"), new("奖励是一个 6 格容器")) is null &&
            Read("箭袋", new("箭袋"), new("6格箭袋")) is null &&
            Read("小包", new("另一个物品"), new("6格容器")) is null, "忽略描述、专用袋和不属于当前物品的提示。");

        static int? Read(string name, params GearTooltipLine[] lines) => BagExpansionRules.ReadCapacity(name, lines);
    }

    internal static async Task DiscardWindowAsync()
    {
        foreach (var mode in new[] { "closed", "open", "normal", "combat", "unconfirmed", "cancel", "changed" })
        {
            var bags = new[] { Bag(11, "名单", 0, 1, 0), Bag(12, "碎片", 0, 2, 0), Bag(13, "碎片", 0, 3, 0) };
            var source = new Source(bags)
            {
                Open = mode == "open",
                Stock = bags.Select(b => new BagItem(b.Item.Id, b.Item.EntryId, b.Item.Name, 0, null, b.Item.Slot, mode == "normal" ? 4u : 1u)
                    { Quality = ItemQuality.Poor, VendorSellPriceCopper = 1 }).ToList()
            };
            var input = new Input(source);
            using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var game = new DmaHuntSession(provider, input, input)
                { DiscardRules = new() { AllAuction = true, Discard = ["名单"] } };
            input.OnDiscard = () =>
            {
                if (mode == "changed")
                    source.Stock = [source.Stock![0] with { Id = Guid.NewGuid(), Quantity = 10 }];
                if (mode == "combat") source.Busy = true;
                if (mode == "cancel") timeout.Cancel();
            };
            source.ApplyClick = mode != "unconfirmed";
            try
            {
                var result = await game.TryExpandBagsAsync(source.World with { PlayerLevel = 5 }, timeout.Token, fullBag: mode != "normal");
                Check(result == BagExpansionResult.Sent && mode != "cancel", $"整批丢弃结果异常 {mode} {result}");
            }
            catch (OperationCanceledException) when (mode == "cancel" && timeout.IsCancellationRequested) { }
            Check(input.Discards == (mode is "closed" or "open" or "normal" ? 3 : 1) && source.Open == (mode == "open") &&
                (mode == "open" ? input.Keys.Count == 0 : input.Keys.SequenceEqual(["B", "B"])),
                $"丢弃 {mode} 确认次数 {input.Discards}，背包按键 {string.Join(",", input.Keys)}");
        }
    }

    internal static async Task ExpandsOneOfEachKindAsync()
    {
        var green = Bag(5572, "绿色小包", 0, 1, 6);
        var copy = Bag(5572, "绿色小包", 0, 2, 6);
        var blue = Bag(5571, "同样是 6 格的小包", 2, 3, 6);
        var source = new Source([green, copy, blue]) { Open = false };
        var input = new Input(source);
        using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(snapshots, input, input);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<BagExpansionResult> Expand() => game.TryExpandBagsAsync(source.World, budget.Token);

        Check(await Expand() == BagExpansionResult.Sent && source.Inventory.Capacity == 26 &&
            source.Inventory.EquippedBags.Contains(green.Item.Id) && source.Inventory.Candidates.All(bag => bag.Id != green.Item.Id),
            "绿色小包装进空槽，增加 6 格并释放原格。");
        Check(await Expand() == BagExpansionResult.Sent && source.Inventory.Capacity == 32 &&
            input.Clicked.SequenceEqual([green.Item, blue.Item]) && input.Keys.SequenceEqual(["B", "B", "B", "B"]),
            "同为 6 格的不同编号各点一次，自动打开的背包会关回去。");

        var moved = copy with { Item = copy.Item with { Bag = 1, Slot = 4 } };
        source.Bags = [moved, Bag(5572, "绿色小包", 0, 5, 6)];
        Check(await Expand() == BagExpansionResult.Finished && input.Clicked.Count == 2 &&
            source.Inventory.HasOpenSlot && !source.Open, "挪格或再次拾取同种包也不会再尝试。");
    }

    internal static async Task WaitsForActualExpansionAsync()
    {
        var bag = Bag(5572, "绿色小包", 0, 1, 6);
        var copy = Bag(5572, "绿色小包", 0, 2, 6);
        var other = Bag(4238, "其他 8 格背包", 0, 3, 8);
        var source = new Source([bag, copy, other])
        {
            Equipped = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.Empty],
            ApplyClick = false
        };
        var input = new Input(source);
        using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(snapshots, input, input);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<BagExpansionResult> Expand() => game.TryExpandBagsAsync(source.World, budget.Token);

        Check(await Expand() == BagExpansionResult.Sent && input.Clicked.SequenceEqual([bag.Item]), "只送出第一下右键。");
        Check(await Expand() == BagExpansionResult.Deferred && input.Clicked.Count == 1, "结果暂未确认时不重放。");
        source.Bags = [copy, other];
        Check(await Expand() == BagExpansionResult.Deferred && input.Clicked.Count == 1,
            "单凭物品离开原格不能确认扩容，也不能误点第二只。");
        source.Equipped[3] = bag.Item.Id;
        Check(await Expand() == BagExpansionResult.Deferred && input.Clicked.Count == 1, "包槽更新后仍等待对应容量。");
        source.Capacity += 6;
        Check(await Expand() == BagExpansionResult.Finished && source.Bags.Length == 2 && input.Clicked.Count == 1,
            "确认占用最后一个包槽后，同种与不同种的剩余背包均留在原处。");
    }

    internal static async Task ExpansionConfirmationRejectsReopenedSessionAsync()
    {
        var bag = Bag(5572, "绿色小包", 0, 1, 6);
        var source = new Source([bag]) { ApplyClick = false };
        var input = new Input(source);
        using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var log = new InMemoryAppLogger();
        var game = new DmaHuntSession(snapshots, input, input, logger: log);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        Check(await game.TryExpandBagsAsync(source.World, stop.Token) == BagExpansionResult.Sent, "已提交装包。");

        source.SessionMissing = true;
        Check(await game.TryExpandBagsAsync(source.World, stop.Token) == BagExpansionResult.Deferred, "会话消失时没有新库存。");
        source.SessionMissing = false;
        source.Bags = [];
        source.Equipped[0] = bag.Item.Id;
        source.Capacity += bag.Slots;
        Check(await game.TryExpandBagsAsync(source.World, stop.Token) == BagExpansionResult.Finished &&
              log.Entries.All(entry => entry.EventName != "hunt.bag_expansion.confirmed") && input.Clicked.Count == 1,
            "恢复后的背包可以继续使用，不能用来确认上一会话的装包提交。");
    }

    internal static async Task GuardsClickAndRetriesMovedBagAsync()
    {
        var newBag = Bag(5572, "绿色小包", 0, 1, 6);
        var source = new Source([newBag]);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var count = 0;
        var original = Source.Bounds(newBag.Item);
        source.Cursor = original.Location + new Size(16, 16);
        Task<bool> Click() => provider.TryInstallBagAsync(source.Scope, newBag.Item, original,
            (_, _, _) => { count++; return Task.CompletedTask; }, default);

        source.Busy = true;
        Check(!await Click() && source.InventoryReads == 0, "正式访问快照确认进战时不读取扩容物品，也不点击。");
        source.Busy = false;
        source.Blocked = true;
        Check(!await Click(), "出现商人窗口或弹窗时不点击。");
        source.Blocked = false;
        source.Complete = false;
        Check(!await Click(), "短读不使用旧物品坐标。");
        source.Complete = true;
        var moved = newBag with { Item = newBag.Item with { Bag = 2, Slot = 2 } };
        source.Bags = [moved];
        Check(!await Click() && count == 0, "小包换包或换格后，原格禁止右键。");
        var input = new Input(source);
        var game = new DmaHuntSession(provider, input, input);
        Check(await game.TryExpandBagsAsync(source.World, default) == BagExpansionResult.Sent &&
            input.Clicked.SequenceEqual([moved.Item]), "还没实际出键的同种包，可以重新定位并尝试。");
    }

    internal static async Task OpensLootByInstanceAsync()
    {
        Check(BagExpansionRules.CanOpen("Box", [new("Box"), new("<Right Click to Open>")]) &&
            !BagExpansionRules.CanOpen("Box", [new("Other"), new("<Right Click to Open>")]) &&
            !BagExpansionRules.CanOpen("Box", [new("Box"), new("使用：右键点击打开地图")]), "仅接受标题一致且独立的打开提示。");
        var first = Bag(7973, "巨型蚌壳", 0, 1, 0);
        var next = Bag(7973, "巨型蚌壳", 2, 2, 0);
        var source = new Source([first, next])
        {
            Open = false, ApplyClick = false, Capacity = 2, Equipped = [Guid.NewGuid()]
        };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<BagExpansionResult> Tick() => game.TryExpandBagsAsync(source.World, budget.Token);
        Check(await Tick() == BagExpansionResult.Finished && input.Keys.Count == 0, "满包不打开物品。");
        source.Capacity++;
        Check(await Tick() == BagExpansionResult.Sent && !source.Open, "没有空装备槽也能自动开包并恢复。");
        source.Bags = [first with { Item = first.Item with { Slot = 3 } }, next];
        Check(await Tick() == BagExpansionResult.Deferred && input.Clicked.Count == 1, "同一实例挪格不算打开，不重放。");
        source.Bags = [next];
        source.Open = true;
        Check(await Tick() == BagExpansionResult.Sent && input.Clicked.SequenceEqual([first.Item, next.Item]) &&
            source.Open, "原实例消失后继续开同编号的另一件，保留用户打开的背包。");
        source.Bags = [];
        Check(await Tick() == BagExpansionResult.Finished, "已打开所有实例。");
    }

    internal static async Task SkipsLockedKindsAsync()
    {
        var first = Bag(5758, "秘银宝箱", 0, 1, 0);
        var source = new Source([first, Bag(5758, "秘银宝箱", 0, 2, 0)])
            { Open = false, LockHint = "已锁定", ApplyClick = false };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        Task<BagExpansionResult> Tick() => game.TryExpandBagsAsync(source.World, budget.Token);
        Check(await Tick() == BagExpansionResult.Finished && Source.Bounds(first.Item).Contains(source.Cursor)
            && !source.Open && input.Clicked.Count == 0, "同批同类型只悬停第一件。");
        input.Keys.Clear();
        source.Bags = [Bag(5758, "秘银宝箱", 0, 3, 0)];
        source.LockHint = "";
        Check(await Tick() == BagExpansionResult.Finished && input.Keys.Count == 0,
            "新拾取同类型宝箱也不再开背包。");
        var clam = Bag(7973, "巨型蚌壳", 0, 2, 0);
        source.Bags = [.. source.Bags, clam];
        Check(await Tick() == BagExpansionResult.Sent && input.Clicked.SequenceEqual([clam.Item]),
            "跳过锁箱不影响其他类型。");
    }

    internal static async Task SkipsUnconfirmedLootAsync()
    {
        var box = Bag(7973, "巨型蚌壳", 0, 1, 0);
        var next = Bag(7973, "巨型蚌壳", 0, 2, 0);
        var source = new Source([box, next]) { ApplyClick = false };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input);
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        Task<BagExpansionResult> Tick() => game.TryExpandBagsAsync(source.World, budget.Token);
        Check(await Tick() == BagExpansionResult.Sent, "发出打开操作。");
        await Task.Delay(2050, budget.Token);
        Check(await Tick() == BagExpansionResult.Sent && input.Clicked.SequenceEqual([box.Item, next.Item]),
            "首件未消失时不再点击该实例，其他同类物品仍能打开。");
        source.Bags = [box];
        Check(await Tick() == BagExpansionResult.Finished && input.Clicked.Count == 2, "后续检查不重放超时实例。");
    }

    internal static async Task GuardsLootClicksAsync()
    {
        var box = Bag(123, "宝盒", 0, 1, 0);
        var source = new Source([box]);
        var bounds = Source.Bounds(box.Item);
        source.Cursor = bounds.Location + new Size(16, 16);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var clicks = 0;
        Task<bool> Click() => provider.TryOpenLootItemAsync(source.Scope, box.Item, bounds,
            (_, _) => { clicks++; return Task.CompletedTask; }, default);
        source.Busy = true;
        Check(!await Click(), "进战不打开。");
        source.Busy = false;
        source.Blocked = true;
        Check(!await Click(), "商人或拾取窗口挡住时不打开。");
        source.Blocked = false;
        source.OpenHint = "右键点击装备";
        Check(!await Click(), "物品标志不能替代提示。");
        source.OpenHint = "<右键点击打开>";
        foreach (var hint in new[] { "|cffff2020已锁定|r", "已上锁", "需要：真银万能钥匙", "需要开锁 (175)",
                     "Locked", "Requires Lockpicking (175)", "Requires a Key" })
        {
            source.LockHint = hint;
            Check(!await Click() && clicks == 0, $"右键前复核发现 {hint} 时跳过。");
        }
        source.LockHint = "";
        const string chest = "强化钢制宝箱";
        Check(!BagExpansionRules.CanOpen(chest, [new(chest), new("<右键点击打开>"), new("已锁")]) &&
            BagExpansionRules.CanOpen(chest, [new(chest), new("已解锁"), new("<右键点击打开>")]),
            "检查打开提示之后的锁定行，允许已经解锁的同名箱子。");
        source.Bags = [Bag(123, "宝盒", 0, 1, 0)];
        Check(!await Click(), "同名同格换实例时不点。");
        source.Bags = [box];
        source.Complete = false;
        Check(!await Click() && clicks == 0, "短读不能点击。");
        source.Complete = true;
        Check(await Click() && clicks == 1, "其他编号满足条件也能打开。");
    }

    private static async Task PoorItemsAsync()
    {
        var fixture = Bag(1, "碎片", 0, 1, 0);
        var source = new Source([fixture]);
        var item = new BagItem(fixture.Item.Id, 1, "碎片", 0, null, 1, 1)
            { Quality = ItemQuality.Poor, VendorSellPriceCopper = 30 };
        var other = item with { Id = Guid.NewGuid(), Slot = 2 };
        var batch = new PoorItemBatch(new Random(42));
        HashSet<Guid> submitted = [];
        HashSet<int> thresholds = [];
        var mixed = new Wow.Core.Accounts.BagFilterSettings { AllAuction = true, Discard = ["名单"] };
        var listed = other with { Name = "名单", Quality = ItemQuality.Common, VendorSellPriceCopper = 999 };
        var combined = new PoorItemBatch(new Random(19));
        Check(combined.Next(source.Scope, 30, [listed], mixed, submitted) is null, "单件名单物品不能立即丢");
        for (int i = 0; i < 50; i++)
            Check(combined.Next(source.Scope, 30, [listed, item], mixed, submitted) is null, "重复快照不能累计件数");
        var stackForBatch = item with { Quantity = (uint)combined.Threshold - 1 };
        Check(combined.Next(source.Scope, 30, [stackForBatch, listed], mixed, submitted) == listed &&
            combined.Next(source.Scope, 30, [stackForBatch], mixed, submitted) == stackForBatch, "两类合计达标，先名单再清剩余灰色");
        var full = new PoorItemBatch(new Random(5));
        Check(full.Next(source.Scope, 30, [item], mixed, submitted, fullBag: true) == item &&
            full.Next(source.Scope, 30, [listed], mixed with { AutoDiscardPoor = false }, submitted, fullBag: true) == listed &&
            full.Next(source.Scope, 2, [listed], mixed, submitted, fullBag: true) is null &&
            full.Next(source.Scope, 30, [item], mixed with { Keep = ["碎片"] }, submitted, fullBag: true) is null,
            "满包只跳过数量条件，仍保留各自等级、开关和名单保护");
        var early = item with { Quantity = 20, VendorSellPriceCopper = 4 };
        var boundary = new PoorItemBatch(new Random(7));
        Check(boundary.Next(source.Scope, 3, [early with { VendorSellPriceCopper = 1 }], new() { DiscardMinLevelEnabled = false }, submitted) is null &&
            boundary.Next(source.Scope, 4, [early], new() { AutoDiscardPoor = false }, submitted) is null &&
            boundary.Next(source.Scope, 4, [early], new() { DiscardMinLevel = 5 }, submitted) is null &&
            boundary.Next(source.Scope, 4, [early with { VendorSellPriceCopper = 5 }], new(), submitted) is null &&
            boundary.Next(source.Scope, 4, [early], new(), submitted) == early, "4 级起按单件铜价不超过等级清理。");
        Check(PoorItemBatch.Eligible(item with { VendorSellPriceCopper = 60 }, new(), 60) &&
            !PoorItemBatch.Eligible(item with { VendorSellPriceCopper = 60 }, new(), 59), "高等级不再套用固定 50 铜。");
        foreach (var invalid in new[] { item with { Quality = ItemQuality.Common }, item with { Quality = null },
            item with { VendorSellPriceCopper = null }, item with { VendorSellPriceCopper = 31 } })
            Check(!PoorItemBatch.Eligible(invalid, new(), 30), "只清理已知低价灰色物品。");
        Check(!PoorItemBatch.Eligible(item, new() { Keep = ["碎片"] }, 30) &&
            !PoorItemBatch.Eligible(item, new() { Auction = ["碎片"] }, 30) &&
            !PoorItemBatch.Eligible(item, new() { Sell = ["碎片"] }, 30), "名单优先。");
        for (var round = 0; round < 100; round++)
        {
            Check(batch.Next(source.Scope, 30, [item], new(), submitted) is null, "单件不触发。");
            var threshold = batch.Threshold;
            thresholds.Add(threshold);
            var stack = item with { Quantity = (uint)threshold - 1 };
            Check(batch.Next(source.Scope, 30, [stack], new(), submitted) is null &&
                batch.Threshold == threshold, "不足时门槛不变。");
            Check(batch.Next(source.Scope, 30, [stack, other], new(), submitted) == stack, "堆叠累计达标。");
            submitted.Add(stack.Id);
            Check(batch.Next(source.Scope, 30, [stack, other], new(), submitted) == other, "不重发，继续处理尾件。");
            submitted.Clear();
        }
        Check(thresholds.SetEquals(Enumerable.Range(3, 8)), "每批重抽，覆盖三至十件。");
        Check(batch.Next(source.Scope with { Player = Guid.NewGuid() }, 30, [other], new(), submitted) is null,
            "换角色不延续批次。");

        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        source.Carried = item;
        var current = await provider.ReadDiscardCandidatesAsync(source.Scope, timeout.Token, true);
        Check(current?.SequenceEqual([item]) == true, "候选包含单件价格和品质。");
        var bounds = Source.Bounds(fixture.Item);
        Task<bool> Drag(bool enabled = true) => provider.TryDiscardStepAsync(source.Scope, new() { AutoDiscardPoor = enabled }, item, bounds, null,
            (_, _, _) => Task.CompletedTask, timeout.Token, 30, automatic: true);
        Check(!await Drag(false), "关闭灰色清理后不能拖动。");
        source.Carried = item with { VendorSellPriceCopper = 31 };
        Check(!await Drag(), "拖动前价格变化须拦截。");
        source.Carried = item;
        Check(await Drag(), "无丢弃名单也可自动清理。");
        source.Prompt = new(1, "DELETE_QUEST_ITEM", "是", bounds);
        var view = await provider.ReadDiscardUiAsync(source.Scope, null, timeout.Token);
        Check(!await provider.TryConfirmDiscardAsync(source.Scope, view!.Stamp, _ => Task.CompletedTask,
            timeout.Token, ordinaryOnly: true), "内置清理不放弃任务。");
        Check(await provider.TryCancelQuestDiscardAsync(source.Scope, view.Stamp, 1, _ => Task.FromResult(true),
            timeout.Token), "取消同一任务销毁框。");
    }

    private sealed record BagFixture(BagExpansionCandidate Item, int Slots);
    private static BagFixture Bag(uint entryId, string name, int bag, int slot, int slots) =>
        new(new(Guid.NewGuid(), entryId, name, bag, slot), slots);

    private sealed class Source(BagFixture[] bags) :
        IWowSkillObservationSource, IWowEquipmentObservationSource, IWowBagExpansionObservationSource, IWowInventoryAccessSource,
        IWowTransactionObservationSource, IWowInventoryObservationSource
    {
        internal SkillGameSession Scope = new(6, 0x10000, 0x34000, Guid.NewGuid(), 1);
        internal BagFixture[] Bags = bags;
        internal BagItem? Carried;
        internal List<BagItem>? Stock;
        internal DiscardPrompt? Prompt;
        public SkillObservation<EquipmentUi> ObserveDiscardUi(SkillGameSession session, CancellationToken token)
        {
            var ui = ObserveBagUi(session, token);
            return new(ui.Value with { Discard = Prompt, Blocked = Prompt != null || Blocked }, true);
        }
        public SkillObservation<BagInventory> ObserveAuctionInventory(SkillGameSession session, CancellationToken token) =>
            new(new([Carried!, new(Guid.NewGuid(), 2, null, 0, null, 2, 1)]), false);
        internal int TransactionReads;
        public SkillObservation<CarriedItemState> ObserveCarriedItem(SkillGameSession session, Guid id, CancellationToken token)
        {
            TransactionReads++;
            var current = Stock is null ? Carried : Stock.SingleOrDefault(item => item.Id == id);
            return new(new(session, id, current is null ? null : current with { Name = null }), Complete);
        }
        public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token) =>
            new(new(Stock?.ToArray() ?? (Carried is { } item ? [item] : [])), true);
        public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<RepairInventory> ObserveRepairResult(SkillGameSession session, IReadOnlySet<Guid> damaged, CancellationToken token) => throw new NotSupportedException();
        internal Guid[] Equipped = new Guid[4];
        internal Point Cursor = new(50, 50);
        internal int Capacity = 20;
        internal bool Open = true;
        internal bool Busy;
        internal bool Blocked;
        internal bool Complete = true;
        internal bool SessionMissing;
        internal bool ApplyClick = true;
        internal int InventoryReads;
        internal HuntWorld World => new(Scope, new(Scope.Map, default, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, 2);
        internal string OpenHint = "<右键点击打开>";
        internal string LockHint = "";
        internal BagExpansionInventory Inventory => new(Scope, !Busy, Capacity, [.. Equipped],
            Bags.Where(bag => bag.Slots > 0).Select(bag => bag.Item).ToArray())
        {
            OpenableItems = Bags.Where(bag => bag.Slots == 0).Select(bag => bag.Item).ToArray(),
            CarriedIds = Bags.Select(bag => bag.Item.Id).ToHashSet()
        };
        public SkillGameSession? GetSession() => SessionMissing ? null : Scope;
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<EquipmentInventory> ObserveEquipmentInventory(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<InventoryAccess> ObserveInventoryAccess(SkillGameSession session, bool equipment, CancellationToken token) =>
            !equipment ? new(new(Scope, 0, null, World.Life, Busy, false, Guid.Empty), true)
                : throw new InvalidOperationException("Bag expansion must not require equipment-only character fields.");
        public SkillObservation<BagExpansionInventory> ObserveBagExpansion(SkillGameSession session, CancellationToken token)
        {
            InventoryReads++;
            return new(Inventory, Complete);
        }
        public SkillObservation<EquipmentPointer> ObserveEquipmentPointer(SkillGameSession session, CancellationToken token) =>
            new(new(Scope, new(Cursor, new(0, 0, 800, 600))), true);
        public SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token) =>
            throw new InvalidOperationException("扩容不能采集穿装界面");

        public SkillObservation<EquipmentUi> ObserveBagUi(SkillGameSession session, CancellationToken token)
        {
            var hovered = Open ? Bags.SingleOrDefault(bag => Bounds(bag.Item).Contains(Cursor)) : null;
            var slots = Open ? Bags.Select(bag => new MerchantBagSlot(bag.Item.Bag, bag.Item.Slot, 1, Bounds(bag.Item))).ToArray() : [];
            return new(new(Scope, new(Cursor, new(0, 0, 800, 600)), Blocked, slots, false,
                new Dictionary<HunterGearSlot, Rectangle>(), hovered is null ? [] :
                [new(hovered.Item.Name), new(hovered.Slots == 0 ? OpenHint : $"{hovered.Slots}格容器", LockHint)], BagKey: "B"), true);
        }
        internal static Rectangle Bounds(BagExpansionCandidate item) => new(40 * item.Slot, 36 + 40 * item.Bag, 32, 32);
    }

    private sealed class Input(Source source) : IKeyboardInput, IInputStateReset
    {
        internal int Discards;
        internal Action? OnDiscard;
        private BagItem? _dragged;
        internal List<BagExpansionCandidate> Clicked { get; } = [];
        internal List<string> Keys { get; } = [];
        public Task<OperationResult> PressKeyAsync(string key, TimeSpan holdDuration, CancellationToken token)
        {
            Keys.Add(key);
            if (key == "B") source.Open = !source.Open;
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> MoveMouseRelativeAsync(int deltaX, int deltaY, CancellationToken token)
        {
            source.Cursor.Offset(deltaX, deltaY);
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> MouseDownAsync(InputMouseButton button, CancellationToken token)
        {
            if (button == InputMouseButton.Left && source.Stock is { } stock)
            {
                if (source.Prompt is { } prompt)
                {
                    Check(prompt.Bounds.Contains(source.Cursor) && _dragged is not null, "必须点击当前物品确认框");
                    if (source.ApplyClick) stock.Remove(_dragged!);
                    source.Prompt = null;
                    _dragged = null;
                    Discards++;
                    OnDiscard?.Invoke();
                }
                else
                {
                    var hit = source.Bags.Single(b => Source.Bounds(b.Item).Contains(source.Cursor));
                    _dragged = stock.Single(i => i.Id == hit.Item.Id);
                }
                return Task.FromResult(OperationResult.Ok());
            }
            Check(button == InputMouseButton.Right, "扩容使用鼠标右键。");
            var bag = source.Bags.Single(item => Source.Bounds(item.Item).Contains(source.Cursor));
            Clicked.Add(bag.Item);
            if (source.ApplyClick)
            {
                var index = Array.IndexOf(source.Equipped, Guid.Empty);
                Check(index >= 0, "点击时必须有空的背包装备槽。");
                source.Equipped[index] = bag.Item.Id;
                source.Capacity += bag.Slots;
                source.Bags = source.Bags.Where(item => item != bag).ToArray();
            }
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> MouseUpAsync(InputMouseButton button, CancellationToken token)
        {
            if (_dragged is not null) source.Prompt = new(1, "DELETE_ITEM", "是", new(310, 200, 56, 22));
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> ReleaseAllAsync(CancellationToken token) => Task.FromResult(OperationResult.Ok());
        public Task<OperationResult> KeyDownAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> KeyUpAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> ScrollMouseAsync(int wheelDelta, CancellationToken token) => throw new NotSupportedException();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
