using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record HuntPanels(SkillGameSession Session, bool Map, bool Bags, bool Blocked, string? BagKey,
    string[]? ActiveFrames = null)
{
    internal bool OtherOpen => ActiveFrames is { Length: > 0 };
    internal bool AnyOpen => Map || Bags || Blocked || OtherOpen;
    internal bool Matches(string key) => ActiveFrames?.Any(frame => WowRecoveryUi.ShortcutFrames[frame].Contains(key)) == true;

    internal string? OpenKey(bool bags, PanelKey key = PanelKey.M) =>
        Blocked || Map || Bags || OtherOpen || !Enum.IsDefined(key) ? null : bags ? BagKey : key.ToString();
}

internal sealed record MapWindow(SkillGameSession Session, bool Shown);

internal sealed partial class WowRecoveryUi
{
    internal MapWindow ReadMapWindow(SkillGameSession session)
    {
        var (state, globals) = ReadFrameScript();
        var shown = PanelShown(globals, "WorldMapFrame");
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state, "Panel state changed");
        return new(session, shown);
    }

    private bool PanelShown(ulong globals, string key)
    {
        var frame = Get(globals, key);
        Require(frame.Kind is Nil or TableType, "Unexpected panel type");
        return frame.Kind == TableType && FrameShown(Native(Table(frame)));
    }

    // Several shortcuts share a parent window or select different tabs in the same frame.
    internal static readonly IReadOnlyDictionary<string, string[]> ShortcutFrames = new Dictionary<string, string[]>
    {
        ["QuestLogFrame"] = ["L"], ["SpellBookFrame"] = ["P"], ["PlayerSpellsFrame"] = ["P"],
        ["FriendsFrame"] = ["O"], ["SocialUIFrame"] = ["O"],
        ["GuildFrame"] = ["J"], ["CommunitiesFrame"] = ["J"],
        ["CharacterFrame"] = ["C", "U"], ["ProfessionsFrame"] = ["K"],
        // Other managed windows prevent opening a shortcut but never authorize a toggle.
        ["PVPFrame"] = [], ["PVPUIFrame"] = [], ["PVEFrame"] = [], ["LFGParentFrame"] = [],
        ["PlayerTalentFrame"] = [], ["TalentFrame"] = [], ["EncounterJournal"] = []
    };

    internal HuntPanels ReadPanels(SkillGameSession session, bool selection = false)
    {
        var (state, globals) = ReadFrameScript();
        bool Visible(string key) => PanelShown(globals, key);
        var map = Visible("WorldMapFrame");
        var active = ReadManagedPanels(globals).Where(panel => panel.Kind == TableType).ToHashSet();
        // Selection only needs to know whether a panel is active. Dormant service frames can be unmapped.
        var frames = !selection && !map && active.Count != 0
            ? ShortcutFrames.Keys.Where(key => active.Contains(Get(globals, key))).ToArray() : [];
        var other = frames.Length != 0;
        var bags = !map && !other && (!selection || active.Count == 0) && (Visible("ContainerFrameCombinedBags") ||
            Enumerable.Range(1, 13).Any(i => Visible($"ContainerFrame{i}")));
        var blocked = !map && !bags && !other && (active.Count != 0 || ShownDialogs(globals).Length != 0 ||
            Visible("LootFrame") || Visible("GameMenuFrame"));
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state &&
            active.SetEquals(ReadManagedPanels(globals).Where(panel => panel.Kind == TableType)), "Panel state changed");
        return new(session, map, bags, blocked, null, frames);
    }
}

internal interface IWowPanelSource
{
    SkillObservation<MapWindow> ObserveMapWindow(SkillGameSession session);
    SkillObservation<HuntPanels> ObservePanels(SkillGameSession session, CancellationToken token);
    SkillObservation<HuntPanels> ObserveSelectionPanels(SkillGameSession session, CancellationToken token) =>
        ObservePanels(session, token);
}

internal sealed partial class WowSkillReader : IWowPanelSource
{
    public SkillObservation<MapWindow> ObserveMapWindow(SkillGameSession session)
    {
        var memory = EquipmentMemory(session);
        return new((_equipmentUi ??= new(memory)).ReadMapWindow(session), true);
    }

    public SkillObservation<HuntPanels> ObserveSelectionPanels(SkillGameSession session, CancellationToken token)
    {
        var memory = EquipmentMemory(session);
        return new((_equipmentUi ??= new(memory)).ReadPanels(session, selection: true), true);
    }

    public SkillObservation<HuntPanels> ObservePanels(SkillGameSession session, CancellationToken token)
    {
        var memory = EquipmentMemory(session);
        var panels = (_equipmentUi ??= new(memory)).ReadPanels(session);
        if (!panels.Blocked && !panels.Map && !panels.Bags && !panels.OtherOpen)
            panels = panels with { BagKey = _equipmentBindings.ObserveCommandKey("OPENALLBAGS", "SHIFT-B", token).Key ??
                _equipmentBindings.ObserveCommandKey("TOGGLEBACKPACK", "B", token).Key };
        return new(panels, true);
    }
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<MapWindow> MapUi = new("hunt.map_window",
        (source, session, _, _) => ((IWowPanelSource)source).ObserveMapWindow(session));

    internal async Task<bool> CheckMapAsync(SkillGameSession session,
        Func<CancellationToken, Task> close, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var map = Capture(MapUi, token, requireComplete: true);
            if (map?.Session != session) return false;
            if (!map.Shown) return true;
            token.ThrowIfCancellationRequested();
            await close(token).ConfigureAwait(false);
            return false;
        }
        finally { _gate.Release(); }
    }

    private static readonly Channel<HuntPanels> Panels = new("hunt.panels",
        (source, session, _, token) => ((IWowPanelSource)source).ObservePanels(session, token));

    internal async Task<bool> ClearActionPanelsAsync(SkillGameSession session,
        Func<CancellationToken, Task> close, CancellationToken token)
    {
        WowSnapshotStamp? boundary = null;
        var nextClose = 0L;
        var attempts = 0;
        var start = Environment.TickCount64;
        while (Environment.TickCount64 - start < 2200)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                // Use the same visibility-only read as mouse selection, without resolving bag bindings.
                var current = CaptureInputPublication(Panels, token, default, out var fields);
                if (current != null && fields.Complete)
                {
                    if (current.Value.Session != session || boundary is { } last && !current.Stamp.IsAfter(last))
                        return false;
                    if (!current.Value.AnyOpen) return true;
                    if (HasPendingTrade()) return false;
                    if (Environment.TickCount64 >= nextClose)
                    {
                        if (attempts >= 6) return false;
                        boundary = current.Stamp;
                        token.ThrowIfCancellationRequested();
                        await close(token).ConfigureAwait(false);
                        attempts++;
                        nextClose = Environment.TickCount64 + 300;
                    }
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(60, token).ConfigureAwait(false);
        }
        return false;
    }

    internal async Task<bool> TryPanelActionAsync(SkillGameSession session, bool opening,
        Func<HuntPanels, CancellationToken, Task<bool>> action, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (opening && (CaptureInputPublication(World, token, default, out _)?.Value is not
                { Life: HuntLife.Alive, Session: var current } || current != session)) return false;
            var ui = Capture(Panels, token, requireComplete: true);
            if (ui?.Session != session) return false;
            token.ThrowIfCancellationRequested();
            return await action(ui, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
