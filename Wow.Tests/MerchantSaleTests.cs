using System.Collections.Immutable;
using System.Drawing;
using Wow.Application.Hunting;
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
    internal static async Task BlockedRecheckBreaksUnchangedWindowAsync()
    {
        var (_, source, _) = ServiceFixture();
        var item = source.Bags[0];
        using var scratch = new TradeScratch();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance)
            { TradeStore = scratch.Store, HuntReadTimeout = TimeSpan.FromMilliseconds(180) };
        using var stop = new CancellationTokenSource(9000);
        var ui = await provider.ReadMerchantAsync(stop.Token);
        var sent = await provider.TrySellBagItemAsync(ui, item, ui.Slots[0], new() { Sell = [item.Name!] },
            _ => Task.CompletedTask, stop.Token);
        Task<bool> Recheck() => provider.ReconcileTradeAsync(source.Session, stop.Token, wait: false);
        Check(sent is not null && !await Recheck(), "第一份原格未变的反馈尚不能核销。");
        using var release = new ManualResetEventSlim();
        source.FailSaleConfirmation = () => { release.Wait(stop.Token); return false; };
        try { Check(!await Recheck(), "阻塞超时不能核销。"); }
        finally { release.Set(); }
        source.FailSaleConfirmation = null;
        await Task.Delay(5100, stop.Token);
        Check(!await Recheck() && provider.HasPendingTrade(), "中间有核对超时，不能把两段读数拼成五秒未变。");
        source.Bags = [];
        Check(await Recheck() && !provider.HasPendingTrade(), "原物品已消失后可确认。");
    }

    internal static async Task RecheckBudgetAsync(bool journal)
    {
        var (_, source, _) = ServiceFixture();
        source.Bags = source.Bags.Take(1).ToArray();
        using var scratch = new TradeScratch();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance)
            { TradeStore = journal ? scratch.Store : null, HuntReadTimeout = TimeSpan.FromMilliseconds(160) };
        using var stop = new CancellationTokenSource(5000);
        var ui = await provider.ReadMerchantAsync(stop.Token);
        var item = source.Bags[0];
        var clicks = 0;
        var sent = await provider.TrySellBagItemAsync(ui, item, ui.Slots[0], new() { Sell = [item.Name!] },
            _ => { clicks++; return Task.CompletedTask; }, stop.Token);
        Check(sent is not null && clicks == 1, "首笔出售提交成功。");
        source.Bags = [];
        using var release = new ManualResetEventSlim();
        var entered = 0;
        source.FailSaleConfirmation = () => { Interlocked.Increment(ref entered); release.Wait(stop.Token); return false; };
        try
        {
            using var outer = new CancellationTokenSource(1600);
            for (int i = 0; i < 2; i++)
                Check(!await provider.ReconcileTradeAsync(source.Session, outer.Token, wait: false),
                    "待核对时不能报告已完成。");
            Check(entered == 1 && provider.HasPendingTrade() && !provider.HasActiveTrade(),
                "原生采集未退出，后续核对也应有界且不得叠加。");
        }
        finally { release.Set(); }
        source.FailSaleConfirmation = () => true;
        Check(!await provider.ReconcileTradeAsync(source.Session, stop.Token, wait: false) && provider.HasPendingTrade(),
            "取消后返回的结果不能核销原单。");
        source.FailSaleConfirmation = null;
        Check(await provider.ReconcileTradeAsync(source.Session, stop.Token, wait: false) && clicks == 1 &&
            !provider.HasPendingTrade(), "恢复后核销原单，无需重发。");
    }

    internal static async Task AutomaticTradeYieldAsync(MerchantServices service)
    {
        var (npc, source, input) = ServiceFixture();
        source.Bags = source.Bags.Take(1).ToArray();
        using var scratch = new TradeScratch();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        using var automation = provider.BeginAutomation();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        using var first = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        first.CancelAfter(TimeSpan.FromSeconds(12));
        var misses = 0;
        bool Missing() => input.Clicks > 0 && ++misses > 0;
        if (service == MerchantServices.Sale) source.FailSaleConfirmation = Missing;
        else if (service == MerchantServices.Repair) source.FailRepairConfirmation = Missing;
        else source.FailQuiverConfirmation = Missing;
        await provider.RunHuntStepAsync(async token =>
        {
            var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, log,
                token, service, keepTrading: _ => Task.FromResult(true));
            Check(service switch
            {
                MerchantServices.Sale => result.Unconfirmed is not null && result.Sold.Length == 0,
                MerchantServices.Repair => result.Repair == RepairOutcome.Unconfirmed,
                _ => result.Arrows == ArrowSupplyOutcome.Unconfirmed
            }, "无证据不得结算交易。");
        }, first.Token);
        Check(misses > 1 && input.Clicks == 1 && provider.HasPendingTrade() && !provider.HasActiveTrade(),
            "单笔确认应在商人整段时限前返回，保留原交易并恢复挂机监控。");
        if (service == MerchantServices.Arrows)
            await provider.RunHuntStepAsync(async token =>
            {
                Check(await provider.ConfirmPendingArrowPurchaseAsync(token) is { Stock: null },
                    "补箭确认超时仍有原单，不能返回从未购买。");
            }, stop.Token);
        Check(!await provider.ReconcileTradeAsync(source.Session, stop.Token, wait: false), "短读时不能消除待办。");
        source.FailSaleConfirmation = source.FailRepairConfirmation = source.FailQuiverConfirmation = null;
        Check(await provider.ReconcileTradeAsync(source.Session, stop.Token, wait: false) &&
            !provider.HasPendingTrade() && input.Clicks == 1, "读取恢复后只能核对原交易。");
        using var next = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        await next.ReadMerchantAsync(stop.Token);
        Check(!next.HasPendingTrade(), "完成后清除同一角色的持久化待办。");
    }

    internal static async Task BlockedSaleFeedbackAsync()
    {
        var item = Item("测试材料", ItemQuality.Poor, 1);
        var source = new Source(new CleanupNpcBinding(3488, "商人", 1), [item]) { Cursor = new(20, 20), Merchant = Vendor(3488) };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(5000);
        var ui = await provider.ReadMerchantAsync(stop.Token);
        var clicks = 0;
        var sent = await provider.TrySellBagItemAsync(ui, item, ui.Slots[0], new() { Sell = [item.Name!] },
            _ => { clicks++; return Task.CompletedTask; }, stop.Token);
        Check(sent is not null && clicks == 1, "测试交易应只发出一次。");
        source.Bags = [];
        await HuntTests.VerifyBlockedFeedbackAsync((block, token) =>
        {
            source.FailSaleConfirmation = () => { block(); return false; };
            return provider.ConfirmPendingSaleAsync(token, wait: false);
        });
        source.FailSaleConfirmation = null;
        Check(provider.HasPendingTrade() &&
            await provider.ConfirmPendingSaleAsync(stop.Token, wait: false) is { Outcome: SaleOutcome.Confirmed } &&
            clicks == 1 && !provider.HasPendingTrade(), "取消只结束本次核对，保留待确认交易且不重发。");
    }

    internal static async Task BlockedMerchantPageAsync()
    {
        var source = new Source(new CleanupNpcBinding(3488, "商人", 1), [])
            { Page = 2, Cursor = new(35, 125), Merchant = Vendor(3488) };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(5000);
        var expected = await provider.ReadMerchantServicesAsync(stop.Token);
        var stamp = await provider.TryChangeMerchantPageAsync(expected, MerchantPageAction.Previous, Source.PreviousHit,
            _ => Task.CompletedTask, stop.Token) ?? throw new InvalidOperationException("没有发出翻页。");
        await HuntTests.VerifyBlockedFeedbackAsync((block, token) =>
        {
            source.FailMerchantRead = () => { block(); return false; };
            return provider.ConfirmMerchantPageAsync(expected, MerchantPageAction.Previous, stamp, token);
        });
        source.FailMerchantRead = null;
        source.Page = 1;
        Check(await provider.ConfirmMerchantPageAsync(expected, MerchantPageAction.Previous, stamp, stop.Token)
            is { Controls.Page: 1 }, "翻页等待被取消后能继续核对同一份提交。");
    }

    internal static async Task BlockedHearthstoneCheckAsync()
    {
        var source = new HearthstoneMaintenanceSource(new CleanupNpcBinding(3488, "商人", 1)
            { Position = new(1, 0, 0) }, [], new(0, 0, 0));
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        await HuntTests.VerifyBlockedFeedbackAsync((block, token) =>
        {
            source.OnCooldownRead = block;
            return provider.CheckHearthstoneAsync(source.Session, false, token);
        });
    }

    internal static async Task MerchantSlotAssemblyAsync()
    {
        var source = new Source(new CleanupNpcBinding(3488, "商人", 1), []) { Merchant = Vendor(3488) };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var attempts = 0;
        source.SampleSlots = () =>
        {
            var attempt = ++attempts;
            return PartialSlots(source, Enumerable.Range(1, 20).Where(i => attempt switch
            {
                1 => i <= 10,
                2 => i is >= 8 and <= 15,
                _ => i != 8
            }), attempt);
        };
        var result = await provider.ReadSaleWindowAsync(stop.Token);
        Check(attempts == 3 && result.Slots.Length == 20 &&
              result.Slots.All(s => s.Quantity == (s.Slot == 8 ? 2u : 3u)),
            "商人格位按本次请求补齐，重复格位取最新数量。");
    }

    internal static async Task MerchantSlotIsolationAsync()
    {
        var source = new Source(new CleanupNpcBinding(3488, "商人", 1), []) { Merchant = Vendor(3488) };
        var clock = new SlotClock();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, clock: clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        foreach (var change in new[] { "merchant", "layout", "bounds", "expired" })
        {
            var attempts = 0;
            source.SampleSlots = () =>
            {
                var attempt = ++attempts;
                if (change == "merchant" && attempt == 2) source.Merchant = Vendor(3489);
                if (change == "expired") clock.Milliseconds += attempt == 1 ? 300 : 201;
                var sample = PartialSlots(source, attempt == 2 ? Enumerable.Range(10, 11) : Enumerable.Range(1, 10), attempt);
                if (change == "layout" && attempt >= 2)
                {
                    var buttons = sample.MerchantSlots!.Buttons;
                    buttons[0] = buttons[0] with { Button = 999 };
                }
                if (change == "bounds" && attempt >= 2)
                {
                    var buttons = sample.MerchantSlots!.Buttons;
                    buttons[9] = buttons[9] with { Slot = buttons[9].Slot! with { Bounds = new(12, 50, 12, 12) } };
                }
                return sample;
            };
            var first = await provider.ReadSaleWindowAsync(stop.Token);
            Check(attempts == 3 && first.Merchant == Vendor(3489) && first.Slots.Length == 20 &&
                first.Slots.All(s => s.Quantity >= 2), $"格位补齐必须隔离 {change} 变化前的数据。");
        }
        source.SampleSlots = () => PartialSlots(source, Enumerable.Range(1, 10), 4);
        using var cancel = new CancellationTokenSource(150);
        try { await provider.ReadSaleWindowAsync(cancel.Token); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
        throw new InvalidOperationException("上一轮正式发布不能补齐本轮缺失的格位。");
    }

    private sealed class SlotClock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private static SkillObservation<MerchantSellUi> PartialSlots(Source source, IEnumerable<int> ids, int attempt)
    {
        var slots = ids.Select(i => new MerchantBagSlot(0, i, (uint)attempt, Source.Hit(i))).ToArray();
        var buttons = Enumerable.Range(1, 20).Select(i =>
        {
            var slot = slots.FirstOrDefault(s => s.Slot == i);
            return new MerchantSlotButton(100, 101, (ulong)i, slot is not null, slot);
        }).ToArray();
        return new(new(source.Session, new(source.Cursor, new(0, 0, 800, 600)), source.Merchant, false, slots), false)
        {
            MerchantSlots = new(1, 2, new(500, 10, 100, 400), buttons)
        };
    }

    internal static async Task FreshSaleFeedbackAsync()
    {
        var source = new Source(new CleanupNpcBinding(3488, "商人", 1), [Item("杂物", ItemQuality.Poor, 1)])
            { Merchant = Vendor(3488), BagsOpen = false };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var closed = await provider.ReadSaleWindowAsync(limit.Token);
        Check(closed.Slots.Length == 0, "初始背包关闭");
        var reads = 0;
        source.FailSlotRead = () => ++reads % 3 != 0;
        foreach (var open in new[] { true, true, false })
        {
            source.BagsOpen = open;
            var before = reads;
            var next = await provider.ReadSaleWindowAsync(limit.Token);
            Check(reads == before + 3 && next.Slots.Length == (open ? 1 : 0),
                "每轮必须等待新发布，短读不能返回上次格位，即使内容未变");
        }
        source.FailSlotRead = () => true;
        using var stop = new CancellationTokenSource(150);
        try { await provider.ReadSaleWindowAsync(stop.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        throw new InvalidOperationException("持续短读不得用旧格位完成确认");
    }

    internal static async Task SaleBagFeedbackAfterShortReadsAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var item = Item("灰色杂物", ItemQuality.Poor, 1);
        var source = new Source(npc, [item]) { BagsOpen = false };
        var input = new Input(source);
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var attempts = 0;
        source.FailSlotRead = () => source.BagsOpen && ++attempts <= 2;
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger,
            stop.Token, MerchantServices.Sale);
        Check(result.Sold.SequenceEqual([item]) && input.Keys.Count(key => key == "Shift+B") == 1 &&
            input.Clicks == 1, "格位短读恢复后只开包一次、只卖一次");
        var summary = logger.Entries.Single(e => e.EventName == "maintenance.sale.summary").Fields;
        Check(summary.GetValueOrDefault("bagBeforeVersion") is long before &&
            summary.GetValueOrDefault("bagFeedbackVersion") is long after && after > before &&
            Equals(summary.GetValueOrDefault("bagFeedbackCount"), 1), "只记录开包后新发布的格位反馈");
    }

    internal static async Task CareBagItemAsync(bool wrongTooltip, bool cooldownOnHover = false, bool enterCombatOnHover = false,
        bool changeStack = false, CareMethod method = CareMethod.Potion)
    {
        var (name, id) = method switch
        {
            CareMethod.Scroll => ("力量卷轴", 954u),
            CareMethod.Elixir => ("狮王之力药剂", 2454u),
            _ => ("初级治疗药水", 118u)
        };
        var item = Item(name, ItemQuality.Common, 7) with { EntryId = id, Quantity = 5 };
        var action = new CareAction(enterCombatOnHover ? CareMethod.Food : method, item.EntryId);
        Check(action.UsesBagItem && !(action with { Key = "D5" }).UsesBagItem, "手动按键优先于背包右键");
        var rule = new CareRule(CareSubject.PlayerHealth, CareTiming.Always, action);
        var source = new CareBagSource(item, action)
        {
            FailBag = true, ChangeStack = changeStack, BagsOpen = false, WrongTooltip = wrongTooltip, CooldownOnHover = cooldownOnHover, EnterCombatOnHover = enterCombatOnHover
        };
        var input = new Input(source)
        {
            HandleOutsideMerchantClick = button =>
                Check(button == InputMouseButton.Right && source.BagsOpen && Source.Hit(item.Slot).Contains(source.Cursor),
                    "消耗品必须在对应背包格用右键使用。")
        };
        using var provider = new WowSkillSnapshotProvider(source, new InMemoryAppLogger(), input);
        var session = new DmaHuntSession(provider, input, input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var expected = await session.ReadCareAsync(deadline.Token);
        var dispatched = await session.TryCareActionAsync(expected, rule, deadline.Token);
        var shouldClick = !wrongTooltip && !cooldownOnHover && !enterCombatOnHover && !changeStack;
        Check(source.Searches == 1 && source.Rechecks >= (shouldClick ? 2 : 1),
            "只按编号查找一次，开包和点击前按实例复核。");
        Check(dispatched == shouldClick && input.Clicks == (shouldClick ? 1 : 0) &&
            input.Keys.SequenceEqual(["Shift+B", "Shift+B"]) && input.Moves.Count > 0 && !source.BagsOpen,
            "打开背包并移动到物品格，仅在提示和维护条件均有效时右键，随后关闭背包。");
    }

    private sealed class CareBagSource(BagItem item, CareAction action)
        : HearthstoneMaintenanceSource(new CleanupNpcBinding(1, "商人", 1) { Position = new(0, 0, 0) }, [item], new(0, 0, 0)),
            IWowHuntCareObservationSource
    {
        internal bool WrongTooltip;
        internal bool ChangeStack;
        internal bool CooldownOnHover;
        internal bool EnterCombatOnHover;
        private bool _hovered;

        public SkillObservation<HuntCareSnapshot> ObserveCare(SkillGameSession session, CancellationToken token) =>
            new(new(session, HuntLife.Alive, EnterCombatOnHover && _hovered, false, new(session.Player, new(20, 100), new(100, 100), []), null,
                ImmutableDictionary<CareAction, string?>.Empty), true)
            {
                RequiredCareActionCount = 1,
                CareActions = new(10, CooldownOnHover && _hovered ? [new(0, 1, 500, 0, 0, 0, 0, 0, 0, ItemId: action.ActionId)] : [],
                    false, [action], ImmutableDictionary<CareAction, ImmutableArray<CareBindingReadings>>.Empty)
            };

        public override SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token)
        {
            var observed = base.ObserveEquipmentUi(session, token);
            _hovered |= observed.Value.Tooltip.Length != 0;
            if (_hovered && ChangeStack) Bags = [item with { Quantity = 3 }];
            return !WrongTooltip || observed.Value.Tooltip.Length == 0 ? observed :
                observed with { Value = observed.Value with { Tooltip = [new("其他物品")] } };
        }
    }

    internal static async Task BrokenEquipmentUsesHearthstoneBeforeMaintenanceAsync(bool crossMap = false, bool returnTimesOut = false)
    {
        var field = new HuntRoutePoint(300, 0, 0);
        var inn = new HuntRoutePoint(15, 0, 0);
        var vendor = new CleanupNpcBinding(3160, "修理商人", crossMap ? 2u : 1u)
            { Position = inn, CanRepair = true, SellsGoods = false };
        var hearthstone = new BagItem(Guid.NewGuid(), 6948, "炉石", 0, null, 7, 1) { IsEquipment = false };
        var unrelated = Item("普通材料", ItemQuality.Common, 2);
        var source = new HearthstoneMaintenanceSource(vendor, [unrelated, hearthstone], field)
        {
            Gear = [new(Guid.NewGuid(), 0, 40), new(Guid.NewGuid(), 30, 30)],
            HasRepair = true,
            BagsOpen = false
        };
        var log = new InMemoryAppLogger();
        var hearthClicks = new List<Guid>();
        var input = new Input(source)
        {
            HandleOutsideMerchantClick = button =>
            {
                var item = source.BagsOpen
                    ? source.Bags.SingleOrDefault(candidate => Source.Hit(candidate.Slot).Contains(source.Cursor))
                    : null;
                Check(button == InputMouseButton.Right && item?.Id == hearthstone.Id,
                    "打开背包后，必须向炉石所在的物品格发送右键。");
                hearthClicks.Add(item!.Id);
                source.World = source.World with { PlayerCastingOrChanneling = true };
            }
        };
        using var provider = new WowSkillSnapshotProvider(source, log, input);
        var session = new DmaHuntSession(provider, input, input);
        var clock = new HearthstoneMaintenanceClock();
        var destinations = new List<HuntRoutePoint>();
        var navigation = new HuntTests.FakeHuntNavigation
        {
            Near = (_, goal, _) =>
            {
                destinations.Add(goal);
                return null;
            }
        };
        var settings = new AccountAutomationSettings { AutoHuntEnabled = true, Maintenance = new() { RepairNpc = vendor } };
        var bot = new HuntController(settings, session, log, [], [], clock, navigation, session);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        for (var step = 0; step < 6 && hearthClicks.Count == 0; step++)
            await TickAsync();
        Check(input.Keys.Count(key => key == "Shift+B") == 1 && hearthClicks.SequenceEqual([hearthstone.Id]),
            $"穿戴装备 0/40 耐久，应先打开背包并右键炉石。实际键位 [{string.Join(", ", input.Keys)}]，" +
            $"炉石右键 {hearthClicks.Count} 次，商人寻路 {navigation.StartCalls} 次，阶段 {bot.State}。");

        await TickAsync();
        await TickAsync();
        // Casting can finish before the new position is published.
        source.World = source.World with { PlayerCastingOrChanneling = false };
        await TickAsync();
        Check(source.World.Position.Point == field && !input.Keys.Contains("F") &&
            input.Actions.Count == 0 && hearthClicks.Count == 1 && navigation.StartCalls == 0,
            "炉石读条期间及仍在原地时，等待回程坐标，不能向商人寻路、开商人、交易或重复右键。");

        if (returnTimesOut)
        {
            clock.Advance(21_000);
            await TickAsync();
            Check(destinations.SequenceEqual([inn]) && hearthClicks.Count == 1 && !input.Keys.Contains("F"),
                "回程未确认且等待超时后恢复原整备去程，不会重复使用炉石或提前开窗。");
            return;
        }
        source.Session = source.Session with { Map = vendor.MapId };
        source.Interaction = source.Interaction! with { Session = source.Session };
        source.World = source.World with { Session = source.Session, Position = new(source.Session.Map, inn, clock.GetUtcNow()) };
        for (var step = 0; step < 16 && !input.Actions.Contains("repair"); step++)
            await TickAsync();
        Check(input.Keys.Count(key => key == "F") == 1 && input.Actions.SequenceEqual(["repair"]) &&
            source.Gear.All(item => item.Current == item.Maximum) && hearthClicks.Count == 1,
            "确认已回到旅店后，才打开配置的修理商人并完成一次整备，零耐久装备恢复满值。");
        if (!crossMap)
        {
            for (var step = 0; step < 8 && destinations.Count == 0; step++)
                await TickAsync();
            Check(destinations.SequenceEqual([field]), "同图整备后仍从旅店返回炉石使用前的挂机位置。");
        }

        async Task TickAsync()
        {
            clock.Advance(250);
            await bot.TickAsync(deadline.Token);
        }
    }

    private sealed class HearthstoneMaintenanceClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(int milliseconds) => _now = _now.AddMilliseconds(milliseconds);
    }

    internal static async Task HearthstoneUsesBindingPositionAsync(string scenario)
    {
        var bind = new HuntRoutePoint(-1594m, 3149m, 46.49m);
        var point = scenario switch
        {
            "distance-edge" => bind with { Y = bind.Y + 192, Z = bind.Z + 56 },
            "height-edge" => bind with { Z = bind.Z + 100 },
            "far" or "rest" => bind with { Y = bind.Y + 193, Z = bind.Z + 56 },
            "rebound" => bind with { Y = bind.Y + 201 },
            "other-floor" => bind with { Z = bind.Z - 101 },
            _ => new HuntRoutePoint(-1594.476m, 3146.21m, 46.49511m)
        };
        var vendor = new CleanupNpcBinding(3160, "修理商人", 1)
            { Position = new(-1677m, 3073m, 34.53744m), CanRepair = true };
        var hearthstone = new BagItem(Guid.NewGuid(), 6948, "炉石", 0, null, 7, 1);
        var source = new BoundHearthstoneMaintenanceSource(vendor, [hearthstone], point)
        {
            Gear = [new(Guid.NewGuid(), scenario == "far" ? 5u : 0u, 40), new(Guid.NewGuid(), 30, 30)],
            HasRepair = true,
            BagsOpen = false,
            BindingMap = scenario == "other-map" ? 0u : 1u,
            BindingPoint = bind,
            RebindOnHover = scenario == "rebound"
        };
        var clicks = 0;
        var input = new Input(source) { HandleOutsideMerchantClick = _ => clicks++ };
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, log, input);
        var session = new DmaHuntSession(provider, input, input);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        if (scenario == "stormwind")
        {
            source.BindingMap = 1;
            source.Gear = [];
            source.Cooldown = new(8690, 100, 500, 0, 0, 0, 0, 0, 0, ItemId: 6948);
            source.Tick = 599;
            Task<HearthstoneUseResult> Use() => session.TryCityHearthstoneAsync(source.World, StormwindMaintenance.Route, timeout.Token);
            Check(await Use() == HearthstoneUseResult.OnCooldown && clicks == 0 && input.Keys.Count == 0, "冷却中不打开背包。");
            source.Tick = 600;
            source.Cooldown = new(123, 500, 900, 0, 0, 0, 1, 500, 1500, ItemId: 123);
            Check(await provider.CheckHearthstoneAsync(source.Session, false, timeout.Token) is null, "其他物品和公共冷却不能拦截炉石。");
            source.CdComplete = false;
            Check(await Use() == HearthstoneUseResult.Deferred && clicks == 0, "冷却读取不完整不能使用。");
            source.CdComplete = true;
            source.Cooldown = new(8690, 0, 0, 1, 500, 200, 0, 0, 0);
            Check(await Use() == HearthstoneUseResult.OnCooldown, "炉石类别冷却生效。");
            source.Tick = 700;
            source.CooldownOnHover = true;
            Check(await Use() == HearthstoneUseResult.Deferred && clicks == 0, "悬停时进入冷却，不点击。");
            source.CooldownOnHover = false;
            source.Tick = 800;
            Check(await Use() == HearthstoneUseResult.Sent && clicks == 1, "冷却结束后不受绑定地点和耐久限制。");
            return;
        }
        if (scenario == "rest")
        {
            source.Gear = [];
            var frame = source.World with { OnTaxi = false };
            Task<bool> Press(string key) => session.RestKeyAsync(frame.Session, key, timeout.Token);
            source.World = frame with { PlayerCastingOrChanneling = true };
            Check(!await Press("Space"), "Casting blocks rest input.");
            source.World = frame;
            source.InCombat = true;
            Check(!await Press("A") &&
                await session.RestHearthstoneAsync(frame, timeout.Token) != HearthstoneUseResult.Sent &&
                clicks == 0 && input.Keys.Count == 0, "Combat blocks rest input.");
            source.InCombat = false;
            Check(await session.RestHearthstoneAsync(frame, timeout.Token) == HearthstoneUseResult.Sent &&
                clicks == 1, "Rest can hearth without broken gear.");
            source.BindingPoint = point;
            Check(await session.RestHearthstoneAsync(frame, timeout.Token) == HearthstoneUseResult.AtBindPoint &&
                clicks == 1, "在线休息到达后不重复点击。");
            int before = input.Keys.Count;
            source.World = frame with { OnTaxi = true };
            Check(!await Press("D"), "No rest input on taxi.");
            source.World = frame with { Life = HuntLife.Dead };
            Check(!await Press("A"), "No rest input after death.");
            source.World = frame;
            Check(!await session.RestKeyAsync(frame.Session, "D", timeout.Token, () => false), "No input after rest ends.");
            Check(!await session.RestKeyAsync(frame.Session with { Player = Guid.NewGuid() }, "A", timeout.Token) &&
                input.Keys.Count == before, "No rest input across sessions.");
            Check(await Press("A") && await Press("Space") && await Press("D") &&
                input.Keys.Skip(before).SequenceEqual(["A", "Space", "D"]), "Rest key dispatch.");
            return;
        }

        source.FailBag = true;
        source.BindingShortRead = scenario == "short-read";
        var result = await session.TryUseHearthstoneAsync(source.World, timeout.Token);
        Check(result == HearthstoneUseResult.Sent && source.Searches == 1 && source.Rechecks == 2 && clicks == 1 && input.Keys.SequenceEqual(["Shift+B"]),
            "整备炉石忽略绑定地点、距离和绑定记录读取状态。");
    }

    private sealed class BoundHearthstoneMaintenanceSource(CleanupNpcBinding npc, BagItem[] bags, HuntRoutePoint origin)
        : HearthstoneMaintenanceSource(npc, bags, origin), IWowHearthstoneBindingSource
    {
        internal bool CooldownOnHover;
        internal uint BindingMap;
        internal HuntRoutePoint BindingPoint;
        internal bool BindingShortRead;
        internal bool RebindOnHover;

        public SkillObservation<HearthstoneBinding> ObserveHearthstoneBinding(SkillGameSession session, CancellationToken token)
        {
            if (BindingShortRead) throw new InvalidDataException("绑定记录短读");
            return new(new(session, BindingMap, BindingPoint, 2408), true);
        }

        public override SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token)
        {
            var ui = base.ObserveEquipmentUi(session, token);
            if (CooldownOnHover && ui.Value.Tooltip.Length > 0)
                Cooldown = new(0, Tick, 100, 0, 0, 0, 0, 0, 0, ItemId: 6948);
            if (RebindOnHover && ui.Value.Tooltip.Length > 0) BindingPoint = World.Position.Point;
            return ui;
        }
    }

    internal static void HearthstoneBindingReadsMapAndCoordinates()
    {
        var scope = new SkillGameSession(1, 0x140000000, 1, Guid.NewGuid(), 1);
        var code = Convert.FromHexString("4883EC388B15E2D92D054C8D4C24404533C0488D0D47C62A03E802BB60FD");
        var record = new byte[24];
        WriteSingleLittleEndian(record.AsSpan(8), -1594.5f);
        WriteSingleLittleEndian(record.AsSpan(12), 3149.25f);
        WriteSingleLittleEndian(record.AsSpan(16), 46.5f);
        WriteUInt32LittleEndian(record.AsSpan(20), 2408);
        byte[] Read(uint rva, int size) => rva switch
        {
            0x2FCFE60 when size == code.Length => code,
            0x82AD838 when size == record.Length => record,
            _ => throw new InvalidOperationException($"意外的炉石绑定地址 {rva:X}，长度 {size}。")
        };

        Check(WowSkillReader.ReadHearthstoneBinding(scope, Read, Read) is
            { MapId: 0, AreaId: 2408, Point: { X: -1594.5m, Y: 3149.25m, Z: 46.5m } },
            "绑定记录应解析地图和三维世界坐标，地图 0 是合法地图。");
        var changed = record.ToArray();
        WriteSingleLittleEndian(changed.AsSpan(16), 50);
        try { WowSkillReader.ReadHearthstoneBinding(scope, Read, (_, _) => changed); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("读取期间变化的炉石绑定不能用于发键判断。");
    }

    private class HearthstoneMaintenanceSource : Source, IWowHuntObservationSource, IWowEquippedDurabilitySource,
        IWowMaintenanceSuppliesSource, IWowEquipmentObservationSource, IWowBagExpansionObservationSource,
        IWowHearthstoneCooldownSource, IWowInventoryAccessSource, IWowBagUseSource
    {
        internal int Searches, Rechecks;
        public SkillObservation<BagInventory> ObserveUsableItems(SkillGameSession session, uint entry, Guid id, CancellationToken token)
        {
            if (id == Guid.Empty) Searches++;
            else Rechecks++;
            return new(new(Bags.Where(it => id == Guid.Empty ? it.EntryId == entry : it.Id == id).ToArray()), true);
        }
        internal HuntWorld World;
        internal bool InCombat;
        internal uint Tick;
        internal SkillCooldown Cooldown;
        internal bool CdComplete = true;
        internal Action? OnCooldownRead;
        public SkillObservation<HearthstoneCooldown> ObserveHearthstoneCooldown(SkillGameSession session, CancellationToken token)
        {
            OnCooldownRead?.Invoke();
            return new(new(session, Tick, [Cooldown]), CdComplete);
        }
        public SkillObservation<InventoryAccess> ObserveInventoryAccess(SkillGameSession session, bool equipment, CancellationToken token) =>
            new(new(session, 3, 15, World.Life, InCombat, World.PlayerCastingOrChanneling, Guid.Empty), true);

        internal HearthstoneMaintenanceSource(CleanupNpcBinding npc, BagItem[] bags, HuntRoutePoint field) : base(npc, bags)
        {
            World = new(Session, new(Session.Map, field, DateTimeOffset.UnixEpoch), HuntLife.Alive,
                new(Guid.Empty, 0, false, false), null, 15);
            Interaction = new(Session, true, npc.Position!.Value, Vendor(npc.EntryId), npc, null);
        }

        public SkillObservation<RecoveryEquipmentObservation> ObserveRecoveryEquipment(SkillGameSession session, CancellationToken token)
        {
            var wear = new RepairInventory(Gear);
            return new(new(session, wear.HasBrokenItem, wear.BelowRepairThreshold, wear.Signature), true);
        }
        public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session, CancellationToken token)
        {
            var wear = new RepairInventory(Gear);
            return new(new(session, new(16, 16 - Bags.Length), Quiver, wear.BelowRepairThreshold, wear.HasBrokenItem), true);
        }
        internal int WorldReads;
        public SkillObservation<HuntWorld> ObserveHuntWorld(SkillGameSession session, CancellationToken token)
        {
            WorldReads++;
            return new(World, true);
        }
        public SkillObservation<HuntMonsters> ObserveHuntMonsters(SkillGameSession session, CancellationToken token) =>
            new(new(session, []), true);
        public SkillObservation<RoutePosition> ObservePosition(SkillGameSession session, CancellationToken token) =>
            new(World.Position, true);
        public SkillObservation<HuntLoot> ObserveHuntLoot(SkillGameSession session, Guid id, CancellationToken token) =>
            throw new NotSupportedException();
        public SkillObservation<HuntPoseObservation> ObserveHuntPose(SkillGameSession session, CancellationToken token) =>
            new(new(session, new(World.Position, new(0, 10, DateTimeOffset.UtcNow), false)), true);
        public SkillObservation<HuntCameraObservation> ObserveHuntCamera(SkillGameSession session, CancellationToken token) =>
            new(new(session, new(0, 10, DateTimeOffset.UtcNow)), true);
        public SkillObservation<HuntRecoveryUi> ObserveRecoveryUi(SkillGameSession session, CancellationToken token) =>
            throw new NotSupportedException();

        public SkillObservation<BagExpansionInventory> ObserveBagExpansion(SkillGameSession session, CancellationToken token) =>
            new(new(session, !World.PlayerCastingOrChanneling, 16, new Guid[4], []), true);
        public SkillObservation<EquipmentInventory> ObserveEquipmentInventory(SkillGameSession session, CancellationToken token) =>
            new(new(session, World.PlayerLevel, !World.PlayerCastingOrChanneling, [],
                [new(Gear[0].Id, "皮甲手套", HunterGearSlot.Hands), new(Gear[1].Id, "皮甲靴", HunterGearSlot.Feet)]), true);
        public virtual SkillObservation<EquipmentPointer> ObserveEquipmentPointer(SkillGameSession session, CancellationToken token) =>
            new(new(session, new(Cursor, new(0, 0, 800, 600))), true);
        public SkillObservation<EquipmentUi> ObserveBagUi(SkillGameSession session, CancellationToken token) =>
            ObserveEquipmentUi(session, token);

        public virtual SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token)
        {
            var slots = BagsOpen ? Bags.Select(item => new MerchantBagSlot(item.Bag, item.Slot, item.Quantity, Hit(item.Slot))).ToArray() : [];
            var hovered = BagsOpen ? Bags.SingleOrDefault(item => Hit(item.Slot).Contains(Cursor)) : null;
            return new(new(session, new(Cursor, new(0, 0, 800, 600)), false, slots, false,
                new Dictionary<HunterGearSlot, Rectangle>(), hovered?.Name is { } name ? [new(name)] : [], BagKey: "Shift+B"), true);
        }
    }

    internal static async Task JunkSaleAsync()
    {
        var npc = new CleanupNpcBinding(9099, "杂货商", 1);
        var grey = Item("保留灰", ItemQuality.Poor, 1) with { HasNoVendorValue = false };
        var other = Item("拍卖灰", ItemQuality.Poor, 2) with { HasNoVendorValue = false, Quantity = 5 };
        var keep = Item("保留白", ItemQuality.Common, 3);
        var listed = Enumerable.Range(4, 6).Select(i => Item("出售", ItemQuality.Common, i)).ToArray();
        var source = new Source(npc, [grey, other, keep, .. listed]) { HasJunk = true };
        source.OpenMerchant();
        var input = new Input(source);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var scratch = new TradeScratch();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance) { TradeStore = scratch.Store };
        var rules = new BagFilterSettings { Keep = ["保留灰", "保留白"], Auction = ["拍卖灰"], Sell = ["出售"] }.Normalize();
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc, BagFilter = rules }, provider, input,
            NoOpAppLogger.Instance, stop.Token, MerchantServices.Sale);
        Check(input.Actions.SequenceEqual(["junk", "yes", .. Enumerable.Repeat("sell", listed.Length)]) &&
            result.Sold.Take(2).SequenceEqual([grey, other]) && source.Bags.SequenceEqual([keep]) &&
            result.Sold.Skip(2).OrderBy(i => i.Slot).SequenceEqual(listed) &&
            !result.Sold.Skip(2).SequenceEqual(listed) && !result.Sold.Skip(2).SequenceEqual(listed.Reverse()),
            "先一次卖完所有灰色，再乱序卖名单物品，保留受保护的非灰物品。");

        source.Bags = [grey, other];
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        var code = File.ReadAllText(Path.Combine(root!.FullName, "Wow/Infrastructure/Vmm/WowRecoveryUi.Merchant.cs"));
        var start = code.IndexOf("private Rectangle ReadJunkPrompt(", StringComparison.Ordinal);
        var prompt = code[start..code.IndexOf("\n    }", start, StringComparison.Ordinal)];
        Check(prompt.Contains("name + \"Button1\"") && !prompt.Contains("ReadLabel(") &&
            !prompt.Contains("Text(") && !prompt.Contains("\"Text\""), "卖灰只定位弹窗 Button1，不解码弹窗和按钮文字。");
        source.Popup = true;
        source.Cursor = new(160, 75);
        var ui = (await provider.ReadJunkWindowAsync(stop.Token))!;
        var clicks = 0;
        Task Click(CancellationToken _) { clicks++; return Task.CompletedTask; }
        source.HasJunk = false;
        Check(await provider.TrySellJunkAsync(ui, Source.YesHit, Click, stop.Token) is null && clicks == 0, "按钮变化禁止点击。");
        source.HasJunk = true;
        await provider.TrySellJunkAsync(ui, Source.YesHit, Click, stop.Token);
        source.Bags = [other];
        using var restored = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance) { TradeStore = scratch.Store };
        await restored.ReadMerchantAsync(stop.Token);
        Check(!await restored.ReconcileTradeAsync(source.Session, stop.Token, wait: false), "部分消失不能确认整批。");
        source.Bags = [];
        Check(await restored.ReconcileTradeAsync(source.Session, stop.Token) && clicks == 1, "恢复时只确认整批，不重复提交。");
    }

    internal static async Task WhiteEquipmentSaleAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var white = Item("白色皮靴", ItemQuality.Common, 1) with { IsEquipment = true };
        var cloth = Item("白色布甲", ItemQuality.Common, 2) with { IsEquipment = true };
        var material = Item("普通材料", ItemQuality.Common, 3) with { IsEquipment = false };
        var green = Item("绿色装备", ItemQuality.Uncommon, 4) with { IsEquipment = true };
        var unknown = Item("类型未知", ItemQuality.Common, 5);
        var keep = white with { Id = Guid.NewGuid(), Name = "保留装备", Slot = 6 };
        var discard = white with { Id = Guid.NewGuid(), Name = "丢弃装备", Slot = 7 };
        var noValue = white with { Id = Guid.NewGuid(), Name = "无商人售价", Slot = 8, HasNoVendorValue = true };
        var rules = new BagFilterSettings
        {
            SellWhiteEquipment = true, Keep = [keep.Name!], Discard = [discard.Name!]
        };
        var off = new BagFilterSettings();
        Check(!off.CanSell(white), "默认关闭白色装备出售。");
        var hot = new Source(npc, [white, cloth]);
        var hotInput = new Input(hot);
        using (var hotProvider = new WowSkillSnapshotProvider(hot, NoOpAppLogger.Instance)
        {
            ReadBagRules = original => hotInput.Clicks == 0 ? original : original with { Auction = [hot.Bags.Single().Name!] }
        })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var hotResult = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc, BagFilter = rules },
                hotProvider, hotInput, NoOpAppLogger.Instance, deadline.Token, services: MerchantServices.Sale);
            Check(hotResult.Sold.Length == 1 && hot.Bags.Length == 1 && hotResult.Sold[0] != hot.Bags[0] && hotInput.Clicks == 1,
                "第一笔提交后改为拍卖，确认第一笔并保护已排队的第二件。");
        }

        var source = new Source(npc, [white, cloth, material, green, unknown, keep, discard, noValue]);
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc, BagFilter = rules }, provider, input,
            NoOpAppLogger.Instance, timeout.Token, services: MerchantServices.Sale);
        Check(result.Sold.OrderBy(i => i.Slot).SequenceEqual([white, cloth]) && result.NoVendorValue.SequenceEqual([noValue]) &&
            source.Bags.SequenceEqual([material, green, unknown, keep, discard, noValue]) && input.Clicks == 2,
            "开启时只出售确认属于装备的白色物品，并尊重名单和商人售价。");

        source.Bags = [white];
        source.Cursor = new(20, 20);
        await provider.ReadBagInventoryAsync(timeout.Token);
        var ui = await provider.ReadMerchantAsync(timeout.Token);
        source.Bags = [white with { IsEquipment = null }];
        var clicks = 0;
        Task Click(CancellationToken _) { clicks++; return Task.CompletedTask; }
        Check(await provider.TrySellBagItemAsync(ui, white, ui.Slots[0], rules, Click, timeout.Token) is null && clicks == 0,
            "白装自动出售前需要重新确认分类。");
        Check(await provider.TrySellBagItemAsync(ui, white, ui.Slots[0], rules with { Sell = [white.Name!] }, Click, timeout.Token)
            is not null && clicks == 1, "仅分类未读到时，明确加入出售名单的物品仍按原规则处理。");
        source.Bags = [];
        Check(await provider.ConfirmPendingSaleAsync(timeout.Token) is { Outcome: SaleOutcome.Confirmed }, "核对第一笔完成后再验证绿装。");

        var greenRules = System.Text.Json.JsonSerializer.Deserialize<BagFilterSettings>(
            """{"SellGreenEquipment":true,"Keep":["保留装备"],"Discard":["丢弃装备"]}""")!;
        var greenMaterial = green with { Id = Guid.NewGuid(), Name = "绿色材料", Slot = 2, IsEquipment = false };
        var greenUnknown = green with { Id = Guid.NewGuid(), Name = "类型未知的绿色物品", Slot = 3, IsEquipment = null };
        var rare = green with { Id = Guid.NewGuid(), Name = "蓝色护甲", Slot = 5, Quality = ItemQuality.Rare };
        var unknownQuality = green with { Id = Guid.NewGuid(), Name = "品质未知的装备", Slot = 10, Quality = null };
        Check(!off.CanSell(green) && !greenRules.CanSell(white), "绿装开关默认关闭，并可独立于白装开关使用。");
        source.Bags = [greenMaterial, greenUnknown, green, rare, keep with { Quality = ItemQuality.Uncommon },
            discard with { Quality = ItemQuality.Uncommon }, noValue with { Quality = ItemQuality.Uncommon }, unknownQuality];
        var greenSale = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc, BagFilter = greenRules }, provider, input,
            NoOpAppLogger.Instance, timeout.Token, services: MerchantServices.Sale);
        Check(greenSale.Sold.SequenceEqual([green]) && greenSale.NoVendorValue.Length == 1 &&
            source.Bags.All(item => item.Id != green.Id) && source.Bags.Length == 7,
            "开启绿装出售时，仅出售已确认分类和品质的绿装，并保留名单和零售价的物品。");
        source.Bags = [green];
        source.Cursor = new(20 * green.Slot, 20);
        var greenUi = await provider.ReadMerchantAsync(timeout.Token);
        Check(await provider.TrySellBagItemAsync(greenUi, green, greenUi.Slots[0], greenRules, Click, timeout.Token) is not null && clicks == 2,
            "当前品质和装备类型确认后，绿装允许出售。");
        source.Bags = [];
        Check(await provider.ConfirmPendingSaleAsync(timeout.Token) is { Outcome: SaleOutcome.Confirmed }, "核对已提交绿装后再测试品质短读。");
        source.Bags = [green with { Quality = null }];
        Check(await provider.TrySellBagItemAsync(greenUi, green, greenUi.Slots[0], greenRules, Click, timeout.Token) is null && clicks == 2,
            "右键前当前品质失去确认时，绿装规则必须停止出售。");
    }

    internal static void BagExactNames()
    {
        var rules = new BagFilterSettings
        {
            Keep = [" 精制 "], Sell = ["皮", "ClOtH", " "], Discard = ["破损"], Auction = ["厚皮", "皮"],
            AuctionPriceModes = new Dictionary<string, AuctionPriceMode> { ["皮"] = AuctionPriceMode.Manual }
        };
        var leather = Item("厚皮", ItemQuality.Common, 1);
        var hat = Item("厚皮帽", ItemQuality.Poor, 2);
        Check(rules.CanAuctionAtLowestPrice(leather) && !rules.CanSell(leather) &&
            !rules.CanAuctionAtLowestPrice(hat) && rules.CanSell(hat) && rules.MatchListedRule(hat.Name!) is null,
            "厚皮按最低价拍卖，灰色厚皮帽仍可出售，皮的手动定价不影响厚皮。");
        Check(!rules.CanAuctionAtLowestPrice(leather with { Name = "皮" }) &&
            rules.CanSell(leather with { Name = "cloth" }) && !rules.CanSell(leather with { Name = "Soft cloth roll" }),
            "全名匹配忽略英文大小写，手动定价物品不自动上架。");
        Check(!rules.CanSell(hat with { Name = "精制" }) && !rules.CanSell(hat with { Name = "破损" }) &&
            rules.CanSell(hat with { Name = "精制厚皮" }) && rules.CanSell(hat with { Name = "破损厚皮" }),
            "保留与丢弃只阻止同名灰色物品出售。");
        Check(rules.MatchListedRule("") is null && !rules.CanSell(leather with { Name = "cloth", HasNoVendorValue = true }),
            "空名称不匹配，零售价物品不出售。");
    }

    internal static async Task SellWithSelectedMouseModeAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var item = Item("灰色杂物", ItemQuality.Poor, 1);
        var settings = new MaintenanceSettings { CleanupNpc = npc };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var mode in Enum.GetValues<PointMouseMovementMode>())
        {
            var source = new Source(npc, [item]) { Cursor = new Point(200, 20) };
            var input = new Input(source);
            using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
            var result = await DmaMerchantSale.SellAsync(settings, provider, input, NoOpAppLogger.Instance,
                deadline.Token, MerchantServices.Sale, pointMouseMovement: mode);
            var followsSelectedMode = mode == PointMouseMovementMode.Standard ? input.Moves.FirstOrDefault() == new Point(-70, 0)
                : input.Moves.Any(move => move.Y != 0) && (mode != PointMouseMovementMode.Natural ||
                    input.Moves.All(move => Math.Max(Math.Abs(move.X), Math.Abs(move.Y)) <= 8));
            Check(followsSelectedMode && input.Clicks == 1 && result.Sold.SequenceEqual([item]),
                "商人出售使用选定的移动方式，到位后只发送一次点击并确认出售结果。");
        }
    }

    internal static async Task TradePreparationRetryAsync(MerchantServices service)
    {
        var (npc, source, input) = ServiceFixture();
        source.Bags = source.Bags.Take(1).ToArray();
        var logger = new InMemoryAppLogger();
        const int expectedRetries = 3;
        bool Waiting() => logger.Entries.Count(e => e.EventName == "skill.snapshot.wait_timeout") < expectedRetries;
        if (service == MerchantServices.Sale) source.FailSlotRead = Waiting;
        else source.FailControlRead = requested => requested == service && Waiting();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await provider.RunHuntStepAsync(async token =>
        {
            var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger, token, service);
            Check(service switch
            {
                MerchantServices.Sale => result.Sold.Length == 1 && input.Actions.SequenceEqual(["sell"]),
                MerchantServices.Repair => result.Repair == RepairOutcome.Repaired && input.Actions.SequenceEqual(["repair"]),
                _ => result.ArrowPurchases == 1 && input.Actions.SequenceEqual(["buy:2512"])
            }, "交易准备超时恢复后只执行并确认所需操作。");
        }, stop.Token);
        Check(logger.Entries.Count(e => e.EventName == "maintenance.trade.read_retry") == expectedRetries, "应记录每次交易准备重试。");
    }

    internal static async Task SaleRetryStopsAsync(bool cancel)
    {
        var (npc, source, input) = ServiceFixture();
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        source.FailSlotRead = () =>
        {
            if (cancel && logger.Entries.Any(e => e.EventName == "maintenance.trade.read_retry")) stop.Cancel();
            return true;
        };
        try
        {
            await provider.RunHuntStepAsync(token => DmaMerchantSale.SellAsync(new() { CleanupNpc = npc },
                provider, input, logger, token, MerchantServices.Sale), stop.Token);
            throw new InvalidOperationException("持续无法读取格位时不能报告交易完成。");
        }
        catch (OperationCanceledException) when (cancel && stop.IsCancellationRequested) { }
        catch (HuntSnapshotTimeoutException error) when (!cancel && error.Channel == "maintenance.merchant") { }
        Check(input.Actions.Count == 0 && logger.Entries.Count(e => e.EventName == "maintenance.trade.read_retry") ==
            (cancel ? 1 : 3), "取消或重试耗尽后不得点击交易。");
    }

    internal static async Task LogsReasonsForZeroSalesAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var noValue = Item("无售价", ItemQuality.Poor, 1) with { HasNoVendorValue = true };
        var unmatched = Item("界面数量不符", ItemQuality.Poor, 2);
        var changed = Item("点击前变化", ItemQuality.Poor, 3);
        var kept = Item("普通物品", ItemQuality.Common, 4);
        var source = new Source(npc, [noValue, unmatched, changed, kept])
        {
            SlotQuantity = item => item == unmatched ? item.Quantity + 1 : item.Quantity
        };
        var logger = new InMemoryAppLogger();
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger, stop.Token,
            services: MerchantServices.Sale, keepTrading: _ =>
            {
                source.Bags = [noValue, unmatched, changed with { Quantity = 2 }, kept];
                return Task.FromResult(true);
            });

        Check(result.Sold.Length == 0 && result.Unconfirmed is null && input.Clicks == 0,
            "无售价、界面格位不匹配和点击前物品变化均不能发送出售点击。");
        var summary = logger.Entries.SingleOrDefault(entry => entry.EventName == "maintenance.sale.summary");
        Check(summary is not null && Equals(summary.Fields["inventoryItems"], 4) &&
            Equals(summary.Fields["candidates"], 3) && Equals(summary.Fields["noVendorValue"], 1) &&
            Equals(summary.Fields["unmatchedSlots"], 1) && Equals(summary.Fields["inputRejected"], 1) &&
            Equals(summary.Fields["firstUnmatchedExpectedQuantity"], unmatched.Quantity) &&
            Equals(summary.Fields["firstUnmatchedObservedQuantity"], unmatched.Quantity + 1) &&
            Equals(summary.Fields["submitted"], 0) && Equals(summary.Fields["sold"], 0),
            "零出售时应追踪候选、无售价、格位不匹配和点击前拒绝数量。");
        var rejected = logger.Entries.SingleOrDefault(entry => entry.EventName == "maintenance.sale.input_blocked");
        Check(rejected is not null && Equals(rejected.Fields["reason"], "item_changed") &&
            Equals(rejected.Fields["itemEntryId"], changed.EntryId), "Provider 应记录点击前拒绝的具体原因。");
    }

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
        Check(result.Candidates == 3 && result.Sold.OrderBy(i => i.Slot).SequenceEqual([grey, listed]) && result.NoVendorValue.SequenceEqual([noValue]) &&
            input.Clicks == 2 && input.Keys.SequenceEqual(["F"]),
            "只出售灰色和明确登记的物品，保留、丢弃、冲突和品质未知的未登记物品均跳过。");
        Check(source.Bags.SequenceEqual([keep, discard, conflict, unknown, regular, noValue]), "确认时背包中保留其他物品。");

        source.Bags = [grey];
        source.Cursor = new(20, 20);
        var previous = await provider.ReadMerchantAsync(token);
        var originalSlot = previous.Slots[0];
        var dispatched = 0;
        source.Bags = [grey with { Quantity = 2 }];
        Check(await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token) is null, "堆叠变化时拒绝点击。");
        source.Bags = [grey];
        source.Popup = true;
        Check(await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token) is null, "弹窗阻止点击。");
        source.Popup = false;
        source.Merchant = Vendor(77);
        Check(await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token) is null, "商人身份变化时拒绝点击。");
        source.Merchant = previous.Merchant;
        source.Bags = [grey with { Quality = null }];
        Check(await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token) is null,
            "当前样本缺少灰色品质时，输入不会使用上一次发布的品质。");
        source.Bags = [grey];
        source.FailBag = true;
        Check(await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token) is null && dispatched == 0,
            "短读保留发布数据，但输入校验不会消耗旧数据。");
        source.FailBag = false;
        source.SampleSlots = () => PartialSlots(source, Enumerable.Range(2, 19), 1);
        Check(await provider.TrySellBagItemAsync(previous, grey, originalSlot, settings.BagFilter, Dispatch, token) is null &&
            dispatched == 0, "临发读取不能沿用先前发布的目标格位。");
        source.SampleSlots = null;
        input.Register = false;
        result = await DmaMerchantSale.SellAsync(settings, provider, input, NoOpAppLogger.Instance, token);
        Check(result is { Sold.Length: 0, Unconfirmed: null } && input.Clicks == 3 && source.Bags.Contains(grey),
            "连续五秒原格不变时跳过，不重复点击或计入已售。");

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
        Check(result is { Sold.Length: 1, Repair: RepairOutcome.Repaired, Arrows: ArrowSupplyOutcome.NoFreeSlots, ArrowPurchases: 2,
                Quiver.Quantity: 1902, Quiver.Capacity: 2000, Quiver.FreeSlots: 0 } &&
            input.Actions.SequenceEqual(["sell", "repair", "next", "buy:2515", "buy:2515"]) &&
            source.Bags.Length == 0 &&
            source.Gear.All(item => item.Current == item.Maximum),
            "先出售，再修理，再翻页直接购买两组同种箭。箭袋没有空格后结束。");

        input.Actions.Clear();
        source.Quiver = Stock(10, 0, FullStacks(2515, 10).ToArray());
        result = await Execute();
        Check(result is { Sold.Length: 0, Repair: RepairOutcome.Skipped, Arrows: ArrowSupplyOutcome.Full, ArrowPurchases: 0 } &&
            input.Actions.Count == 0, "满耐久和满箭袋时不点击。");

        source.Quiver = Stock(1, 0, [new(2515, 170)]);
        var carriedArrows = Item("锋利的箭", ItemQuality.Common, 22) with { EntryId = 2515, Quantity = 102 };
        source.Bags = [carriedArrows];
        source.BagsOpen = false;
        input.Keys.Clear();
        result = await Execute();
        Check(result is { Arrows: ArrowSupplyOutcome.NoFreeSlots, ArrowPurchases: 0, Quiver.Quantity: 170 } && input.Actions.Count == 0 &&
            input.Keys.Count == 0 && source.Bags.SequenceEqual([carriedArrows]),
            "有同种余箭时也不搬动普通背包里的箭，箭袋没有空格就结束。");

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
        source.Quiver = Stock(1, 1, []);
        source.ArrowOffers = [];
        result = await Execute();
        Check(result is { Repair: RepairOutcome.Skipped, Arrows: ArrowSupplyOutcome.NoOffer, ArrowPurchases: 0 } &&
            input.Actions.Count == 0, "箭袋有空格而商人没有箭时不点击。");

        source.ArrowOffers = [(1, new(2515, 45, -1))];
        source.Quiver = Stock(1, 1, []);
        input.Register = false;
        result = await Execute();
        Check(result is { Arrows: ArrowSupplyOutcome.Unconfirmed, ArrowPurchases: 0 } &&
            input.Actions.SequenceEqual(["buy:2515"]), "补箭未确认时只点击一次。");

        input.Actions.Clear();
        input.Register = true;
        source.BuyIntoBags = true;
        result = await Execute();
        Check(result is { Arrows: ArrowSupplyOutcome.Unconfirmed, ArrowPurchases: 0, Quiver.Quantity: 0 } &&
            input.Actions.SequenceEqual(["buy:2515"]) && source.Bags.Single() is { EntryId: 2515, Quantity: 200 },
            "买入后只在普通背包发现箭时停止，不重复购买。");

        input.Actions.Clear();
        input.Register = false;
        source.HasRepair = true;
        source.Gear = [worn];
        result = await Execute();
        Check(result is { Repair: RepairOutcome.Unconfirmed, ArrowPurchases: 0 } && input.Actions.SequenceEqual(["repair"]),
            "修理未确认时只左键一次，停止后续交易。");

        Task<MerchantSaleResult> Execute() => DmaMerchantSale.SellAsync(settings, provider, input, NoOpAppLogger.Instance, token);
    }

    internal static async Task MerchantServiceShortReadAsync(MerchantServices unreadable, bool recovers = false)
    {
        var (npc, source, input) = ServiceFixture();
        var failures = 0;
        source.FailControlRead = requested => (requested & unreadable) != 0 && (!recovers || failures++ < 2);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, NoOpAppLogger.Instance, deadline.Token);

        var repairAvailable = recovers || !unreadable.HasFlag(MerchantServices.Repair);
        var arrowsAvailable = recovers || !unreadable.HasFlag(MerchantServices.Arrows);
        Check(result.Sold.Length == 7 && source.Bags.Length == 0 && input.Actions.Count(action => action == "sell") == 7,
            "服务短读后仍返回已确认的七格出售，且每格只卖一次。");
        Check(result.Repair == (repairAvailable ? RepairOutcome.Repaired : RepairOutcome.Unavailable) &&
            result.Arrows == (arrowsAvailable ? ArrowSupplyOutcome.Full : ArrowSupplyOutcome.Unavailable) &&
            input.Actions.Skip(7).SequenceEqual(new[]
                { (Available: repairAvailable, Name: "repair"), (Available: arrowsAvailable, Name: "buy:2512") }
                .Where(action => action.Available).Select(action => action.Name)),
            "已核实的服务继续执行；持续短读的服务单独返回未执行。");
        if (recovers) Check(failures >= 2, "确实经历短读后才完成修理。");
    }

    internal static async Task MerchantConfirmationShortReadDoesNotReplayAsync(bool repair)
    {
        var (npc, source, input) = ServiceFixture();
        var action = repair ? "repair" : "buy:2512";
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var waiting = false;
        bool FailWhileWaiting()
        {
            if (!input.Actions.Contains(action)) return false;
            if (!waiting) deadline.CancelAfter(TimeSpan.FromSeconds(3.4));
            waiting = true;
            return true;
        }
        if (repair) source.FailRepairConfirmation = FailWhileWaiting;
        else source.FailQuiverConfirmation = FailWhileWaiting;
        var services = MerchantServices.Sale | (repair ? MerchantServices.Repair : MerchantServices.Arrows);
        var cancelled = false;
        try { await SellAsync(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { cancelled = true; }
        var prefix = repair ? "maintenance.repair" : "maintenance.arrows";
        Check(cancelled && source.Bags.Length == 0 && input.Actions.Skip(7).SequenceEqual([action]) &&
            logger.Entries.Any(entry => entry.EventName == prefix + ".confirmation_wait_paused"),
            "持续短读时保留已提交的一笔，停止后退出等待。");
        Check(logger.Entries.Any(e => e.EventName == prefix + ".confirmation_wait_paused" &&
            e.Fields.GetValueOrDefault("readId") is long && e.Fields["confirmationStage"] is string),
            "确认暂停必须关联最近一次采集和实际暂停阶段。");

        source.FailQuiverConfirmation = null;
        source.FailRepairConfirmation = null;
        using var retry = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var resumed = await SellAsync(retry.Token);
        Check((repair ? resumed.Repair == RepairOutcome.Repaired :
            resumed is { Arrows: ArrowSupplyOutcome.Full, Quiver.Quantity: 200, ArrowPurchases: 0 }) &&
            input.Actions.Skip(7).SequenceEqual([action]), "同一会话恢复时确认先前已到账的购买，不能重发。");

        Task<MerchantSaleResult> SellAsync(CancellationToken token) =>
            DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger, token, services);
    }

    internal static async Task ArrowOfferReadFailureIsLoggedAsync()
    {
        var (npc, source, input) = ServiceFixture();
        var rows = new byte[2 * 0x98];
        WriteUInt32LittleEndian(rows.AsSpan(0x98 + 0x0C), 1);
        WriteUInt32LittleEndian(rows.AsSpan(0x98 + 0x10), 200);
        WriteInt32LittleEndian(rows.AsSpan(0x98 + 0x14), -1);
        WriteUInt32LittleEndian(rows.AsSpan(0x98 + 0x28), 2512);
        source.FailControlRead = requested =>
        {
            if (requested != MerchantServices.Arrows) return false;
            try
            {
                WowMerchantLayout.DecodeArrowOffers(rows, id => throw new WowItemKindRangeException(id, 40, 2, packed: true));
            }
            catch (IOException error)
            {
                throw new MerchantShopReadException("goods_table", npc.EntryId, 1, 2, error);
            }
            return false;
        };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger, deadline.Token,
            services: MerchantServices.Arrows);

        var entries = logger.Entries;
        Check(result.Arrows == ArrowSupplyOutcome.Unavailable && input.Actions.Count == 0 &&
            entries.Any(entry => entry.EventName == "skill.snapshot.read" &&
                Equals(entry.Fields.GetValueOrDefault("channel"), "maintenance.merchant_services") &&
                Equals(entry.Fields.GetValueOrDefault("merchantReadStep"), "item_kind") &&
                Equals(entry.Fields.GetValueOrDefault("merchantEntryId"), npc.EntryId) &&
                Equals(entry.Fields.GetValueOrDefault("merchantTab"), 1) &&
                Equals(entry.Fields.GetValueOrDefault("merchantPage"), 2) &&
                Equals(entry.Fields.GetValueOrDefault("itemEntryId"), 2512u) &&
                Equals(entry.Fields.GetValueOrDefault("merchantGoodsRow"), 2) &&
                Equals(entry.Fields.GetValueOrDefault("itemClass"), 40u) &&
                Equals(entry.Fields.GetValueOrDefault("itemSubclass"), 2u) &&
                Equals(entry.Fields.GetValueOrDefault("itemRecordLayout"), "packed")),
            "商品分类读取失败须记录商人、页码、商品编号、货物表行号和实读类型，且不能购买。");
        Check(entries.Any(entry => entry.EventName == "maintenance.arrows.unavailable" &&
            Equals(entry.Fields.GetValueOrDefault("phase"), "shop_read") &&
            Equals(entry.Fields.GetValueOrDefault("purchases"), 0)),
            "补箭结束日志须说明首次商品读取失败及确认的购买次数。");
    }

    internal static async Task TradeConfirmationSurvivesShortReadsAsync(bool repair)
    {
        var (npc, source, input) = ServiceFixture();
        source.Bags = source.Bags.Take(1).ToArray();
        var operation = repair ? "repair" : "sell";
        var readBegan = DateTimeOffset.MinValue;
        bool DelayResult()
        {
            if (!input.Actions.Contains(operation)) return false;
            if (readBegan == DateTimeOffset.MinValue) readBegan = DateTimeOffset.UtcNow;
            return DateTimeOffset.UtcNow - readBegan < TimeSpan.FromSeconds(3.4);
        }
        source.FailMerchantRead = () => input.Actions.Contains(operation);
        if (repair) source.FailRepairConfirmation = DelayResult;
        else source.FailSaleConfirmation = DelayResult;
        source.FailUnrelatedInventoryAfterSale = () => input.Actions.Contains("sell");
        source.FailUnrelatedDurabilityAfterRepair = () => input.Actions.Contains("repair");
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger, deadline.Token,
            repair ? MerchantServices.Repair : MerchantServices.Sale);

        Check(input.Actions.SequenceEqual([operation]) && (repair ? result.Repair == RepairOutcome.Repaired : result.Sold.Length == 1),
            "提交后商人窗口短读且交易结果迟到时，原操作应只提交一次并完成确认。");
        var prefix = $"maintenance.{(repair ? "repair" : "sale")}.";
        var submitted = logger.Entries.Single(entry => entry.EventName == prefix + "submitted");
        Check(logger.Entries.Any(entry => entry.EventName == prefix + "confirmation_waiting" &&
            Equals(entry.Fields["submittedVersion"], submitted.Fields["submittedVersion"])), "等待日志必须关联原提交版本。");
        Check(logger.Entries.Any(entry => entry.EventName == "skill.snapshot.read" &&
            Equals(entry.Fields.GetValueOrDefault("partitionId"), submitted.Fields["partitionId"]) &&
            Equals(entry.Fields.GetValueOrDefault("sessionGeneration"), submitted.Fields["sessionGeneration"])),
            "底层短读日志能用分区和会话关联到原提交。");
        var waiting = logger.Entries.First(e => e.EventName == prefix + "confirmation_waiting");
        var finished = logger.Entries.Single(e => e.EventName == prefix + "confirmation_finished");
        Check(waiting.Fields.GetValueOrDefault("readId") is long previous &&
              finished.Fields.GetValueOrDefault("readId") is long final && final > previous &&
              Equals(finished.Fields["submittedVersion"], submitted.Fields["submittedVersion"]),
            "等待和最终确认要区分采集编号并保留原提交版本。");
    }

    internal static async Task UnchangedRepairRecoveryAsync()
    {
        var (npc, source, input) = ServiceFixture();
        ItemDurability[] original = [new(Guid.NewGuid(), 25, 45), new(Guid.NewGuid(), 1, 20)];
        source.Gear = original;
        using var scratch = new TradeScratch();
        var log = new InMemoryAppLogger();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = stop.Token;
        using (var first = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store })
        {
            var ui = await first.ReadMerchantRepairAsync(token);
            var button = ui.Controls!.RepairAll;
            source.Cursor = new(button.Left + 4, button.Top + 4);
            var submitted = await first.TryRepairAllAsync(ui, button, _ =>
            {
                input.Actions.Add("repair");
                return Task.CompletedTask;
            }, token);
            Check(submitted is not null && first.HasPendingTrade(), "提交未到账的修理后重启。");
        }

        using var next = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        var confirmations = 0;
        next.TradeConfirmed += () => confirmations++;
        await next.ReadMerchantAsync(token);
        Task<bool> Poll() => next.ReconcileTradeAsync(source.Session, token, wait: false);
        Check(!await Poll() && next.HasPendingTrade(), "重启首读不能释放原单。");
        source.Gear = [original[0], original[1] with { Current = 2 }];
        Check(!await Poll(), "首件耐久相同但第二件变化时不能释放。");
        source.Gear = [original[0]];
        Check(!await Poll(), "缺件时不能释放。");
        source.Gear = original;
        source.FailRepairConfirmation = () => true;
        Check(!await Poll(), "短读时不能释放。");
        source.FailRepairConfirmation = null;
        var stable = System.Diagnostics.Stopwatch.StartNew();
        while (!await Poll()) await Task.Delay(500, token);
        Check(stable.ElapsedMilliseconds >= 15_000 && !next.HasPendingTrade() && confirmations == 0 &&
            input.Actions.SequenceEqual(["repair"]) && log.Entries.Any(e => e.EventName == "maintenance.repair.confirmation_finished" &&
            Equals(e.Fields["outcome"], "skipped_unchanged")), "持续未变应释放旧单，不报修好，不重放。");

        using var fresh = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        await fresh.ReadMerchantAsync(token);
        Check(!fresh.HasPendingTrade(), "重启不能复活已结束的修理。");
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, fresh, input, log, token, MerchantServices.Repair);
        Check(result.Repair == RepairOutcome.Repaired && input.Actions.SequenceEqual(["repair", "repair"]),
            "新一轮整备重新核实耐久和商人后允许修理。");
    }

    internal static async Task RestartServiceAsync(bool repair)
    {
        var (npc, source, input) = ServiceFixture();
        if (!repair) source.Quiver = Stock(2, 1, [new(2512, 200)]);
        var log = new InMemoryAppLogger();
        using var scratch = new TradeScratch();
        using var provider = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool CancelAfterInput()
        {
            if (input.Actions.Count == 0) return false;
            stop.Cancel();
            return true;
        }
        if (repair) source.FailRepairConfirmation = CancelAfterInput;
        else source.FailQuiverConfirmation = CancelAfterInput;
        try
        {
            await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, log, stop.Token,
                repair ? MerchantServices.Repair : MerchantServices.Arrows);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Check(provider.HasPendingTrade(), "中断时必须保留本次交易");
        using var next = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await next.ReadMerchantAsync(deadline.Token);
        Check(!await next.ReconcileTradeAsync(source.Session, deadline.Token, wait: false) &&
            next.HasPendingTrade() && !next.HasActiveTrade(), "修理和补箭短读应保留旧单并让出挂机循环。");
        source.FailRepairConfirmation = source.FailQuiverConfirmation = null;
        Check(await next.ReconcileTradeAsync(source.Session, deadline.Token, wait: false) && !next.HasPendingTrade() &&
            input.Actions.SequenceEqual([repair ? "repair" : "buy:2512"]) &&
            log.Entries.Count(e => e.EventName == "maintenance.trade.restored") == 1,
            "重启时只核对先前交易，不重复服务");
    }

    internal static async Task SaleConfirmationResumesAfterCancellationAsync(bool restart = false)
    {
        var (npc, source, input) = ServiceFixture();
        source.Bags = source.Bags.Take(1).ToArray();
        var item = source.Bags.Single();
        var log = new InMemoryAppLogger();
        using var scratch = new TradeScratch();
        using var provider = new WowSkillSnapshotProvider(source, log) { TradeStore = restart ? scratch.Store : null };
        using var cancelled = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        source.FailSaleConfirmation = () =>
        {
            if (input.Actions.Count == 0) return false;
            cancelled.Cancel();
            return true;
        };
        var stopped = false;
        try { await Sell(cancelled.Token); }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { stopped = true; }
        Check(stopped && source.Bags.Length == 0 && input.Actions.SequenceEqual(["sell"]), "停止后保留已提交的出售。");
        source.FailSaleConfirmation = null;
        using var retry = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (restart)
        {
            using var second = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
            await second.ReadMerchantAsync(retry.Token);
            Check(await second.ReconcileTradeAsync(source.Session, retry.Token) && !second.HasPendingTrade() &&
                input.Actions.SequenceEqual(["sell"]) && log.Entries.Any(e => e.EventName == "maintenance.trade.restored"),
                "新后台从磁盘复核上次的出售，不重新点击");
            return;
        }
        var result = await Sell(retry.Token);
        Check(result.Sold.SequenceEqual([item]) && input.Actions.SequenceEqual(["sell"]), "恢复确认原销售，不再点击。");

        Task<MerchantSaleResult> Sell(CancellationToken token) =>
            DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, log, token, MerchantServices.Sale);
    }

    internal static async Task ArrowConfirmationWaitsForLateStockAsync(bool blockMerchantRead)
    {
        var (npc, source, input) = ServiceFixture();
        source.Quiver = Stock(2, blockMerchantRead ? 1 : 2,
            blockMerchantRead ? [new(2512, 200)] : []);
        var confirmationStarted = DateTimeOffset.MinValue;
        if (blockMerchantRead)
            source.FailMerchantRead = () => input.Actions.Count != 0;
        else
            source.FailQuiverConfirmation = () =>
            {
                if (input.Actions.Count != 1) return false;
                if (confirmationStarted == DateTimeOffset.MinValue) confirmationStarted = DateTimeOffset.UtcNow;
                return DateTimeOffset.UtcNow - confirmationStarted < TimeSpan.FromSeconds(3.4);
            };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger,
            deadline.Token, MerchantServices.Arrows);

        var expectedPurchases = blockMerchantRead ? 1 : 2;
        Check(result is { Arrows: ArrowSupplyOutcome.Full, Quiver.Quantity: 400 } &&
            result.ArrowPurchases == expectedPurchases && input.Actions.SequenceEqual(Enumerable.Repeat("buy:2512", expectedPurchases)),
            "购买后只核对箭袋，短读超过 3 秒后仍确认原购买并继续补满。");
        Check(logger.Entries.Count(entry => entry.EventName == "maintenance.arrows.submitted") == expectedPurchases,
            "每次真实提交都有对应的快照版本和商品日志。");
        if (!blockMerchantRead)
            Check(logger.Entries.Any(entry => entry.EventName == "maintenance.arrows.confirmation_waiting"),
                "等待超过 3 秒时记录同一笔购买及读取进度。");
    }

    internal static async Task ArrowConfirmationRejectsNewSessionAsync()
    {
        var (npc, source, input) = ServiceFixture();
        source.FailQuiverConfirmation = () =>
        {
            if (input.Actions.Count != 1) return false;
            source.Session = source.Session with { ProcessId = 124 };
            return false;
        };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger,
            deadline.Token, MerchantServices.Arrows);

        Check(result is { Arrows: ArrowSupplyOutcome.Unconfirmed, ArrowPurchases: 0 } && input.Actions.SequenceEqual(["buy:2512"]) &&
            logger.Entries.Any(entry => entry.EventName == "maintenance.arrows.confirmation_finished" &&
                Equals(entry.Fields["outcome"], "session_changed")), "切换进程后，不能用新进程的箭数确认原交易。");
        source.FailQuiverConfirmation = null;
        source.Quiver = Stock(1, 1, []);
        result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, logger,
            deadline.Token, MerchantServices.Arrows);
        Check(result is { Arrows: ArrowSupplyOutcome.Full, ArrowPurchases: 1 } && input.Actions.SequenceEqual(["buy:2512", "buy:2512"]),
            "新会话能独立购买并确认。");
    }

    internal static async Task SkipUnchangedSaleAsync(bool restart)
    {
        var (npc, source, input) = ServiceFixture();
        var stuck = source.Bags[0] with { Quantity = 5 };
        var next = source.Bags[1];
        source.Bags = [stuck, next];
        using var scratch = new TradeScratch();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(13));
        var token = deadline.Token;
        var confirmations = 0;
        provider.TradeConfirmed += () => confirmations++;
        input.Register = false;
        using var pause = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reads = 0;
        source.FailSaleConfirmation = () =>
        {
            if (input.Actions.Count == 0) return false;
            input.Register = true;
            if (reads == 0 && Source.Hit(next.Slot).Contains(source.Cursor)) (next, stuck) = (stuck, next);
            if (restart) pause.Cancel();
            return ++reads == 1;
        };
        Task<MerchantSaleResult> Sell(CancellationToken ct) =>
            DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, log, ct);
        if (restart)
        {
            try { await Sell(pause.Token); }
            catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
            Check(provider.HasPendingTrade() && input.Actions.SequenceEqual(["sell"]), "短读和停止必须保留原单。");
            source.FailSaleConfirmation = null;
            using var resumed = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
            await resumed.ReadMerchantAsync(token);
            Check(!await resumed.ReconcileTradeAsync(source.Session, token, wait: false) && resumed.HasPendingTrade(),
                "原格未变的第一次核对必须立即让出挂机循环。");
            await Task.Delay(5100, token);
            Check(await resumed.ReconcileTradeAsync(source.Session, token, wait: false) && !resumed.HasPendingTrade() &&
                input.Actions.SequenceEqual(["sell"]), "重启后旧单原格未变，核对结束且不补点。");
        }
        else
        {
            var result = await Sell(token);
            Check(result.Unconfirmed is null && result.Sold.SequenceEqual([next]) && source.Bags.SequenceEqual([stuck]) &&
                input.Actions.SequenceEqual(["sell", "sell", "repair", "buy:2512"]) &&
                result.Repair == RepairOutcome.Repaired && result.ArrowPurchases == 1 &&
                confirmations == 3 && !provider.HasPendingTrade(),
                "跳过第一格后正常出售第二格、修理和补箭，跳过不计成功。");
        }
        using var fresh = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        await fresh.ReadMerchantAsync(token);
        var restored = log.Entries.Count(e => e.EventName == "maintenance.trade.restored");
        Check(await fresh.ReconcileTradeAsync(source.Session, token) &&
            log.Entries.Count(e => e.EventName == "maintenance.trade.restored") == restored, "跳过必须清除磁盘旧单。");
        var retry = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, fresh, input, log, token, MerchantServices.Sale);
        Check(retry.Sold.Contains(stuck) && source.Bags.Length == 0 && input.Actions.Count(x => x == "sell") == 3,
            "下次卖货重新判断该格。");
    }

    internal static async Task InterruptedSaleNeedsFreshWindowAsync()
    {
        var (npc, source, input) = ServiceFixture();
        var item = source.Bags[0];
        source.Bags = [item, source.Bags[1]];
        input.Register = false;
        using var scratch = new TradeScratch();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, log) { TradeStore = scratch.Store };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(16));
        using var pause = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        long? started = null;
        source.FailSaleConfirmation = () =>
        {
            if (input.Actions.Count == 0) return false;
            started ??= Environment.TickCount64;
            var elapsed = Environment.TickCount64 - started.Value;
            if (elapsed >= 5600) pause.Cancel();
            return elapsed is >= 2000 and < 3000;
        };
        Task<MerchantSaleResult> Sell(CancellationToken token) =>
            DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, log, token, MerchantServices.Sale);
        try { await Sell(pause.Token); }
        catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
        Check(pause.IsCancellationRequested && provider.HasPendingTrade() && input.Actions.SequenceEqual(["sell"]),
            "有效快照被短读打断，不能把前后两段拼成五秒。");
        source.FailSaleConfirmation = null;
        input.Register = true;
        item = source.Bags.Single(i => Source.Hit(i.Slot).Contains(source.Cursor));
        var resumed = await Sell(deadline.Token);
        Check(resumed.Sold.Length == 1 && source.Bags.SequenceEqual([item]) && input.Actions.SequenceEqual(["sell", "sell"]),
            "恢复旧单后跳过原格，本次重新枚举背包也不能重卖该格。");
        Check((await Sell(deadline.Token)).Sold.SequenceEqual([item]) && input.Actions.Count == 3,
            "同一个后台的下一次卖货可以重新出售。");
    }

    internal static async Task SaleConfirmationRejectsReopenedSessionAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var item = Item("灰色杂物", ItemQuality.Poor, 1);
        var source = new Source(npc, [item]) { LoseSessionWhenBagEmpties = true };
        source.OpenMerchant();
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, NoOpAppLogger.Instance,
            deadline.Token, MerchantServices.Sale);

        Check(input.Actions.SequenceEqual(["sell"]) && result.Sold.Length == 0 && result.Unconfirmed?.Id == item.Id,
            "角色会话中途消失后，即使进程和角色身份恢复相同，也不能确认上个会话的交易。");
    }

    private static (CleanupNpcBinding Npc, Source Source, Input Input) ServiceFixture()
    {
        var npc = new CleanupNpcBinding(3488, "阿瑟罗克", 1);
        var source = new Source(npc, Enumerable.Range(1, 7).Select(slot => Item("灰色杂物", ItemQuality.Poor, slot)).ToArray())
        {
            HasRepair = true,
            Gear = [new(Guid.NewGuid(), 1, 20)],
            Quiver = Stock(1, 1, []),
            ArrowOffers = [(1, new(2512, 9, -1))]
        };
        source.OpenMerchant();
        return (npc, source, new Input(source));
    }

    internal static async Task ArrowPurchaseBudgetAsync(ulong balance, int price, int expectedPurchases)
    {
        var npc = new CleanupNpcBinding(3158, "多克纳", 1);
        var initialStock = Stock(3, 2, [new(2512, QuiverArrowStock.StackSize)]);
        var source = new Source(npc, [])
        {
            ArrowOffers = [(1, new(2512, price, -1))],
            Quiver = initialStock,
            WalletCopper = balance
        };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, NoOpAppLogger.Instance,
            deadline.Token, MerchantServices.Arrows);

        Check(input.Actions.Count(action => action == "buy:2512") == expectedPurchases,
            $"余额 {balance} 铜、每组 {price} 铜时，应只点购买 {expectedPurchases} 次。");
        Check(result.ArrowPurchases == expectedPurchases &&
            result.Quiver?.Quantity == initialStock.Quantity + expectedPurchases * QuiverArrowStock.StackSize &&
            source.WalletCopper == balance - (ulong)(expectedPurchases * price) && result.LowestArrowPriceCopper == price,
            "购买次数、箭量、剩余铜币和商人报价一致。");
        Check(result.Arrows == (expectedPurchases == 2 ? ArrowSupplyOutcome.Full : ArrowSupplyOutcome.InsufficientFunds),
            "余额不足与买满分别报告。");
    }

    internal static async Task WeaponAmmoAsync()
    {
        var npc = new CleanupNpcBinding(3158, "多克纳", 1);
        foreach (var (gun, hasShot, expected) in new[] { (true, true, 2516), (false, true, 2512), (true, false, 0) })
        {
            var source = new Source(npc, [])
            {
                ArrowOffers = hasShot ? [(1, new(2512, 1, -1)), (1, new(2516, 7, -1))] : [(1, new(2512, 1, -1))],
                Quiver = Stock(1, 1, []) with { ForGun = gun }, WalletCopper = 10
            };
            var input = new Input(source);
            using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, NoOpAppLogger.Instance,
                deadline.Token, MerchantServices.Arrows);
            if (expected == 0)
                Check(input.Actions.Count == 0 && result.Arrows == ArrowSupplyOutcome.NoOffer, "缺轻弹丸时不能改买箭。");
            else
                Check(input.Actions.SequenceEqual([$"buy:{expected}"]) && result.ArrowPurchases == 1 &&
                    result.Quiver?.QuantityOf((uint)expected) == 200 && result.LowestArrowPriceCopper == (gun ? 7 : 1),
                    "按武器选择弹药、计算最低价并确认整组入袋。");
        }
    }

    internal static async Task ArrowPurchaseUsesAffordableOfferAsync()
    {
        var npc = new CleanupNpcBinding(3158, "多克纳", 1);
        var source = new Source(npc, [])
        {
            ArrowOffers = [(1, new(2512, 45, -1)), (1, new(2515, 7, -1))],
            Quiver = Stock(3, 2, [new(2512, QuiverArrowStock.StackSize)]),
            WalletCopper = 7
        };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, provider, input, NoOpAppLogger.Instance,
            deadline.Token, MerchantServices.Arrows);

        Check(input.Actions.SequenceEqual(["buy:2515"]) && result.ArrowPurchases == 1 &&
            result.Quiver?.QuantityOf(2515) == QuiverArrowStock.StackSize && source.WalletCopper == 0 && result.LowestArrowPriceCopper == 7,
            "旧箭同款的报价超过余额时，只购买当前买得起的箭。");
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
        var repairUi = await provider.ReadMerchantRepairAsync(token);
        var repairButton = repairUi.Controls!.RepairAll;
        var clicks = 0;
        source.Cursor = new(button.Bounds.Left + 4, button.Bounds.Top + 4);
        source.FailServices = true;
        using (var unavailable = new CancellationTokenSource(120))
        {
            try
            {
                await provider.ReadMerchantServicesAsync(unavailable.Token);
                throw new InvalidOperationException("货物短读不能把旧商品作为新反馈。");
            }
            catch (OperationCanceledException) when (unavailable.IsCancellationRequested) { }
        }
        Check(await Buy() is null, "点击仍需重新核对实物。");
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
        source.Quiver = Stock(1, 0, [new(2512, 170)]);
        Check(await Buy() is null, "点击前发现箭袋只剩不足一组的空间时阻止购买。");
        source.Quiver = Stock(1, 1, []) with { ForGun = true };
        Check(await Buy() is null, "点击前换枪时禁止购买已定位的箭。");
        source.Quiver = Stock(1, 1, []);
        source.FailWallet = true;
        Check(await Buy() is null, "钱包短读时不能沿用上次的余额发出购买。");
        source.FailWallet = false;
        Check(await provider.TryBuyArrowsAsync(before, button, _ => Task.CompletedTask, token) is { Submitted: not null },
            "成功读取钱包后可通过点击前校验。");
        Check(await Buy() is null, "上一笔仍待确认时，禁止继续提交新的购买。");
        source.Cursor = new(repairButton.Left + 4, repairButton.Top + 4);
        source.FailRepair = true;
        Check(await Repair() is null, "耐久短读阻止修理。");
        source.FailRepair = false;
        source.HasRepair = false;
        Check(await Repair() is null, "按钮禁用时阻止修理。");
        source.HasRepair = true;
        source.Session = source.Session with { ProcessId = 124 };
        Check(await Repair() is null && clicks == 0, "会话改变时阻止旧窗口上的修理。");

        Task<PublishedWowSnapshot<RepairInventory>?> Repair() => provider.TryRepairAllAsync(repairUi, repairButton, Dispatch, token);
        Task<ArrowPurchaseAttempt?> Buy() => provider.TryBuyArrowsAsync(before, button, Dispatch, token);
        Task Dispatch(CancellationToken _)
        {
            clicks++;
            return Task.CompletedTask;
        }
    }

    internal static async Task RecoversFailedMouseUpAsync()
    {
        var npc = new CleanupNpcBinding(3488, "商人", 1);
        var source = new Source(npc, []) { Quiver = Stock(1, 1, []), ArrowOffers = [(1, new(2512, 9, -1))] };
        var input = new Input(source) { FailMouseUp = true };
        using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc }, snapshots, input, NoOpAppLogger.Instance,
            default, MerchantServices.Arrows);
        Check(input.Releases == 1 && input.Actions.SequenceEqual(["buy:2512"]) && result.ArrowPurchases == 1,
            "单键松开失败时确认释放设备，再核对原购买结果。");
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
            new(Guid.Empty, 0, false, false), null);
        source.Interaction = new(source.Session, true, point, Vendor(77), npc with { EntryId = 77 }, "Ctrl+Tab");
        Check(!await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.SequenceEqual(["Ctrl+Tab"]) && source.Merchant == Guid.Empty,
            "错误的交互候选只允许找附近友方，不能按交互键。");
        source.Interaction = source.Interaction with { Target = Vendor(3488), Npc = npc, Position = point with { X = 20 } };
        Check(!await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.Count == 1, "距离过远不发交互或选友方。");
        source.Interaction = source.Interaction with { Position = point };
        source.Popup = true;
        Check(!await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.Count == 1, "弹窗出现时不发任何整备按键。");
        source.Popup = false;
        source.FailFriendlyBinding = true;
        Check(await game.TryOpenMerchantAsync(expected, npc, token) && input.Keys.SequenceEqual(["Ctrl+Tab", "F"]) &&
            source.FriendlyBindingReads == 1,
            "匹配的目标直接按 F，无需查询友方选中键，仍需等实际窗口 GUID 确认。");
        source.Bags = [Item("灰色杂物", ItemQuality.Poor, 1)];
        source.Quiver = Stock(1, 1, []);
        source.ArrowOffers = [(1, new(2512, 9, -1))];
        source.FailBag = true;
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

    internal static async Task ManualMerchantInitialReadAsync(bool recovers)
    {
        var vendor = new CleanupNpcBinding(3488, "清包商人", 1);
        var item = Item("适合出售的皮革", ItemQuality.Common, 1);
        var source = new Source(vendor, [item]);
        source.OpenMerchant();
        var reads = 0;
        source.FailMerchantRead = () => ++reads < 3 || !recovers;
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var input = new Input(source);

        if (!recovers)
        {
            try
            {
                await provider.ReadMerchantAsync(caller.Token, readSlots: false);
                throw new InvalidOperationException("持续短读时应报商人面板超时。");
            }
            catch (TimeoutException error) when (error.Message.Contains("商人面板", StringComparison.Ordinal)) { }
            Check(!caller.IsCancellationRequested && input.Actions.Count == 0, "首次读取自行到期，让手动流程返回并释放资源。");
            source.FailMerchantRead = null;
        }

        var window = await provider.ReadMerchantAsync(caller.Token, readSlots: false);
        var settings = new MaintenanceSettings { CleanupNpc = vendor, BagFilter = new() { Sell = [item.Name!] } };
        var result = await DmaMerchantSale.SellAsync(settings, provider, input, NoOpAppLogger.Instance, caller.Token,
            expectedWindow: window);
        Check(reads >= 3 && result.Sold.SequenceEqual([item]) && input.Actions.SequenceEqual(["sell"]),
            "首次短读恢复或超时后重开，都能继续操作且只提交一次。");
    }

    private sealed class DialogSource(CleanupNpcBinding npc, HuntRoutePoint point)
        : HearthstoneMaintenanceSource(npc, [], point), IVendorDialogSource
    {
        internal int Reads;
        public SkillObservation<VendorDialog> ObserveVendorDialog(SkillGameSession session, CancellationToken token)
        {
            Reads++;
            return new(new(session, new(Cursor, new(0, 0, 800, 600)), new(1, new(10, 10, 100, 30))), true);
        }
    }

    internal static async Task MerchantDialogAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(3488, "商人", 1) { Position = point };
        Check(VendorDialog.IsGoods(132060, 0) && !VendorDialog.IsGoods(132060, 1) &&
            !VendorDialog.IsGoods(132058, 0) && !VendorDialog.IsGoods(132057, 0) &&
            !VendorDialog.IsGoods(null, 0) && !VendorDialog.IsGoods(132060, null),
            "只匹配可用的货物图标，不依赖商人台词和选项编号。");
        foreach (var hasDialog in new[] { false, true })
        {
            var source = new DialogSource(npc, point);
            using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
            var input = new Input(source)
            {
                HandleKey = key => key == "F" && hasDialog,
                HandleOutsideMerchantClick = button =>
                {
                    Check(button == InputMouseButton.Left, "选择货物服务须左键。");
                    source.OpenMerchant();
                }
            };
            var game = new DmaHuntSession(provider, input, input);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var opened = await game.OpenManualMerchantAsync(source.World, npc, deadline.Token);
            Check(opened.Merchant == Vendor(npc.EntryId) && input.Keys.SequenceEqual(["F"]) &&
                input.Clicks == (hasDialog ? 1 : 0) && (source.Reads > 0) == hasDialog,
                "直开不点对话，只有选项商人才点一次货物。");
        }
    }

    internal static async Task ManualMerchantWindowAsync()
    {
        var destination = new HuntRoutePoint(5, 5, 5);
        var arrival = destination with { X = 4 };
        var npc = new CleanupNpcBinding(3488, "清包商人", 1) { Position = destination };
        var item = Item("适合出售的皮革", ItemQuality.Common, 1);
        var source = new HearthstoneMaintenanceSource(npc, [item], arrival);
        var target = source.Interaction! with { Position = arrival, SelectFriendlyKey = "Ctrl+Tab" };
        source.Interaction = target with { Target = Vendor(77), Npc = npc with { EntryId = 77 } };
        var input = new Input(source)
        {
            HandleKey = key => { if (key != "Ctrl+Tab") return false; source.Interaction = target; return true; }
        };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var game = new DmaHuntSession(provider, input, input);
        var opened = await game.OpenManualMerchantAsync(source.World, npc, deadline.Token);
        Check(input.Keys.SequenceEqual(["Ctrl+Tab", "F"]) && opened.Merchant == Vendor(npc.EntryId),
            "抵达后先找正确的商人，再用固定 F 打开窗口。");
        var settings = new MaintenanceSettings { CleanupNpc = npc, BagFilter = new() { Sell = [item.Name!] } };
        var result = await DmaMerchantSale.SellAsync(settings, provider, input, NoOpAppLogger.Instance, deadline.Token,
            expectedWindow: opened);
        Check(result.Sold.SequenceEqual([item]) && input.Actions.SequenceEqual(["sell"]), "只在确认过的窗口出售匹配物品。");

        source.Merchant = Guid.Empty;
        source.Interaction = target;
        input.HandleKey = key => key == "F";
        try { await game.OpenManualMerchantAsync(source.World, npc, deadline.Token); }
        catch (InvalidOperationException)
        {
            Check(input.Keys.SequenceEqual(["Ctrl+Tab", "F", "F"]), "窗口未确认时不重发已派发的 F。");
            return;
        }
        throw new InvalidOperationException("打开商人窗口未确认，应停止交易。");
    }

    internal static async Task ManualMerchantClosesPreopenedWindowAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var vendor = new CleanupNpcBinding(3488, "清包商人", 1) { Position = point };
        var source = new HearthstoneMaintenanceSource(vendor, [], point);
        source.OpenMerchant();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var input = new Input(source);
        var game = new DmaHuntSession(provider, input, input);
        var opened = await provider.ReadMerchantAsync(deadline.Token, readSlots: false);
        source.Merchant = Vendor(77);
        Check(!await game.TryCloseManualMerchantAsync(source.World, vendor, opened, deadline.Token) && input.Keys.Count == 0,
            "已被替换的商人窗口不能授权关闭。");
        source.Merchant = Vendor(vendor.EntryId);
        Check(await game.TryCloseManualMerchantAsync(source.World, vendor, opened, deadline.Token) &&
            input.Keys.SequenceEqual(["Escape"]) && source.Merchant == Guid.Empty,
            "初始已打开的绑定商人窗口也要确认关闭才能前往拍卖师。");
    }

    internal static void AuctionOrder()
    {
        var items = Enumerable.Range(1, 10).Select(i => Item("重皮", ItemQuality.Common, i)).ToArray();
        var filter = new BagFilterSettings { Auction = ["重皮"] }.Normalize();
        var queue = DmaAuctionListing.RegistrationOrder([.. items, Item("轻皮", ItemQuality.Common, 11)], filter, items[^1]);
        Check(queue[0] == items[^1] && queue.OrderBy(i => i.Slot).SequenceEqual(items) &&
            !queue.Skip(1).SequenceEqual(items[..^1]) && !queue.Skip(1).SequenceEqual(items[..^1].Reverse()),
            "恢复已有草稿后乱序登记其余符合拍卖规则的物品。");
    }

