using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal interface IWowEquipmentObservationSource
{
    SkillObservation<EquipmentInventory> ObserveEquipmentInventory(SkillGameSession session, CancellationToken token);
    SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token);
    SkillObservation<EquipmentPointer> ObserveEquipmentPointer(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader
{
    private WowSkillMemory? _equipmentMemory;
    private WowSkillUnits _equipmentUnits = null!;
    private WowActionBindings _equipmentBindings = null!;
    private WowRecoveryUi? _equipmentUi;
    private WowInventoryLayout? _equipmentLayout;
    private WowInventoryLayout? _bagExpansionLayout;
    private WowUnitLevelLayout? _equipmentLevel;

    private WowSkillMemory EquipmentMemory(SkillGameSession session)
    {
        if (_equipmentMemory is not null) return _equipmentMemory;
        var memory = new WowSkillMemory(session.Module, _memory.Layout, ReadUncached);
        _equipmentUnits = new(memory);
        _equipmentBindings = new(memory);
        _equipmentUi = null;
        _equipmentLayout = null;
        _bagExpansionLayout = null;
        _equipmentLevel = null;
        return _equipmentMemory = memory;
    }

    public SkillObservation<EquipmentInventory> ObserveEquipmentInventory(SkillGameSession session, CancellationToken token)
    {
        var memory = EquipmentMemory(session);
        var hunt = HuntLayout(session);
        _equipmentLayout ??= WowInventoryLayout.Resolve(memory.Relative).WithDurability(memory.Relative);
        _equipmentLevel ??= WowUnitLevelLayout.Resolve(memory.Relative);
        return new(_equipmentUnits.ReadEquipmentInventory(session, _equipmentLayout, hunt, _equipmentLevel, _petCombat!, token), true);
    }

    public SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token)
    {
        var memory = EquipmentMemory(session);
        var ui = (_equipmentUi ??= new(memory)).ReadEquipmentUi(session, token);
        if (ui.Blocked) return new(ui, true);
        return new(ui with
        {
            BagKey = _equipmentBindings.ObserveCommandKey("OPENALLBAGS", "SHIFT-B", token).Key ??
                _equipmentBindings.ObserveCommandKey("TOGGLEBACKPACK", "B", token).Key,
            CharacterKey = _equipmentBindings.ObserveCommandKey("TOGGLECHARACTER0", "C", token).Key
        }, true);
    }

    public SkillObservation<EquipmentPointer> ObserveEquipmentPointer(SkillGameSession session, CancellationToken token) =>
        new((_equipmentUi ??= new(EquipmentMemory(session))).ReadEquipmentPointer(session), true);
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<EquipmentInventory> EquipmentItems = new("inventory.equipment",
        (source, session, _, token) => ((IWowEquipmentObservationSource)source).ObserveEquipmentInventory(session, token));
    private static readonly Channel<EquipmentUi> GearUi = new("inventory.equipment_ui",
        (source, session, _, token) => ((IWowEquipmentObservationSource)source).ObserveEquipmentUi(session, token));
    private static readonly Channel<EquipmentPointer> GearPointer = new("inventory.equipment_pointer",
        (source, session, _, token) => ((IWowEquipmentObservationSource)source).ObserveEquipmentPointer(session, token));

    internal Task<PublishedWowSnapshot<EquipmentInventory>?> TryReadEquipmentPublicationAsync(SkillGameSession session, CancellationToken token) =>
        ReadPublishedAsync(EquipmentItems, token, expectedSession: session);
    internal Task<EquipmentUi?> TryReadEquipmentUiAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(GearUi, session, token);
    internal Task<EquipmentPointer> ReadEquipmentPointerAsync(CancellationToken token) =>
        ReadForHuntAsync(GearPointer, token);

    internal Task<bool> TryToggleEquipmentWindowAsync(SkillGameSession session, AutoEquipSettings settings,
        bool character, bool open, string key, Func<string, CancellationToken, Task> press, CancellationToken token) =>
        TryToggleInventoryWindowAsync(session, character, open, key, current =>
            Capture(EquipmentItems, current) is { CanEquip: true } inventory && inventory.Session == session &&
            settings.Allows(inventory.Level), press, token);

    private async Task<bool> TryToggleInventoryWindowAsync(SkillGameSession session, bool character, bool open, string key,
        Func<CancellationToken, bool> canOpen, Func<string, CancellationToken, Task> press, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (open && !canOpen(token)) return false;
            if (Capture(GearUi, token) is not { Blocked: false } ui || ui.Session != session) return false;
            var visible = character ? ui.CharacterShown : ui.Bags.Length != 0;
            if (visible == open || (character ? ui.CharacterKey : ui.BagKey) != key) return false;
            await press(key, token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryEquipAsync(EquipmentInventory expected, EquipmentUpgrade upgrade, GearStats? wornStats,
        Rectangle bounds, AutoEquipSettings settings, Func<WowSnapshotStamp, CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!CanDispatchEquip(expected.Session, upgrade, settings, token)) return false;
            var generation = _publicationGeneration;
            if (Capture(GearUi, token) is not { Blocked: false } ui || generation != _publicationGeneration || ui.Session != expected.Session ||
                ui.Find(upgrade.Item)?.Bounds != bounds || !bounds.Contains(ui.Cursor.Position) ||
                AutoEquipRules.ReadTooltip(upgrade.Item.Name, upgrade.Item.Kind, ui.Tooltip) != upgrade.Stats ||
                !AutoEquipRules.Improves(upgrade.Stats, wornStats) ||
                (upgrade.Replaced is null) != (wornStats is null))
                return false;
            await dispatch(PublicationBoundary(EquipmentItems), token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryConfirmEquipmentBindAsync(SkillGameSession session, EquipmentUpgrade upgrade,
        EquipmentBindConfirmation expected, AutoEquipSettings settings, WowSnapshotStamp submitted,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!AutoEquipRules.RequiresBindConfirmation(upgrade.Item, upgrade.Stats) || !expected.Matches(upgrade) ||
                !CanDispatchEquip(session, upgrade, settings, token) ||
                Capture(GearUi, token) is not { Blocked: true } ui || ui.Session != session ||
                submitted.Generation != _publicationGeneration || ui.BindConfirmation != expected ||
                !expected.Bounds.Contains(ui.Cursor.Position)) return false;
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    private bool CanDispatchEquip(SkillGameSession session, EquipmentUpgrade upgrade, AutoEquipSettings settings, CancellationToken token) =>
        Capture(EquipmentItems, token) is { CanEquip: true, Level: int level } now && now.Session == session &&
        settings.Allows(level) && AutoEquipRules.CanUse(upgrade.Item, upgrade.Stats, level) && now.Candidates.Contains(upgrade.Item) &&
        now.Equipped.SingleOrDefault(item => item.Slot == upgrade.Stats.Slot) == upgrade.Replaced;
}
