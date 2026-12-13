using System.Diagnostics;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    private static readonly TimeSpan MaximumFeedbackGap = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SelectionResponse = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan LootResponse = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan CameraResponse = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan SkillResponse = TimeSpan.FromSeconds(1);
    private PublishedWowSnapshot<HuntWorld>? _lastActionObservation;
    private HuntRoutePoint _progressAnchor;
    private long? _lastMovementObservation;
    private TimeSpan _movementEvidence;
    private (WowSnapshotStamp Boundary, long Sent)? _selectionFeedback;
    private LootFeedback? _lootFeedback;
    private (RouteCamera Camera, WowSnapshotStamp Stamp)? _cameraObservation;
    private (RouteCamera Camera, WowSnapshotStamp Boundary, long Sent)? _cameraFeedback;
    private WowSnapshotStamp? _lastCombatObservation;
    private (PublishedWowSnapshot<SkillCombatFrame> Baseline, uint Spell, long Sent)? _skillFeedback;

    private void RecordSelection(PublishedWowSnapshot<HuntWorld> publication)
    {
        if (_selectionFeedback is null)
            _selectionFeedback = (publication.Stamp, Stopwatch.GetTimestamp());
    }

    private void ObserveActionFeedback(PublishedWowSnapshot<HuntWorld> publication, bool moving)
    {
        var world = publication.Value;
        var previous = _lastActionObservation;
        _lastActionObservation = publication;
        var movement = stall!.Movement;
        if (previous?.Stamp.Generation != publication.Stamp.Generation)
        {
            movement.Reset();
            stall.Progress.Confirmed();
        }
        if (previous is null || publication.Stamp.IsAfter(previous.Stamp) ||
            publication.Stamp.Generation != previous.Stamp.Generation)
            stall.Progress.ObserveWorld(world);
        if (movement.ObserveWorld(world))
            logger?.Info("hunt.movement.resumed", new Dictionary<string, object?>
            {
                ["processId"] = world.Session.ProcessId, ["life"] = world.Life.ToString(),
                ["mapId"] = world.Position.MapId
            });
        if (previous?.Value.Session != world.Session || previous.Stamp.Generation != publication.Stamp.Generation)
        {
            _progressAnchor = world.Position.Point;
            _selectionFeedback = null;
            _lootFeedback = null;
            _skillFeedback = null;
            ResetMovementFeedback();
            ObserveStall(TimeSpan.Zero, progressed: true);
            return;
        }
        if (world.Life != HuntLife.Alive || world.OnTaxi == true || world.PlayerCastingOrChanneling)
        {
            _lastMovementObservation = null;
            _selectionFeedback = null;
            _lootFeedback = null;
            _skillFeedback = null;
            if (world.PlayerCastingOrChanneling && !previous.Value.PlayerCastingOrChanneling)
                ObserveStall(TimeSpan.Zero, progressed: true);
            return;
        }

        if (!publication.Stamp.IsAfter(previous.Stamp))
        {
            // The same publication cannot confirm elapsed action time.
            _lastMovementObservation = null;
            _selectionFeedback = null;
            return;
        }

        var now = Stopwatch.GetTimestamp();
        if (PathRecordingBuffer.Distance(_progressAnchor, world.Position.Point) >= .5 ||
            world.Target.Id != previous.Value.Target.Id || world.Target.Health < previous.Value.Target.Health)
        {
            _progressAnchor = world.Position.Point;
            _selectionFeedback = null;
            _movementEvidence = TimeSpan.Zero;
            ObserveStall(TimeSpan.Zero, progressed: true);
        }
        if (moving && _lastMovementObservation is { } sampled)
        {
            var elapsed = Stopwatch.GetElapsedTime(sampled, now);
            if (elapsed <= MaximumFeedbackGap) _movementEvidence += elapsed;
        }
        _lastMovementObservation = moving ? now : null;

        if (_selectionFeedback is { } selection && publication.Stamp.IsAfter(selection.Boundary))
        {
            var elapsed = Stopwatch.GetElapsedTime(selection.Sent, now);
            if (elapsed < SelectionResponse) return;
            _selectionFeedback = null;
            if (!moving && elapsed <= MaximumFeedbackGap)
                ObserveStall(SelectionResponse, progressed: false);
        }
    }

    private void ObserveLootFeedback(HuntLoot? current)
    {
        if (_lootFeedback is not { } attempt) return;
        if (current is null || current.Session != attempt.Session || current.Id != attempt.Id)
        {
            _lootFeedback = null;
            return;
        }
        if (current is { WindowOpen: true } or { Busy: true } or { Skinning: true } ||
            (attempt.Action == HuntLootAction.Loot ? current.Corpse?.Lootable != true : current.Corpse?.Skinnable != true))
        {
            _lootFeedback = null;
            ObserveStall(TimeSpan.Zero, progressed: true);
            return;
        }
        var elapsed = Stopwatch.GetElapsedTime(attempt.Sent);
        if (elapsed < LootResponse) return;
        _lootFeedback = null;
        if (elapsed <= MaximumFeedbackGap) ObserveStall(LootResponse, progressed: false);
    }

    private void RecordSkillInput(PublishedWowSnapshot<SkillCombatFrame> publication, uint spell)
    {
        if (_skillFeedback is null)
            _skillFeedback = (publication, spell, Stopwatch.GetTimestamp());
    }

    private void ObserveSkillFeedback(PublishedWowSnapshot<SkillCombatFrame> publication)
    {
        var previous = _lastCombatObservation;
        _lastCombatObservation = publication.Stamp;
        if (previous is { } prior && prior.Generation != publication.Stamp.Generation)
        {
            _skillFeedback = null;
            ObserveStall(TimeSpan.Zero, progressed: true);
            return;
        }
        if (_skillFeedback is not { } attempt) return;
        var frame = publication.Value;
        var baseline = attempt.Baseline.Value;
        if (!frame.CanFight || frame.Session != baseline.Session || frame.Target != baseline.Target ||
            previous is { } observed && !publication.Stamp.IsAfter(observed))
        {
            _skillFeedback = null;
            return;
        }
        if (!publication.Stamp.IsAfter(attempt.Baseline.Stamp)) return;
        if (frame.Busy || frame.Cooldowns.Any(cooldown => cooldown.SpellId == attempt.Spell &&
            cooldown.ItemId == 0 && !baseline.Cooldowns.Contains(cooldown)))
        {
            _skillFeedback = null;
            ObserveStall(TimeSpan.Zero, progressed: true);
            return;
        }
        var elapsed = Stopwatch.GetElapsedTime(attempt.Sent);
        if (elapsed < SkillResponse) return;
        _skillFeedback = null;
        if (elapsed <= MaximumFeedbackGap) ObserveStall(SkillResponse, progressed: false);
    }

    private void ResetMovementFeedback()
    {
        stall?.Movement.EndAttempt();
        _lastMovementObservation = null;
        _movementEvidence = TimeSpan.Zero;
        _cameraObservation = null;
        _cameraFeedback = null;
    }

    private void RecordCameraInput()
    {
        if (_cameraObservation is { } current)
            _cameraFeedback = (current.Camera, current.Stamp, Stopwatch.GetTimestamp());
    }

    private sealed class MovementRecoveryNeeded(MovementRecovery action, HuntWorld world) : Exception
    {
        internal MovementRecovery Action => action;
        internal HuntWorld World => world;
    }

    private void ObserveRouteTurn(bool changed)
    {
        var action = stall!.Movement.TurnFinished(changed);
        if (action != MovementRecovery.None && _lastActionObservation is { } current)
            throw new MovementRecoveryNeeded(action, current.Value);
    }

    private async Task RecoverMovementAsync(MovementRecoveryNeeded request, CancellationToken token)
    {
        await ReleaseCameraAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (request.Action == MovementRecovery.RestartWorker)
        {
            RequestRestart();
            return;
        }

        if (stall!.Progress.ReloadSent) return;
        await snapshots.RecoverMovementAsync(request.World,
            (verifyChat, cancel) => ReloadGameUiAsync(verifyChat, cancel, stall!.Movement.ReloadDispatched),
            RequestRestart, token).ConfigureAwait(false);

        void RequestRestart()
        {
            token.ThrowIfCancellationRequested();
            logger?.Warn("hunt.movement.worker_restart_requested", new Dictionary<string, object?>
            {
                ["processId"] = request.World.Session.ProcessId, ["life"] = request.World.Life.ToString(),
                ["mapId"] = request.World.Position.MapId
            });
            stall!.RequestRecovery();
        }
    }

    private void ObserveCameraFeedback(HuntWorld world, RouteCamera camera, WowSnapshotStamp stamp, bool moving)
    {
        var previous = _cameraObservation;
        _cameraObservation = (camera, stamp);
        if (world.Life != HuntLife.Alive || world.OnTaxi == true || world.PlayerCastingOrChanneling ||
            previous is { } sample && !stamp.IsAfter(sample.Stamp))
        {
            _cameraFeedback = null;
            return;
        }
        if (_cameraFeedback is not { } attempt || !stamp.IsAfter(attempt.Boundary)) return;
        var yaw = Math.Abs(camera.Yaw - attempt.Camera.Yaw) % 360;
        if (Math.Min(yaw, 360 - yaw) >= .25 || Math.Abs(camera.PitchDown - attempt.Camera.PitchDown) >= .25)
        {
            _cameraFeedback = null;
            _movementEvidence = TimeSpan.Zero;
            ObserveStall(TimeSpan.Zero, progressed: true);
            return;
        }
        var elapsed = Stopwatch.GetElapsedTime(attempt.Sent);
        if (elapsed < CameraResponse) return;
        _cameraFeedback = null;
        if (!moving && elapsed <= MaximumFeedbackGap) ObserveStall(CameraResponse, progressed: false);
    }

    private void ObserveStall(TimeSpan unresponsive, bool progressed) => stall?.Observe(unresponsive, progressed);
    private sealed record LootFeedback(SkillGameSession Session, Guid Id, HuntLootAction Action, long Sent);
}