#if WOW_LOCAL_AUCTION
    internal static async Task ScanCycleAsync(bool remainLow = false, bool hourly = true)
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
        var source = new AuctionSource(npc, [], point) { Open = true, WalletCopper = 12345 };
        source.World = source.World with { OnTaxi = false };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(28));
        var clock = new SlotClock();
        var refresh = new Rectangle(440, 120, 20, 20);
        var buy = new Rectangle(310, 310, 80, 20);
        var confirm = new Rectangle(310, 250, 80, 20);
        var fields = new ScanSellFields(default, default, default, default, default, true, default);
        var dialog = false;
        ulong version = 1;
        int bought = 0, visits = 0, posts = 0;
        source.Commodity = () => dialog ? new(8170, "硬甲皮", 1, 921, default, default, true, confirm, 0) :
            new(8170, "硬甲皮", 1, 921, refresh, buy, false, default, version);
        source.Listing = () => new(null!, source.Draft, new(8170, 1, 1, 3, [950, 960, 971]), fields);
        input.HandleKey = key =>
        {
            Check(key == "F" && !source.Open, "整备只能按交互键开窗");
            source.Open = true;
            return true;
        };
        input.HandleOutsideMerchantClick = button =>
        {
            var at = source.Cursor;
            if (button == InputMouseButton.Right)
            {
                var item = source.Bags.Single();
                Check(Source.Hit(item.Slot).Contains(at) && visits > posts, "收件后只登记本轮商品");
                source.Selling = true;
                source.Draft = new(item.Bag, item.Slot, null, 970, AuctionSource.Post, true);
            }
            else if (AuctionSource.CloseHit.Contains(at)) source.Open = source.Selling = false;
            else if (source.Draft is not null && AuctionSource.Post.Contains(at))
            {
                posts++;
                source.WalletCopper -= 10;
                source.Bags = [];
                source.Draft = null;
            }
            else if (refresh.Contains(at)) version++;
            else if (buy.Contains(at))
            {
                var expectedPosts = !hourly && bought == 3 ? 2 : bought;
                Check(!dialog && posts == expectedPosts && !source.Selling, "仅在开启按小时整备时第三件后须先上架");
                dialog = true;
            }
            else if (confirm.Contains(at))
            {
                Check(dialog, "未发起购买");
                bought++;
                dialog = false;
                source.WalletCopper -= 921;
                if (bought == 3) clock.Milliseconds += 3_600_000;
                version++;
            }
            else throw new InvalidOperationException($"意外点击 {at}");
        };
        var waiting = false;
        var progress = new Progress<string>(message =>
        {
            if (remainLow && message.Contains("余额仍低于"))
            {
                waiting = true;
                timeout.Cancel();
            }
        });
        var scan = new DmaAuctionScan(provider, input, input, progress,
            approach: (_, world, _) => Task.FromResult(world),
            collect: (_, _, _) =>
            {
                visits++;
                var expectedBought = !hourly && visits == 3 ? 4 : visits;
                Check(!source.Open && !dialog && bought == expectedBought, "仅在低余额、满额或启用的定时整备时收件");
                source.WalletCopper += !remainLow && visits == 1 ? 10_000UL : 100UL;
                source.Bags = [Item("硬甲皮", ItemQuality.Common, 1) with { EntryId = 8170, Quantity = 1 }];
                return Task.CompletedTask;
            }) { Clock = clock };
        var purchases = new List<int>();
        try
        {
            await scan.RunAsync(new("硬甲皮", 921, Quantity: remainLow ? 1 : 2, ItemId: 8170)
                { AuctionNpc = npc, Mailbox = new(1, 179896, point), ReserveCopper = 12345, HourlyService = hourly }, timeout.Token, update: value =>
                {
                    if (value.Pending == 0 && value.Purchased > 0 && purchases.LastOrDefault() != value.Purchased)
                    {
                        Check(value.Spent == value.Purchased * 921, "整备期间收款和保证金不计入买入成本");
                        purchases.Add(value.Purchased);
                    }
                    if (bought == 4 && value.Purchased == 0) timeout.Cancel();
                });
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        if (remainLow)
        {
            Check(waiting && visits == 1 && posts == 1 && bought == 1 && !source.Open,
                "整备后仍低于设定金额，等待下一次整备时可停止，不重复收件和购买");
            return;
        }
        var expectedVisits = hourly ? 4 : 3;
        Check(visits == expectedVisits && posts == expectedVisits && bought == 4 && purchases.SequenceEqual([1, 2, 1, 2]),
            $"整点保留进度，买满收件上架后重置数量 {visits}/{posts}/{bought}");
    }

    internal static async Task ScanListingAsync()
    {
        Check(WowRecoveryUi.IsTwoHours("2 小时") && !WowRecoveryUi.IsTwoHours("12 小时"), "必须确认两小时");
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
        var items = Enumerable.Range(1, 5).Select(slot => Item("硬甲皮", ItemQuality.Common, slot) with
            { EntryId = 8170, Quantity = slot == 2 ? 20u : 2u })
            .Append(Item("硬甲皮", ItemQuality.Common, 6) with { EntryId = 9999 })
            .Append(Item("硬甲皮碎片", ItemQuality.Common, 7))
            .Append(Item("其他商品", ItemQuality.Common, 8)).ToArray();
        var source = new AuctionSource(npc, items, point) { Open = true, Selling = false };
        var input = new ListingInput(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var fields = new ScanSellFields(new(235, 150, 20, 20), new(265, 150, 20, 20), new(295, 150, 20, 20),
            new(225, 190, 60, 20), new(230, 218, 40, 16), false, new(310, 110, 20, 20));

        var stage = 0;
        ulong revision = 5;
        var repriced = false;
        var keyFailed = false;
        var interrupted = false;
        var copperAttempts = 0;
        var staged = new List<int>();
        var selected = false;
        var menu = false;
        var posts = new List<int>();
        var cleared = new List<int>();
        var amounts = new int[3];
        int active = -1;
        source.Listing = () =>
        {
            if (source.Draft is not { } draft) return new(null!, null, null, null);
            var atPost = AuctionSource.Post.Contains(source.Cursor);
            long[] rows = stage == 1 ? [50, 60] : stage == 2 ? [943, 948, 949, 950] : [50, 100, 12346];
            if (stage == 3 && atPost) repriced = true;
            if (stage == 3 && repriced) rows[^1]++;
            if (stage == 2) revision++;
            var controls = fields;
            if (stage == 5 && copperAttempts == 1 && !interrupted)
            {
                interrupted = true;
                controls = fields with { Copper = default };
            }
            return new(null!, draft, new(8170, revision, 1, stage == 1 ? 2 : 5, rows),
                controls with { TwoHours = selected && !(atPost && stage == 4), FirstOption = menu ? fields.FirstOption : default });
        };
        input.Wheel = _ => throw new InvalidOperationException("禁止翻页");
        input.HandleKey = key =>
        {
            Check(active >= 0 && selected, "先选 2 小时再输入单价");
            if (stage == 2 && key == "D8" && !keyFailed)
            {
                keyFailed = true;
                throw new IOException("模拟价格键发送中断");
            }
            if (stage == 5 && active == 2 && key == "Ctrl+A") copperAttempts++;
            if (key == "Ctrl+A") amounts[active] = 0;
            else amounts[active] = amounts[active] * 10 + int.Parse(key[1..]);
            source.Draft = source.Draft! with { TotalPrice = (stage == 2 ? 20 : 2) * (amounts[0] * 10000 + amounts[1] * 100 + amounts[2]) };
            return true;
        };
        input.HandleOutsideMerchantClick = button =>
        {
            var at = source.Cursor;
            if (button == InputMouseButton.Right)
            {
                if (fields.Remove.Contains(at))
                {
                    cleared.Add(stage);
                    source.Draft = null;
                    return;
                }
                var item = source.Bags.Single(i => Source.Hit(i.Slot).Contains(at));
                Check(item.EntryId == 8170 && item.Name == "硬甲皮", "不得登记非当前商品");
                stage = item.Slot;
                staged.Add(stage);
                source.Selling = true;
                selected = stage == 2;
                amounts = selected ? [0, 8, 20] : [0, 2, 0];
                source.Draft = new(item.Bag, item.Slot, null, selected ? 16400 : 400, AuctionSource.Post, true);
            }
            else if (fields.Duration.Contains(at)) { Check(!selected, "已选两小时"); menu = true; }
            else if (fields.FirstOption.Contains(at) && menu) { selected = true; menu = false; }
            else if (fields.Gold.Contains(at)) { Check(stage != 2, "无需改金"); active = 0; }
            else if (fields.Silver.Contains(at)) active = 1;
            else if (fields.Copper.Contains(at)) active = 2;
            else
            {
                Check(AuctionSource.Post.Contains(at) && selected && (stage == 2 ? source.Draft?.TotalPrice == 18960 && amounts.SequenceEqual([0, 9, 48]) : stage == 3 ? repriced && source.Draft?.TotalPrice == 24692 && amounts.SequenceEqual([1, 23, 46]) :
                    source.Draft?.TotalPrice == 24690 &&
                    amounts.SequenceEqual([1, 23, 45])), "提交前必须核对第三行减一铜和数量对应的总价");
                posts.Add(stage);
                source.Bags = source.Bags.Where(i => i.Slot != stage).ToArray();
                source.Draft = null;
            }
        };
        var scan = new DmaAuctionScan(provider, input, input, new Progress<string>());
        Check((await scan.ListBagsAsync(new("硬甲皮"), null, timeout.Token)).Contains("同名") && input.Clicks == 0,
            "未指定编号时同名歧义不能上架");
        Check((await scan.ListBagsAsync(new("硬甲皮", ItemId: 8888), null, timeout.Token)).Contains("没有") && input.Clicks == 0,
            "编号不匹配不能退回全背包");
        var result = await scan
            .ListBagsAsync(new("硬甲皮", ItemId: 8170), null, timeout.Token);
        foreach (var hit in new[] { Source.Hit(2), fields.Remove, fields.Duration, fields.FirstOption,
                     fields.Gold, fields.Silver, fields.Copper, AuctionSource.Post })
            Check(input.FastTargets.Any(hit.Contains), $"上架控件应使用扫货的快速移动 {hit}");
        Check(posts.SequenceEqual([2, 3, 5]) && cleared.SequenceEqual([1, 4]) && result.Contains("24 件") &&
            staged.SequenceEqual([1, 2, 3, 4, 5]) && keyFailed && interrupted && copperAttempts == 2,
            $"刷新不打断，改价和输入中断须原地重填，报价不足或时限变化须跳过 {result} {string.Join(",", posts)}");
    }

    internal static async Task ScanApproachAsync()
    {
        var target = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = target, CanAuction = true };
        var source = new AuctionSource(npc, [], new(55, 5, 5)) { Open = false, Category = true, Cloth = true };
        source.World = source.World with { OnTaxi = false };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        int walks = 0, opens = 0;
        input.HandleKey = key =>
        {
            if (key != "F") return false;
            Check(walks == 1, "抵达后才能开窗");
            opens++;
            source.Open = true;
            return true;
        };
        var visits = 0;
        var mailbox = new AuctionMailboxBinding(1, 179896, target);
        var scan = new DmaAuctionScan(provider, input, input, new Progress<string>(), collect: (box, world, ct) =>
        {
            Check(box == mailbox && !source.Open, "必须先关闭拍卖行再去绑定邮箱");
            visits++;
            return Task.CompletedTask;
        }, approach: (bound, world, ct) =>
        {
            Check(bound == npc && !RouteArrival.Auctioneer.Contains(world.Position.Point, target), "前往绑定目标");
            walks++;
            source.World = world with { Position = new(1, target, DateTimeOffset.UtcNow) };
            return Task.FromResult(source.World);
        });
        source.FailWallet = true;
        Check((await scan.CollectMailAsync(mailbox, null, timeout.Token)).Contains("已清空") &&
            visits == 1 && walks == 0 && opens == 0 && source.WorldReads == 1, "手动收件仅在出发时读一次世界，不读余额或打开拍卖行");
        source.FailWallet = false;
        visits = 0;
        var rule = new AuctionScanSettings("魔纹布", 324) { AuctionNpc = npc };
        try
        {
            await scan.RunAsync(rule with { AuctionNpc = npc with { MapId = 0 } }, timeout.Token);
            throw new Exception("应拦截跨地图寻路");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("不在当前地图")) { }
        source.Commodity = () => new(4338, "魔纹布", 1, 319, default, default, false, default, 1);
        source.WalletCopper = 1999;
        Check((await scan.RunAsync(rule, timeout.Token)).Contains("20 银") && walks == 0 && opens == 0, "低余额不出发");
        Check((await scan.RunAsync(rule with { Mailbox = mailbox, AuctionNpc = null }, timeout.Token)).Contains("邮箱已清空") &&
            visits == 1 && walks == 0 && opens == 0, "只绑定邮箱时低于 20 银直接收件，不去拍卖师");
        source.WalletCopper = 2000;
        source.AfterWalletRead = () => source.WalletCopper = 1999;
        Check((await scan.RunAsync(rule, timeout.Token)).Contains("20 银") && walks == 1 && opens == 1, "抵达后重新核对余额");
    }

    internal static async Task MaterialsAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
        var source = new AuctionSource(npc, [], point) { Open = true, Category = true, Cloth = true, FailWallet = true };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var page = 0;
        bool searched = false;
        source.Results = () => new(new(source.Session, new(source.Cursor, new(0, 0, 800, 600)),
            new(200, 100, 300, 300), false), [], default,
            [new("材料" + page, new(260, 200, 80, 20), false, page + 1, 100 + page, 100),
             new("材料" + (page + 1), new(260, 220, 80, 20), false, page + 2, 101 + page, 123)],
            Total: 4, Results: searched ? 2UL : 1UL, First: page + 1);
        input.HandleOutsideMerchantClick = _ =>
        {
            Check(!searched && source.Cursor.Y == 160, "刷新只能点搜索");
            searched = true;
        };
        input.Wheel = delta => { Check(delta < 0, "滚动方向"); page++; };
        var attempts = 0;
        source.PluginRead = session => ++attempts == 1 ? throw new IOException("模拟统计短读") :
            new(session, true, new(8170, "硬甲皮", 5, 2, 3, 2400, 1, 1, 0, 1));
        var report = await provider.ReadPluginReportAsync(timeout.Token);
        Check(attempts == 2 && report.Stats?.Summary().Contains("均价 8 银 0 铜") == true && source.WorldReads == 0,
            "插件统计短读后重试，成交均价按件数计算且不读取挂机世界");
        using var stopStats = new CancellationTokenSource();
        var tracking = new AuctionScanProgress(new Progress<string>());
        var polls = 0;
        await DmaMerchantSale.PollPluginAsync(ct =>
        {
            if (++polls == 1) stopStats.Cancel();
            return Task.FromResult(polls == 1 ? report : report with
            {
                Stats = report.Stats! with { Orders = 3, Quantity = 4, Spent = 3200, Pending = 0 }
            });
        }, tracking, stopStats.Token);
        Check(polls == 2 && tracking.PluginSummary.Contains("成交 3 单 / 4 件") &&
            tracking.PluginSummary.Contains("待核实 0"), "停止后补读最后一笔成交");
        var items = await new DmaAuctionScan(provider, input, input, new Progress<string>()).MaterialsAsync(new(), timeout.Token);
        Check(searched && page == 2 && items.Select(x => x.Id).SequenceEqual([1, 2, 3, 4]) && input.Clicks == 1,
            "须完整收集跨页材料且不进入购买流程");
    }

    internal static async Task ScanFollowUpAsync()
    {
        foreach (var mode in new[] { "same", "cheaper", "discount", "expensive", "rising", "stale", "low", "boundary", "last" })
        {
            var point = new HuntRoutePoint(5, 5, 5);
            var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
            var source = new AuctionSource(npc, [], point) { Open = true };
            var input = new Input(source);
            using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var refresh = new Rectangle(440, 120, 20, 20);
            var buy = new Rectangle(310, 310, 80, 20);
            var confirm = new Rectangle(310, 250, 80, 20);
            ulong version = 1;
            int paid = 0, reads = 0, price = 921;
            if (mode == "low") source.WalletCopper = 1999;
            if (mode is "boundary" or "last") source.WalletCopper = 2000;
            bool dialog = false;
            var clicks = "";
            source.Commodity = () =>
            {
                if (mode == "rising" && paid == 1 && ++reads == 2) price = 922;
                return dialog ? new(8170, "硬甲皮", 1, price, default, default, true, confirm, 0) :
                    new(8170, "硬甲皮", 1, price, refresh, buy, false, default, version);
            };
            input.HandleOutsideMerchantClick = _ =>
            {
                if (AuctionSource.CloseHit.Contains(source.Cursor)) source.Open = false;
                else if (refresh.Contains(source.Cursor)) { clicks += "R"; version++; price = 921; }
                else if (buy.Contains(source.Cursor))
                {
                    Check(price <= 921 && !dialog, "不得按涨价后的报价购买");
                    clicks += "B";
                    dialog = true;
                }
                else if (confirm.Contains(source.Cursor))
                {
                    Check(dialog && paid < 3, "连买不得超过目标");
                    clicks += "C";
                    source.WalletCopper -= mode == "discount" ? 909UL : (ulong)price;
                    dialog = false;
                    paid++;
                    if (mode != "stale" || paid != 1) version++;
                    price = mode == "cheaper" ? 910 : mode == "expensive" && paid == 1 ? 922 : 921;
                }
            };
            AuctionScanStats stats = new();
            var visits = 0;
            await new DmaAuctionScan(provider, input, input, new Progress<string>(), collect: (box, world, ct) =>
            {
                Check(!source.Open && paid == 1, "扣款和关窗后再去收件");
                visits++;
                return Task.CompletedTask;
            }).RunAsync(
                new("硬甲皮", 921, Quantity: mode == "last" ? 1 : 3, ItemId: 8170)
                { Mailbox = mode is "last" or "boundary" ? new(1, 179896, point) : null }, timeout.Token, update: value => stats = value);
            if (mode is "low" or "boundary" or "last")
            {
                Check(clicks == (mode == "low" ? "" : "RBC") && stats.Purchased == paid && visits == paid, $"20 银停扫 {mode} {clicks}");
                continue;
            }
            var expected = mode is "same" or "cheaper" or "discount" ? "RBCBCBC" : "RBCRBCBC";
            Check(clicks == expected && stats.Purchased == 3 && stats.Refreshes == clicks.Count(c => c == 'R') &&
                stats.Spent == (mode == "cheaper" ? 2741 : mode == "discount" ? 2727 : 2763), $"连买 {mode} 点击 {clicks} 统计 {stats}");
        }
    }

    private sealed class RestartProgress(CancellationTokenSource stop) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value.Contains("自动重启")) stop.Cancel();
        }
    }

    internal static async Task ScanBatchAsync(bool retry = false, bool silent = false, bool delayedDebit = false, bool stall = false, bool confirmTimeout = false, bool stopRestart = false)
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
        var source = new AuctionSource(npc, [], point) { Open = true, FailFriendlyBinding = true, Category = true, Cloth = true };
        var input = new Input(source);
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var refresh = new Rectangle(440, 120, 20, 20);
        var buy = new Rectangle(310, 310, 80, 20);
        var confirm = new Rectangle(310, 250, 80, 20);
        int confirmed = 0, closed = 0, opened = 0, searched = 0, rows = 0;
        ulong version = 1;
        bool dialog = false, busy = false;
        var spinner = new System.Diagnostics.Stopwatch();
        bool positionedBeforeClose = false;
        bool Processing()
        {
            if (busy && AuctionSource.CloseHit.Contains(source.Cursor)) positionedBeforeClose = true;
            return busy && !silent;
        }
        var loading = 0;
        source.Commodity = () => delayedDebit && rows == 1 && loading++ < 2 ? default :
            Processing() ? new(4338, "魔纹布", 1, 319, default, default, true, default, 0, Processing: true) :
            dialog ? new(4338, "魔纹布", 1, 319, default, default, true, confirm, 0) :
            new(4338, "魔纹布", 1, 319, refresh, buy, false, default, version);
        input.HandleKey = key =>
        {
            if (key != "F") return false;
            opened++;
            source.Open = true;
            return true;
        };
        input.HandleOutsideMerchantClick = _ =>
        {
            if (refresh.Contains(source.Cursor))
            {
                if (stopRestart) throw new TimeoutException("模拟刷新超时");
                if (!stall || confirmed != 1 || closed >= 2) version++;
            }
            else if (buy.Contains(source.Cursor)) dialog = true;
            else if (confirm.Contains(source.Cursor))
            {
                dialog = false;
                if (++confirmed == 1 && !stall)
                {
                    busy = true;
                    spinner.Start();
                    if (confirmTimeout) throw new TimeoutException("模拟确认时超时");
                }
                else source.WalletCopper -= 319;
            }
            else if (AuctionSource.CloseHit.Contains(source.Cursor))
            {
                spinner.Stop();
                if (delayedDebit) source.WalletCopper -= 310;
                source.Open = busy = false;
                closed++;
            }
            else if (source.Cursor.Y == 160) searched++;
            else if (source.Cursor.Y == 210) rows++;
        };
        var stats = new List<AuctionScanStats>();
        var log = new InMemoryAppLogger();
        if (stopRestart)
        {
            try
            {
                await new DmaAuctionScan(provider, input, input, new RestartProgress(timeout), log)
                    .RunAsync(new("魔纹布", 324), timeout.Token);
                throw new Exception("手动停止应取消任务");
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                Check(closed == 0 && confirmed == 0 && log.Entries.Count(e => e.EventName == "auction.scan.restart") == 1,
                    "恢复等待期间手动停止后不得重开或购买");
                return;
            }
        }
        var result = await new DmaAuctionScan(provider, input, input, new Progress<string>(), log)
            .RunAsync(new("魔纹布", 324, TimeoutSeconds: 5, Quantity: 3, RetryUncharged: retry), timeout.Token, update: stats.Add);
        if (stall)
        {
            Check(log.Entries.Count(e => e.EventName == "auction.scan.restart") == 2 && closed == 2 && opened == 2 && searched == 2 && rows == 2 && confirmed == 3 &&
                stats[^1] is { Purchased: 3, Spent: 957, Pending: 0, Refreshes: >= 5 } &&
                source.WalletCopper == 9043, $"连续刷新超时后应保留首单并只补足剩余两件 {result}");
            return;
        }
        if (delayedDebit)
        {
            Check((!confirmTimeout || spinner.ElapsedMilliseconds >= 5000) && confirmed == 3 && closed == 1 && opened == 1 && stats[^1] is { Purchased: 3, Spent: 948, Pending: 0 }
                && source.WalletCopper == 9052 && !result.Contains("待核实"), "重开期间扣款要按实计入，不重复补单");
            return;
        }
        Check(stats[^1].Purchased == (retry ? 3 : 2) && stats[^1].Spent == (retry ? 957 : 638) &&
            stats[^1].Pending == 1 && stats[^1].Refreshes >= confirmed && stats[^1].Misses == 0, "重开统计不能把未扣款算入花费");
        Check(positionedBeforeClose && spinner.ElapsedMilliseconds >= 5000, "应提前移到关闭按钮，等满超时并复核后才点击");
        Check(closed == 1 && opened == 1 && searched == 1 && rows == 1 && confirmed == (retry ? 4 : 3) &&
            source.WalletCopper == (retry ? 9043UL : 9362UL) && result.Contains("待核实 1"), $"超时重开、重新搜索和限购数量异常 {result}");
    }

    internal static async Task ScanAsync()
    {
        Check(WowRecoveryUi.IsAuctionRejection("该物品已不存在。") && WowRecoveryUi.IsAuctionRejection("该物品不存在。") &&
            !WowRecoveryUi.IsAuctionRejection("正在处理购买请求"), "识别缺货提示，处理中不可重提");
        foreach (var mode in new[] { "success", "changed", "wrong", "multiple", "unknown", "session", "browse", "switch", "soldout", "rejected", "lateDebit", "differentDebit", "excess", "credit", "unstable", "changedSession" })
        foreach (var update in mode is "soldout" or "rejected" ? new[] { "stale", "eligible", "duringMove", "expensive" } : new[] { "stale" })
        {
            var point = new HuntRoutePoint(5, 5, 5);
            var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
            var source = new AuctionSource(npc, [], point) { Open = true, FailBagRead = true, FailSellTab = true };
            var input = new Input(source);
            using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var refresh = new Rectangle(440, 120, 20, 20);
            var buy = new Rectangle(310, 310, 80, 20);
            var confirm = new Rectangle(310, 250, 80, 20);
            var promptClock = new System.Diagnostics.Stopwatch();
            var updatedOnMove = false;
            int notices = 0, stale = 0, searches = 0, rows = 0, refreshes = 0, bought = 0, submitted = 0, prompts = 0, reads = 0;
            source.Commodity = () =>
            {
                if (++reads == 1) throw new IOException("首次短读");
                if (mode == "rejected" && submitted == 1 && notices == 0)
                {
                    if (promptClock.ElapsedMilliseconds < 80)
                        return new(4338, "魔纹布", 1, 319, default, default, true, default, 0, Processing: true);
                    if (promptClock.ElapsedMilliseconds >= 580) throw new InvalidOperationException("错过 500ms 缺货提示");
                    return new(4338, "魔纹布", 1, 0, default, default, true, default, 0, confirm,
                        Rejected: WowRecoveryUi.IsAuctionRejection("该物品不存在"));
                }
                if (mode == "browse" && rows == 0) return default;
                if (mode == "switch" && rows == 0) return new(2589, "亚麻布", 1, 16, refresh, buy, false, default, 1);
                if ((mode == "soldout" || (mode is "rejected" or "lateDebit") && submitted == 1) && bought == 1 && notices == 0)
                    return new(4338, "魔纹布", 1, 0, default, default, true, default, 0, new(340, 220, 50, 20), Rejected: WowRecoveryUi.IsAuctionRejection("该物品不存在"));
                if (bought > notices)
                {
                    prompts++;
                    return new(mode == "wrong" ? 4339 : 4338, "魔纹布", mode == "multiple" ? 2 : 1,
                        mode == "changed" && prompts > 1 ? 385 : 384, default, default, true, confirm, 0);
                }
                if (notices == 1 && refresh.Contains(source.Cursor)) updatedOnMove = true;
                if (notices == 1 && update != "stale" && (update != "duringMove" || updatedOnMove))
                    return new(4338, "魔纹布", 1, update == "expensive" && refreshes == 2 ? 385 : 384,
                        refresh, buy, false, default, (ulong)refreshes + 2);
                // The old result is cheap, the first new result exceeds the limit.
                if (refreshes == 1 && stale++ == 0)
                    return new(4338, "魔纹布", 1, 370, refresh, buy, false, default, 1);
                return new(4338, "魔纹布", 1, refreshes == 1 ? 385 : 384, refresh, buy, false, default, (ulong)refreshes + 1);
            };
            input.HandleOutsideMerchantClick = _ =>
            {
                if (refresh.Contains(source.Cursor))
                {
                    refreshes++;
                    if (mode == "session") source.Session = source.Session with { Player = Guid.NewGuid() };
                }
                else if (source.Cursor.Y == 230 || mode == "rejected" && submitted == 1 && notices == 0 && confirm.Contains(source.Cursor))
                {
                    notices++;
                    if (mode == "lateDebit") source.WalletCopper -= 384;
                }
                else if (buy.Contains(source.Cursor)) bought++;
                else if (confirm.Contains(source.Cursor))
                {
                    submitted++;
                    if (mode == "rejected" && submitted == 1) promptClock.Start();
                    if (mode == "unknown") timeout.Cancel();
                    else if (mode == "differentDebit") source.WalletCopper -= 380;
                    else if (mode == "excess") source.WalletCopper -= 385;
                    else if (mode == "credit") source.WalletCopper += 10;
                    else if (mode == "changedSession") source.Session = source.Session with { Player = Guid.NewGuid() };
                    else if (mode == "unstable")
                    {
                        source.WalletCopper -= 381;
                        source.AfterWalletRead = () => source.WalletCopper--;
                    }
                    else if (mode is not ("rejected" or "lateDebit") || submitted == 2) source.WalletCopper -= 384;
                }
                else if (source.Cursor.Y == 120) source.Category = true;
                else if (source.Cursor.Y == 140 && source.Category) source.Cloth = true;
                else if (source.Cursor.Y == 160) searches++;
                else if (source.Cursor.Y == 210) rows++;
            };
            var log = new InMemoryAppLogger();
            var scan = new DmaAuctionScan(provider, input, input, new Progress<string>(), log);
            try
            {
                AuctionScanStats stats = new();
                var result = await scan.RunAsync(new("魔纹布", 384, ItemId: mode == "switch" ? 4338 : 0) { AuctionNpc = npc },
                    timeout.Token, update: value => stats = value);
                Check(source.WorldReads == 0, "拍卖行已打开时不读取挂机世界");
                Check(stats.Refreshes == refreshes, "只统计实际发出的刷新");
                if (mode == "differentDebit")
                {
                    Check(stats is { Purchased: 1, Spent: 380, Pending: 0, UnverifiedDebit: 0 } && submitted == 1 &&
                        result.Contains("已扣款 380 铜"), "低于确认价的稳定扣款按实际金额入账");
                    continue;
                }
                if (mode is "excess" or "credit" or "unstable" or "changedSession")
                {
                    var entry = log.Entries.Single(e => e.EventName == "auction.scan.stopped");
                    Check(stats is { Purchased: 0, Spent: 0, Pending: 1 } && submitted == 1 &&
                        result.Contains("未核实") && entry.Fields.ContainsKey("reason") && entry.Fields.ContainsKey("stage"),
                        mode + " 异常不得计入或补买，须记录原因");
                    continue;
                }
                if (mode == "unknown") Check(stats is { Purchased: 0, Spent: 0, Pending: 1 }, "中断后保留待核实件数");
                if (mode is "soldout" or "rejected")
                    Check(stats is { Purchased: 1, Spent: 384, Misses: 1, Pending: 0 }, "缺货不计入已购");
                if (mode == "lateDebit")
                {
                    Check(notices == 1 && submitted == 1 && bought == 1 && result.Contains("已扣款"),
                        "关闭提示时已扣款不得重复下单");
                    continue;
                }
                var expectedRefreshes = update is "eligible" or "duringMove" ? 2 : 2 + notices;
                Check(notices == (mode is "soldout" or "rejected" ? 1 : 0) && refreshes == expectedRefreshes && bought == 1 + notices,
                    $"{mode} {update} 缺货后仅合规新报价跳过刷新，实际刷新 {refreshes} 次、购买 {bought} 次");
                Check(submitted == (mode == "rejected" ? 2 : mode is "success" or "unknown" or "browse" or "switch" or "soldout" ? 1 : 0), mode + " 确认次数");
                Check(mode != "unknown" || result.Contains("未核实"), "提交后取消不能当作未成交");
                Check(mode != "success" || result.Contains("已扣款"), "必须核对扣款");
                Check(mode is not ("browse" or "switch") || source.Cloth && searches == 1 && rows == 1, "首次选择或切换商品时只应单击一次目标行");
            }
            catch (InvalidOperationException) when (mode == "session" && refreshes == 1 && bought == 0) { }
        }
    }
