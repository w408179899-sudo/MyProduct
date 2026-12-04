using System.Globalization;
using System.Text.RegularExpressions;
using Wow.Core.Skills;

namespace Wow.Core.Inventory;

internal enum HunterGearKind { Leather, Bow }

// One-based game equipment slots, independent of the physical bag numbering.
internal enum HunterGearSlot { Head = 1, Shoulder = 3, Chest = 5, Waist, Legs, Feet, Wrist, Hands, Ranged = 18 }

internal sealed record EquippedGear(Guid Id, string? Name, HunterGearSlot Slot);
internal sealed record BagGear(Guid Id, string Name, int Bag, int Slot, ItemQuality Quality, HunterGearKind Kind);
internal sealed record EquipmentInventory(SkillGameSession Session, int? Level, bool CanEquip,
    BagGear[] Candidates, EquippedGear[] Equipped);

internal readonly record struct GearTooltipLine(string Left, string Right = "");
internal sealed record GearStats(HunterGearSlot Slot, int Agility, int RangedAttackPower, decimal SingleHit,
    int RequiredLevel, bool Soulbound, bool HasOtherRequirement, int? Armor, bool BindsOnEquip);
internal sealed record EquipmentUpgrade(BagGear Item, GearStats Stats, EquippedGear? Replaced);

internal static partial class AutoEquipRules
{
    internal static HunterGearKind? GetKind(uint itemClass, uint subclass) => (itemClass, subclass) switch
    {
        (2, 2) => HunterGearKind.Bow,
        (4, 2) => HunterGearKind.Leather,
        _ => null
    };

    internal static bool CanUse(BagGear item, GearStats stats, int level) =>
        level >= stats.RequiredLevel && !stats.HasOtherRequirement &&
        (item.Quality is ItemQuality.Poor or ItemQuality.Common || stats.Soulbound || RequiresBindConfirmation(item, stats));

    internal static bool RequiresBindConfirmation(BagGear item, GearStats stats) =>
        item.Quality >= ItemQuality.Uncommon && stats.BindsOnEquip && !stats.Soulbound;

    internal static (decimal Output, int? Armor) Score(GearStats stats) => stats.Slot == HunterGearSlot.Ranged
        ? (stats.SingleHit, null)
        : (stats.Agility * 2m + stats.RangedAttackPower, stats.Armor);

    internal static bool Improves(GearStats candidate, GearStats? previous)
    {
        if (previous is null) return true;
        if (candidate.Slot != previous.Slot) return false;
        var next = Score(candidate);
        var current = Score(previous);
        return next.Output > current.Output || next.Output == current.Output && next.Armor > current.Armor;
    }

