using System.Drawing;
using System.Globalization;
using Wow.Application.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record MerchantBagSlot(int Bag, int Slot, uint Quantity, Rectangle Bounds);
internal readonly record struct MerchantSlotButton(ulong Container, ulong Items, ulong Button, bool Observed, MerchantBagSlot? Slot);
internal sealed record MerchantSlotSample(ulong Script, ulong Vendor, Rectangle VendorHit, MerchantSlotButton[] Buttons);
internal sealed record MerchantArrowButton(MerchantArrowOffer Offer, Rectangle Bounds);

internal sealed class MerchantShopReadException(string step, uint? merchantEntryId, int? tab, int? page, Exception inner, int? buttonSlot = null)
    : IOException(inner.Message, inner)
{
    internal string Step { get; } = step;
    internal uint? MerchantEntryId { get; } = merchantEntryId;
    internal int? Tab { get; } = tab;
    internal int? Page { get; } = page;
    internal int? ButtonSlot { get; } = buttonSlot;
}
internal sealed record MerchantControls(int Tab, int Page, Rectangle RepairAll, Rectangle ShopTab,
    Rectangle Previous, Rectangle Next, MerchantArrowOffer[] ArrowOffers, MerchantArrowButton[] ArrowButtons)
{
    internal Rectangle SellJunk { get; init; }
}
internal enum MerchantCursorItem { Empty, Item, Other }

internal sealed record MerchantSellUi(SkillGameSession Session, CursorSnapshot Cursor, Guid Merchant, bool BlockingPopup,
    MerchantBagSlot[] Slots)
{
    internal uint EntryId => (uint)((ReadUInt64LittleEndian(Merchant.ToByteArray().AsSpan(8)) >> 6) & 0x7FFFFF);
    internal Rectangle ConfirmJunk { get; init; }
    internal bool KnifeOnly { get; init; }
    internal MerchantControls? Controls { get; init; }
    internal MerchantCursorItem Held { get; init; }
}

internal sealed partial class WowRecoveryUi
{
    private Rectangle ReadJunkPrompt(ulong globals, UiViewport viewport, ulong dialog)
    {
        var which = Get(dialog, "which");
        if (which.Kind != String || Text(which) != "GENERIC_CONFIRMATION" ||
            !ReadRect(Native(dialog)).Visible || Get(dialog, "acceptDelay").Kind != Nil) return Rectangle.Empty;
        for (var i = 1; i <= 4; i++)
        {
            var name = $"StaticPopup{i}";
            if (Get(globals, name) != (TableType, dialog)) continue;
            var button = Table(Get(globals, name + "Button1"));
            var native = Native(button);
            var bounds = VisibleFrame(viewport, native, name + "Button1");
            var (offset, mask) = _merchantButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
            if (bounds.IsEmpty || !ButtonEnabled(native, offset, mask, name + "Button1")) return Rectangle.Empty;
            var body = ReadLabel(memory, Native(Table(Get(dialog, "Text"))), 512);
            var label = ReadLabel(memory, Native(Table(Get(button, "Text"))));
            return IsJunkPrompt(body, label) && Get(dialog, "which") == which &&
                ShownDialogs(globals).AsSpan().SequenceEqual([dialog]) ? bounds : Rectangle.Empty;
        }
        return Rectangle.Empty;
    }

    internal static bool IsJunkPrompt(string body, string label) => label == "是" &&
        body.ReplaceLineEndings("\n").Trim() == "你即将出售所有垃圾物品，而且无法回购。\n你确定要继续吗？";

    private uint? _merchantGuid;
    private const uint CursorModeCode = 0x131E177;
    private const uint FrameVisibilityCode = 0x9B22CC;
    private uint? _merchantCursorMode;
    private WowMerchantLayout? _merchantLayout;
    private (uint Offset, byte Mask)? _merchantButtonEnabled;

    internal MerchantSellUi ReadMerchant(SkillGameSession session, bool readSlots, CancellationToken token,
        WowInventoryLayout? inventoryLayout = null, bool readRepair = false, bool knifeOnly = false, bool readJunk = false)
    {
        var ui = ReadMerchant(session, readSlots, token, out var sample, inventoryLayout, readRepair, knifeOnly, readJunk);
        Require(sample is null, "商人格位采集尚未完成。");
        return ui;
    }

