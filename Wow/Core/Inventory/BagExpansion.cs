using System.Globalization;
using System.Text.RegularExpressions;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Core.Inventory;

internal sealed record BagExpansionCandidate(Guid Id, uint EntryId, string Name, int Bag, int Slot);

internal sealed record BagExpansionInventory(SkillGameSession Session, bool CanEquip, int Capacity,
    Guid[] EquippedBags, BagExpansionCandidate[] Candidates)
{
    internal BagExpansionCandidate[] OpenableItems { get; init; } = [];
    internal IReadOnlySet<Guid> CarriedIds { get; init; } = new HashSet<Guid>();
    internal bool CanOpenItems => CanEquip && CarriedIds.Count < Capacity && OpenableItems.Length != 0;
    internal bool HasOpenSlot => EquippedBags.Contains(Guid.Empty);
}

internal sealed record BagExpansionAttempt(BagExpansionInventory Before, BagExpansionCandidate Candidate, int Slots)
{
    internal bool ConfirmedBy(BagExpansionInventory now) =>
        now.Session == Before.Session && now.Capacity == Before.Capacity + Slots &&
        now.EquippedBags.Length == Before.EquippedBags.Length &&
        now.EquippedBags.Where((bag, index) => Before.EquippedBags[index] == Guid.Empty).Contains(Candidate.Id) &&
        now.Candidates.All(bag => bag.Id != Candidate.Id);
}

internal enum BagExpansionResult { Finished, Deferred, Sent, Skipped }

internal interface IHuntBagExpansionSession
{
    Task<BagExpansionResult> TryExpandBagsAsync(HuntWorld world, CancellationToken token, bool fullBag = false);
}

internal static partial class BagExpansionRules
{
    internal static bool CanOpen(string name, IReadOnlyList<GearTooltipLine> lines)
        => CanOpen(name, lines, out _);

    internal static bool CanOpen(string name, IReadOnlyList<GearTooltipLine> lines, out bool locked)
    {
        locked = false;
        if (lines.Count < 2 || AutoEquipRules.CleanTooltipText(lines[0].Left) != name) return false;
        var canOpen = false;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var text = i == 0 ? "" : AutoEquipRules.CleanTooltipText(line.Left);
            if (LockHint().IsMatch(text) ||
                (!string.IsNullOrEmpty(line.Right) && LockHint().IsMatch(AutoEquipRules.CleanTooltipText(line.Right))))
            {
                locked = true;
                return false;
            }
            canOpen |= text is "<右键点击打开>" or "<Right Click to Open>" or "右键点击打开" or "Right Click to Open";
        }
        return canOpen;
    }

    [GeneratedRegex(@"已锁|上锁|加锁|锁定|锁住|钥匙|开锁|撬锁|\b(?:locked|keys?|lock\s*picking)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LockHint();

    internal const int MaximumContainerSlots = 128;

    internal static int? ReadCapacity(string name, IReadOnlyList<GearTooltipLine> lines)
    {
        if (lines.Count < 2 || AutoEquipRules.CleanTooltipText(lines[0].Left) != name) return null;
        foreach (var line in lines.Skip(1))
        {
            var capacity = CapacityLine().Match(AutoEquipRules.CleanTooltipText(line.Left));
            if (capacity.Success && int.TryParse(capacity.Groups[1].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var slots) && slots is > 0 and <= MaximumContainerSlots)
                return slots;
        }
        return null;
    }

    [GeneratedRegex(@"^([0-9]+)(?:\s*格\s*容器|\s+Slot Bag)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CapacityLine();
}