#endif

    internal static async Task AuctionQuoteAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true, SellsGoods = false };
        var item = Item("重毛皮", ItemQuality.Common, 9) with { Quantity = 6 };
        var source = new AuctionSource(npc, [item], point) { Open = true, Selling = true };
        using var provider = new WowSkillSnapshotProvider(source, new InMemoryAppLogger());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var opened = await provider.ReadAuctionWindowAsync(source.Session, timeout.Token);
        var draft = new AuctionDraft(item.Bag, item.Slot, null, 6978, AuctionSource.Post, true);
        Check(draft.MatchesPrice(item, 6, 1163) && !draft.MatchesPrice(item, 3, 2326) &&
            !draft.MatchesPrice(item, 6, 1162) && !(draft with { Post = default }).MatchesPrice(item, 6, 1163),
            "需要指定价时单价、默认数量和可用按钮缺一不可");
        var reads = 0;
        source.Quote = () => ++reads switch
        {
            1 => draft,
            2 => draft with { TotalPrice = 6972 },
            3 => throw new IOException("表单总价暂时不可读"),
            _ => draft
        };
        var confirmed = await provider.ConfirmAuctionQuoteAsync(opened!, item, 6, 1163, timeout.Token);
        Check(confirmed == draft && reads >= 5, "金额变化后必须重新取得两份匹配的正式发布");
        source.Quote = () => draft with { Slot = item.Slot + 1 };
        Check(await provider.ConfirmAuctionQuoteAsync(opened!, item, 6, 1163, timeout.Token) is null,
            "登记格位变化不能确认原单");
    }

    internal static async Task DiscountListingAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
        var item = Item("皮革", ItemQuality.Common, 2) with { EntryId = 8170, Quantity = 20 };
        var fields = new ScanSellFields(new(235, 150, 20, 20), new(265, 150, 20, 20), new(295, 150, 20, 20),
            default, default, false, new(230, 180, 20, 20));
        var sample = new ScanListingUi(null!, new(item.Bag, item.Slot, null, 0, AuctionSource.Post, true),
            new(item.EntryId, 10, 1, 1, [10000]), fields);
        for (int percent = 80; percent <= 100; percent++)
            Check(sample.DiscountedPrice(item, percent) == percent * 100, "折扣每档相差百分之一");
        foreach (var bad in new[] { sample.Offer! with { First = 2 }, sample.Offer! with { Prices = [20, 19] },
            sample.Offer! with { EntryId = 1 }, sample.Offer! with { Prices = [0] }, sample.Offer! with { Prices = [] } })
            Check((sample with { Offer = bad }).DiscountedPrice(item, 99) is null, "错误报价不能定价");
        Check((sample with { Offer = sample.Offer! with { Prices = [1] } }).DiscountedPrice(item, 80) == 1, "最低一铜");
        foreach (var scenario in new[] { "ok", "none", "changed", "disabled", "quantity", "single" })
        {
            var single = scenario == "single";
            var stock = item with { Quantity = single ? 1u : 20u };
            var source = new AuctionSource(npc, [stock], point) { Selling = true };
            var input = new Input(source);
            var rules = new BagFilterSettings { AllAuction = true, CommonPercent = 90 };
            var submitted = 0;
            var removed = 0;
            var active = -1;
            int[] amounts = [0, 0, 0];
            source.Listing = () =>
            {
                var moved = AuctionSource.Post.Contains(source.Cursor);
                var offer = scenario == "none" ? new ScanOffer(8170, 0, 0, 0, []) :
                    new ScanOffer(8170, 1, 1, 1, [scenario == "changed" && moved ? 10000 : 12346]);
                return new(null!, source.Draft, offer, fields);
            };
            input.HandleKey = key =>
            {
                if (key == "F") { source.Open = true; return true; }
                Check(active >= 0, "未选中价格框");
                amounts[active] = key == "Ctrl+A" ? 0 : amounts[active] * 10 + int.Parse(key[1..]);
                source.Draft = source.Draft! with { TotalPrice = (amounts[0] * 10000L + amounts[1] * 100 + amounts[2]) *
                    (scenario == "quantity" ? 19 : stock.Quantity) };
                return true;
            };
            input.HandleOutsideMerchantClick = button =>
            {
                var at = source.Cursor;
                if (AuctionSource.CloseHit.Contains(at)) { source.Open = false; return; }
                if (button == InputMouseButton.Right && fields.Remove.Contains(at)) { source.Draft = null; removed++; return; }
                if (button == InputMouseButton.Right)
                {
                    source.Draft = new(stock.Bag, stock.Slot, null, 0, AuctionSource.Post, !single);
                    return;
                }
                if (fields.Gold.Contains(at)) active = 0;
                else if (fields.Silver.Contains(at)) active = 1;
                else if (fields.Copper.Contains(at)) active = 2;
                else
                {
                    Check(AuctionSource.Post.Contains(at) && amounts.SequenceEqual([1, 11, 11]) &&
                        source.Draft?.TotalPrice == 11111L * stock.Quantity, "按最低单价打折取整并核对总价");
                    submitted++;
                    source.Bags = [];
                    source.Draft = null;
                }
            };
            using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance)
            {
                ReadBagRules = _ => scenario == "disabled" && AuctionSource.Post.Contains(source.Cursor) ?
                    rules with { AllAuction = false } : rules
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var result = await new DmaAuctionListing(provider, input).ListAsync(source.World, npc, rules, deadline.Token);
            Check(scenario switch
            {
                "ok" or "single" => submitted == 1 && result.Listed == 1 && result.Quantity == stock.Quantity,
                "none" => removed == 1 && result.WindowClosed == true && submitted == 0,
                _ => submitted == 0 && result.Listed == 0 && result.Failure != null
            }, $"折扣上架场景 {scenario}，提交 {submitted}，撤下 {removed}，结果 {result}");
        }
    }

    internal static async Task AllAuctionAsync()
    {
        var rules = new BagFilterSettings { AllAuction = true, PoorPercent = 80, CommonPercent = 92,
            UncommonPercent = 99, Keep = ["保留"], Discard = ["丢弃"], Sell = ["出售"], Auction = ["集合", "手动"],
            AuctionPriceModes = new Dictionary<string, AuctionPriceMode> { ["手动"] = AuctionPriceMode.Manual } }.Normalize();
        Check(rules.CanAutoDiscardPoor(5) && !rules.CanAutoDiscardPoor(3) &&
            !(rules with { AutoDiscardPoor = false }).CanAutoDiscardPoor(5),
            "全拍卖应保留自动丢灰的等级和独立开关");
        var shared = (new AccountAutomationSettings { Maintenance = new() { BagFilter = rules } }).WithLists(new() { Keep = ["共享"] });
        Check(shared.Maintenance.BagFilter is { AllAuction: true, PoorPercent: 80, CommonPercent: 92, UncommonPercent: 99 },
            "共享名单不覆盖账号模式和折扣");
        var gray = Item("出售", ItemQuality.Poor, 1);
        Check(!rules.CanSell(gray) && rules.DiscountPercent(gray) == 80 &&
            rules.DiscountPercent(gray with { Quality = ItemQuality.Common }) == 92 &&
            rules.DiscountPercent(gray with { Quality = ItemQuality.Uncommon }) == 99, "品质折扣和商人互斥");
        foreach (var name in new[] { "保留", "丢弃", "手动" })
            Check(!rules.CanAuctionAtLowestPrice(gray with { Name = name }), "保留、丢弃、手动定价不参与自动拍卖");
        var listed = gray with { Name = "集合" };
        Check(rules.CanAuctionAtLowestPrice(listed) && rules.DiscountPercent(listed) is null &&
            !rules.CanAuctionAtLowestPrice(gray with { Quality = null }) &&
            !rules.CanAuctionAtLowestPrice(gray with { Name = "稀有", Quality = ItemQuality.Rare }), "集合优先，未知品质不自动定价");
        var (npc, source, input) = ServiceFixture();
        source.HasJunk = true;
        source.Bags = [gray with { HasNoVendorValue = false }];
        var setup = new MaintenanceSettings { CleanupNpc = npc with { CanRepair = false }, BagFilter = rules };
        Check(DmaMerchantSale.ManualStops(setup, false).Length == 0, "无修理和补给任务时直接拍卖");
        var combined = setup with { RepairNpc = npc with { CanRepair = true }, ArrowNpc = npc };
        Check(DmaMerchantSale.ManualStops(combined, true) is [{ Services: MerchantServices.Repair | MerchantServices.Arrows }],
            "修理和弹药合并，排除出售");
        var separate = combined with { ArrowNpc = new CleanupNpcBinding(999, "补给", 1) };
        Check(DmaMerchantSale.ManualStops(separate, true) is [{ Services: MerchantServices.Repair }, { Services: MerchantServices.Arrows }],
            "不同商人分开执行");
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var result = await DmaMerchantSale.SellAsync(new() { CleanupNpc = npc, BagFilter = rules }, provider,
            input, NoOpAppLogger.Instance, stop.Token);
        Check(result.Repair == RepairOutcome.Repaired && result.Sold.Length == 0 && result.ArrowPurchases == 1 &&
            input.Actions.SequenceEqual(["repair", "buy:2512"]), "同一商人应只修理、补箭，不能卖灰或单卖");
        using var live = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance) { ReadBagRules = _ => rules };
        source.Popup = true;
        source.Cursor = new(160, 75);
        var prompt = (await live.ReadJunkWindowAsync(stop.Token))!;
        var clicks = 0;
        Check(await live.TrySellJunkAsync(prompt, Source.YesHit, _ => { clicks++; return Task.CompletedTask; }, stop.Token) is null &&
            clicks == 0, "切换为全拍卖后不允许确认卖灰");
        var attempts = new List<string>();
        var mixed = await DmaAuctionListing.RunQueueAsync(new([listed, gray, gray with { Name = "保留" }]), rules, (next, _) =>
        {
            attempts.Add(next.Name!);
            return Task.FromResult(next.Name == "集合" ? new AuctionItemResult(null, false, null, Skipped: true) :
                new AuctionItemResult(new(null, next.Quantity), true, null));
        }, stop.Token);
        Check(attempts.SequenceEqual(["集合", "出售"]) && mixed.Listed == 1 && mixed.Candidates == 1, "跳过后继续处理下一件");
        attempts.Clear();
        var pending = await DmaAuctionListing.RunQueueAsync(new([gray, listed]), rules, (next, _) =>
        {
            attempts.Add(next.Name!);
            return Task.FromResult(new AuctionItemResult(null, true, "未确认"));
        }, stop.Token);
        Check(attempts.Count == 1 && pending.Pending == gray && pending.Listed == 0, "未确认不可重发或处理下一件");
    }

    internal static async Task AuctionDepartureInventoryAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true, SellsGoods = false };
        var source = new AuctionSource(npc, [Item("中皮", ItemQuality.Common, 2)], point);
        var rules = new BagFilterSettings { Auction = ["中皮"] }.Normalize();
        var current = rules;
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance) { ReadBagRules = _ => current };
        var input = new Input(source);
        var game = new DmaHuntSession(provider, input, input);
        using var stop = new CancellationTokenSource(3000);
        Task<bool> CheckBag() => AuctionDeparture.CanVisitAsync(game, source.Session, rules, NoOpAppLogger.Instance, stop.Token);
        Check(await CheckBag(), "有符合规则的物品才出发");
        current = new BagFilterSettings { AllAuction = true };
        Check(await CheckBag(), "全拍卖空集合也可从背包品质判断出发");
        current = new BagFilterSettings { Keep = ["中皮"], Auction = ["中皮"] }.Normalize();
        Check(!await CheckBag(), "实时保留规则优先");
        current = rules;
        source.Bags = [];
        Check(!await CheckBag() && input.Keys.Count == 0 && input.Clicks == 0, "不能复用清包前快照或发送输入");
        var oldSession = source.Session;
        source.Bags = [Item("中皮", ItemQuality.Common, 2)];
        source.Session = oldSession with { Player = Guid.NewGuid() };
        Check(!await AuctionDeparture.CanVisitAsync(game, oldSession, rules, NoOpAppLogger.Instance, stop.Token),
            "不能使用换角后的背包出发");
    }

    internal static async Task ManualAuctionInputAsync(bool blockOnRecheck, string? bagReadFails = null, bool changePriceOnRecheck = false,
        bool slowNatural = false, bool stallFirstMove = false)
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true, SellsGoods = false };
        BagItem[] items = bagReadFails == "close" ? [] : [Item("中皮", ItemQuality.Common, 2), Item("重皮", ItemQuality.Common, 3)];
        var filter = new BagFilterSettings { Auction = ["中皮", "重皮"] }.Normalize();
        var source = new AuctionSource(npc, items, point) { FailBagReadWithDraft = bagReadFails == "draft" };
        source.SlowWindow = slowNatural;
        source.StallFirstMove = stallFirstMove;
        List<string> events = [];
        var input = new Input(source)
        {
            HandleKey = key =>
            {
                if (key != "F") return false;
                events.Add("F");
                source.Open = true;
                return true;
            },
            HandleOutsideMerchantClick = button =>
            {
                if (AuctionSource.CloseHit.Contains(source.Cursor))
                {
                    Check(button == InputMouseButton.Left && source.Draft is null && source.Bags.Length == 0,
                        "全部上架确认后才能左键点击拍卖窗口的右上角关闭按钮。");
                    events.Add("close");
                    source.Open = false;
                }
                else if (AuctionSource.Tab.Contains(source.Cursor))
                {
                    Check(button == InputMouseButton.Left, "出售标签使用左键。");
                    source.Selling = true;
                    events.Add("tab");
                }
                else if (source.Draft is { } draft && draft.Post.Contains(source.Cursor))
                {
                    Check(button == InputMouseButton.Left && !source.AuctionPopup, "创建拍卖使用左键且不得点击被遮挡的按钮。");
                    events.Add($"post:{draft.Slot}");
                    source.Draft = null;
                    source.Bags = source.Bags.Where(item => item.Slot != draft.Slot).ToArray();
                    if (bagReadFails == "post-late" && source.Bags.Length == 1)
                    {
                        var postedAt = DateTimeOffset.UtcNow;
                        source.FailSaleConfirmation = () => DateTimeOffset.UtcNow - postedAt < TimeSpan.FromSeconds(3.4);
                    }
                    if (bagReadFails == "post-resume") source.FailSaleConfirmation = () => true;
                }
                else
                {
                    Check(button == InputMouseButton.Right && source.Selling && source.Draft is null, "拍卖行从背包右键登记。");
                    var item = source.Bags.Single(item => Source.Hit(item.Slot).Contains(source.Cursor));
                    events.Add($"register:{item.Slot}");
                    source.Draft = new(item.Bag, item.Slot, item.Slot == 2 ? 900 : null, 900 * item.Quantity, AuctionSource.Post);
                    source.FailPostProbe = true;
                }
            }
        };
        if (bagReadFails == "resume-draft")
        {
            source.Open = source.Selling = true;
            source.Draft = new(items[0].Bag, items[0].Slot, null, null, AuctionSource.Post);
        }
        if (changePriceOnRecheck) source.FailPriceRead = true;
        source.BlockPostOnProbe = blockOnRecheck;
        source.ChangePriceOnProbe = changePriceOnRecheck;
        var logger = new InMemoryAppLogger();
        using var scratch = new TradeScratch();
        if (bagReadFails == "resume-draft") scratch.Store.Save(WowSkillSnapshotProvider.DraftKey(source.Session), items[0]);
        using var snapshots = new WowSkillSnapshotProvider(source, logger) { TradeStore = scratch.Store };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(slowNatural || bagReadFails is "post-late" or "post-resume" ? 22 : 5));
        var mode = slowNatural ? PointMouseMovementMode.Natural : PointMouseMovementMode.Standard;
        var listing = await new DmaAuctionListing(snapshots, input, logger, mode).ListAsync(source.World, npc, filter, deadline.Token,
            keepTrading: bagReadFails is "post-resume" or "resume-draft" ? _ => Task.FromResult(true) : null,
            onOpened: _ => source.FailBagRead = source.FailPriceRead = bagReadFails == "close");
        if (bagReadFails == "resume-draft")
        {
            Check(events.SequenceEqual(["post:2", "register:3", "post:3", "close"]) && listing.Listed == 2,
                "续接待登记草稿，不能再次登记或漏掉余货");
            return;
        }
        var firstSlot = events.Contains("register:3") && events.IndexOf("register:3") == 2 ? 3 : 2;
        var nextSlot = 5 - firstSlot;
        if (bagReadFails == "post-resume")
        {
            Check(listing.Pending?.Slot == firstSlot && listing.Listed == 0 && events.SequenceEqual(["F", "tab", $"register:{firstSlot}", $"post:{firstSlot}"]) && source.Open,
                "确认时限用尽后仍保留已扣库存的原单，不提交下一单也不关窗。");
            var game = new DmaHuntSession(snapshots, input, input);
            Check(!await game.TryConfirmPendingAuctionAsync(source.World, deadline.Token), "结果读取未恢复时不能解锁关窗。");
            await snapshots.ResetGameSessionAsync(deadline.Token);
            await snapshots.ReadWorldAsync(deadline.Token);
            Check(snapshots.HasPendingTrade(), "同一后台重新取得会话时也必须先恢复未确认上架。");
            var held = await new DmaAuctionListing(snapshots, input, logger, game: game)
                .ListAsync(source.World, npc, filter, deadline.Token);
            Check(held.Pending?.Slot == firstSlot && input.Keys.SequenceEqual(["F"]) && input.Text.Count == 0 &&
                events.SequenceEqual(["F", "tab", $"register:{firstSlot}", $"post:{firstSlot}"]), "原单待确认时不能重载、重开或重发。");
            using var resumed = new WowSkillSnapshotProvider(source, logger) { TradeStore = scratch.Store };
            await resumed.ReadWorldAsync(deadline.Token);
            Check(!await resumed.ReconcileTradeAsync(source.Session, deadline.Token) && resumed.HasPendingTrade(),
                "重启后仍缺提交结果时不能再次上架");
            var restarted = new DmaHuntSession(resumed, input, input);
            using (var startup = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                await restarted.ReconcileTradeOnStartAsync(_ => Task.CompletedTask, startup.Token);
            Check(resumed.HasPendingTrade() && !resumed.HasActiveTrade() && events.Count(e => e.StartsWith("post:")) == 1,
                "上架结果未确认时应能进入挂机，不重复提交。");
            source.Open = source.Selling = false;
            source.FailSellState = true;
            using var manualCopy = new TradeScratch();
            scratch.CopyTo(manualCopy);
            var manualStore = manualCopy.Store;
            var key = $"trade-{source.Session.Player:N}";
            manualStore.Begin(recovery: false, scheduled: true);
            Check(!manualStore.PredatesManualStart(key), "定时启动不应清理待确认的旧拍卖。");
            manualStore.Begin(recovery: false);
            var confirmed = 0;
            using var manual = new WowSkillSnapshotProvider(source, logger) { TradeStore = manualStore };
            manual.TradeConfirmed += () => confirmed++;
            await manual.ReadWorldAsync(deadline.Token);
            Check(!await manual.ReconcileTradeAsync(source.Session, deadline.Token) && manual.HasPendingTrade(),
                "手动重启后库存短读仍要保护原单。");
            source.FailSaleConfirmation = null;
            var recoveryStore = scratch.Store;
            recoveryStore.Begin(recovery: true);
            using var automatic = new WowSkillSnapshotProvider(source, logger) { TradeStore = recoveryStore };
            await automatic.ReadWorldAsync(deadline.Token);
            Check(!await automatic.ReconcileTradeAsync(source.Session, deadline.Token) && automatic.HasPendingTrade(),
                "自动恢复不能跳过草稿确认。");
            var deducted = source.Bags;
            source.Bags = items;
            Check(!await manual.ReconcileTradeAsync(source.Session, deadline.Token) && manual.HasPendingTrade(),
                "手动重启时库存未扣减不能丢弃原单。");
            source.Bags = deducted;
            Check(await manual.ReconcileTradeAsync(source.Session, deadline.Token) && !manual.HasPendingTrade() &&
                manual.RegisteredItem(source.Session) is null && confirmed == 0 && !manualStore.PredatesManualStart(key) &&
                manualStore.Read<object>(key) is null && events.Count(e => e.StartsWith("post:")) == 1,
                "手动重启后已扣库存的旧单应解除整备阻塞并清掉旧草稿，不再发键。");
            source.Open = source.Selling = true;
            source.FailSellState = false;
            source.FailSaleConfirmation = null;
            Check(await resumed.ReconcileTradeAsync(source.Session, deadline.Token) && !resumed.HasPendingTrade(),
                "重建进程后应复核原单");
            using var next = new WowSkillSnapshotProvider(source, logger) { TradeStore = scratch.Store };
            Check(await next.ReconcileTradeAsync(source.Session, deadline.Token), "确认后不应再恢复原单");
            Check(await game.TryConfirmPendingAuctionAsync(source.World, deadline.Token) &&
                snapshots.PendingAuctionItem(source.Session) is null && events.Count(e => e.StartsWith("post:")) == 1,
                "在下一轮用同一 Provider 核对原单并清除待确认，不重新提交。");
            return;
        }
        Check(source.UnrelatedReads == 0, "关窗及确认登记不得尝试读取当前步骤不需要的字段。");
        if (bagReadFails == "close")
        {
            Check(events.SequenceEqual(["F", "close"]) && !source.Open &&
                listing is { Candidates: 0, Pending: null, Failure: null, WindowClosed: true },
                "拍卖窗口和关闭按钮正常时，背包控件及报价持续短读不应阻止关闭窗口。");
            return;
        }
        var expectCancelled = blockOnRecheck;
        if (stallFirstMove)
            Check(logger.Entries.Count(e => e.EventName == "maintenance.auction.pointer_retry") == 1,
                $"首次移动超时后应重新核对拍卖窗口并只补一次移动。失败 {listing.Failure}，操作 {string.Join(",", events)}，" +
                string.Join(", ", logger.Entries.Where(e => e.EventName == "mouse.move")
                    .Select(e => $"{e.Fields["stage"]}/{e.Fields["outcome"]}")));
        if (slowNatural)
            foreach (var entry in logger.Entries.Where(e => e.EventName == "mouse.move"))
                Console.WriteLine(string.Join(" ", entry.Fields!.Where(f => f.Key is "plannedMs" or "elapsedMs" or
                    "lastX" or "lastY" or "stage" or "outcome" or "corrections").Select(f => $"{f.Key}={f.Value}")));
        Check(source.Faults == (expectCancelled ? 1 : 2),
            $"创建前的短读应在 Provider 内重试。次数 {source.Faults}，操作 {string.Join(",", events)}，失败 {listing.Failure}");
        Check(expectCancelled
            ? events.SequenceEqual(["F", "tab", $"register:{firstSlot}"]) && source.Open && listing is { Listed: 0, Pending: null, Failure.Length: > 0, WindowClosed: null }
            : events.SequenceEqual(["F", "tab", $"register:{firstSlot}", $"post:{firstSlot}", $"register:{nextSlot}", $"post:{nextSlot}", "close"]) && !source.Open &&
                listing is { Listed: 2, Candidates: 2, Quantity: 2, Pending: null, Failure: null, WindowClosed: true },
            "全部上架确认后点击关闭并核实窗口状态，遇到遮挡保留现场，最低价不等待价格。");
        if (bagReadFails == "post-late")
        {
            var submitted = logger.Entries.First(entry => entry.EventName == "maintenance.auction.submitted");
            Check(logger.Entries.Any(entry => entry.EventName == "maintenance.auction.confirmation_waiting" &&
                Equals(entry.Fields["submittedVersion"], submitted.Fields["submittedVersion"])), "到账等待应该按原上架单记录提交版本。");
        }
    }

    internal static async Task AuctionOpeningRetriesAsync(string scenario)
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
        var source = new AuctionSource(npc, [], point) { FailFriendlyBinding = true };
        var interactions = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var input = new Input(source)
        {
            HandleKey = key =>
            {
                if (key == "F")
                {
                    interactions++;
                    if (scenario == "opens" && interactions == 3) source.Open = true;
                    if (scenario == "blocked") source.AuctionPopup = true;
                    if (scenario == "cancelled") deadline.Cancel();
                }
                else if (key == "W" && scenario == "late") source.Open = true;
                return true;
            }
        };
        using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        AuctionWindowUi? opened = null;
        var stopped = false;
        try { opened = await new DmaAuctionListing(snapshots, input).OpenAsync(source.World, npc, deadline.Token); }
        catch (InvalidOperationException) when (scenario is "exhausted" or "blocked") { stopped = true; }
        catch (OperationCanceledException) when (scenario == "cancelled") { stopped = true; }

        string[] expected = scenario switch
        {
            "opens" => ["F", "W", "F", "W", "F"],
            "late" => ["F", "W"],
            "exhausted" => ["F", "W", "F", "W", "F", "W", "F", "W", "F", "W", "F"],
            _ => ["F"]
        };
        Check(input.Keys.SequenceEqual(expected) && source.FriendlyBindingReads == 0,
            $"拍卖行开窗应直接按固定 F：{string.Join(", ", input.Keys)}。");
        Check(scenario is "opens" or "late" ? opened is { Window.IsEmpty: false } : stopped,
            "已确认开窗则结束重试，达到上限、遇阻挡或取消则结束本次开窗。");
    }

    internal static void AuctionBagSlotOverlap()
    {
        var auction = new Rectangle(34, 84, 750, 505);
        var bagSlot = new Rectangle(780, 425, 34, 34);
        var target = WowRecoveryUi.AuctionBagHit(bagSlot, auction);
        Check(target == new Rectangle(784, 425, 30, 34) && !auction.IntersectsWith(target),
            "拍卖行压住背包格左边时，移动到仍可右键点击的区域。");
        Check(WowRecoveryUi.AuctionBagHit(new(770, 425, 20, 34), auction).IsEmpty &&
            WowRecoveryUi.AuctionBagHit(new(740, 425, 34, 34), auction).IsEmpty,
            "拍卖行只露出过窄的一条或完全遮挡时不得点背包格。");
    }

    internal static void AuctionCloseButtonOverlap()
    {
        var window = new Rectangle(34, 84, 750, 505);
        Check(WowRecoveryUi.AuctionCloseHit(window, new(758, 82, 26, 26)) == new Rectangle(758, 84, 26, 24) &&
            WowRecoveryUi.AuctionCloseHit(window, new(758, 58, 26, 26)).IsEmpty,
            "右上角关闭按钮部分超出窗口边沿时点击重叠区域，完全在窗口外时禁止点击。");
    }

    internal static async Task AuctionRecoveryAsync(string scenario)
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(8673, "拍卖师", 1) { Position = point, CanAuction = true };
        var filter = new BagFilterSettings { Auction = ["重皮"] }.Normalize();
        var first = Item("重皮", ItemQuality.Common, 2);
        var second = Item("重皮", ItemQuality.Common, 3) with { Quantity = 4 };
        var source = new AuctionSource(npc, [first, second], point with { X = 4 }) { BagsOpen = false };
        source.World = source.World with { OnTaxi = false };
        if (scenario == "late") source.Bags = [first, second with { Name = null }];
        var logger = new InMemoryAppLogger();
        using var snapshots = new WowSkillSnapshotProvider(source, logger);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(scenario == "inventory" ? 55 : 35));
        var token = deadline.Token;
        var input = new Input(source);
        var rejects = 0;
        var posts = new List<int>();
        var reloads = 0;
        if (scenario == "stale")
        {
            source.Open = source.Selling = true;
            await snapshots.ReadAuctionSellTabAsync(source.Session, token);
            await snapshots.ReadAuctionBagAsync(source.Session, new(0, 2), token);
            source.Open = source.Selling = false;
            source.FailSellTab = true;
        }
        source.ReloadBlocked = scenario == "unsafe";
        source.FailAuctionWindow = scenario == "preopen";
        source.RecheckSlot = item =>
        {
            if (posts.Count == 0 || !Source.Hit(item.Slot).Contains(source.Cursor) ||
                scenario is "preopen" or "stale" or "late" or "inventory") return true;
            if (scenario == "missing") source.Bags = [];
            if (scenario == "cancel") deadline.Cancel();
            if (scenario == "transient" && rejects >= 2 || scenario != "limit" && reloads != 0) return true;
            rejects++;
            return false;
        };
        input.HandleKey = key =>
        {
            if (key == "F") source.Open = source.BagsOpen = true;
            if (key == "Enter")
            {
                source.ChatOpen = !source.ChatOpen;
                if (!source.ChatOpen)
                {
                    Check(input.Text.SequenceEqual(["/reload"]), "只允许提交一次重载。");
                    reloads++;
                    source.UiGeneration++;
                    source.Open = source.BagsOpen = source.Selling = source.FailAuctionWindow = source.FailSellTab = false;
                    if (scenario == "reopen") source.Bags = [source.Bags.Single() with { Slot = 4 }];
                    if (scenario == "session") source.Session = source.Session with { Player = Guid.NewGuid() };
                }
            }
            return true;
        };
        input.HandleOutsideMerchantClick = button =>
        {
            if (!source.Open) return;
            if (AuctionSource.Tab.Contains(source.Cursor)) source.Selling = true;
            else if (AuctionSource.CloseHit.Contains(source.Cursor)) source.Open = false;
            else if (button == InputMouseButton.Right)
            {
                Check(source.Selling && source.Draft is null, "不能重复登记或在错误的页签右键。");
                var item = source.Bags.Single(i => Source.Hit(i.Slot).Contains(source.Cursor));
                source.Draft = new(item.Bag, item.Slot, 900, 900 * item.Quantity, AuctionSource.Post, Commodity: true);
            }
            else
            {
                var draft = source.Draft!;
                Check(draft.Post.Contains(source.Cursor), "只点击当前草稿的创建按钮。");
                if (posts.Count == 0 && draft.Slot == second.Slot) (first, second) = (second, first);
                posts.Add(draft.Slot);
                source.Bags = source.Bags.Where(i => i.Slot != draft.Slot).ToArray();
                if (scenario == "late" && draft.Slot == first.Slot)
                {
                    source.Bags = [second];
                    source.AlsoInInventory = first;
                }
                source.Draft = null;
            }
        };
        var game = new DmaHuntSession(snapshots, input, input, logger: logger);
        AuctionListingResult result;
        try
        {
            if (scenario == "inventory")
            {
                source.FailUnrelatedInventoryAfterSale = () => logger.Entries.Count(e => e.EventName == "maintenance.trade.read_retry") < 3;
                AuctionListingResult? completed = null;
                await snapshots.RunHuntStepAsync(async ct =>
                    completed = await game.ServiceAuctionAsync(source.World, npc, filter, _ => Task.FromResult(true), ct), token);
                result = completed!;
                Check(logger.Entries.Count(e => e.EventName == "maintenance.trade.read_retry") == 3, "应重试三次拍卖背包读取。");
            }
            else result = await game.ServiceAuctionAsync(source.World, npc, filter, _ => Task.FromResult(true), token);
        }
        catch (OperationCanceledException) when (scenario == "cancel" && rejects == 1 && token.IsCancellationRequested)
        {
            Check(input.Keys.SequenceEqual(["F"]) && posts.SequenceEqual([first.Slot]), "停止后没有额外输入。");
            return;
        }
        Check(scenario != "cancel", "取消应传播到调用方。");
        var expectedReloads = scenario is "reopen" or "limit" or "preopen" or "stale" or "session" ? 1 : 0;
        Check(reloads == expectedReloads && input.Keys.Count(key => key == "F") ==
            (scenario is "preopen" or "session" ? 1 : 1 + expectedReloads), $"重载及 F 次数错误，{string.Join(",", input.Keys)}，{result}。");
        if (scenario is "limit" or "unsafe" or "missing" or "session")
            Check(posts.SequenceEqual([first.Slot]) && result is { Listed: 1, Pending: null } && result.Quantity == first.Quantity, "保留已确认进度且不提交异常格。");
        else
            Check(posts.SequenceEqual([first.Slot, scenario == "reopen" ? 4 : second.Slot]) &&
                result is { Listed: 2, Candidates: 2, Quantity: 5, Pending: null, Failure: null, WindowClosed: true },
                $"登记失败后没有按实际背包继续或存在重复提交。{result}");
        if (scenario == "transient") Check(rejects == 2, "允许两次本地补试。");
    }

    private sealed class TradeScratch : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
        internal Wow.Infrastructure.Config.WorkerWorkflowStore Store => new(_dir.FullName);
        internal void CopyTo(TradeScratch copy)
        {
            foreach (var file in _dir.GetFiles("workflow-*.json"))
                file.CopyTo(Path.Combine(copy._dir.FullName, file.Name));
        }
        public void Dispose() => _dir.Delete(true);
    }

    private sealed class AuctionSource(CleanupNpcBinding npc, BagItem[] items, HuntRoutePoint point)
        : HearthstoneMaintenanceSource(npc, items, point), IWowAuctionObservationSource, IWowUiReloadObservationSource, IWowPanelSource,