    internal static GearStats? ReadTooltip(string name, HunterGearKind kind, IReadOnlyList<GearTooltipLine> lines,
        HunterGearSlot? equippedSlot = null)
    {
        if (lines.Count < 2 || !MatchesItemName(name, CleanTooltipText(lines[0].Left))) return null;
        HunterGearSlot? slot = equippedSlot;
        decimal? damage = null;
        int? armor = null;
        var agility = 0;
        var attackPower = 0;
        var level = 0;
        var restricted = false;
        var bound = false;
        var bindsOnEquip = false;
        foreach (var line in lines.Skip(1))
        {
            var label = CleanTooltipText(line.Left);
            var detail = CleanTooltipText(line.Right);
            bound |= label is "Soulbound" or "已绑定" or "灵魂绑定";
            bindsOnEquip |= label is "Binds when equipped" or "装备后绑定";
            if (kind == HunterGearKind.Leather)
            {
                if (equippedSlot is null && detail is "Leather" or "皮甲")
                    slot = ArmorSlot(label);
                var armorLine = ArmorLine().Match(label);
                if (armorLine.Success && int.TryParse(armorLine.Groups[1].Value,
                        NumberStyles.None, CultureInfo.InvariantCulture, out var armorValue))
                    armor = armorValue;
            }
            else if (kind == HunterGearKind.Bow)
            {
                if (equippedSlot is null && detail is "Bow" or "弓" && label is "Ranged" or "远程" or "远程武器")
                    slot = HunterGearSlot.Ranged;
                var range = DamageRange().Match(label);
                if (range.Success && decimal.TryParse(range.Groups[1].Value, NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var min) &&
                    decimal.TryParse(range.Groups[2].Value, NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var max) && min <= max && max > 0)
                    damage = (min + max) / 2;
            }
            var stat = StatLine().Match(label);
            if (stat.Success && int.TryParse(stat.Groups[1].Value, out var amount))
            {
                switch (stat.Groups[2].Value)
                {
                    case "Agility": case "敏捷": agility += amount; break;
                    case "Attack Power": case "Ranged Attack Power":
                    case "攻击强度": case "远程攻击强度": attackPower += amount; break;
                }
            }
            var required = RequiredLevel().Match(label);
            if (required.Success && int.TryParse(required.Groups[1].Value, out var minimum))
                level = Math.Max(level, minimum);
            else if (label.StartsWith("Requires ", StringComparison.Ordinal) ||
                     label.StartsWith("需要", StringComparison.Ordinal) ||
                     label.StartsWith("Classes:", StringComparison.Ordinal) || label.StartsWith("职业", StringComparison.Ordinal))
                restricted = true;
        }
        if (slot is null || kind == HunterGearKind.Bow && damage is null) return null;
        return new(slot.Value, agility, attackPower, damage ?? 0, level, bound, restricted, armor, bindsOnEquip);
    }

    private static HunterGearSlot? ArmorSlot(string name) => name switch
    {
        "Head" or "头部" => HunterGearSlot.Head,
        "Shoulder" or "肩" or "肩部" => HunterGearSlot.Shoulder,
        "Chest" or "胸" or "胸部" => HunterGearSlot.Chest,
        "Waist" or "腰" or "腰部" => HunterGearSlot.Waist,
        "Legs" or "腿" or "腿部" => HunterGearSlot.Legs,
        "Feet" or "脚" or "脚部" => HunterGearSlot.Feet,
        "Wrist" or "手腕" => HunterGearSlot.Wrist,
        "Hands" or "手" or "手部" => HunterGearSlot.Hands,
        _ => null
    };

    internal static string CleanTooltipText(string line) => ColorCodes().Replace(line, "").Trim();

    private static bool MatchesItemName(string name, string title)
    {
        if (title == name) return true;
        // The item catalog returns the base name. Random affixes appear in the visible item title.
        var nameStart = title.Length - name.Length;
        if (nameStart > 1 && title[nameStart - 1] == '之' && title.AsSpan(nameStart).SequenceEqual(name)) return true;
        const string suffixSeparator = " of ";
        return title.Length > name.Length + suffixSeparator.Length &&
            title.StartsWith(name + suffixSeparator, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\|c[0-9A-Fa-f]{8}|\|r", RegexOptions.CultureInvariant)]
    private static partial Regex ColorCodes();
    [GeneratedRegex(@"^([0-9]+(?:\.[0-9]+)?)\s*[-–]\s*([0-9]+(?:\.[0-9]+)?)\s*(?:点)?\s*(?:Damage|伤害)$", RegexOptions.CultureInvariant)]
    private static partial Regex DamageRange();
    [GeneratedRegex(@"^([0-9]+)\s*(?:点\s*)?(?:Armor|护甲)$", RegexOptions.CultureInvariant)]
    private static partial Regex ArmorLine();
    [GeneratedRegex(@"^\+\s*([0-9]+)\s*(Agility|敏捷|Ranged Attack Power|Attack Power|远程攻击强度|攻击强度)$", RegexOptions.CultureInvariant)]
    private static partial Regex StatLine();
    [GeneratedRegex(@"^(?:Requires Level|需要等级)\s*([0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex RequiredLevel();
}
