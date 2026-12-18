using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record EquipmentUi(SkillGameSession Session, CursorSnapshot Cursor, bool Blocked,
    MerchantBagSlot[] Bags, bool CharacterShown, IReadOnlyDictionary<HunterGearSlot, Rectangle> Equipped,
    GearTooltipLine[] Tooltip, string? BagKey = null, string? CharacterKey = null,
    EquipmentBindConfirmation? BindConfirmation = null, bool HoldingItem = false,
    DiscardPrompt? Discard = null)
{
    internal MerchantBagSlot? Find(BagGear item) =>
        Find(item.Bag, item.Slot);

    internal MerchantBagSlot? Find(BagItem item) => Find(item.Bag, item.Slot, item.Quantity);

    internal MerchantBagSlot? Find(int bag, int slot, uint quantity = 1) =>
        Bags.SingleOrDefault(candidate => (candidate.Bag, candidate.Slot, candidate.Quantity) == (bag, slot, quantity));

    internal bool IsHovering(BagItem item, Rectangle bounds) =>
        Find(item)?.Bounds == bounds && bounds.Contains(Cursor.Position) && Tooltip.Length != 0 &&
        AutoEquipRules.CleanTooltipText(Tooltip[0].Left) == item.Name;
}

internal sealed record DiscardPrompt(ulong Dialog, string Kind, string Message, string Label, Rectangle Bounds, Rectangle Cancel)
{
    internal Rectangle Target(bool allowQuestLoss) =>
        Kind == "DELETE_ITEM" || Kind == "DELETE_QUEST_ITEM" && allowQuestLoss ? Bounds : Cancel;

    internal bool Matches(BagItem item)
    {
        if (Label is not ("是" or "Yes") || item.Name is not { Length: > 0 } name) return false;
        var first = Message.Split('\n')[0].Trim();
        return first == $"确定要销毁{name}吗？" || first == $"Do you want to destroy {name}?";
    }
}

internal sealed record EquipmentBindConfirmation(ulong Dialog, int Bag, int BagSlot, HunterGearSlot? Destination, Rectangle Bounds)
{
    internal bool Matches(EquipmentUpgrade upgrade) => Bag == upgrade.Item.Bag && BagSlot == upgrade.Item.Slot &&
        (Destination is null || Destination == upgrade.Stats.Slot);
}
internal sealed record EquipmentPointer(SkillGameSession Session, CursorSnapshot Cursor);

internal sealed partial class WowRecoveryUi
{
    private static readonly string[] InventoryServicePanels =
        ["MerchantFrame", "BankFrame", "AuctionHouseFrame", "GossipFrame", "QuestFrame", "TradeFrame", "MailFrame", "TaxiFrame"];
    private static readonly string[] ManagedPanelSlots = ["left", "center", "right", "doublewide", "fullscreen"];
    private (uint Offset, byte Mask)? _equipmentButtonEnabled;
    private static readonly (HunterGearSlot Slot, string Frame)[] EquipmentFrames =
    [
        (HunterGearSlot.Head, "CharacterHeadSlot"), (HunterGearSlot.Shoulder, "CharacterShoulderSlot"),
        (HunterGearSlot.Chest, "CharacterChestSlot"), (HunterGearSlot.Waist, "CharacterWaistSlot"),
        (HunterGearSlot.Legs, "CharacterLegsSlot"), (HunterGearSlot.Feet, "CharacterFeetSlot"),
        (HunterGearSlot.Wrist, "CharacterWristSlot"), (HunterGearSlot.Hands, "CharacterHandsSlot"),
        (HunterGearSlot.Ranged, "CharacterRangedSlot")
    ];

