using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class MerchantSaleTests
{
    internal static async Task SellAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var grey = Item("灰色杂物", ItemQuality.Poor, 1);
        var listed = Item("登记白色", ItemQuality.Common, 2);
        var keep = Item("保留灰色", ItemQuality.Poor, 3);
        var discard = Item("丢弃灰色", ItemQuality.Poor, 4);
        var conflict = Item("名单冲突", ItemQuality.Poor, 5);
        var unknown = Item("未知品质", null, 6);
        var regular = Item("普通物品", ItemQuality.Common, 7);
        var noValue = Item("无商人售价", ItemQuality.Common, 8) with { HasNoVendorValue = true };
        var settings = new MaintenanceSettings
        {
            CleanupNpc = npc,
            BagFilter = new BagFilterSettings
            {
                Keep = [keep.Name!], Sell = [listed.Name!, conflict.Name!, noValue.Name!], Discard = [discard.Name!, conflict.Name!]
            }.Normalize()
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var source = new Source(npc, [grey, listed, keep, discard, conflict, unknown, regular, noValue]);
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var result = await DmaMerchantSale.SellAsync(settings, provider, input, NoOpAppLogger.Instance, token);
        Check(result.Candidates == 3 && result.Sold.SequenceEqual([grey, listed]) && result.NoVendorValue.SequenceEqual([noValue]) &&
            input.Clicks == 2 && input.Keys.SequenceEqual(["F"]),
            "只出售灰色和明确登记的物品，保留、丢弃、冲突和品质未知的未登记物品均跳过。");
        Check(source.Bags.SequenceEqual([keep, discard, conflict, unknown, regular, noValue]), "确认时背包中保留其他物品。");

        source.Bags = [grey];
        source.Cursor = new(20, 20);
        var previous = await provider.ReadMerchantAsync(token);
        var originalSlot = previous.Slots[0];
        var dispatched = 0;
        source.Bags = [grey with { Quantity = 2 }];
        Check(!await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token), "堆叠变化时拒绝点击。");
        source.Bags = [grey];
        source.Popup = true;
        Check(!await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token), "弹窗阻止点击。");
        source.Popup = false;
        source.Merchant = Vendor(77);
        Check(!await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token), "商人身份变化时拒绝点击。");
        source.Merchant = previous.Merchant;
        source.Bags = [grey with { Quality = null }];
        Check(!await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token),
            "当前样本缺少灰色品质时，输入不会使用上一次发布的品质。");
        source.Bags = [grey];
        source.FailBag = true;
        Check(!await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token) && dispatched == 0,
            "短读保留发布数据，但输入校验不会消耗旧数据。");
        source.FailBag = false;
        input.Register = false;
        result = await DmaMerchantSale.SellAsync(settings, provider, input, NoOpAppLogger.Instance, token);
        Check(result is { Sold.Length: 0, Unconfirmed: not null } && input.Clicks == 3 && source.Bags.Contains(grey),
            "右键已发送但结果未确认时停止，避免重复点击。");

        Task Dispatch(CancellationToken _)
        {
            dispatched++;
            return Task.CompletedTask;
        }
    }

    internal static async Task ResupplyAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var grey = Item("灰色杂物", ItemQuality.Poor, 1);
        var worn = new ItemDurability(Guid.NewGuid(), 0, 42);
        var spare = new ItemDurability(Guid.NewGuid(), 13, 28);
        var settings = new MaintenanceSettings { CleanupNpc = npc };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var token = deadline.Token;
        var source = new Source(npc, [grey])
        {
            HasRepair = true, Gear = [worn, spare],
            ArrowOffers = [(1, new(2512, 9, -1)), (2, new(2515, 45, -1))],
            Quiver = Stock(10, 2, FullStacks(2515, 7).Append(new(2515, 102)).ToArray())
        };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var result = await Execute();
        Check(result is { Sold.Length: 1, Repair: RepairOutcome.Repaired, Arrows: ArrowSupplyOutcome.Full,
                ArrowPurchases: 3, Quiver.Quantity: 2000, Quiver.Capacity: 2000 } &&
            input.Actions.SequenceEqual(["sell", "repair", "next", "buy:2515", "buy:2515", "buy:2515", "pick-up", "merge", "put-back"]) &&
            source.Bags.Single() is { EntryId: 2515, Quantity: 102 } && source.HeldStack is null &&
            source.Gear.All(item => item.Current == item.Maximum),
            "先出售，再左键全部修理，再翻页续买同种箭。缺 498 支时右键 3 次并确认补满 2000 支。");

        input.Actions.Clear();
        result = await Execute();
        Check(result is { Sold.Length: 0, Repair: RepairOutcome.Skipped, Arrows: ArrowSupplyOutcome.Full, ArrowPurchases: 0 } &&
            input.Actions.Count == 0, "满耐久和满箭袋时不点击。");

        source.Quiver = Stock(1, 0, [new(2515, 170)]);
        source.RetainOriginWhileHolding = true;
        source.VisibleBags = 1;
        result = await Execute();
        Check(result is { Arrows: ArrowSupplyOutcome.Full, ArrowPurchases: 0, Quiver.Quantity: 200 } &&
            input.Actions.SequenceEqual(["pick-up", "merge"]) && source.Bags.Single().Quantity == 72 &&
            input.Keys.TakeLast(2).SequenceEqual(["Shift+B", "Shift+B"]),
            "仅普通背包可见时打开所有包，再用已有同种余箭补满最后一格。");

        input.Actions.Clear();
        source.Bags = [];
        source.Gear = [worn];
        source.Quiver = new(0);
        result = await Execute();
        Check(result is { Sold.Length: 0, Repair: RepairOutcome.Repaired, Arrows: ArrowSupplyOutcome.Skipped } &&
            input.Actions.SequenceEqual(["repair"]), "没有物品可卖且未装备箭袋时，仍修理装备。");

        input.Actions.Clear();
        source.HasRepair = false;
        source.Page = 1;
        source.Quiver = Stock(1, 0, [new(2515, 160)]);
        source.ArrowOffers = [(1, new(2512, 9, -1))];
        result = await Execute();
        Check(result is { Repair: RepairOutcome.Skipped, Arrows: ArrowSupplyOutcome.NoOffer, ArrowPurchases: 0 } &&
            input.Actions.Count == 0, "其他品种的箭不能占用已有箭堆的剩余位置。");

        source.ArrowOffers = [(1, new(2515, 45, -1))];
        source.Quiver = Stock(1, 1, []);
        input.Register = false;
        result = await Execute();
        Check(result is { Arrows: ArrowSupplyOutcome.Unconfirmed, ArrowPurchases: 0 } &&
            input.Actions.SequenceEqual(["buy:2515"]), "补箭未确认时只点击一次。");

        input.Actions.Clear();
        source.HasRepair = true;
        source.Gear = [worn];
        result = await Execute();
        Check(result is { Repair: RepairOutcome.Unconfirmed, ArrowPurchases: 0 } && input.Actions.SequenceEqual(["repair"]),
            "修理未确认时只左键一次，停止后续交易。");

        Task<MerchantSaleResult> Execute() => DmaMerchantSale.SellAsync(settings, provider, input, NoOpAppLogger.Instance, token);
    }

    internal static async Task MaintenanceClickGuardsAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var offer = new MerchantArrowOffer(2512, 9, -1);
        var source = new Source(npc, [])
        {
            HasRepair = true, Gear = [new(Guid.NewGuid(), 1, 2)], Quiver = Stock(1, 1, []), ArrowOffers = [(1, offer)]
        };
        source.OpenMerchant();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = deadline.Token;
        var before = await provider.ReadMerchantServicesAsync(token);
        var button = before.Controls!.ArrowButtons.Single();
        var clicks = 0;
        source.Cursor = new(button.Bounds.Left + 4, button.Bounds.Top + 4);
        source.FailServices = true;
        Check((await provider.ReadMerchantServicesAsync(token)).Controls == before.Controls && await Buy() is null,
            "货物读取失败时保留已发布的数据，点击需重新核对实物。");
        source.FailServices = false;
        source.Popup = true;
        Check(await Buy() is null, "弹窗变化阻止购买。");
        source.Popup = false;
        source.ArrowOffers = [(1, offer with { Copper = 19 })];
        Check(await Buy() is null, "同一格的价格变化阻止购买。");
        source.ArrowOffers = [(1, offer)];
        source.FailQuiver = true;
        Check(await Buy() is null, "箭袋短读阻止购买。");
        source.FailQuiver = false;
        source.Cursor = new(before.Controls.RepairAll.Left + 4, before.Controls.RepairAll.Top + 4);
        source.FailRepair = true;
        Check(await Repair() is null, "耐久短读阻止修理。");
        source.FailRepair = false;
        source.HasRepair = false;
        Check(await Repair() is null, "按钮禁用时阻止修理。");
        source.HasRepair = true;
        source.Session = source.Session with { ProcessId = 124 };
        Check(await Repair() is null && clicks == 0, "会话改变时阻止旧窗口上的修理。");

        Task<RepairInventory?> Repair() => provider.TryRepairAllAsync(before, before.Controls.RepairAll, Dispatch, token);
        Task<MerchantArrowStock?> Buy() => provider.TryBuyArrowsAsync(before, button, Dispatch, token);
        Task Dispatch(CancellationToken _)
        {
            clicks++;
            return Task.CompletedTask;
        }
    }

    internal static async Task AutomaticMerchantInteractionAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(3488, "已绑定商人", 1) { Position = point };
        var source = new Source(npc, []);
        var input = new Input(source);
        using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(snapshots, input, input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var expected = new HuntWorld(source.Session, new(1, point, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, "Tab", null);
        source.Interaction = new(source.Session, true, point, Vendor(77), npc with { EntryId = 77 }, "F", "Ctrl+Tab");
        Check(!await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.SequenceEqual(["Ctrl+Tab"]) && source.Merchant == Guid.Empty,
            "错误的交互候选只允许找附近友方，不能按交互键。");
        source.Interaction = source.Interaction with { Target = Vendor(3488), Npc = npc, Position = point with { X = 20 } };
        Check(!await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.Count == 1, "距离过远不发交互或选友方。");
        source.Interaction = source.Interaction with { Position = point };
        source.Popup = true;
        Check(!await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.Count == 1, "弹窗出现时不发任何整备按键。");
        source.Popup = false;
        Check(await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.SequenceEqual(["Ctrl+Tab", "F"]),
            "匹配的目标和绑定键需等实际窗口 GUID 确认。");
        source.Bags = [Item("灰色杂物", ItemQuality.Poor, 1)];
        source.Quiver = Stock(1, 1, []);
        source.ArrowOffers = [(1, new(2512, 9, -1))];
        var result = await game.ServiceMerchantAsync(expected, npc, new MaintenanceSettings(), MerchantServices.Arrows,
            _ => Task.FromResult(true), token);
        Check(result is { Sold.Length: 0, ArrowPurchases: 1, Quiver.Quantity: 200 } &&
            source.Bags.Single().Quality == ItemQuality.Poor, "自动补箭专用商人复用交易确认并保留普通背包物品。");
        source.Merchant = Vendor(77);
        Check(!await game.TryCloseMerchantAsync(expected, npc, token) && input.Keys.Count == 2, "不关闭其它商人窗口。");
        source.Merchant = Vendor(3488);
        Check(await game.TryCloseMerchantAsync(expected, npc, token) && input.Keys[^1] == "Escape" && source.Merchant == Guid.Empty,
            "已确认窗口关闭后才允许离开。");
        source.Session = source.Session with { ProcessId = source.Session.ProcessId + 1 };
        Check(!await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.Count == 3, "旧会话不能发送商人输入。");
    }

    internal static async Task RepairOnlyMerchantAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(3490, "只修理的商人", 1) { Position = point, CanRepair = true, SellsGoods = false };
        var item = Item("灰色杂物", ItemQuality.Poor, 1);
        var source = new Source(npc, [item])
        {
            HasRepair = true,
            Gear = [new(Guid.NewGuid(), 2, 20)],
            Quiver = Stock(1, 1, []),
            ArrowOffers = [(1, new(2512, 9, -1))]
        };
        var expected = new HuntWorld(source.Session, new(1, point, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null, "Tab", null);
        source.Interaction = new(source.Session, true, point, Vendor(npc.EntryId), npc, "F", null);
        var input = new Input(source);
        using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(snapshots, input, input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        Check(await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.SequenceEqual(["F"]),
            "未出售商品的修理 NPC 也能通过贸易窗口身份确认。");
        var result = await game.ServiceMerchantAsync(expected, npc, new MaintenanceSettings(), MerchantServices.Repair,
            _ => Task.FromResult(true), token);
        Check(result is { Repair: RepairOutcome.Repaired, Sold.Length: 0, ArrowPurchases: 0 } &&
            input.Actions.SequenceEqual(["repair"]) && source.Bags.SequenceEqual([item]) && source.Gear[0].Current == 20,
            "修理专用站只点击全部修理并确认耐久，不在该站出售品或买箭。");
    }

    internal static void DecodeArrowOffers()
    {
        var signatures = new Dictionary<uint, byte[]>
        {
            [0x2DE9970] = Convert.FromHexString("48391D690244057631488BC30F1F40004869C89800000048030D4A024405E81DFCFFFF84C07506FF0553024405"),
            [0x2DEAE63] = Convert.FromHexString("4885C074DE83780C0175D88B502885D274D1"),
            [0x2DE8BBD] = Convert.FromHexString("458B66104C8BE848897C2478"),
            [0x2DE8DBC] = Convert.FromHexString("498B0E0F57C04885C9"),
            [0x2DE8DF2] = Convert.FromHexString("418B46148986B4000000418B5618E8FB6FBEFF"),
            [0xB3FBEC] = Convert.FromHexString("488B5D40F683580200000F0F954530")
        };
        WowMerchantLayout Resolve() => WowMerchantLayout.Resolve((rva, length) => signatures[rva].AsSpan(0, length).ToArray());
        Check(Resolve() == new WowMerchantLayout(0x8229BD8, 0x258, 15), "按 71139 指令解析货物表和商人按钮状态。");
        signatures[0xB3FBEC][10] = 7;
        var rejected = false;
        try { Resolve(); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "控件状态特征码变化后拒绝读取。");

        var rows = new byte[7 * 0x98];
        Row(0, 2512, 200, -1);
        Row(1, 2515, 200, 200);
        Row(2, 2516, 200, -1);
        Row(3, 2512, 200, 199);
        Row(4, 2512, 20, -1);
        Row(5, 2512, 200, -1, type: 2);
        Row(6, 2512, 200, -1, extendedCost: 9);
        var offers = WowMerchantLayout.DecodeArrowOffers(rows, id => id == 2516 ? (6u, 3u) : (6u, 2u));
        Check(offers.SequenceEqual([new(2512, 45, -1), new(2515, 45, 200)]),
            "仅保留普通铜币价、购买单位 200、有库存且类型为箭的商品。");
        Check(WowRecoveryUi.ItemLinkEntry("|cnIQ1:|Hitem:2515::::::::16:1485:::::::::|h[锋利的箭]|h|r") == 2515 &&
            WowRecoveryUi.ItemLinkEntry("|Hcurrency:2515:0|h") == 0, "商品按钮只按物品链接匹配 EntryID。");

        void Row(int index, uint id, int quantity, int stock, uint type = 1, uint extendedCost = 0)
        {
            var row = rows.AsSpan(index * 0x98, 0x98);
            WriteUInt64LittleEndian(row, 45);
            WriteUInt32LittleEndian(row[0x0C..], type);
            WriteInt32LittleEndian(row[0x10..], quantity);
            WriteInt32LittleEndian(row[0x14..], stock);
            WriteUInt32LittleEndian(row[0x18..], extendedCost);
            WriteUInt32LittleEndian(row[0x28..], id);
        }
    }

    private static QuiverArrowStock Stock(int slots, int freeSlots, QuiverArrowStack[] stacks) =>
        new(stacks.Sum(stack => (long)stack.Quantity), slots, freeSlots)
        {
            Stacks = [.. stacks.Select((stack, index) => stack.Id != Guid.Empty ? stack :
                stack with { Id = Guid.NewGuid(), Bag = 1, Slot = index + 1 })]
        };

    private static IEnumerable<QuiverArrowStack> FullStacks(uint entry, int count) =>
        Enumerable.Repeat(new QuiverArrowStack(entry, QuiverArrowStock.StackSize), count);

    private static Guid Vendor(uint id) => new(7, 0, 0, BitConverter.GetBytes((8UL << 58) | ((ulong)id << 6)));
    private static BagItem Item(string name, ItemQuality? quality, int slot) => new(Guid.NewGuid(), (uint)slot, name, 0, null, slot, 1)
        { Quality = quality };

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private sealed class Source(CleanupNpcBinding npc, BagItem[] bags) : IWowSkillObservationSource,
        IWowCleanupNpcObservationSource, IWowInventoryObservationSource, IWowMerchantObservationSource, IWowMerchantInteractionSource
    {
        internal SkillGameSession Session = new(123, 0x10000, 0x20000, Guid.NewGuid(), 1);
        internal Guid Merchant;
        internal bool Popup;
        internal bool FailBag;
        internal bool FailServices;
        internal bool FailQuiver;
        internal bool FailRepair;
        internal bool HasRepair;
        internal MerchantInteraction? Interaction;
        internal int Page = 1;
        internal ItemDurability[] Gear = [];
        internal QuiverArrowStock Quiver = new(0);
        internal BagItem? HeldStack;
        internal bool RetainOriginWhileHolding;
        internal int VisibleBags = 2;
        internal (int Page, MerchantArrowOffer Offer)[] ArrowOffers = [];
        internal Point Cursor = new(20, 20);
        internal BagItem[] Bags = bags;
        public SkillGameSession? GetSession() => Session;
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SelectedCleanupNpc> ObserveCleanupNpc(SkillGameSession session, CancellationToken token) => new(new(npc), true);
        public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token) =>
            !FailBag ? new(new(Bags), true) : throw new IOException("背包短读");
        public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) =>
            !FailQuiver ? new(Quiver, true) : throw new IOException("箭袋短读");
        public SkillObservation<RepairInventory> ObserveRepairInventory(SkillGameSession session, CancellationToken token) =>
            !FailRepair ? new(new(Gear), true) : throw new IOException("耐久短读");
        public SkillObservation<MerchantInteraction> ObserveMerchantInteraction(SkillGameSession session, CancellationToken token) =>
            new(Interaction ?? throw new InvalidOperationException("本用例需要设置商人候选。"), true);
        public SkillObservation<MerchantSellUi> ObserveMerchant(SkillGameSession session, bool readSlots, CancellationToken token)
        {
            List<MerchantBagSlot> slots = [];
            if (readSlots && VisibleBags != 0)
            {
                slots.AddRange(Bags.Select(item => new MerchantBagSlot(item.Bag, item.Slot, item.Quantity, Hit(item.Slot))));
                if (VisibleBags == 2)
                    slots.AddRange(Quiver.Stacks.Select(stack => new MerchantBagSlot(stack.Bag, stack.Slot, stack.Quantity, QuiverHit(stack.Slot))));
                if (HeldStack is { } held && !RetainOriginWhileHolding) slots.Add(new(held.Bag, held.Slot, 0, Hit(held.Slot)));
            }
            return new(new(session, new(Cursor, new(0, 0, 800, 600)), Merchant, Popup, slots.ToArray())
            {
                Held = HeldStack is null ? MerchantCursorItem.Empty : MerchantCursorItem.Item
            }, true);
        }

        public SkillObservation<MerchantSellUi> ObserveMerchantServices(SkillGameSession session, CancellationToken token) =>
            !FailServices ? new(ObserveMerchant(session, false, token).Value with
            {
                Controls = new(1, Page, HasRepair ? RepairHit : Rectangle.Empty, Rectangle.Empty,
                    Page > 1 ? PreviousHit : Rectangle.Empty,
                    ArrowOffers.Any(offer => offer.Page > Page) ? NextHit : Rectangle.Empty,
                    ArrowOffers.Select(offer => offer.Offer).ToArray(),
                    ArrowOffers.Where(offer => offer.Page == Page)
                        .Select((offer, i) => new MerchantArrowButton(offer.Offer, ArrowHit(i))).ToArray())
            }, true) : throw new IOException("商人商品短读");

        internal void Buy(MerchantArrowOffer offer)
        {
            if (Quiver.FreeSlots == 0 && Quiver.SpaceFor(offer.EntryId) < QuiverArrowStock.StackSize)
            {
                Bags = [.. Bags, new(Guid.NewGuid(), offer.EntryId, "箭", 0, null, 22, QuiverArrowStock.StackSize)
                    { Quality = ItemQuality.Common }];
                return;
            }
            var remaining = QuiverArrowStock.StackSize;
            var stacks = Quiver.Stacks.ToArray();
            for (var i = 0; i < stacks.Length && remaining > 0; i++)
            {
                if (stacks[i].EntryId != offer.EntryId) continue;
                var space = QuiverArrowStock.StackSize - (int)stacks[i].Quantity;
                var added = Math.Min(remaining, space);
                remaining -= added;
                stacks[i] = stacks[i] with { Quantity = stacks[i].Quantity + (uint)added };
            }
            var free = Quiver.FreeSlots;
            if (remaining > 0 && free > 0)
            {
                free--;
                stacks = [.. stacks, new(offer.EntryId, (uint)remaining)];
            }
            Quiver = Stock(Quiver.SlotCount, free, stacks);
        }

        internal void MergeArrows(QuiverArrowStack target)
        {
            var held = HeldStack!;
            Check(held.EntryId == target.EntryId, "同种箭才能合并。");
            var quantity = Math.Min(held.Quantity, QuiverArrowStock.StackSize - target.Quantity);
            Quiver = Stock(Quiver.SlotCount, Quiver.FreeSlots, Quiver.Stacks.Select(stack =>
                stack.Id == target.Id ? stack with { Quantity = stack.Quantity + quantity } : stack).ToArray());
            var remainder = quantity < held.Quantity ? held with { Quantity = held.Quantity - quantity } : null;
            if (RetainOriginWhileHolding)
                Bags = Bags.Where(item => item.Id != held.Id).Concat(remainder is null ? [] : [remainder]).ToArray();
            HeldStack = RetainOriginWhileHolding ? null : remainder;
        }

        internal void OpenMerchant() => Merchant = Vendor(npc.EntryId);
        internal static Rectangle Hit(int slot) => new(20 * slot - 8, 12, 16, 16);
        internal static Rectangle QuiverHit(int slot) => new(20 * slot - 8, 242, 16, 16);
        internal static Rectangle RepairHit => new(40, 65, 20, 20);
        internal static Rectangle PreviousHit => new(30, 120, 20, 20);
        internal static Rectangle NextHit => new(70, 120, 20, 20);
        private static Rectangle ArrowHit(int index) => new(40 + 24 * index, 180, 20, 20);
    }

    private sealed class Input(Source source) : IKeyboardInput, IInputStateReset
    {
        internal List<string> Keys { get; } = [];
        internal List<string> Actions { get; } = [];
        internal int Clicks;
        internal bool Register = true;

        public Task<OperationResult> PressKeyAsync(string key, TimeSpan holdDuration, CancellationToken cancellationToken)
        {
            Keys.Add(key);
            if (key == "F") source.OpenMerchant();
            if (key == "Escape") source.Merchant = Guid.Empty;
            if (key == "Shift+B") source.VisibleBags = source.VisibleBags == 0 ? 2 : 0;
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> MouseDownAsync(InputMouseButton button, CancellationToken cancellationToken)
        {
            Clicks++;
            var product = source.ObserveMerchantServices(source.Session, cancellationToken).Value.Controls!.ArrowButtons
                .FirstOrDefault(product => product.Bounds.Contains(source.Cursor));
            if (product is not null)
            {
                Check(button == InputMouseButton.Right, "购买使用右键。");
                Actions.Add($"buy:{product.Offer.EntryId}");
                if (Register) source.Buy(product.Offer);
            }
            else if (Source.RepairHit.Contains(source.Cursor))
            {
                Check(button == InputMouseButton.Left, "全部修理使用左键。");
                Actions.Add("repair");
                if (Register) source.Gear = source.Gear.Select(item => item with { Current = item.Maximum }).ToArray();
            }
            else if (Source.PreviousHit.Contains(source.Cursor) || Source.NextHit.Contains(source.Cursor))
            {
                Check(button == InputMouseButton.Left, "商人翻页使用左键。");
                var next = Source.NextHit.Contains(source.Cursor);
                Actions.Add(next ? "next" : "previous");
                if (Register) source.Page += next ? 1 : -1;
            }
            else if (button == InputMouseButton.Left)
            {
                if (source.HeldStack is null)
                {
                    Actions.Add("pick-up");
                    var item = source.Bags.Single(item => Source.Hit(item.Slot).Contains(source.Cursor));
                    source.HeldStack = item;
                    if (!source.RetainOriginWhileHolding)
                        source.Bags = source.Bags.Where(value => value != item).ToArray();
                }
                else if (source.Quiver.Stacks.FirstOrDefault(stack => Source.QuiverHit(stack.Slot).Contains(source.Cursor)) is { } stack)
                {
                    Actions.Add("merge");
                    source.MergeArrows(stack);
                }
                else
                {
                    Actions.Add("put-back");
                    Check(Source.Hit(source.HeldStack.Slot).Contains(source.Cursor), "多余箭回原格。");
                    source.Bags = [.. source.Bags, source.HeldStack];
                    source.HeldStack = null;
                }
            }
            else
            {
                Check(button == InputMouseButton.Right, "出售使用右键。");
                Actions.Add("sell");
                if (Register) source.Bags = source.Bags.Where(item => !Source.Hit(item.Slot).Contains(source.Cursor)).ToArray();
            }
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> MouseUpAsync(InputMouseButton button, CancellationToken cancellationToken) => Task.FromResult(OperationResult.Ok());
        public Task<OperationResult> MoveMouseRelativeAsync(int deltaX, int deltaY, CancellationToken cancellationToken)
        {
            source.Cursor.Offset(deltaX, deltaY);
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> KeyDownAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> KeyUpAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> ScrollMouseAsync(int wheelDelta, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> ReleaseAllAsync(CancellationToken cancellationToken) => Task.FromResult(OperationResult.Ok());
    }
}
