using System.Diagnostics;
using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    private sealed class SelectionTrackingStopped(string reason) : Exception(reason);

    private async Task<bool> SelectWithNaturalTrackingAsync(HuntWorld expected, Guid candidate, Guid petEnemy,
        decimal? reach, bool requireAttacker, MonsterSnapSettings settings, ShotGuard? shotGuard,
        Action? onSelectionOutOfRange, Action? onMouseMiss, Action<HuntSelectionVeto>? onSelectionBlocked, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        var samples = 0;
        var attempts = 0;
        WowSnapshotStamp? submitted = null;
        var initialized = false;
        var blockReason = "tracking_target_changed";
        await snapshots.TryHuntInputAsync(expected, static (_, _) => Task.FromResult(false), token,
            action: HuntInput.SelectEnemy, selection: candidate, selectionReach: reach, requireAttacker: requireAttacker,
            onSelectionOutOfRange: onSelectionOutOfRange, onSelectionBlocked: onSelectionBlocked,
            aim: (now, _, _) => { initialized = CanSelect(expected, now, petEnemy, candidate, true); return Task.FromResult(false); })
            .ConfigureAwait(false);
        if (!initialized) return false;

        Point? Project(SelectionTrackingFrame frame)
        {
            if (frame.Session != expected.Session || frame.Candidate != candidate ||
                frame.SelectedTarget != expected.Target.Id || frame.Life != HuntLife.Alive || frame.OnTaxi != false ||
                !frame.Alive || frame.Position is not { } position || frame.Camera is not { } camera ||
                !frame.Cursor.Bounds.Contains(frame.Cursor.Position))
            {
                blockReason = frame.Session != expected.Session ? "session_changed" :
                    frame.SelectedTarget != expected.Target.Id ? "selected_target_changed" :
                    !frame.Alive ? "candidate_missing" : "tracking_target_changed";
                return null;
            }
            if (reach is { } limit && PathRecordingBuffer.Distance(frame.PlayerPosition, position) > (double)limit)
            {
                blockReason = "candidate_outside_acquire_range";
                onSelectionOutOfRange?.Invoke();
                return null;
            }
            if (camera.Project(position, frame.Cursor.Bounds, settings) is not { } point)
            {
                blockReason = "outside_view";
                return null;
            }
            var world = expected with { Position = expected.Position with { Point = frame.PlayerPosition },
                Life = frame.Life, OnTaxi = frame.OnTaxi };
            if (shotGuard is not null && !shotGuard(world, new(camera, frame.Cursor.Bounds), position, token))
            {
                blockReason = "shot_obstructed";
                return null;
            }
            return point;
        }

        async Task<PointerTargetSnapshot> Read(CancellationToken ct)
        {
            var frame = await snapshots.ReadSelectionTrackingAsync(expected.Session, candidate, ct, submitted).ConfigureAwait(false);
            if (submitted.HasValue && frame?.SelectedTarget == candidate)
                return new(frame.Cursor, frame.Cursor.Position, Complete: true);
            if (frame is null || Project(frame) is not { } target) throw new SelectionTrackingStopped(blockReason);
            samples++;
            return new(frame.Cursor, target);
        }

        var mover = new FeedbackMouseMover(input, async ct => (await Read(ct).ConfigureAwait(false)).Cursor,
            movementMode: PointMouseMovementMode.Natural, logger: logger, context: $"selection/{candidate:D}");
        var budget = TimeSpan.FromMilliseconds(Math.Min(3000, mover.Motion.BudgetMs));
        try
        {
            while (attempts++ < settings.MaxMoves)
            {
                var remaining = budget - timer.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new MouseMovementTimeoutException("动态吸附等待对准超时。");
                await mover.TrackAsync(Read, remaining, token, settings.TolerancePixels).ConfigureAwait(false);
                var clicked = await snapshots.TrySelectionTrackingClickAsync(expected.Session, candidate, frame =>
                    timer.Elapsed < budget && !CameraProjection.InMinimapArea(frame.Cursor.Position, frame.Cursor.Bounds) &&
                    Project(frame) is { } target &&
                    Math.Abs(frame.Cursor.Position.X - target.X) <= settings.TolerancePixels &&
                    Math.Abs(frame.Cursor.Position.Y - target.Y) <= settings.TolerancePixels, token,
                    onSubmitted: stall is null ? null : RecordSelection,
                    onTrackingSubmitted: stamp => submitted = stamp).ConfigureAwait(false);
                if (clicked is null) continue;
                _lastAimFailure = null;
                snapshots.LogSelectionInput(expected, candidate, "mouse", clicked.Value ? "acknowledged" : "uncertain", mouse: true,
                    aimTrace: $"mode=Natural tracking samples={samples} attempts={attempts}", elapsedMs: timer.Elapsed.TotalMilliseconds);
                remaining = budget - timer.Elapsed;
                if (remaining <= TimeSpan.Zero) return FinishSubmitted("tracking_timeout");
                await mover.TrackAsync(Read, remaining, token, settings.TolerancePixels, followUntilComplete: true)
                    .ConfigureAwait(false);
                return FinishSubmitted("target_confirmed");
            }
            return Block("cursor_outside");
        }
        catch (SelectionTrackingStopped stopped) { return submitted.HasValue ? FinishSubmitted(stopped.Message) : Block(stopped.Message); }
        catch (MouseMovementTimeoutException) { return submitted.HasValue ? FinishSubmitted("tracking_timeout") : Block("tracking_timeout"); }

        bool FinishSubmitted(string reason)
        {
            // The caller still verifies the submitted action against World. Never retry a pending click here.
            snapshots.LogSelectionInput(expected, candidate, "tracking", reason == "target_confirmed" ? "confirmed" : "pending",
                reason: reason, mouse: true, aimTrace: $"mode=Natural tracking samples={samples} attempts={attempts}",
                elapsedMs: timer.Elapsed.TotalMilliseconds);
            return true;
        }

        bool Block(string reason)
        {
            if (reason is "cursor_outside" or "outside_view" or "tracking_timeout" or "shot_obstructed")
                onMouseMiss?.Invoke();
            snapshots.LogSelectionInput(expected, candidate, "mouse", "blocked", reason: reason, mouse: true,
                aimTrace: $"mode=Natural tracking samples={samples} attempts={attempts}", elapsedMs: timer.Elapsed.TotalMilliseconds);
            return false;
        }
    }
}