    internal MerchantSellUi ReadMerchant(SkillGameSession session, bool readSlots, CancellationToken token,
        out MerchantSlotSample? sample, WowInventoryLayout? inventoryLayout = null, bool readRepair = false, bool knifeOnly = false, bool readJunk = false)
    {
        sample = null;
        _merchantGuid ??= ResolveMerchantGuid();
        _merchantCursorMode ??= Resolve(memory, CursorModeCode, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF");
        var (state, globals, viewport) = ReadViewport();
        var vendor = Get(globals, "MerchantFrame");
        var vendorHit = FrameHit(vendor);
        var firstMerchant = memory.Relative(_merchantGuid.Value, 16);
        var mode = memory.Relative(_merchantCursorMode.Value, 1)[0];
        var shown = ShownDialogs(globals);
        var merchant = Guid.Empty;
        MerchantControls? controls = null;
        List<MerchantBagSlot> slots = [];
        if (!vendorHit.IsEmpty && firstMerchant.AsSpan().ContainsAnyExcept((byte)0))
        {
            var high = ReadUInt64LittleEndian(firstMerchant.AsSpan(8));
            Require(high >> 58 is 8 or 10, "商人窗口缺少有效的交互 NPC。");
            merchant = new Guid(firstMerchant);
            if (readSlots && shown.Length == 0)
            {
                var buttons = new List<MerchantSlotButton>();
                slots.AddRange(ReadBagSlots(globals, viewport, vendorHit, token, out _, samples: buttons));
                if (buttons.Any(button => !button.Observed))
                    sample = new(state, vendor.Address, vendorHit, buttons.ToArray());
            }
            if ((readJunk || readRepair || knifeOnly || inventoryLayout is not null) && shown.Length == 0)
                controls = ReadControls(inventoryLayout, (uint)((high >> 6) & 0x7FFFFF));
        }
        var confirmJunk = readJunk && merchant != Guid.Empty && shown.Length == 1
            ? ReadJunkPrompt(globals, viewport, shown[0]) : Rectangle.Empty;
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state &&
            memory.Relative(_merchantGuid.Value, 16).AsSpan().SequenceEqual(firstMerchant) &&
            memory.Relative(_merchantCursorMode.Value, 1)[0] == mode &&
            Get(globals, "MerchantFrame") == vendor && FrameHit(vendor) == vendorHit &&
            shown.AsSpan().SequenceEqual(ShownDialogs(globals)), "读取期间商人窗口发生变化。");
        return new(session, viewport.Cursor, merchant, shown.Length != 0, slots.ToArray())
        {
            KnifeOnly = knifeOnly, Controls = controls, ConfirmJunk = confirmJunk,
            Held = mode switch { 0 => MerchantCursorItem.Empty, 1 or 8 => MerchantCursorItem.Item, _ => MerchantCursorItem.Other }
        };

        Rectangle FrameHit((byte Kind, ulong Address) value) => VisibleFrame(viewport, value, "MerchantFrame");

        MerchantControls ReadControls(WowInventoryLayout? layout, uint merchantEntryId)
        {
            var step = "shop_controls";
            int? tab = null;
            int? page = null;
            int? buttonSlot = null;
            try
            {
                var merchantLayout = !knifeOnly && layout is null ? null : _merchantLayout ??= WowMerchantLayout.Resolve(memory.Relative);
                var (enabledOffset, enabledMask) = merchantLayout is { } shop
                    ? (shop.EnabledOffset, shop.EnabledMask)
                    : _merchantButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
                var frame = Table(vendor);
                tab = Integer(Get(frame, "selectedTab"), 1, 2);
                page = Integer(Get(frame, "page"), 1, 100);
                Require(tab.HasValue && page.HasValue, "商人窗口页码或标签无效。");
                var repair = readRepair ? Button("MerchantRepairAllButton") : Rectangle.Empty;
                var shopTab = (knifeOnly || layout is not null) && tab == 2 ? Button("MerchantFrameTab1", insideWindow: false) : Rectangle.Empty;
                var previous = (knifeOnly || layout is not null) && tab == 1 && page > 1 ? Button("MerchantPrevPageButton") : Rectangle.Empty;
                var next = (knifeOnly || layout is not null) && tab == 1 ? Button("MerchantNextPageButton") : Rectangle.Empty;
                step = "goods_table";
                var offers = (knifeOnly || layout is not null) && tab == 1 ? merchantLayout!.ReadArrowOffers(memory, layout is null ? null : new(memory, layout)) : [];
                step = "item_buttons";
                List<MerchantArrowButton> productButtons = [];
                if (offers.Length != 0)
                {
                    for (var i = 1; i <= 10; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        buttonSlot = i;
                        var key = $"MerchantItem{i}ItemButton";
                        var field = Get(globals, key);
                        if (field.Kind != TableType || !HasItem(Get(field.Address, "hasItem"))) continue;
                        var hit = Button(key);
                        if (hit.IsEmpty) continue;
                        var identity = Get(field.Address, "link");
                        var id = ItemLinkEntry(identity.Kind == String ? Text(identity) : "");
                        if (id == 0 || knifeOnly != (id == 7005) || Integer(Get(field.Address, "count"), 1, int.MaxValue) != (id == 7005 ? 1 : QuiverArrowStock.StackSize)) continue;
                        var price = Integer(Get(field.Address, "price"), 0, int.MaxValue);
                        var stock = Integer(Get(field.Address, "numInStock"), -1, int.MaxValue);
                        var offer = offers.FirstOrDefault(offer => offer.EntryId == id && offer.Copper == price && offer.Stock == stock);
                        if (offer is null) continue;
                        Require(Get(globals, key) == field && Get(field.Address, "link") == identity &&
                            Integer(Get(field.Address, "price"), 0, int.MaxValue) == price &&
                            Integer(Get(field.Address, "count"), 1, int.MaxValue) == (id == 7005 ? 1 : QuiverArrowStock.StackSize) &&
                            Integer(Get(field.Address, "numInStock"), -1, int.MaxValue) == stock &&
                            HasItem(Get(field.Address, "hasItem")) && Button(key) == hit, "商人商品格在读取期间变化。");
                        productButtons.Add(new(offer, hit));
                    }
                }
                step = "verify_page";
                buttonSlot = null;
                Require(Integer(Get(frame, "selectedTab"), 1, 2) == tab && Integer(Get(frame, "page"), 1, 100) == page,
                    "商人窗口正在切换页面。");
                return new(tab!.Value, page!.Value, repair, shopTab, previous, next, offers, productButtons.ToArray())
                {
                    SellJunk = readJunk && tab == 1 ? Button("MerchantSellAllJunkButton") : Rectangle.Empty
                };

                Rectangle Button(string key, bool insideWindow = true)
                {
                    var field = Get(globals, key);
                    if (field.Kind != TableType) return Rectangle.Empty;
                    var native = Native(Table(field));
                    var bounds = VisibleFrame(viewport, native, key);
                    return !bounds.IsEmpty && (!insideWindow || vendorHit.Contains(bounds)) &&
                        ButtonEnabled(native, enabledOffset, enabledMask, key)
                        ? bounds : Rectangle.Empty;
                }
            }
            catch (Exception error) when (layout is not null && IsReadIssue(error))
            {
                throw new MerchantShopReadException(step, merchantEntryId, tab, page, error, buttonSlot);
            }
        }
    }