    internal EquipmentPointer ReadEquipmentPointer(SkillGameSession session)
    {
        var (state, _, viewport) = ReadViewport();
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state, "读取穿装鼠标位置时游戏界面已变化。");
        return new(session, viewport.Cursor);
    }

    internal EquipmentUi ReadEquipmentUi(SkillGameSession session, CancellationToken token, bool equipment = true, bool forDiscard = false)
    {
        _merchantCursorMode ??= Resolve(memory, CursorModeCode, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF");
        var (state, globals, viewport) = ReadViewport();
        var shown = ShownDialogs(globals);
        var holdingItem = memory.Relative(_merchantCursorMode.Value, 1)[0] != 0;
        var panels = ReadManagedPanels(globals);
        var blocked = shown.Length != 0 || holdingItem || HasBlockingWindow();
        var character = blocked ? Rectangle.Empty : CharacterBounds();
        var bags = blocked ? [] : ReadBagSlots(globals, viewport, character, token);
        var equipped = new Dictionary<HunterGearSlot, Rectangle>();
        if (equipment && !character.IsEmpty && !blocked)
            foreach (var (slot, key) in EquipmentFrames)
                if (Frame(key) is { IsEmpty: false } bounds) equipped.Add(slot, bounds);

        var hoveredBag = bags.FirstOrDefault(slot => slot.Quantity > 0 && slot.Bounds.Contains(viewport.Cursor.Position));
        var hasItem = hoveredBag is not null ||
            equipped.Values.Any(bounds => bounds.Contains(viewport.Cursor.Position));
        var tooltip = blocked || !hasItem ? [] : ReadTooltip(forDiscard || hoveredBag is { Quantity: > 1 });
        var discard = forDiscard && shown.Length == 1 && !HasBlockingWindow()
            ? ReadDiscardPrompt(globals, viewport, shown[0]) : null;
        var bindConfirmation = equipment && shown.Length == 1 && !HasBlockingWindow()
            ? ReadEquipmentBindConfirmation(globals, viewport, shown[0]) : null;
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state &&
            shown.AsSpan().SequenceEqual(ShownDialogs(globals)) &&
            panels.SequenceEqual(ReadManagedPanels(globals)) &&
            (blocked || CharacterBounds() == character) &&
            (blocked && !forDiscard || (memory.Relative(_merchantCursorMode.Value, 1)[0] != 0) == holdingItem) &&
            (blocked && bindConfirmation is null || !HasBlockingWindow()), "穿装界面在读取期间变化。");
        return new(session, viewport.Cursor, blocked, bags, !character.IsEmpty, equipped, tooltip, BindConfirmation: bindConfirmation,
            HoldingItem: forDiscard && holdingItem && shown.Length == 0 && !HasBlockingWindow(), Discard: discard);

        Rectangle Frame(string key) => VisibleFrame(viewport, Get(globals, key));
        Rectangle CharacterBounds()
        {
            if (!ContainsPanel(globals, panels, "CharacterFrame")) return Rectangle.Empty;
            var bounds = Frame("CharacterFrame");
            Require(!bounds.IsEmpty, "活动角色面板缺少可见范围。");
            return bounds;
        }

        bool HasBlockingWindow() => ContainsPanel(globals, panels, InventoryServicePanels) ||
            !Frame("LootFrame").IsEmpty || !Frame("GameMenuFrame").IsEmpty;

        GearTooltipLine[] ReadTooltip(bool titleOnly)
        {
            var frame = Get(globals, "GameTooltip");
            if (frame.Kind != TableType || !ReadRect(Native(Table(frame))).Visible) return [];
            var headline = Line("Left", 1);
            if (headline.Length == 0) return [];
            var lines = new List<GearTooltipLine> { new(headline) };
            var empty = 0;
            for (var i = 2; !titleOnly && i <= 32 && empty < 3; i++)
            {
                token.ThrowIfCancellationRequested();
                var line = new GearTooltipLine(Line("Left", i), Line("Right", i));
                empty = line is { Left.Length: 0, Right.Length: 0 } ? empty + 1 : 0;
                lines.Add(line);
            }
            Require(Get(globals, "GameTooltip") == frame && ReadRect(Native(Table(frame))).Visible &&
                Line("Left", 1) == headline, "悬浮物品提示已变化。");
            return lines.ToArray();
        }

        string Line(string side, int line)
        {
            var value = Get(globals, $"GameTooltipText{side}{line}");
            if (value.Kind != TableType) return "";
            var font = Native(Table(value));
            return ReadRect(font).Visible ? ReadLabel(memory, font, maximum: 512) : "";
        }
    }

    private bool HasManagedPanel(ulong globals, params string[] names)
    {
        var panels = ReadManagedPanels(globals);
        var found = ContainsPanel(globals, panels, names);
        Require(panels.SequenceEqual(ReadManagedPanels(globals)), "活动面板发生变化。");
        return found;
    }

    private bool ContainsPanel(ulong globals, (byte Kind, ulong Address)[] panels, params string[] names)
    {
        if (panels.All(panel => panel.Kind == Nil)) return false;
        foreach (var name in names)
        {
            var frame = Get(globals, name);
            Require(frame.Kind is Nil or TableType, "活动面板类型无效。");
            if (frame.Kind == TableType && panels.Contains(frame)) return true;
        }
        return false;
    }

    private (byte Kind, ulong Address)[] ReadManagedPanels(ulong globals)
    {
        // GetUIPanel captures the panel manager. Closed windows can have unmapped native pages.
        var function = Get(globals, "GetUIPanel");
        Require(function.Kind == Function, "找不到活动游戏面板入口。");
        var closure = memory.Read(function.Address, 0x40);
        Require(closure[0x12] == 0 && closure[0x13] == 1, "活动游戏面板入口布局变化。");
        var upvalue = memory.Read(Pointer(closure.AsSpan(0x38)), 0x20);
        var address = Pointer(upvalue.AsSpan(0x18));
        var value = memory.Read(address, ValueSize);
        var manager = Table((value[8], ReadUInt64LittleEndian(value)));
        Require(Get(manager, "GetUIPanel").Kind == Function && PanelsStable(), "游戏面板管理器正在更新。");

        var panels = ManagedPanelSlots.Select(key => Get(manager, key)).ToArray();
        Require(panels.All(panel => panel.Kind == Nil || panel.Kind == TableType && IsPointer(panel.Address)) &&
            panels.SequenceEqual(ManagedPanelSlots.Select(key => Get(manager, key))) && PanelsStable() &&
            Get(globals, "GetUIPanel") == function && memory.Read(address, ValueSize).AsSpan().SequenceEqual(value),
            "Active panels changed during capture");
        return panels;

        bool PanelsStable() => Get(manager, "updatingPanels") is { Kind: Nil } or { Kind: Boolean, Address: 0 };
    }

    private DiscardPrompt? ReadDiscardPrompt(ulong globals, UiViewport viewport, ulong dialog)
    {
        var which = Get(dialog, "which");
        if (which.Kind != String || Text(which) is not ("DELETE_ITEM" or "DELETE_QUEST_ITEM") || !ReadRect(Native(dialog)).Visible ||
            Get(dialog, "acceptDelay").Kind != Nil) return null;
        for (var i = 1; i <= 4; i++)
        {
            var name = $"StaticPopup{i}";
            if (Get(globals, name) != (TableType, dialog)) continue;
            var button = Get(globals, name + "Button1");
            var font = Get(dialog, "Text");
            if (font.Kind != TableType) font = Get(globals, name + "Text");
            if (button.Kind != TableType || font.Kind != TableType) return null;
            var native = Native(button.Address);
            var bounds = viewport.Hit(ReadRect(native));
            var (offset, mask) = _equipmentButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
            if (bounds.IsEmpty || (memory.Read(native + offset, 1)[0] & mask) == 0) return null;
            var label = ReadLabel(memory, Native(Table(Get(button.Address, "Text"))));
            var message = ReadLabel(memory, Native(font.Address), 256);
            if (Get(dialog, "which") != which || Get(globals, name + "Button1") != button ||
                viewport.Hit(ReadRect(native)) != bounds || !ReadRect(Native(dialog)).Visible) return null;
            if (Text(which) == "DELETE_ITEM") return new(dialog, Text(which), message, label, bounds, Rectangle.Empty);
            var cancel = Get(globals, name + "Button2");
            if (cancel.Kind != TableType ||
                ReadLabel(memory, Native(Table(Get(cancel.Address, "Text")))) is not ("否" or "No")) return null;
            var negative = viewport.Hit(ReadRect(Native(cancel.Address)));
            return negative.IsEmpty ? null : new(dialog, Text(which), message, label, bounds, negative);
        }
        return null;
    }

    private EquipmentBindConfirmation? ReadEquipmentBindConfirmation(ulong globals, UiViewport viewport, ulong dialog)
    {
        var which = Get(dialog, "which");
        if (which.Kind != String || Text(which) != "EQUIP_BIND" || !ReadRect(Native(dialog)).Visible) return null;
        var data = Get(dialog, "data");
        if (data.Kind != TableType || Get(dialog, "acceptDelay").Kind != Nil) return null;
        var location = Get(data.Address, "itemLocation");
        var target = Get(data.Address, "slot");
        if (location.Kind != TableType || Integer(target, 0, 19) is not { } destination) return null;
        var bagId = Get(location.Address, "bagID");
        var slotIndex = Get(location.Address, "slotIndex");
        if (Integer(bagId, 0, 4) is not { } bag || Integer(slotIndex, 1, 128) is not { } slot) return null;

        for (var number = 1; number <= 4; number++)
        {
            var name = $"StaticPopup{number}";
            if (Get(globals, name) != (TableType, dialog)) continue;
            var buttonName = name + "Button1";
            var bounds = ReadButton();
            if (bounds.IsEmpty) return null;
            Require(Get(globals, name) == (TableType, dialog) && Get(dialog, "which") == which && Get(dialog, "data") == data &&
                Get(data.Address, "itemLocation") == location && Get(data.Address, "slot") == target &&
                Get(location.Address, "bagID") == bagId && Get(location.Address, "slotIndex") == slotIndex &&
                Get(dialog, "acceptDelay").Kind == Nil && ReadRect(Native(dialog)).Visible && ReadButton() == bounds,
                "装备绑定弹窗在读取期间变化。");
            return new(dialog, bag, slot, destination == 0 ? null : (HunterGearSlot)destination, bounds);

            Rectangle ReadButton()
            {
                var button = Get(globals, buttonName);
                if (button.Kind != TableType) return Rectangle.Empty;
                var native = Native(button.Address);
                var hit = viewport.Hit(ReadRect(native));
                if (hit.IsEmpty) return Rectangle.Empty;
                var (offset, mask) = _equipmentButtonEnabled ??= WowMerchantLayout.ResolveButtonEnabled(memory.Relative);
                if ((memory.Read(native + offset, 1)[0] & mask) == 0) return Rectangle.Empty;
                var label = ReadLabel(memory, Native(Table(Get(button.Address, "Text"))));
                return label.Length != 0 && label == Text(Get(globals, "OKAY")) ? hit : Rectangle.Empty;
            }
        }
        return null;
    }
}
