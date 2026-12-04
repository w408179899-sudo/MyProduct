using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record EquipmentUi(SkillGameSession Session, CursorSnapshot Cursor, bool Blocked,
    MerchantBagSlot[] Bags, bool CharacterShown, IReadOnlyDictionary<HunterGearSlot, Rectangle> Equipped,
    GearTooltipLine[] Tooltip, string? BagKey = null, string? CharacterKey = null)
{
    internal MerchantBagSlot? Find(BagGear item) =>
        Find(item.Bag, item.Slot);

    internal MerchantBagSlot? Find(int bag, int slot) =>
        Bags.SingleOrDefault(candidate => (candidate.Bag, candidate.Slot, candidate.Quantity) == (bag, slot, 1u));
}

internal sealed record EquipmentPointer(SkillGameSession Session, CursorSnapshot Cursor);

internal sealed partial class WowRecoveryUi
{
    private static readonly string[] EquipmentBlockingFrames =
        ["MerchantFrame", "LootFrame", "BankFrame", "TradeFrame", "MailFrame", "AuctionHouseFrame", "GossipFrame", "QuestFrame", "GameMenuFrame"];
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
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state &&
            shown.AsSpan().SequenceEqual(ShownDialogs(globals)) &&
            Frame("CharacterFrame") == character && (blocked ||
            memory.Relative(_merchantCursorMode.Value, 1)[0] == 0 && !HasBlockingWindow()), "穿装界面在读取期间变化。");
        return new(session, viewport.Cursor, blocked, bags, !character.IsEmpty, equipped, tooltip);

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
}