    private Rectangle VisibleFrame(UiViewport viewport, (byte Kind, ulong Address) value, string key, bool child = false) =>
        value.Kind == TableType ? VisibleFrame(viewport, Native(Table(value)), key, child) : Rectangle.Empty;

    private Rectangle VisibleFrame(UiViewport viewport, ulong frame, string key, bool child = false) =>
        VisibleFrame(viewport, frame, out _, key, child);

    private Rectangle VisibleFrame(UiViewport viewport, ulong frame, out bool shown, string key, bool child = false)
    {
        shown = FrameShown(frame, key, child);
        return shown ? viewport.Hit(ReadRect(frame)) : Rectangle.Empty;
    }

    private MerchantBagSlot[] ReadBagSlots(ulong globals, UiViewport viewport, Rectangle excluded, CancellationToken token) =>
        ReadBagSlots(globals, viewport, excluded, token, out _);

    private MerchantBagSlot[] ReadBagSlots(ulong globals, UiViewport viewport, Rectangle excluded, CancellationToken token,
        out bool bagsOpen, bool clipObstructed = false, (int Bag, int Slot)? target = null,
        List<MerchantSlotButton>? samples = null)
    {
        var slots = new List<MerchantBagSlot>();
        var visible = false;
        var merged = Get(globals, "ContainerFrameCombinedBags");
        if (!VisibleFrame(viewport, merged, "ContainerFrameCombinedBags").IsEmpty) AddSlots(merged);
        else
        {
            for (var i = 1; i <= 13; i++)
            {
                var key = $"ContainerFrame{i}";
                var frame = Get(globals, key);
                if (!VisibleFrame(viewport, frame, key).IsEmpty) AddSlots(frame);
            }
        }
        Require(slots.DistinctBy(slot => (slot.Bag, slot.Slot)).Count() == slots.Count, "可见背包格位重复。");
        bagsOpen = visible;
        return slots.ToArray();

        void AddSlots((byte Kind, ulong Address) frame)
        {
            visible = true;
            var items = Get(Table(frame), "Items");
            if (items.Kind != TableType) return;
            var list = memory.Read(Table(items), 0x48);
            var count = BoundedCount(ReadUInt32LittleEndian(list.AsSpan(0x40)), 512);
            if (count == 0) return;
            var buttons = memory.Read(Pointer(list.AsSpan(0x20)), count * ValueSize);
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var value = buttons.AsSpan(i * ValueSize, ValueSize);
                if (value[8] != TableType) continue;
                var button = Table((value[8], ReadUInt64LittleEndian(value)));
                try
                {
                    var observed = ReadButton(button);
                    if (observed is not null) slots.Add(observed);
                    samples?.Add(new(frame.Address, items.Address, button, true, observed));
                }
                catch (Exception error) when (samples is not null && IsReadIssue(error))
                {
                    // Keep the known position in the list even when reading this button failed.
                    samples.Add(new(frame.Address, items.Address, button, false, null));
                }
            }
        }

