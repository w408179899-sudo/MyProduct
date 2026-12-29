using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record SelectionTrackingFrame(SkillGameSession Session, Guid Candidate, Guid SelectedTarget,
    HuntLife Life, bool? OnTaxi, HuntRoutePoint PlayerPosition, HuntRoutePoint? Position, bool Alive,
    CameraProjection? Camera, CursorSnapshot Cursor);

internal interface IWowSelectionTrackingSource
{
    SkillObservation<SelectionTrackingFrame> ObserveSelectionTracking(SkillGameSession session, Guid candidate,
        CancellationToken token);
}

internal sealed partial class WowSkillReader : IWowSelectionTrackingSource
{
    public SkillObservation<SelectionTrackingFrame> ObserveSelectionTracking(SkillGameSession session, Guid candidate,
        CancellationToken token)
    {
        var pose = ObserveHuntPose(session, token);
        var units = _units.ReadSelectionTracking(session, candidate, HuntLayout(session), TaxiLayout(), token);
        var cursor = (_recoveryUi ??= new(_memory)).ReadTrackingCursor();
        var position = _units.ReadTrackingPosition(candidate);
        return new(new(session, candidate, units.Selected, units.Life, units.Taxi, units.PlayerPosition,
            position, units.Alive, pose.Value.Fields.Camera?.Projection, cursor),
            pose.Complete && pose.Value.Fields.Camera?.Projection is not null && units.Taxi.HasValue);
    }
}

internal sealed partial class WowSkillUnits
{
    private UnitRef? _trackingTarget;

    internal HuntRoutePoint? ReadTrackingPosition(Guid candidate)
    {
        if (_trackingTarget is null) return null;
        Require(_trackingTarget.Guid == candidate && Valid(_trackingTarget), "吸附目标身份已变化。");
        return ToPoint(Position(_trackingTarget, uncached: true));
    }

    internal (Guid Selected, HuntLife Life, bool? Taxi, HuntRoutePoint PlayerPosition,
        HuntRoutePoint? Position, bool Alive) ReadSelectionTracking(SkillGameSession session, Guid candidate,
        WowHuntLayout hunt, WowTaxiLayout? taxi, CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var unit = Find(ref _trackingTarget, manager, 0x88, candidate, token);
        var selector = memory.ReadUncached(memory.ModuleAddress(memory.Layout.SelectedTarget), 16);
        var position = unit is null ? (HuntRoutePoint?)null : ToPoint(Position(unit, uncached: true));
        var alive = unit is not null && Health(unit.Object, uncached: true).Alive;
        var life = Life(player, hunt);
        var flight = ReadTaxiFlag(player, taxi);
        var playerPosition = ToPoint(Position(player, uncached: true));
        Require(Valid(player) && (unit is null || Valid(unit)) &&
            memory.ReadUncached(memory.ModuleAddress(memory.Layout.SelectedTarget), 16).AsSpan().SequenceEqual(selector) &&
            Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "吸附期间角色或目标身份已变化。");
        return (new Guid(selector), life, flight, playerPosition, position, alive);
    }
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<SelectionTrackingFrame> SelectionTracking = new("hunt.selection_tracking",
        (source, session, candidate, token) =>
            ((IWowSelectionTrackingSource)source).ObserveSelectionTracking(session, candidate, token), Partitioned: true);

    internal async Task<SelectionTrackingFrame?> ReadSelectionTrackingAsync(SkillGameSession session, Guid candidate,
        CancellationToken token, WowSnapshotStamp? after = null) =>
        (await ReadPublishedAsync(SelectionTracking, token, candidate, after, expectedSession: session).ConfigureAwait(false))?.Value;

    internal async Task<bool?> TrySelectionTrackingClickAsync(SkillGameSession session, Guid candidate,
        Func<SelectionTrackingFrame, bool> canClick, CancellationToken token, Action<WowSnapshotStamp>? onSubmitted = null,
        Action<WowSnapshotStamp>? onTrackingSubmitted = null)
    {
        if (keyboard is null) throw new InvalidOperationException("只读会话无法点击。");
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var panels = CaptureInputPublication(Panels, token, new(PanelAction: "mouse_select"), out var panelFields)?.Value;
            var ui = CaptureInputPublication(RecoveryUi, token, default, out var uiFields)?.Value;
            if (panels?.Session != session || !panelFields.Complete || panels.AnyOpen ||
                ui?.Session != session || !uiFields.Complete || ui.PopupOpen || ui.GossipOpen) return null;
            var publication = CaptureInputPublication(SelectionTracking, token, default, out var fields, candidate);
            if (!fields.Complete || publication?.Value is not { } frame || frame.Session != session ||
                !canClick(frame)) return null;
            var acknowledged = false;
            try
            {
                acknowledged = (await keyboard.MouseDownAsync(InputMouseButton.Left, token).ConfigureAwait(false)).Success;
                onSubmitted?.Invoke(PublicationBoundary(World));
                onTrackingSubmitted?.Invoke(PublicationBoundary(SelectionTracking, candidate));
                if (acknowledged) await Task.Delay(InputTiming.MouseHold(), token).ConfigureAwait(false);
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (!(await keyboard.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                {
                    if (keyboard is not IInputStateReset reset ||
                        !(await reset.ReleaseAllAsync(release.Token).ConfigureAwait(false)).Success)
                        throw new HuntInputReleaseException("动态吸附后无法确认鼠标按键已松开。");
                }
            }
            logger.Info("hunt.select.tracking_click", new Dictionary<string, object?>
            {
                ["targetId"] = candidate, ["acknowledged"] = acknowledged,
                ["snapshotVersion"] = publication.Stamp.Version
            });
            // An unacknowledged click may have reached the game. Let the caller confirm the target.
            return acknowledged;
        }
        finally { _gate.Release(); }
    }
}