#if WOW_LOCAL_AUCTION
          ICommoditySource, IAuctionBrowseSource,
#endif
          IWowCampNpcObservationSource
    {
        public SkillObservation<MapWindow> ObserveMapWindow(SkillGameSession session) => new(new(session, false), true);
        public SkillObservation<HuntPanels> ObservePanels(SkillGameSession session, CancellationToken token) =>
            new(new(session, false, BagsOpen, Open || AuctionPopup, "Shift+B"), true);

        internal Func<BagItem, bool>? RecheckSlot;
        public SkillObservation<CampNpcSurvey> ObserveCampNpcs(SkillGameSession session, CancellationToken token) =>
            new(new(session, [new(Guid.NewGuid(), 8673, "拍卖师", session.Map, new(5, 5, 5), CampNpcServices.Auction)]), true);
        internal Func<ScanListingUi>? Listing;
        public SkillObservation<ScanListingUi> ObserveScanListing(SkillGameSession session) =>
            new(Listing!() with { View = Window(session) }, true);
#if WOW_LOCAL_AUCTION
        internal Func<SkillGameSession, PluginReport>? PluginRead;
        public SkillObservation<PluginReport> ObservePluginReport(SkillGameSession session) => new(PluginRead!(session), true);
        internal Func<AuctionBrowseUi>? Results;
        internal bool Category, Cloth;
        internal Func<CommodityQuote>? Commodity;
        public SkillObservation<AuctionQuoteUi> ObserveCommodity(SkillGameSession session) =>
            new(new(Window(session), Commodity!()), true);
        public SkillObservation<AuctionScrollUi> ObserveAuctionScroll(SkillGameSession session)
        {
            var page = Results?.Invoke();
            return new(new(Window(session), new(210, 155, 275, 230), page?.Results ?? 0, page?.First ?? 0), true);
        }
        public SkillObservation<AuctionBrowseUi> ObserveBrowse(SkillGameSession session, BrowseMode mode)
        {
            var resultsOnly = mode != BrowseMode.Controls;
            return resultsOnly && Results is not null ? new(Results(), true) :
            new(new(Window(session),
                resultsOnly ? [] : [new("杂货", new(230, 110, 50, 20), Category), new("布料", new(230, 130, 50, 20), Cloth)],
                new(270, 150, 50, 20), resultsOnly ? [new(mode == BrowseMode.Ids ? "" : "魔纹布", new(260, 200, 80, 20), false, 4338)] : []), true);
        }
#endif
        internal bool FailAuctionWindow, FailSellTab, FailSellState, ChatOpen;
        internal bool ReloadBlocked;
        internal ulong UiGeneration = 1;
        public SkillObservation<GameUiReloadState> ObserveUiReload(SkillGameSession session, CancellationToken token) =>
            new(new(session, (UiGeneration, 1), ReloadBlocked, ChatOpen ? 123UL : 0), true);
        internal static Rectangle Tab => new(280, 110, 30, 20);
        internal static Rectangle Post => new(280, 250, 45, 20);
        internal static Rectangle CloseHit => new(477, 106, 18, 18);
        internal bool Open;
        internal bool Selling;
        internal bool FailPostProbe;
        internal bool BlockPostOnProbe;
        internal Func<AuctionDraft>? Quote;
        internal bool ChangePriceOnProbe;
        internal bool AuctionPopup;
        internal bool FailBagRead;
        internal bool FailBagReadWithDraft;
        internal bool FailPriceRead;
        internal int UnrelatedReads;
        internal int Faults;
        internal AuctionDraft? Draft;

        private AuctionWindowUi Window(SkillGameSession session) =>
            new(session, new(Cursor, SlowWindow ? new(0, 0, 1280, 720) : new(0, 0, 800, 600)),
                Open ? new(200, 100, 300, 300) : Rectangle.Empty, AuctionPopup);

        internal bool SlowWindow;
        internal bool StallFirstMove, IgnoredMove;
        public override SkillObservation<EquipmentPointer> ObserveEquipmentPointer(SkillGameSession session, CancellationToken token) =>
            new(new(session, Window(session).Cursor), true);
        public SkillObservation<AuctionWindowUi> ObserveAuctionWindow(SkillGameSession session)
        {
            if (IgnoredMove) StallFirstMove = false;
            if (SlowWindow) Thread.Sleep(75);
            return FailAuctionWindow ? throw new IOException("拍卖主窗口短读") : new(Window(session), true);
        }

        public SkillObservation<AuctionSellTabUi> ObserveAuctionSellTab(SkillGameSession session) =>
            FailSellTab ? throw new IOException("拍卖出售页短读") : new(new(Window(session), Selling, Tab), true);

        public SkillObservation<AuctionSellState> ObserveAuctionSellState(SkillGameSession session) =>
            FailSellState ? throw new IOException("拍卖窗口已关闭，出售页短读") :
                new(new(Window(session), Selling, Draft is not null), true);

        public SkillObservation<AuctionCloseUi> ObserveAuctionClose(SkillGameSession session) =>
            new(new(Window(session), Draft is not null, Open ? CloseHit : Rectangle.Empty), true);

        public SkillObservation<AuctionBagUi> ObserveAuctionBag(SkillGameSession session, AuctionBagLocation location, CancellationToken token)
        {
            if (Open && (FailBagRead || FailBagReadWithDraft && Draft is not null))
            {
                UnrelatedReads++;
                throw new IOException("背包控件短读");
            }
            var item = Bags.SingleOrDefault(item => (item.Bag, item.Slot) == (location.Bag, location.Slot));
            MerchantBagSlot? slot = item is null || RecheckSlot?.Invoke(item) == false ? null :
                new(item.Bag, item.Slot, item.Quantity, Hit(item.Slot));
            return new(new(Window(session), location, Selling, Draft is not null, true, slot), true);
        }

        public SkillObservation<AuctionDraftUi> ObserveAuctionDraft(SkillGameSession session, bool withPrice)
        {
            if (withPrice && Quote is not null) return new(new(Window(session), Selling, Quote()), true);
            if (withPrice && FailPriceRead)
            {
                UnrelatedReads++;
                throw new IOException("拍卖报价短读");
            }
            if (FailPostProbe && Draft is { } draft && draft.Post.Contains(Cursor))
            {
                FailPostProbe = false;
                AuctionPopup = BlockPostOnProbe;
                if (ChangePriceOnProbe) Draft = draft with { MarketPrice = 1000, TotalPrice = 1000 };
                Faults++;
                throw new IOException("拍卖行按钮短读");
            }
            return new(new(Window(session), Selling, Draft), true);
        }
    }

    internal static async Task StarterArrowStockLimitAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(3158, "弓箭商人", 1) { Position = point };
        var cases = new (int Level, uint InQuiver, uint InBackpack, int Purchases)[]
        {
            (3, 0, 0, 3), (4, 400, 0, 1), (5, 500, 0, 0), (6, 600, 0, 0),
            (6, 200, 200, 1), (6, 400, 200, 0), (6, 800, 0, 0),
            (7, 600, 0, 3), (7, 400, 200, 4), (10, 0, 0, 6)
        };
        foreach (var (level, inQuiver, inBackpack, purchases) in cases)
        {
            var stacks = FullStacks(2512, (int)(inQuiver / QuiverArrowStock.StackSize)).ToList();
            if (inQuiver % QuiverArrowStock.StackSize is var partial and > 0) stacks.Add(new(2512, partial));
            var arrowsInBackpack = Item("劣质箭", ItemQuality.Common, 1) with { EntryId = 2512, Quantity = inBackpack };
            var source = new Source(npc, inBackpack == 0 ? [] : [arrowsInBackpack])
            {
                Quiver = Stock(6, 6 - stacks.Count, stacks.ToArray()), ArrowOffers = [(1, new(2512, 7, -1))], WalletCopper = 100
            };
            source.OpenMerchant();
            var input = new Input(source);
            using var snapshots = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
            var game = new DmaHuntSession(snapshots, input, input);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frame = new HuntWorld(source.Session, new(1, point, DateTimeOffset.UtcNow), HuntLife.Alive,
                new(Guid.Empty, 0, false, false), null, level);
            Check(await game.TryOpenMerchantAsync(frame, npc, deadline.Token), "确认当前商人窗口。");
            var result = await game.ServiceMerchantAsync(frame, npc, new(), MerchantServices.Arrows,
                _ => Task.FromResult(true), deadline.Token);
            Check(result.ArrowPurchases == purchases && input.Actions.Count == purchases &&
                result.Quiver?.Quantity == inQuiver + purchases * QuiverArrowStock.StackSize &&
                source.Bags.Sum(item => (long)item.Quantity) == inBackpack,
                $"{level} 级，箭袋 {inQuiver} 支，普通包 {inBackpack} 支时，应买 {purchases} 组并保留已有箭。");
        }
    }

    internal static async Task RadarMerchantPublicationAsync()
    {
        var point = new HuntRoutePoint(5, 5, 5);
        var npc = new CleanupNpcBinding(3490, "修理", 1) { Position = point, CanRepair = true, SellsGoods = false };
        var source = new Source(npc, []);
        var frame = new HuntWorld(source.Session, new(1, point, DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Guid.Empty, 0, false, false), null);
        var target = new MerchantInteraction(source.Session, true, point, Vendor(npc.EntryId), npc, null);
        var results = new List<CampNpc>();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, observeMerchant: results.Add);
        source.Interaction = target with { Session = source.Session with { Player = Guid.NewGuid() } };
        await provider.TryMerchantInteractionAsync(frame, npc, (_, _) => Task.FromResult(false), default);
        Check(results.Count == 0, "不同会话的商人不得写入地图");
        source.Interaction = target;
        await provider.TryMerchantInteractionAsync(frame, npc, (_, _) => Task.FromResult(false), default);
        Check(results.Single() == new CampNpc(target.Target, npc.EntryId, npc.Name, 1, point, CampNpcServices.Repair),
            "被动收录必须经过商人正式发布");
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
            new(Guid.Empty, 0, false, false), null);
        source.Interaction = new(source.Session, true, point, Vendor(npc.EntryId), npc, null);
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
            [0x2DE1180] = Convert.FromHexString("48391D590A4F057631488BC30F1F40004869C89800000048030D3A0A4F05E81DFCFFFF84C07506FF05430A4F05"),
            [0x2DE2673] = Convert.FromHexString("4885C074DE83780C0175D88B502885D274D1"),
            [0x2DE03CD] = Convert.FromHexString("458B66104C8BE848897C2478"),
            [0x2DE05CC] = Convert.FromHexString("498B0E0F57C04885C9"),
            [0x2DE0602] = Convert.FromHexString("418B46148986B4000000418B5618E86B7FBEFF"),
            [0xB4144C] = Convert.FromHexString("488B5D40F683580200000F0F954530")
        };
        WowMerchantLayout Resolve() => WowMerchantLayout.Resolve((rva, length) => signatures[rva].AsSpan(0, length).ToArray());
        Check(Resolve() == new WowMerchantLayout(0x82D1BD8, 0x258, 15), "按 71542 指令解析货物表和商人按钮状态。");
        signatures[0xB4144C][10] = 7;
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
        Check(offers.SequenceEqual([new(2512, 45, -1), new(2515, 45, 200), new(2516, 45, -1)]),
            "仅保留普通铜币价、购买单位 200、有库存的箭和轻弹丸。");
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

    internal static async Task RangedWeaponPublicationAsync()
    {
        var (_, source, _) = ServiceFixture();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = limit.Token;
        source.FailCarriedArrows = source.FailRangedWeapon = true;
        var pending = provider.ReadRangedWeaponAsync(token);
        Check(!pending.IsCompleted, "远程槽首次短读等待正式发布。");
        source.FailRangedWeapon = false;
        var gun = await pending;
        Check(gun.IsGun, "箭袋持续短读不影响远程槽发布。");
        source.FailRangedWeapon = true;
        await Task.Delay(550, token);
        Check(ReferenceEquals(gun, await provider.ReadRangedWeaponAsync(token)), "同会话短读保留已发布的远程装备。");
        source.FailRangedWeapon = false;
        source.RangedSubclass = 2;
        Check(!(await provider.ReadRangedWeaponAsync(token)).IsGun, "切回弓后恢复箭量判断。");
        source.Session = source.Session with { Player = Guid.NewGuid() };
        await provider.ReadQuiverArrowStockAsync(token);
        source.FailRangedWeapon = true;
        var next = provider.ReadRangedWeaponAsync(token);
        Check(!next.IsCompleted, "新角色等待自己的武器发布。");
        source.FailRangedWeapon = false;
        source.RangedSubclass = 3;
        var current = await next;
        Check(current.Session == source.Session && current.IsGun, "新角色读取自己的远程槽。");
    }

    internal static async Task CombatAmmoKeepsPublishedStockAsync()
    {
        var (_, source, _) = ServiceFixture();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = limit.Token;
        source.Quiver = new(1, 1);
        source.RangedSubclass = 2;
        var stocked = await provider.ReadCarriedArrowsAsync(token);
        Check((await provider.ReadCombatAmmoAsync(token)).HasArrows == true, "战斗可确认余箭");
        Check(stocked.HasArrows, "Publish the carried arrow count before using it in combat.");

        source.Quiver = new(0, 1, 1);
        source.FailCarriedArrows = true;
        Check(ReferenceEquals(stocked, await provider.ReadCarriedArrowsAsync(token)),
            "A short read retains the published count in the same session.");

        source.FailCarriedArrows = false;
        var empty = await provider.ReadCarriedArrowsAsync(token);
        Check(!empty.HasArrows && (await provider.ReadCombatAmmoAsync(token)).HasArrows == false,
            "A verified zero replaces the old count, including for combat.");
        source.Session = source.Session with { Player = Guid.NewGuid() };
        source.Quiver = new(1, 1);
        await provider.ReadQuiverArrowStockAsync(token);
        var next = await provider.ReadCombatAmmoAsync(token);
        Check(next.Session == source.Session && next.HasArrows == true, "A session change invalidates the previous combat count.");
    }

    private class Source(CleanupNpcBinding npc, BagItem[] bags) : IWowSkillObservationSource,
        IWowCleanupNpcObservationSource, IWowInventoryObservationSource, IWowMerchantObservationSource, IWowMerchantInteractionSource,
        IWowTransactionObservationSource,
        IWowWalletObservationSource, IWowCarriedArrowObservationSource
    {
        internal SkillGameSession Session = new(123, 0x10000, 0x20000, Guid.NewGuid(), 1);
        internal Guid Merchant;
        internal bool Popup;
        internal bool FailBag;
        internal Func<bool>? FailSaleConfirmation;
        internal Func<bool>? FailUnrelatedInventoryAfterSale;
        internal Func<bool>? FailUnrelatedDurabilityAfterRepair;
        internal Func<bool>? FailMerchantRead;
        internal Func<bool>? FailSlotRead;
        internal bool FailServices;
        internal bool FailCarriedArrows;
        internal bool FailQuiver;
        internal bool FailWallet;
        internal Action? AfterWalletRead { get; set; }
        internal bool FailRepair;
        internal Func<MerchantServices, bool>? FailControlRead;
        internal Func<bool>? FailRepairConfirmation;
        internal Func<bool>? FailQuiverConfirmation;
        internal bool HasJunk;
        internal static Rectangle YesHit => new(150, 65, 20, 20);
        internal static Rectangle JunkHit => new(110, 65, 20, 20);
        internal bool HasRepair;
        internal MerchantInteraction? Interaction;
        internal bool FailFriendlyBinding;
        internal int FriendlyBindingReads;
        internal int Page = 1;
        internal ItemDurability[] Gear = [];
        internal QuiverArrowStock Quiver = new(0);
        internal ulong WalletCopper = 10_000;
        internal bool BuyIntoBags;
        internal bool BagsOpen = true;
        internal Func<BagItem, uint>? SlotQuantity;
        internal (int Page, MerchantArrowOffer Offer)[] ArrowOffers = [];
        internal Point Cursor = new(20, 20);
        internal BagItem[] Bags = bags;
        internal BagItem? AlsoInInventory;
        internal bool LoseSessionWhenBagEmpties;
        public SkillGameSession? GetSession()
        {
            if (!LoseSessionWhenBagEmpties || Bags.Length != 0) return Session;
            LoseSessionWhenBagEmpties = false;
            return null;
        }
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SelectedCleanupNpc> ObserveCleanupNpc(SkillGameSession session, CancellationToken token) => new(new(npc), true);
        public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token) =>
            !FailBag && FailSaleConfirmation?.Invoke() != true && FailUnrelatedInventoryAfterSale?.Invoke() != true
                ? new(new(AlsoInInventory is { } extra ? [.. Bags, extra] : Bags), true) : throw new IOException("背包短读");
        public SkillObservation<CarriedItemState> ObserveCarriedItem(SkillGameSession session, Guid id, CancellationToken token) =>
            FailSaleConfirmation?.Invoke() != true ? new(new(session, id, Bags.SingleOrDefault(item => item.Id == id)), true) :
                throw new IOException("交易物品短读");
        public SkillObservation<RepairInventory> ObserveRepairResult(SkillGameSession session, IReadOnlySet<Guid> damaged,
            CancellationToken token) => FailRepairConfirmation?.Invoke() != true
                ? new(new(Gear.Where(item => damaged.Contains(item.Id)).ToArray()), true) : throw new IOException("待修装备耐久短读");
        public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) =>
            !FailQuiver && FailQuiverConfirmation?.Invoke() != true ? new(Quiver, true) : throw new IOException("箭袋短读");
        public SkillObservation<MerchantWallet> ObserveWallet(SkillGameSession session, CancellationToken token)
        {
            if (FailWallet) throw new IOException("钱包短读");
            var wallet = new MerchantWallet(session, WalletCopper);
            AfterWalletRead?.Invoke();
            return new(wallet, true);
        }
        internal bool FailRangedWeapon;
        internal uint RangedSubclass = 3;
        public SkillObservation<EquippedRangedWeapon> ObserveRangedWeapon(SkillGameSession session, CancellationToken token) =>
            !FailRangedWeapon ? new(new(session, 1, 2, RangedSubclass), true) : throw new IOException("远程槽短读");
        public SkillObservation<CombatAmmoState> ObserveCombatAmmo(SkillGameSession session, CancellationToken token)
        {
            var weapon = ObserveRangedWeapon(session, token).Value;
            return new(new(weapon, weapon.IsGun ? null : ObserveCarriedArrows(session, token).Value.HasArrows), true);
        }
        public SkillObservation<CarriedArrowStock> ObserveCarriedArrows(SkillGameSession session, CancellationToken token) =>
            !FailCarriedArrows
                ? new(new(session, Quiver, Bags.Where(item => item.EntryId is 2512 or 2515).Sum(item => (long)item.Quantity)), true)
                : throw new IOException("Carried arrows could not be read.");
        public SkillObservation<RepairInventory> ObserveRepairInventory(SkillGameSession session, CancellationToken token) =>
            !FailRepair && FailRepairConfirmation?.Invoke() != true && FailUnrelatedDurabilityAfterRepair?.Invoke() != true
                ? new(new(Gear), true) : throw new IOException("耐久短读");
        public SkillObservation<MerchantInteraction> ObserveMerchantInteraction(SkillGameSession session, CancellationToken token,
            bool readFriendlyKey)
        {
            var target = Interaction ?? throw new InvalidOperationException("本用例需要设置商人候选。");
            if (!readFriendlyKey) return new(target with { SelectFriendlyKey = null }, true);
            FriendlyBindingReads++;
            if (FailFriendlyBinding) throw new IOException("友方按键短读。");
            return new(target, true);
        }
        internal Func<SkillObservation<MerchantSellUi>>? SampleSlots;
        public SkillObservation<MerchantSellUi> ObserveMerchant(SkillGameSession session, bool readSlots, CancellationToken token)
        {
            if (readSlots && SampleSlots is not null) return SampleSlots();
            if (FailMerchantRead?.Invoke() == true) throw new IOException("商人面板短读。");
            if (readSlots && FailSlotRead?.Invoke() == true) throw new IOException("商人格位短读");
            var slots = readSlots && BagsOpen
                ? Bags.Select(item => new MerchantBagSlot(item.Bag, item.Slot, SlotQuantity?.Invoke(item) ?? item.Quantity,
                    Hit(item.Slot))).ToArray()
                : [];
            return new(new(session, new(Cursor, new(0, 0, 800, 600)), Merchant, Popup, slots), true);
        }

        public SkillObservation<MerchantSellUi> ObserveMerchantServices(SkillGameSession session, MerchantServices requested,
            CancellationToken token) => !FailServices && FailControlRead?.Invoke(requested) != true
                ? new(ObserveMerchant(session, false, token).Value with { Controls = Controls(requested),
                    ConfirmJunk = Popup && HasJunk ? YesHit : Rectangle.Empty }, true)
                : throw new IOException("商人服务控件短读");

        internal MerchantControls Controls(MerchantServices requested)
        {
            var shop = requested.HasFlag(MerchantServices.Arrows);
            return new(1, Page, requested.HasFlag(MerchantServices.Repair) && HasRepair ? RepairHit : Rectangle.Empty,
                Rectangle.Empty, shop && Page > 1 ? PreviousHit : Rectangle.Empty,
                shop && ArrowOffers.Any(offer => offer.Page > Page) ? NextHit : Rectangle.Empty,
                shop ? ArrowOffers.Select(offer => offer.Offer).ToArray() : [],
                shop ? ArrowOffers.Where(offer => offer.Page == Page)
                    .Select((offer, i) => new MerchantArrowButton(offer.Offer, ArrowHit(i))).ToArray() : [])
                { SellJunk = HasJunk && requested == MerchantServices.Sale ? JunkHit : Rectangle.Empty };
        }

        internal void Buy(MerchantArrowOffer offer)
        {
            var price = (ulong)offer.Copper;
            if (WalletCopper < price) return;
            WalletCopper -= price;
            if (BuyIntoBags || Quiver.FreeSlots == 0 && Quiver.SpaceFor(offer.EntryId) < QuiverArrowStock.StackSize)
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
            Quiver = Stock(Quiver.SlotCount, free, stacks) with { ForGun = Quiver.ForGun };
        }

        internal void OpenMerchant() => Merchant = Vendor(npc.EntryId);
        internal static Rectangle Hit(int slot) => new(20 * slot - 8, 12, 16, 16);
        internal static Rectangle RepairHit => new(40, 65, 20, 20);
        internal static Rectangle PreviousHit => new(30, 120, 20, 20);
        internal static Rectangle NextHit => new(70, 120, 20, 20);
        private static Rectangle ArrowHit(int index) => new(40 + 24 * index, 180, 20, 20);
    }

    private sealed class ListingInput(Source source) : Input(source), ITimedMouseCurveInput
    {
        internal readonly List<Point> FastTargets = [];
        private readonly Source world = source;

        public Task<OperationResult> MoveMouseCurveAsync(Point offset, Point firstControl, Point secondControl,
            int durationMs, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var distance = Math.Sqrt(offset.X * offset.X + offset.Y * offset.Y);
            if (durationMs == Math.Clamp((int)(distance / 5.35), 20, 160) &&
                firstControl == new Point(offset.X / 3, offset.Y / 3) &&
                secondControl == new Point(offset.X * 2 / 3, offset.Y * 2 / 3))
                FastTargets.Add(new(world.Cursor.X + offset.X, world.Cursor.Y + offset.Y));
            world.Cursor.Offset(offset);
            return Task.FromResult(OperationResult.Ok());
        }
    }

    private class Input(Source source) : IKeyboardInput, IInputStateReset, ITextInput, IMouseMotionSource
    {
        // Exercise the pointer deadline before the enclosing six-second registration deadline.
        public MouseMotionSettings Motion => source is AuctionSource { StallFirstMove: true }
            ? MouseMotionSettings.Default with { BudgetMs = 1800 } : MouseMotionSettings.Default;
        internal List<string> Text { get; } = [];
        public Task<OperationResult> TypeTextAsync(string text, CancellationToken cancellationToken = default)
        {
            Text.Add(text);
            return Task.FromResult(OperationResult.Ok());
        }
        internal List<string> Keys { get; } = [];
        internal List<string> Actions { get; } = [];
        internal List<Point> Moves { get; } = [];
        internal int Clicks;
        internal int Releases;
        internal bool FailMouseUp;
        internal bool Register = true;
        internal Action<InputMouseButton>? HandleOutsideMerchantClick;
        internal Func<string, bool>? HandleKey;

        public Task<OperationResult> PressKeyAsync(string key, TimeSpan holdDuration, CancellationToken cancellationToken)
        {
            Keys.Add(key);
            if (HandleKey?.Invoke(key) == true) return Task.FromResult(OperationResult.Ok());
            if (key == "F") source.OpenMerchant();
            if (key == "Escape") source.Merchant = Guid.Empty;
            if (key == "Shift+B") source.BagsOpen = !source.BagsOpen;
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> MouseDownAsync(InputMouseButton button, CancellationToken cancellationToken)
        {
            Clicks++;
            if (source.Merchant == Guid.Empty && HandleOutsideMerchantClick is { } handle)
            {
                handle(button);
                return Task.FromResult(OperationResult.Ok());
            }
            var product = source.Controls(MerchantServices.Arrows).ArrowButtons
                .FirstOrDefault(product => product.Bounds.Contains(source.Cursor));
            if (product is not null)
            {
                Check(button == InputMouseButton.Right, "购买使用右键。");
                Actions.Add($"buy:{product.Offer.EntryId}");
                if (Register) source.Buy(product.Offer);
            }
            else if (source.HasJunk && Source.JunkHit.Contains(source.Cursor))
            {
                Check(button == InputMouseButton.Left, "一键卖灰使用左键。");
                Actions.Add("junk");
                source.Popup = true;
            }
            else if (source.HasJunk && source.Popup && Source.YesHit.Contains(source.Cursor))
            {
                Check(button == InputMouseButton.Left, "确认卖灰使用左键。");
                Actions.Add("yes");
                source.Popup = false;
                if (Register) source.Bags = source.Bags.Where(i => i.Quality != ItemQuality.Poor || i.HasNoVendorValue == true).ToArray();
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
            else
            {
                Check(button == InputMouseButton.Right, "出售使用右键。");
                Actions.Add("sell");
                if (Register) source.Bags = source.Bags.Where(item => !Source.Hit(item.Slot).Contains(source.Cursor)).ToArray();
            }
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> MouseUpAsync(InputMouseButton button, CancellationToken cancellationToken) =>
            Task.FromResult(FailMouseUp ? OperationResult.Fail("模拟松键失败") : OperationResult.Ok());
        public Task<OperationResult> MoveMouseRelativeAsync(int deltaX, int deltaY, CancellationToken cancellationToken)
        {
            Moves.Add(new Point(deltaX, deltaY));
            if (source is AuctionSource { StallFirstMove: true } auction)
            {
                auction.IgnoredMove = true;
                return Task.FromResult(OperationResult.Ok());
            }
            source.Cursor.Offset(deltaX, deltaY);
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> KeyDownAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> KeyUpAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();
#if WOW_LOCAL_AUCTION
        internal Action<int>? Wheel;
#endif
        public Task<OperationResult> ScrollMouseAsync(int wheelDelta, CancellationToken cancellationToken)
        {
#if WOW_LOCAL_AUCTION
            (Wheel ?? throw new NotSupportedException())(wheelDelta);
            return Task.FromResult(OperationResult.Ok());
#else
            throw new NotSupportedException();
#endif
        }
        public Task<OperationResult> ReleaseAllAsync(CancellationToken cancellationToken)
        {
            Releases++;
            return Task.FromResult(OperationResult.Ok());
        }
    }
}
