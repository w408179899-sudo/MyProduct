using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    private SkillGameSession? _equipmentScope;
    private EquipmentInventory? _scannedEquipment;
    private readonly Dictionary<Guid, EquipmentSubmission> _equipmentRequests = [];

    public async Task<bool> TryUpgradeEquipmentAsync(HuntWorld world, AutoEquipSettings settings, CancellationToken token)
    {
        if (world.Life != HuntLife.Alive || !settings.Allows(world.PlayerLevel)) return false;
        if (_equipmentScope != world.Session)
        {
            _equipmentScope = world.Session;
            _scannedEquipment = null;
            _equipmentRequests.Clear();
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(12));
        var scanToken = budget.Token;
        string? openedBags = null;
        string? openedCharacter = null;
        EquipmentSubmission? sent = null;
        try
        {
            var publication = await snapshots.TryScanEquipmentAsync(world.Session, scanToken,
                confirming: _equipmentRequests.Count != 0).ConfigureAwait(false);
            if (publication?.Value is not { CanEquip: true, Level: int level } inventory || inventory.Session != world.Session)
                return false;
            foreach (var submission in _equipmentRequests.Values)
                ObserveEquipmentResult(submission, publication);
            if (!settings.Allows(level)) return false;
            var candidates = CandidatesToInspect(inventory).Where(item => !_equipmentRequests.ContainsKey(item.Id)).ToArray();
            if (candidates.Length == 0)
            {
                _scannedEquipment = inventory;
                return false;
            }
            await ClosePanelAsync(token).ConfigureAwait(false);
            var ui = await snapshots.TryReadEquipmentUiAsync(world.Session, scanToken).ConfigureAwait(false);
            if (ui is not { Blocked: false } || ui.Session != world.Session) return false;
            await ReleaseCameraAsync().ConfigureAwait(false);
            if (!candidates.Any(item => ui.Find(item) is not null))
            {
                if (ui.Bags.Length != 0 || ui.BagKey is not { } bagKey ||
                    !await Toggle(character: false, open: true, bagKey, scanToken).ConfigureAwait(false)) return false;
                openedBags = bagKey;
                ui = await WaitForUiAsync(world.Session, view => view.Bags.Length != 0, scanToken).ConfigureAwait(false);
                if (ui is null) return false;
            }

            var details = new List<(BagGear Item, GearStats Stats)>();
            var incomplete = false;
            foreach (var candidate in candidates)
            {
                var view = await snapshots.TryReadEquipmentUiAsync(world.Session, scanToken).ConfigureAwait(false);
                if (view is not { Blocked: false } || view.Session != world.Session) return false;
                if (view.Find(candidate) is not { } slot) { incomplete = true; continue; }
                var stats = await ReadGearAsync(world.Session, slot.Bounds, candidate.Name, candidate.Kind, null, scanToken)
                    .ConfigureAwait(false);
                if (stats is null) { incomplete = true; continue; }
                if (AutoEquipRules.CanUse(candidate, stats, level)) details.Add((candidate, stats));
            }
            if (details.Any(entry => inventory.Equipped.Any(worn => worn.Slot == entry.Stats.Slot)) && !ui.CharacterShown)
            {
                if (ui.CharacterKey is not { } characterKey ||
                    !await Toggle(character: true, open: true, characterKey, scanToken).ConfigureAwait(false)) return false;
                openedCharacter = characterKey;
                ui = await WaitForUiAsync(world.Session, view => view.CharacterShown, scanToken).ConfigureAwait(false);
                if (ui is null) return false;
            }

            foreach (var best in details.GroupBy(entry => entry.Stats.Slot)
                         .OrderBy(group => group.Key == HunterGearSlot.Ranged ? 0 : (int)group.Key)
                         .Select(group => group.MaxBy(entry => AutoEquipRules.Score(entry.Stats))))
            {
                var worn = inventory.Equipped.SingleOrDefault(item => item.Slot == best.Stats.Slot);
                GearStats? wornStats = null;
                if (worn is not null)
                {
                    if (worn.Name is null || !ui.Equipped.TryGetValue(worn.Slot, out var wornBounds))
                    { incomplete = true; continue; }
                    wornStats = await ReadGearAsync(world.Session, wornBounds, worn.Name, best.Item.Kind, worn.Slot, scanToken)
                        .ConfigureAwait(false);
                    if (wornStats is null) { incomplete = true; continue; }
                }
                if (!AutoEquipRules.Improves(best.Stats, wornStats)) continue;
                var view = await snapshots.TryReadEquipmentUiAsync(world.Session, scanToken).ConfigureAwait(false);
                if (view is not { Blocked: false } || view.Session != world.Session || view.Find(best.Item) is not { } slot)
                    return false;
                var currentStats = await ReadGearAsync(world.Session, slot.Bounds, best.Item.Name, best.Item.Kind, null, scanToken)
                    .ConfigureAwait(false);
                if (currentStats != best.Stats) return false;
                var upgrade = new EquipmentUpgrade(best.Item, best.Stats, worn);
                // A tooltip may be rebuilt between the hover read and the dispatch guard.
                for (var attempt = 0; attempt < 3 && sent is null; attempt++)
                {
                    await snapshots.TryEquipAsync(inventory, upgrade, wornStats, slot.Bounds, settings, async (submitted, cancellation) =>
                    {
                        sent = new(upgrade, submitted);
                        _equipmentRequests.Add(upgrade.Item.Id, sent);
                        await ClickInventoryAsync(InputMouseButton.Right, cancellation).ConfigureAwait(false);
                    }, scanToken).ConfigureAwait(false);
                    if (sent is null) await Task.Delay(75, scanToken).ConfigureAwait(false);
                }
                if (sent is null) return false;
                if (!await ConfirmEquipAsync(world.Session, sent, settings, scanToken).ConfigureAwait(false))
                    LogEquipmentResult("hunt.equipment.unconfirmed", upgrade);
                return true;
            }
            if (!incomplete) _scannedEquipment = inventory;
            return false;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && scanToken.IsCancellationRequested)
        {
            if (sent is not null) logger?.Warn("hunt.equipment.unconfirmed");
            return sent is not null;
        }
        catch (MouseMovementTimeoutException error)
        {
            logger?.Warn("hunt.equipment.cursor_timeout", new Dictionary<string, object?> { ["reason"] = error.Message });
            return sent is not null;
        }
        finally
        {
            if (openedCharacter is not null || openedBags is not null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    if (openedCharacter is not null)
                        await Toggle(character: true, open: false, openedCharacter, cleanup.Token).ConfigureAwait(false);
                    if (openedBags is not null)
                        await Toggle(character: false, open: false, openedBags, cleanup.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cleanup.IsCancellationRequested) { }
            }
        }

        IEnumerable<BagGear> CandidatesToInspect(EquipmentInventory next)
        {
            if (_scannedEquipment is not { } previous || next.Level != previous.Level ||
                !next.Equipped.SequenceEqual(previous.Equipped))
                return next.Candidates;
            if (next.Candidates.SequenceEqual(previous.Candidates)) return [];
            if (next.Candidates.Length <= previous.Candidates.Length) return next.Candidates;

            // Only reuse a completed scan when every old item is still in its original slot.
            var scanned = previous.Candidates.ToHashSet();
            return scanned.IsSubsetOf(next.Candidates)
                ? next.Candidates.Where(item => !scanned.Contains(item))
                : next.Candidates;
        }

        async Task<bool> Toggle(bool character, bool open, string key, CancellationToken cancellation)
        {
            await _panels.WaitAsync(cancellation).ConfigureAwait(false);
            return await snapshots.TryToggleEquipmentWindowAsync(world.Session, settings, character, open, key,
                PressPanelAsync, cancellation).ConfigureAwait(false);
        }
    }

    private async Task<GearStats?> ReadGearAsync(SkillGameSession session, Rectangle bounds, string name,
        HunterGearKind kind, HunterGearSlot? wornSlot, CancellationToken token)
    {
        await MoveToInventoryControlAsync(session, bounds, token).ConfigureAwait(false);
        var ui = await WaitForUiAsync(session, now =>
            bounds.Contains(now.Cursor.Position) && now.Tooltip.Length > 0 &&
            (wornSlot is { } slot ? now.Equipped.GetValueOrDefault(slot) == bounds : now.Bags.Any(bag => bag.Bounds == bounds)),
            token).ConfigureAwait(false);
        return ui is null ? null : AutoEquipRules.ReadTooltip(name, kind, ui.Tooltip, wornSlot);
    }

    private async Task MoveToInventoryControlAsync(SkillGameSession session, Rectangle bounds, CancellationToken token)
    {
        var mover = new FeedbackMouseMover(input, async cancellation =>
        {
            var now = await snapshots.ReadEquipmentPointerAsync(cancellation).ConfigureAwait(false);
            if (now.Session != session) throw new MouseMovementTimeoutException("移动到装备格期间角色会话已变化。");
            return now.Cursor;
        }, movementMode: pointMouseMovement, logger: logger, context: "equipment");
        await mover.MoveAsync(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), token,
                arrivalTolerance: 3, targetSize: bounds.Size)
            .ConfigureAwait(false);
        // Hover handlers can populate the tooltip on the next UI frame.
        await Task.Delay(60, token).ConfigureAwait(false);
    }

    private Task<EquipmentUi?> WaitForBagUiAsync(SkillGameSession session, Func<EquipmentUi, bool> ready, CancellationToken token) =>
        WaitForUiAsync(session, ready, token, bagsOnly: true);

    private async Task<EquipmentUi?> WaitForUiAsync(SkillGameSession session, Func<EquipmentUi, bool> ready,
        CancellationToken token, bool bagsOnly = false)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var ui = await (bagsOnly ? snapshots.TryReadBagUiAsync(session, token) :
                snapshots.TryReadEquipmentUiAsync(session, token)).ConfigureAwait(false);
            if (ui is not null && (ui.Blocked || ui.Session != session)) return null;
            if (ui is not null && ready(ui)) return ui;
            await Task.Delay(65, token).ConfigureAwait(false);
        }
        return null;
    }

    private async Task<bool> ConfirmEquipAsync(SkillGameSession session, EquipmentSubmission submission, AutoEquipSettings settings,
        CancellationToken token)
    {
        var upgrade = submission.Upgrade;
        var bindSent = false;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await Task.Delay(120, token).ConfigureAwait(false);
            var now = await snapshots.TryReadEquipmentPublicationAsync(session, token).ConfigureAwait(false);
            if (now is not null)
            {
                if (now.Value.Session != session || !now.Value.CanEquip) return false;
                if (ObserveEquipmentResult(submission, now)) return true;
                if (submission.Finished) return false;
            }
            var ui = await snapshots.TryReadEquipmentUiAsync(session, token).ConfigureAwait(false);
            if (ui is not null && ui.Session != session) return false;
            if (ui is not { Blocked: true } || bindSent) continue;
            if (!AutoEquipRules.RequiresBindConfirmation(upgrade.Item, upgrade.Stats) ||
                ui.BindConfirmation is not { } popup || !popup.Matches(upgrade)) return false;
            await MoveToInventoryControlAsync(session, popup.Bounds, token).ConfigureAwait(false);
            if (!await snapshots.TryConfirmEquipmentBindAsync(session, upgrade, popup, settings, submission.Stamp,
                    cancellation => ClickInventoryAsync(InputMouseButton.Left, cancellation), token).ConfigureAwait(false)) return false;
            bindSent = true;
        }
        return false;
    }

    private bool ObserveEquipmentResult(EquipmentSubmission submission, PublishedWowSnapshot<EquipmentInventory> snapshot)
    {
        if (submission.Finished) return false;
        if (snapshot.Stamp.Generation != submission.Stamp.Generation)
        {
            submission.Finished = true;
            return false;
        }
        var upgrade = submission.Upgrade;
        if (!snapshot.Stamp.IsAfter(submission.Stamp) ||
            !snapshot.Value.Equipped.Any(item => item.Id == upgrade.Item.Id && item.Slot == upgrade.Stats.Slot)) return false;
        submission.Finished = true;
        LogEquipmentResult("hunt.equipment.confirmed", upgrade);
        return true;
    }

    private void LogEquipmentResult(string eventName, EquipmentUpgrade upgrade) => logger?.Info(eventName,
        new Dictionary<string, object?> { ["item"] = upgrade.Item.Name, ["slot"] = upgrade.Stats.Slot });

    private sealed record EquipmentSubmission(EquipmentUpgrade Upgrade, WowSnapshotStamp Stamp)
    {
        internal bool Finished { get; set; }
    }

    private async Task ClickInventoryAsync(InputMouseButton button, CancellationToken token)
    {
        try
        {
            await input.MouseDownAsync(button, token).ConfigureAwait(false);
            await Task.Delay(MouseHold, token).ConfigureAwait(false);
        }
        finally
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (!(await input.MouseUpAsync(button, release.Token).ConfigureAwait(false)).Success)
                await ReleaseAsync(release.Token).ConfigureAwait(false);
        }
    }
}
