using System.Drawing;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal interface IWowPointerObservationSource
{
    SkillObservation<EquipmentPointer> ObserveEquipmentPointer(SkillGameSession session, CancellationToken token);
}

internal interface IWowEquipmentObservationSource : IWowPointerObservationSource
{
    SkillObservation<EquipmentInventory> ObserveEquipmentInventory(SkillGameSession session, CancellationToken token);
    SkillObservation<EquipmentUi> ObserveBagUi(SkillGameSession session, CancellationToken token);
    SkillObservation<EquipmentUi> ObserveDiscardUi(SkillGameSession session, CancellationToken token) =>
        ObserveBagUi(session, token);
    SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token);
}

internal sealed record InventoryAccess(SkillGameSession Session, byte ClassId, int? Level, HuntLife Life,
    bool InCombat, bool Casting, Guid Selected);

internal interface IWowInventoryAccessSource
{
    SkillObservation<InventoryAccess> ObserveInventoryAccess(SkillGameSession session, bool equipment, CancellationToken token);
}

internal sealed partial class WowSkillReader : IWowInventoryAccessSource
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
        var memory = new WowSkillMemory(session.Module, _memory.Layout, ReadUncached)
        {
            UiDiagnostics = PanelLogger is null ? null : new(PanelLogger, session.ProcessId, "equipment",
                address => _process!.MemVirt2Phys(address), address => ReadUncached(address, 1).Length)
        };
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
        _equipmentLayout ??= WowInventoryLayout.Resolve(memory.Relative, InventoryLayoutScope.Equipment);
        return new(_equipmentUnits.ReadEquipmentInventory(session, _equipmentLayout, token), true);
    }

    public SkillObservation<InventoryAccess> ObserveInventoryAccess(SkillGameSession session, bool equipment, CancellationToken token)
    {
        var memory = EquipmentMemory(session);
        var hunt = HuntLayout(session);
        var levels = equipment ? _equipmentLevel ??= WowUnitLevelLayout.Resolve(memory.Relative) : null;
        return new(_equipmentUnits.ReadInventoryAccess(session, hunt, levels, PetCombat(), token), true);
    }

    public SkillObservation<EquipmentUi> ObserveEquipmentUi(SkillGameSession session, CancellationToken token) =>
        ObserveInventoryUi(session, token, equipment: true);

    public SkillObservation<EquipmentUi> ObserveBagUi(SkillGameSession session, CancellationToken token) =>
        ObserveInventoryUi(session, token, equipment: false);

    public SkillObservation<EquipmentUi> ObserveDiscardUi(SkillGameSession session, CancellationToken token) =>
        ObserveInventoryUi(session, token, equipment: false, discard: true);

    private SkillObservation<EquipmentUi> ObserveInventoryUi(SkillGameSession session, CancellationToken token,
        bool equipment, bool discard = false)
    {
        var memory = EquipmentMemory(session);
        var ui = (_equipmentUi ??= new(memory)).ReadEquipmentUi(session, token, equipment, discard);
        if (ui.Blocked || discard) return new(ui, true);
        return new(ui with
        {
            BagKey = _equipmentBindings.ObserveCommandKey("OPENALLBAGS", "SHIFT-B", token).Key ??
                _equipmentBindings.ObserveCommandKey("TOGGLEBACKPACK", "B", token).Key,
            CharacterKey = equipment ? _equipmentBindings.ObserveCommandKey("TOGGLECHARACTER0", "C", token).Key : null
        }, true);
    }

    public SkillObservation<EquipmentPointer> ObserveEquipmentPointer(SkillGameSession session, CancellationToken token) =>
        new((_equipmentUi ??= new(EquipmentMemory(session))).ReadEquipmentPointer(session), true);
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<InventoryAccess> InventoryAccessFacts = new("inventory.access",
        (source, session, _, token) => ((IWowInventoryAccessSource)source).ObserveInventoryAccess(session, equipment: true, token));
    private static readonly Channel<InventoryAccess> BagAccessFacts = new("inventory.bag_access",
        (source, session, _, token) => ((IWowInventoryAccessSource)source).ObserveInventoryAccess(session, equipment: false, token));
    private static readonly Channel<EquipmentInventory> EquipmentItems = new("inventory.equipment",
        (source, session, _, token) => ((IWowEquipmentObservationSource)source).ObserveEquipmentInventory(session, token));
    private static readonly Channel<EquipmentUi> BagUi = new("inventory.bag_ui",
        (source, session, _, token) => ((IWowEquipmentObservationSource)source).ObserveBagUi(session, token));
    private static readonly Channel<EquipmentUi> GearUi = new("inventory.equipment_ui",
        (source, session, _, token) => ((IWowEquipmentObservationSource)source).ObserveEquipmentUi(session, token));
    private static readonly Channel<EquipmentPointer> GearPointer = new("inventory.equipment_pointer",
        (source, session, _, token) => ((IWowPointerObservationSource)source).ObserveEquipmentPointer(session, token));

    private SkillObservation<T> ObserveInventoryWithAccess<T>(Channel<T> channel,
        PublishedWowSnapshot<InventoryAccess> publication, CancellationToken token) where T : class
    {
        var current = publication.Value;
        var collect = channel.Observe!;
        var allowed = current.Life == HuntLife.Alive && !current.InCombat && !current.Casting && !HoldsDefense(current.Selected);
        if (ReferenceEquals(channel, EquipmentItems))
        {
            if (!allowed || current.ClassId != 3)
                return (SkillObservation<T>)(object)new SkillObservation<EquipmentInventory>(
                    new(current.Session, current.Level, false, [], []), true);
            var items = (SkillObservation<EquipmentInventory>)(object)collect(reader, current.Session, Guid.Empty, token);
            return (SkillObservation<T>)(object)(items with { Value = items.Value with { Level = current.Level } });
        }
        return allowed ? collect(reader, current.Session, Guid.Empty, token) :
            (SkillObservation<T>)(object)new SkillObservation<BagExpansionInventory>(new(current.Session, false, 0, [], []), true);
    }

    internal Task<PublishedWowSnapshot<EquipmentInventory>?> TryScanEquipmentAsync(SkillGameSession session, CancellationToken token, bool confirming = true) =>
        confirming ? TryScanInventoryAsync(EquipmentItems, session, token) :
            TryOptionalBagScanAsync(EquipmentItems, session, token);

    internal Task<PublishedWowSnapshot<EquipmentInventory>?> TryReadEquipmentPublicationAsync(SkillGameSession session, CancellationToken token) =>
        ReadPublishedAsync(EquipmentItems, token, expectedSession: session);
    internal Task<EquipmentUi?> TryReadBagUiAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(BagUi, session, token);

    internal Task<EquipmentUi?> TryReadEquipmentUiAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(GearUi, session, token);
    internal Task<EquipmentPointer> ReadEquipmentPointerAsync(CancellationToken token) =>
        ReadForHuntAsync(GearPointer, token);

    internal Task<EquipmentPointer?> ReadPointerInSessionAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(GearPointer, session, token);

    internal Task<bool> TryToggleEquipmentWindowAsync(SkillGameSession session, AutoEquipSettings settings,
        bool character, bool open, string key, Func<string, CancellationToken, Task> press, CancellationToken token) =>
        TryToggleInventoryWindowAsync(GearUi, session, character, open, key, current =>
            Capture(EquipmentItems, current) is { CanEquip: true } inventory && inventory.Session == session &&
            settings.Allows(inventory.Level), press, token);

    private async Task<bool> TryToggleInventoryWindowAsync(Channel<EquipmentUi> channel, SkillGameSession session, bool character, bool open, string key,
        Func<CancellationToken, bool> canOpen, Func<string, CancellationToken, Task> press, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (open && !canOpen(token)) return false;
            if (Capture(channel, token) is not { Blocked: false } ui || ui.Session != session) return false;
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
