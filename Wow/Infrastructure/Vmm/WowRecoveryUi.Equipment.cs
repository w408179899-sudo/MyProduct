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
    EquipmentBindConfirmation? BindConfirmation = null)
{
    internal MerchantBagSlot? Find(BagGear item) =>
        Find(item.Bag, item.Slot);

    internal MerchantBagSlot? Find(int bag, int slot) =>
        Bags.SingleOrDefault(candidate => (candidate.Bag, candidate.Slot, candidate.Quantity) == (bag, slot, 1u));
}

internal sealed record EquipmentBindConfirmation(ulong Dialog, int Bag, int BagSlot, HunterGearSlot? Destination, Rectangle Bounds)
{
    internal bool Matches(EquipmentUpgrade upgrade) => Bag == upgrade.Item.Bag && BagSlot == upgrade.Item.Slot &&
        (Destination is null || Destination == upgrade.Stats.Slot);
}
internal sealed record EquipmentPointer(SkillGameSession Session, CursorSnapshot Cursor);

internal sealed partial class WowRecoveryUi
{
    private static readonly string[] EquipmentBlockingFrames =
        ["MerchantFrame", "LootFrame", "BankFrame", "TradeFrame", "MailFrame", "AuctionHouseFrame", "GossipFrame", "QuestFrame", "GameMenuFrame"];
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

    internal EquipmentUi ReadEquipmentUi(SkillGameSession session, CancellationToken token)
    {
        _merchantCursorMode ??= Resolve(memory, 0x1320257, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF");
        var (state, globals, viewport) = ReadViewport();
        var shown = ShownDialogs(globals);
        var holdingItem = memory.Relative(_merchantCursorMode.Value, 1)[0] != 0;
        var blocked = shown.Length != 0 || holdingItem || HasBlockingWindow();
        var character = Frame("CharacterFrame");
        var bags = blocked ? [] : ReadBagSlots(globals, viewport, character, token);
        var equipped = new Dictionary<HunterGearSlot, Rectangle>();
        if (!character.IsEmpty && !blocked)
            foreach (var (slot, key) in EquipmentFrames)
                if (Frame(key) is { IsEmpty: false } bounds) equipped.Add(slot, bounds);

        var overEquipment = bags.Any(slot => slot.Quantity == 1 && slot.Bounds.Contains(viewport.Cursor.Position)) ||
            equipped.Values.Any(bounds => bounds.Contains(viewport.Cursor.Position));
        var tooltip = blocked || !overEquipment ? [] : ReadTooltip();
        var bindConfirmation = shown.Length == 1 && !HasBlockingWindow()
            ? ReadEquipmentBindConfirmation(globals, viewport, shown[0]) : null;
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state &&
            shown.AsSpan().SequenceEqual(ShownDialogs(globals)) &&
            Frame("CharacterFrame") == character &&
            (blocked || memory.Relative(_merchantCursorMode.Value, 1)[0] == 0) &&
            (blocked && bindConfirmation is null || !HasBlockingWindow()), "穿装界面在读取期间变化。");
        return new(session, viewport.Cursor, blocked, bags, !character.IsEmpty, equipped, tooltip, BindConfirmation: bindConfirmation);

        Rectangle Frame(string key) => VisibleFrame(viewport, Get(globals, key));
        bool HasBlockingWindow() => EquipmentBlockingFrames.Any(key => !Frame(key).IsEmpty);

        GearTooltipLine[] ReadTooltip()
        {
            var frame = Get(globals, "GameTooltip");
            if (frame.Kind != TableType || !ReadRect(Native(Table(frame))).Visible) return [];
            var headline = Line("Left", 1);
            if (headline.Length == 0) return [];
            var lines = new List<GearTooltipLine> { new(headline) };
            var empty = 0;
            for (var i = 2; i <= 32 && empty < 3; i++)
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