        MerchantBagSlot? ReadButton(ulong button)
        {
            var bag = Integer(Get(button, "bagID"), 0, 5);
            if (bag is null) return null;
            ulong native = 0;
            var slot = 0;
            if (target is { } expected)
            {
                if (bag != expected.Bag) return null;
                native = Native(button);
                slot = ReadInt32LittleEndian(memory.Read(native + 0x148, 4)); // Frame:GetID
                if (slot != expected.Slot) return null;
            }

            var hasItem = HasItem(Get(button, "hasItem"));
            var quantity = hasItem ? Integer(Get(button, "count"), 1, int.MaxValue) : 0;
            if (quantity is null) return null;
            if (native == 0) native = Native(button);
            var hit = VisibleFrame(viewport, native, "BagSlot", child: true);
            if (hit.IsEmpty) return null;
            if (hit.IntersectsWith(excluded))
            {
                if (!clipObstructed) return null;
                hit = AuctionBagHit(hit, excluded);
                if (hit.IsEmpty) return null;
            }
            if (target is null) slot = ReadInt32LittleEndian(memory.Read(native + 0x148, 4));
            return slot is > 0 and <= 128 ? new(bag.Value, slot, (uint)quantity.Value, hit) : null;
        }
    }

    private static bool HasItem((byte Kind, ulong Address) value) =>
        value.Kind == 1 && (uint)value.Address == 1 || Integer(value, 1, 1) == 1;

    internal static uint ItemLinkEntry(string link)
    {
        const string prefix = "|Hitem:";
        var start = link.IndexOf(prefix, StringComparison.Ordinal);
        if (start < 0) return 0;
        var payload = link.AsSpan(start + prefix.Length);
        var end = payload.IndexOf(':');
        return end > 0 && uint.TryParse(payload[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;
    }

    private uint ResolveMerchantGuid()
    {
        var context = Resolve(memory, 0x2DDF8C0, "4883EC28E8", "C744243005000000C644243401");
        var address = Resolve(memory, context + 0x20, "488D05", "4883C428C3");
        var getId = Convert.FromHexString("488B5D408B8348010000894538");
        Require(memory.Relative(0x99F88C, getId.Length).AsSpan().SequenceEqual(getId), "当前客户端未通过背包格位特征码校验。");
        var visible = Convert.FromHexString("488B5D408B831C010000D1E84022C7884530");
        Require(memory.Relative(FrameVisibilityCode, visible.Length).AsSpan().SequenceEqual(visible), "当前客户端未通过背包可见性特征码校验。");
        return checked(address + 0x10);
    }

    private static int? Integer((byte Kind, ulong Address) value, int min, int max)
    {
        if (value.Kind != Number) return null;
        var number = BitConverter.UInt64BitsToDouble(value.Address);
        return number >= min && number <= max && number == Math.Truncate(number) ? (int)number : null;
    }
}
