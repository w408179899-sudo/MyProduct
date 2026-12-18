using System.Diagnostics;
using System.Drawing;
using System.Text;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed record MonsterAim(HuntRoutePoint Position, CameraProjection Camera, CursorSnapshot Cursor);

internal sealed partial class DmaHuntSession
{
    public Task<MonsterView?> ReadMonsterViewAsync(Wow.Core.Skills.SkillGameSession session, CancellationToken token) =>
        snapshots.ReadMonsterViewAsync(session, token);

    private (Wow.Core.Skills.SkillGameSession Session, Guid Candidate, long At, int Count)? _lastAimFailure;

    private async Task<bool> SelectWithMouseAsync(HuntWorld expected, Guid candidate, Guid petEnemy,
        decimal? reach, bool requireAttacker, MonsterSnapSettings settings, ShotGuard? shotGuard, Action? onSelectionOutOfRange, Action? onMouseMiss, CancellationToken token)
    {
        if (candidate == Guid.Empty || verifyGame is null) return false;
        var failures = 0;
        if (_lastAimFailure is { } last && last.Session == expected.Session && last.Candidate == candidate)
        {
            var elapsed = Stopwatch.GetElapsedTime(last.At);
            if (last.Count >= 2 && elapsed < TimeSpan.FromMilliseconds(750))
            {
                onMouseMiss?.Invoke();
                return false;
            }
            if (elapsed < TimeSpan.FromSeconds(3)) failures = last.Count;
        }
        await ReleaseCameraAsync().ConfigureAwait(false);
        var moves = 0;
        var timer = Stopwatch.StartNew();
        var trace = new StringBuilder();
        Point previousCursor = default, previousAim = default, command = default;
        int driftX = 0, driftY = 0;
        double gainX = 1, gainY = 1;
        bool moved;
        while (true)
        {
            moved = false;
            // Each correction ends the input round. Reacquire the same candidate before clicking.
            var sent = await snapshots.TryHuntInputAsync(expected, static (_, _) => Task.FromResult(false),
                token, action: HuntInput.SelectEnemy, selection: candidate, selectionReach: reach,
                onDispatched: stall is null ? null : RecordSelection, requireAttacker: requireAttacker,
                aim: AimAsync, onSelectionOutOfRange: onSelectionOutOfRange).ConfigureAwait(false);
            if (sent)
            {
                _lastAimFailure = null;
                return true;
            }
            if (!moved) return false;
            await Task.Delay(settings.MoveMs, token).ConfigureAwait(false);
        }

        async Task<bool> AimAsync(HuntWorld now, MonsterAim aim, CancellationToken cancellation)
        {
            if (!CanSelect(expected, now, petEnemy, candidate, mouse: true) || now.OnTaxi == true) return false;
            var cursor = aim.Cursor;
            if (!cursor.Bounds.Contains(cursor.Position) ||
                aim.Camera.Project(aim.Position, cursor.Bounds, settings) is not { } point)
                return Block("outside_view");
            if (shotGuard is not null && !shotGuard(now, new(aim.Camera, cursor.Bounds), aim.Position, cancellation))
                return Block("shot_obstructed");
            if (!await verifyGame(now.Session.ProcessId, cancellation).ConfigureAwait(false))
                return Block("not_foreground");

            trace.Append($"{timer.ElapsedMilliseconds}ms aim={point.X},{point.Y} cursor={cursor.Position.X},{cursor.Position.Y} ");
            var dx = point.X - cursor.Position.X;
            var dy = point.Y - cursor.Position.Y;
            if (Math.Max(Math.Abs(dx), Math.Abs(dy)) > settings.TolerancePixels)
            {
                if (moves > settings.Corrections) return Block("cursor_outside");
                if (moves > 0)
                {
                    if (cursor.Position == previousCursor) return Block("cursor_stalled");
                    gainX = Response(command.X, cursor.Position.X - previousCursor.X, gainX);
                    gainY = Response(command.Y, cursor.Position.Y - previousCursor.Y, gainY);
                    var shiftX = point.X - previousAim.X;
                    var shiftY = point.Y - previousAim.Y;
                    // Lead only after two consistent observations. Click only on the measured projection.
                    dx += Lead(shiftX, driftX);
                    dy += Lead(shiftY, driftY);
                    driftX = shiftX;
                    driftY = shiftY;
                }
                dx = (int)Math.Round(dx / gainX);
                dy = (int)Math.Round(dy / gainY);
                if (dx == 0 && dy == 0) return Block("cursor_outside");
                previousCursor = cursor.Position;
                previousAim = point;
                command = new(dx, dy);
                trace.Append($"move={dx},{dy} | ");
                moves++;
                var result = input is ITimedMouseCurveInput timed
                    ? await timed.MoveMouseCurveAsync(new(dx, dy), new(dx / 3, dy / 3), new(dx * 2 / 3, dy * 2 / 3),
                        settings.MoveMs, cancellation).ConfigureAwait(false)
                    : await input.MoveMouseRelativeAsync(dx, dy, cancellation).ConfigureAwait(false);
                moved = result.Success;
                return moved ? false : Block("move_failed");
            }

            if (CameraProjection.InMinimapArea(cursor.Position, cursor.Bounds)) return Block("minimap_cursor");
            cancellation.ThrowIfCancellationRequested();
            var acknowledged = false;
            try
            {
                acknowledged = (await input.MouseDownAsync(InputMouseButton.Left, cancellation).ConfigureAwait(false)).Success;
                if (acknowledged) await Task.Delay(Tap, cancellation).ConfigureAwait(false);
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (!(await input.MouseUpAsync(InputMouseButton.Left, release.Token).ConfigureAwait(false)).Success)
                    await ReleaseAsync(release.Token).ConfigureAwait(false);
            }
            snapshots.LogSelectionInput(expected, candidate, "mouse", acknowledged ? "acknowledged" : "uncertain", mouse: true);
            // A lost acknowledgement can still mean the click reached the game. Wait for target confirmation.
            return true;
        }

        static double Response(int sent, int actual, double previous)
        {
            if (Math.Abs(sent) < 4 || Math.Sign(sent) != Math.Sign(actual)) return previous;
            return Math.Clamp((double)actual / sent, .75, 3);
        }

        static int Lead(int current, int previous) =>
            Math.Sign(current) == Math.Sign(previous) && Math.Abs(current - previous) <= 6
                ? Math.Clamp(current, -24, 24) : 0;

        bool Block(string reason)
        {
            if (reason is "cursor_stalled" or "cursor_outside" or "outside_view" or "minimap_cursor" or "shot_obstructed" or "move_failed")
                onMouseMiss?.Invoke();
            if (reason is "cursor_stalled" or "cursor_outside")
                _lastAimFailure = (expected.Session, candidate, Stopwatch.GetTimestamp(), failures + 1);
            snapshots.LogSelectionInput(expected, candidate, "mouse", "blocked", reason: reason, mouse: true,
                aimTrace: trace.ToString(), elapsedMs: timer.Elapsed.TotalMilliseconds);
            return false;
        }
    }
}
