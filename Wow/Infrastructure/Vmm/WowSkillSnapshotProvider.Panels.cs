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
        var step = "lookup";
        try
        {
            var frame = Get(globals, key);
            Require(frame.Kind is Nil or TableType, "Unexpected panel type");
            if (frame.Kind != TableType) return false;
            step = "native";
            var native = Native(Table(frame));
            step = "visibility";
            return FrameShown(native, key);
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
        {
            error.Data["panelFrame"] = key;
            error.Data["panelStep"] = step;
            throw;
        }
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

    internal HuntPanels ReadPanels(SkillGameSession session, bool selection = false,
        Action<WowDmaShortReadException>? optionalVisibilityFailure = null, bool strictMovement = false)
    {
        var (state, globals) = ReadFrameScript();
        var movement = optionalVisibilityFailure != null || strictMovement;
        bool Detected(Func<bool> read)
        {
            try { return read(); }
            catch (WowDmaShortReadException error) when (optionalVisibilityFailure != null &&
                error.RequestedBytes == 1 && error.Data["panelStep"] is "visibility")
            {
                optionalVisibilityFailure(error);
                return false;
            }
        }
        bool Visible(string key) => Detected(() => PanelShown(globals, key));
        bool ListedVisible(ulong table, string key)
        {
            var native = Native(table);
            return Detected(() =>
            {
                try { return FrameShown(native, key, child: true); }
                catch (WowDmaShortReadException error)
                {
                    error.Data["panelFrame"] = key;
                    error.Data["panelStep"] = "visibility";
                    throw;
                }
            });
        }
        bool BlocksMovement(ulong dialog)
        {
            if (!ListedVisible(dialog, "StaticPopup")) return false;
            var which = Get(dialog, "which");
            // Recovery owns these prompts. Escape can open the menu instead of dismissing them.
            return which.Kind != String || Text(which) is not ("DEATH" or "RECOVER_CORPSE");
        }
        var map = Visible("WorldMapFrame");
        var active = ReadManagedPanels(globals).Where(panel => panel.Kind == TableType).ToHashSet();
        var managedOpen = movement ? active.Any(panel => ListedVisible(panel.Address, "UIPanel")) : active.Count != 0;
        // Selection only needs to know whether a panel is active. Dormant service frames can be unmapped.
        var frames = !selection && !map && active.Count != 0
            ? ShortcutFrames.Keys.Where(key => active.Contains(Get(globals, key))).ToArray() : [];
        var other = frames.Length != 0;
        // Ordinary locomotion does not need bag visibility. Selection, pending
        // trades and confirmation after Escape still use the strict read.
        var bags = optionalVisibilityFailure is null && !map && !other && (!selection || !managedOpen) && (Visible("ContainerFrameCombinedBags") ||
            Enumerable.Range(1, 13).Any(i => Visible($"ContainerFrame{i}")));
        var blocked = !map && !bags && !other && (managedOpen ||
            (movement ? ShownDialogs(globals).Any(BlocksMovement) : ShownDialogs(globals).Length != 0) ||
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
    SkillObservation<HuntPanels> ObserveStrictMovementPanels(SkillGameSession session, CancellationToken token) =>
        ObserveSelectionPanels(session, token);
    SkillObservation<HuntPanels> ObserveMovementPanels(SkillGameSession session, CancellationToken token,
        Action<WowDmaShortReadException> report) => ObserveSelectionPanels(session, token);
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

    public SkillObservation<HuntPanels> ObserveStrictMovementPanels(SkillGameSession session, CancellationToken token)
    {
        var memory = EquipmentMemory(session);
        return new((_equipmentUi ??= new(memory)).ReadPanels(session, selection: true, strictMovement: true), true);
    }

    public SkillObservation<HuntPanels> ObserveMovementPanels(SkillGameSession session, CancellationToken token,
        Action<WowDmaShortReadException> report)
    {
        var memory = EquipmentMemory(session);
        return new((_equipmentUi ??= new(memory)).ReadPanels(session, selection: true, optionalVisibilityFailure: report), true);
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
    private static readonly Channel<HuntPanels> MovementPanels = new("hunt.movement_panels",
        (source, session, _, token) => ((IWowPanelSource)source).ObserveStrictMovementPanels(session, token));

    private WowSnapshotStamp? _panelCloseBoundary;

    internal async Task<bool> ClearActionPanelsAsync(SkillGameSession session,
        Func<CancellationToken, Task> close, CancellationToken token, string action)
    {
        const int closeWindowMs = 2200;
        var movement = action is "move" or "face";
        var nextClose = 0L;
        var attempts = 0;
        var start = Environment.TickCount64;
        var polls = 0;
        var incomplete = 0;
        HuntPanels? lastOpen = null;
        var timeout = "snapshot_timeout";
        bool Failed(string reason)
        {
            logger.Warn("hunt.panel.check_failed", new Dictionary<string, object?>
            {
                ["action"] = action, ["reason"] = reason, ["processId"] = session.ProcessId,
                ["elapsedMs"] = Environment.TickCount64 - start, ["polls"] = polls,
                ["incompletePolls"] = incomplete, ["closeAttempts"] = attempts,
                ["lastMap"] = lastOpen?.Map, ["lastBags"] = lastOpen?.Bags,
                ["lastBlocked"] = lastOpen?.Blocked, ["lastFrames"] = string.Join(",", lastOpen?.ActiveFrames ?? [])
            });
            return false;
        }
        // A transient dialog can outlive the last Escape. Give it a short passive
        // confirmation window without sending another key or relaxing freshness.
        while (Environment.TickCount64 - start < closeWindowMs +
            (movement && attempts > 0 && lastOpen?.Blocked == true ? 2000 : 0))
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                polls++;
                // After Escape require strict visibility on the same channel and a newer publication.
                var boundary = _panelCloseBoundary;
                var channel = boundary is { } prior
                    ? (prior.Channel == MovementPanels.Name ? MovementPanels : Panels)
                    : (movement ? MovementPanels : Panels);
                var optional = movement && boundary is null && !HasPendingTrade();
                var current = CaptureInputPublication(channel, token,
                    new(AllowOptionalPanelVisibility: optional, PanelAction: action), out var fields);
                // An optional observation cannot authorize Escape or publish a
                // fictitious closed panel. Movement still verifies its own pose.
                if (optional && fields.OptionalPanelUnavailable)
                    return _session == session && !HasPendingTrade() && CanStartMovement;
                if (current != null && fields.Complete)
                {
                    if (current.Value.Session != session) return Failed("session_changed");
                    if (boundary is { } last && !current.Stamp.IsAfter(last)) return Failed("confirmation_not_newer");
                    if (!current.Value.AnyOpen)
                    {
                        _panelCloseBoundary = null;
                        return true;
                    }
                    lastOpen = current.Value;
                    timeout = "still_open";
                    if (HasPendingTrade()) return Failed("pending_trade");
                    if (Environment.TickCount64 >= nextClose && Environment.TickCount64 - start < closeWindowMs)
                    {
                        if (attempts >= 6)
                        {
                            if (!movement || !current.Value.Blocked) return Failed("close_limit");
                            nextClose = long.MaxValue;
                        }
                        else
                        {
                            token.ThrowIfCancellationRequested();
                            _panelCloseBoundary = current.Stamp;
                            await close(token).ConfigureAwait(false);
                            attempts++;
                            nextClose = Environment.TickCount64 + 300;
                        }
                    }
                }
                else
                {
                    incomplete++;
                    if (optional) return Failed("session_unconfirmed");
                    timeout = boundary is null ? "snapshot_timeout" : "confirmation_timeout";
                }
            }
            finally { _gate.Release(); }
            await Task.Delay(60, token).ConfigureAwait(false);
        }
        return Failed(timeout);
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
