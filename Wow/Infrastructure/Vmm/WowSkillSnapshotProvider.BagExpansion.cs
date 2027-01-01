using System.Drawing;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal interface IWowBagExpansionObservationSource
{
    SkillObservation<BagExpansionInventory> ObserveBagExpansion(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader
{
    public SkillObservation<BagExpansionInventory> ObserveBagExpansion(SkillGameSession session, CancellationToken token)
    {
        var memory = EquipmentMemory(session);
        var layout = _bagExpansionLayout ??= _equipmentLayout ??
            WowInventoryLayout.Resolve(memory.Relative, InventoryLayoutScope.NamedItems);
        return new(_equipmentUnits.ReadBagExpansionContents(session, layout, token), true);
    }
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<BagExpansionInventory> BagExpansion = new("inventory.bag_expansion",
        (source, session, _, token) => ((IWowBagExpansionObservationSource)source).ObserveBagExpansion(session, token));

    internal Task<PublishedWowSnapshot<BagExpansionInventory>?> TryReadBagExpansionPublicationAsync(
        SkillGameSession session, CancellationToken token, bool confirming = false) =>
        confirming ? TryScanInventoryAsync(BagExpansion, session, token) :
            TryOptionalBagScanAsync(BagExpansion, session, token);

    internal Task<bool> TryToggleBagExpansionWindowAsync(SkillGameSession session, bool open, string key,
        Func<string, CancellationToken, Task> press, CancellationToken token) =>
        TryToggleInventoryWindowAsync(BagUi, session, character: false, open, key, current =>
            Capture(BagExpansion, current) is { CanEquip: true } inventory && inventory.Session == session &&
            (inventory.CanOpenItems || inventory.HasOpenSlot && inventory.Candidates.Length != 0), press, token);

    internal async Task<bool> TryOpenLootItemAsync(SkillGameSession session, BagExpansionCandidate item, Rectangle bounds,
        Func<WowSnapshotStamp, CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Capture(BagExpansion, token, requireComplete: true) is not { CanOpenItems: true } now ||
                now.Session != session || !now.OpenableItems.Contains(item)) return false;
            var generation = _publicationGeneration;
            if (Capture(BagUi, token, requireComplete: true) is not { Blocked: false } ui ||
                generation != _publicationGeneration || ui.Session != session ||
                ui.Find(item.Bag, item.Slot)?.Bounds != bounds || !bounds.Contains(ui.Cursor.Position) ||
                !BagExpansionRules.CanOpen(item.Name, ui.Tooltip)) return false;
            token.ThrowIfCancellationRequested();
            await dispatch(PublicationBoundary(BagExpansion), token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryInstallBagAsync(SkillGameSession session, BagExpansionCandidate candidate, Rectangle bounds,
        Func<BagExpansionAttempt, WowSnapshotStamp, CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Capture(BagExpansion, token) is not { CanEquip: true, HasOpenSlot: true } now || now.Session != session ||
                !now.Candidates.Contains(candidate)) return false;
            var generation = _publicationGeneration;
            if (Capture(BagUi, token) is not { Blocked: false } ui || generation != _publicationGeneration || ui.Session != session ||
                ui.Find(candidate.Bag, candidate.Slot)?.Bounds != bounds || !bounds.Contains(ui.Cursor.Position) ||
                BagExpansionRules.ReadCapacity(candidate.Name, ui.Tooltip) is not int capacity) return false;
            token.ThrowIfCancellationRequested();
            await dispatch(new(now, candidate, capacity), PublicationBoundary(BagExpansion), token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }
}
