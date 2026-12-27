using System.Drawing;
using System.Reflection;
using Hardware.KmBox;
using Microsoft.Win32;
using Wow.Application.Input;
using Wow.Core.Common;
using Wow.Core.Diagnostics;
using Wow.Core.Input;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Hardware;
using Wow.Infrastructure.Input;
using Wow.Infrastructure.Diagnostics;
using System.Text.Json;

namespace Wow.Tests;

internal static class InputCapabilityTests
{
    public static void NaturalRetargetContinuity()
    {
        var path=new FeedbackMouseMover.NaturalPath(new(100,200),new(700,250),new(0,0,1280,720),false,
            MouseMotionSettings.Default);
        var at=path.Duration*.4;
        var before=path.At(at);
        var prior=path.At(at-.01);
        path.Retarget(new(650,330),at);
        var after=path.At(at);
        var next=path.At(at+.01);
        Require(Math.Abs(before.X-after.X)<.001 && Math.Abs(before.Y-after.Y)<.001,"更新终点不能跳变");
        Require(Math.Abs((before.X-prior.X)-(next.X-after.X))<.001 &&
            Math.Abs((before.Y-prior.Y)-(next.Y-after.Y))<.001,"衔接时保留当前速度");
        var end=path.At(path.Duration);
        Require(Math.Abs(end.X-650)<.001 && Math.Abs(end.Y-330)<.001,"衔接到新终点");
    }

    public static async Task OriginPositioningAsync()
    {
        var input = new RecordingInput();
        var result = await ScreenPointMouseMover.MoveToAsync(input, 308, 77, stepDelay: TimeSpan.Zero);
        Require(result.Success && input.Moves.SequenceEqual([new(-2000, -2000), new(-2000, -2000), new(308, 77)]),
            "Origin positioning sends both reset reports before the destination.");
        result = await ScreenPointMouseMover.MoveToAsync(input, -1, 77);
        Require(!result.Success && input.Moves.Count == 3, "An out-of-range target produces no input.");

        input.Move = (_, _) => OperationResult.Fail("disconnected");
        result = await ScreenPointMouseMover.MoveToAsync(input, 308, 77, stepDelay: TimeSpan.Zero);
        Require(!result.Success && result.Error!.Contains("disconnected") && input.Moves.Count == 4,
            "A failed reset does not issue a target move.");

        using var stop = new CancellationTokenSource();
        input.Move = (_, _) => { stop.Cancel(); return OperationResult.Ok(); };
        await ExpectAsync<OperationCanceledException>(() =>
            ScreenPointMouseMover.MoveToAsync(input, 10, 10, stepDelay: TimeSpan.Zero, cancellationToken: stop.Token));
        Require(input.Moves.Count == 5, "Cancellation with zero delay still stops subsequent input.");
    }

    public static async Task ObservedMovementAsync()
    {
        var input = new RecordingInput();
        var clock = new StepClock();
        var position = new Point(-30, -40);
        var origin = position;
        Point? targetOfCommand = null;
        var polls = 0;
        input.Move = (dx, dy) =>
        {
            Require(targetOfCommand is null, "Movement must wait for the preceding command to finish.");
            origin = position;
            targetOfCommand = new Point(position.X + dx, position.Y + dy);
            polls = 0;
            return OperationResult.Ok();
        };

        var bounds = new Rectangle(-500, -500, 1500, 1500);
        var mover = new FeedbackMouseMover(input, _ => Task.FromResult(new CursorSnapshot(position, bounds)),
            timeProvider: clock, delay: (duration, token) =>
            {
                token.ThrowIfCancellationRequested();
                clock.Advance(duration);
                if (targetOfCommand is not Point pending) return Task.CompletedTask;
                polls++;
                if (polls == 3) position = new Point((origin.X + pending.X) / 2, (origin.Y + pending.Y) / 2);
                if (polls == 5) { position = pending; targetOfCommand = null; }
                return Task.CompletedTask;
            });
        var target = new Point(180, 100);
        await mover.MoveAsync(target);
        Require(input.Moves.Count == 3 && targetOfCommand is null && position == target,
            "Each of three measured steps is acknowledged even on a negative-origin surface.");
        await mover.MoveAsync(target);
        await ExpectAsync<InvalidOperationException>(() => mover.MoveAsync(new Point(1000, 0)));
        Require(input.Moves.Count == 3, "An achieved or out-of-bounds target does not generate input.");

        position = Point.Empty;
        input.Move = (dx, dy) =>
        {
            position = new Point(position.X + (int)Math.Round(dx * 0.6), position.Y + (int)Math.Round(dy * 0.6));
            return OperationResult.Ok();
        };
        await mover.MoveAsync(new Point(150, 90));
        Require(Math.Abs(position.X - 150) <= 1 && Math.Abs(position.Y - 90) <= 1,
            "A stable partial move is corrected from actual position.");
    }

    public static async Task NaturalPointMouseExtendedBudgetAsync()
    {
        var motion = new MouseMotionSettings { BudgetMs = 10_001 }.Normalize();
        Require(motion.BudgetMs == 10_000 && MouseMotionSettings.Default.BudgetMs == 10_000,
            "Default and maximum budgets must both be ten seconds.");
        var target = new Point(900, 450);
        var input = new TimedRecordingInput((_, _) => throw new InvalidOperationException());
        var mover = new FeedbackMouseMover(input, async token =>
        {
            await Task.Delay(3200, token);
            return new CursorSnapshot(target, new Rectangle(0, 0, 1280, 720));
        }, confirmationTimeout: TimeSpan.FromSeconds(5), movementMode: PointMouseMovementMode.Natural);
        await mover.MoveAsync(target);
        Require(input.Moves.Count == 0, "A late initial read at the target must not cause extra movement.");
    }

    public static async Task NaturalPointMouseUsesBoundedRelativeInputAsync()
    {
        var mode = PointMouseMovementMode.Natural;
        Require((int)mode == 2, "Keep old account movement values unchanged.");
        var bounds = new Rectangle(0, 0, 1280, 720);
        var position = new CursorSnapshot(new Point(120, 300), bounds);
        var input = new TimedRecordingInput((_, _) => throw new InvalidOperationException("Unexpected firmware curve"));
        input.Move = (dx, dy) =>
        {
            Require(Math.Abs(dx) <= 8 && Math.Abs(dy) <= 8, "Natural movement must limit each axis to eight units.");
            var p = position.Position;
            p.Offset(dx, dy);
            Volatile.Write(ref position, new CursorSnapshot(p, bounds));
            return OperationResult.Ok();
        };
        var log = new InMemoryAppLogger();
        var mover = new FeedbackMouseMover(input, _ => Task.FromResult(Volatile.Read(ref position)), movementMode: mode, logger: log);
        await mover.MoveAsync(new Point(350, 300));
        Require(input.Moves.Any(m => m.Y != 0) && Math.Abs(position.Position.X - 350) <= 1 &&
            Math.Abs(position.Position.Y - 300) <= 1, "Natural movement bends and settles at the target.");
        var count = input.Moves.Count;
        await mover.MoveIntoAsync(new Rectangle(346, 296, 9, 9), TimeSpan.FromSeconds(1));
        Require(input.Moves.Count == count, "Do not move inside the requested bounds.");
        using var stop = new CancellationTokenSource();
        input.Move = (_, _) => { stop.Cancel(); return OperationResult.Ok(); };
        await ExpectAsync<OperationCanceledException>(() => mover.MoveAsync(new Point(500, 350), stop.Token));
        Require(input.Moves.Count == count + 1, "Stop cancels the remaining trajectory.");
        var rows = log.Entries.Where(e => e.EventName == "mouse.move").Select(e => e.Fields!).ToArray();
        Require(rows.Length == 3 && Equals(rows[0]["sends"], count) && Equals(rows[0]["outcome"], "arrived") &&
            rows[0].ContainsKey("gapP99Ms") && Equals(rows[1]["sends"], 0) &&
            Equals(rows[2]["outcome"], "cancelled") && Equals(rows[2]["sends"], 1), "One summary per move, including cancellation.");
    }

    public static async Task PointMouseFailureFileLogAsync()
    {
        var root = Directory.CreateTempSubdirectory("motion-log-");
        try
        {
            using var log = new FileAppLogger(root.FullName);
            var input = new RecordingInput { Move = (_, _) => OperationResult.Fail("device") };
            var mover = new FeedbackMouseMover(input, _ => Task.FromResult(new CursorSnapshot(new(1, 2),
                new(0, 0, 1280, 720))), logger: log, context: "test");
            await ExpectAsync<InvalidOperationException>(() => mover.MoveAsync(new(40, 50)));
            using var row = JsonDocument.Parse(FileLogCodec.Decode(File.ReadLines(Path.Combine(root.FullName, "latest.log")).Single()));
            var fields = row.RootElement.GetProperty("Fields");
            Require(fields.GetProperty("rejected").GetInt32() == 1 && fields.GetProperty("errorX").GetInt32() == 39 &&
                fields.GetProperty("stage").GetString() == "relative_send", "Rejected movement must persist to the file log.");
        }
        finally { root.Delete(true); }
    }

    public static Task NaturalPointMouseSpeedDistributionAsync()
    {
        var random = new Random(1219);
        var speeds = Enumerable.Range(0, 10000).Select(_ => 240 / NaturalMotion.PointDurationMs(300, random)).ToArray();
        var typical = speeds.Count(s => s is >= .8 and <= 1.2);
        Require(speeds.Average() is > .99 and < 1.01 && typical is > 6600 and < 7200 &&
            speeds.Min() is >= .5 and < .6 && speeds.Max() is > 1.4 and <= 1.5,
            "Most moves use typical speeds with occasional slow and fast paths.");
        var slowShort = Enumerable.Range(0, 500).Max(_ => NaturalMotion.PointDurationMs(150, random));
        var fastLong = Enumerable.Range(0, 500).Min(_ => NaturalMotion.PointDurationMs(500, random));
        Require(fastLong < slowShort, "A longer move can occasionally finish sooner.");
        var bends = Enumerable.Range(0, 10000).Select(_ => NaturalMotion.PointBend(1000, random)).ToArray();
        Require(bends.Count(b => b > 6) is > 240 and < 360 && bends.Max() <= 30,
            "Most paths should be nearly straight with only occasional larger bends.");
        Console.WriteLine($"Typical speed samples {typical}/10000, fast long {fastLong:F0} ms, slow short {slowShort:F0} ms");
        return Task.CompletedTask;
    }

    public static Task NaturalPointMouseRequiresConsecutiveArrivalAsync()
    {
        var stability = new FeedbackMouseMover.ArrivalStability();
        Require(!stability.Confirm(10, 0) && !stability.Confirm(10, 0) && !stability.Confirm(37, 0),
            "A repeated observation or less than 28 ms cannot confirm arrival.");
        Require(!stability.Confirm(85, 60) && !stability.Confirm(112, 60) && stability.Confirm(113, 60),
            "Leaving the target between samples restarts the full stability interval.");
        return Task.CompletedTask;
    }

    public static async Task NaturalTaxiFeedbackAsync()
    {
        var service = new Rectangle(22, 213, 282, 15);
        var station = new Rectangle(288, 325, 15, 15);
        foreach (var (from, box, scale, latency) in new[]
        {
            (new Point(637,349), service, 1d, 63), (new Point(765,383), service, .72, 66),
            (new Point(556,286), service, 1d, 69), (new Point(254,373), station, 1.1, 65),
            (new Point(1220,690), station, .85, 100)
        })
        {
            var surface = new Rectangle(0, 0, 1280, 720);
            double x = from.X, y = from.Y;
            var reads = 0;
            var log = new InMemoryAppLogger();
            var input = new TimedRecordingInput((_, _) => throw new InvalidOperationException());
            input.Move = (dx, dy) =>
            {
                Require(Math.Abs(dx) <= 8 && Math.Abs(dy) <= 8, "bounded relative movement");
                x += dx * scale;
                y += dy * scale;
                return OperationResult.Ok();
            };
            var mover = new FeedbackMouseMover(input, async ct =>
            {
                await Task.Delay(++reads == 2 && latency == 100 ? 302 : latency, ct);
                return new CursorSnapshot(new((int)Math.Round(x), (int)Math.Round(y)), surface);
            }, movementMode: PointMouseMovementMode.Natural, logger: log, context: "taxi")
                { SegmentNaturalMotion = true };
            await mover.MoveIntoAsync(box, TimeSpan.FromSeconds(6));
            var elapsed = (double)log.Entries.Single().Fields["elapsedMs"]!;
            Require(box.Contains((int)Math.Round(x), (int)Math.Round(y)) && reads >= 3 &&
                elapsed < (latency == 100 ? 4800 : 2800), $"taxi {from} {reads} reads {elapsed}ms");
            Console.WriteLine($"Taxi {from} scale={scale} latency={latency} reads={reads} elapsed={elapsed}ms");
        }
    }

    public static async Task NaturalTaxiInterruptedAsync()
    {
        foreach (var fault in new[] { "frozen", "cancel", "surface", "deadline", "session", "drift" })
        {
            using var cancel = new CancellationTokenSource();
            var moves = 0;
            var reads = 0;
            var x = 320;
            var input = new TimedRecordingInput((_, _) => throw new InvalidOperationException());
            input.Move = (dx, dy) =>
            {
                moves++;
                x += dx;
                if (fault == "cancel") cancel.Cancel();
                return OperationResult.Ok();
            };
            var mover = new FeedbackMouseMover(input, async ct =>
            {
                reads++;
                if (fault == "deadline" && reads > 1) await Task.Delay(2000, ct);
                if (fault == "session" && reads > 1) throw new IOException("session");
                if (fault == "drift" && reads == 3) x = 330;
                return new CursorSnapshot(new(fault == "frozen" ? 320 : x, 332),
                    new(0, 0, fault == "surface" && reads > 1 ? 1200 : 1280, 720));
            }, movementMode: PointMouseMovementMode.Natural)
                { SegmentNaturalMotion = true, Motion = MouseMotionSettings.Default with { BudgetMs = fault == "deadline" ? 600 : 3000 } };
            try
            {
                await mover.MoveIntoAsync(new(288,325,15,15), TimeSpan.FromSeconds(8), cancel.Token);
                Require(fault == "drift" && reads >= 5 && x == 295, "final drift requires fresh confirmation");
            }
            catch (OperationCanceledException) when (fault == "cancel" && moves == 1) { }
            catch (IOException e) when (fault == "session" && e.Message == "session") { }
            catch (MouseMovementTimeoutException e) when (fault is "frozen" or "surface" or "deadline")
            {
                Require(e.DeadlineExpired == (fault == "deadline") && x == 295, "no blind repeat");
            }
        }
    }

    public static async Task NaturalPointMouseAuctionLongPathAsync()
    {
        foreach (var scale in new[] { 1.0, .72 })
            await VerifyAsync(scale);

        static async Task VerifyAsync(double scale)
        {
            var bounds = new Rectangle(0, 0, 1280, 720);
            var current = new CursorSnapshot(new Point(1206, 440), bounds);
            double x = 1206, y = 440;
            var input = new TimedRecordingInput((_, _) => throw new InvalidOperationException());
            input.Move = (dx, dy) =>
            {
                var p = new Point((int)Math.Round(x += dx * scale), (int)Math.Round(y += dy * scale));
                Volatile.Write(ref current, new CursorSnapshot(p, bounds));
                return OperationResult.Ok();
            };
            var log = new InMemoryAppLogger();
            var mover = new FeedbackMouseMover(input, async ct =>
            {
                await Task.Delay(3, ct).ConfigureAwait(false);
                return Volatile.Read(ref current);
            }, movementMode: PointMouseMovementMode.Natural, logger: log) { AuctionWindowFeedback = true };
            await mover.MoveAsync(new Point(208, 428), arrivalTolerance: 3);
            var count = (int)log.Entries.Single(e => e.EventName == "mouse.move").Fields!["corrections"]!;
            Require(count <= 8 && (double)log.Entries.Single().Fields!["elapsedMs"]! < 1000,
                $"Long auction path must finish under one second. Corrections: {count}");
        }
    }

    public static async Task NaturalPointMouseAuctionFinalDriftAsync()
    {
        var bounds = new Rectangle(0, 0, 1280, 720);
        var target = new CursorSnapshot(new Point(1206, 442), bounds);
        var drift = target with { Position = new Point(1200, 440) };
        foreach (var persistent in new[] { false, true })
        {
            var checks = 0;
            CancellationToken? main = null;
            var input = new TimedRecordingInput((_, _) => throw new InvalidOperationException());
            var mover = new FeedbackMouseMover(input, ct =>
            {
                main ??= ct;
                // The observer has its own linked token. Only the final read sees drift.
                if (ct != main) return Task.FromResult(target);
                return Task.FromResult(++checks <= 2 || persistent ? drift : target);
            }, movementMode: PointMouseMovementMode.Natural) { AuctionWindowFeedback = true };
            if (persistent)
                await ExpectAsync<MouseMovementTimeoutException>(() => mover.MoveAsync(target.Position, arrivalTolerance: 3));
            else
                await mover.MoveAsync(target.Position, arrivalTolerance: 3);
            Require(checks == 3, "Re-aim once and require another independent final check.");
        }
    }

    public static async Task NaturalPointMouseAuctionLongCorrectionAsync()
    {
        var bounds = new Rectangle(0, 0, 1280, 720);
        var current = new CursorSnapshot(new Point(300, 470), bounds);
        var input = new TimedRecordingInput((_, _) => throw new InvalidOperationException());
        var log = new InMemoryAppLogger();
        // Simulate a delayed response to bounded corrections after an overshoot.
        var corrections = 0;
        input.Move = (dx, dy) =>
        {
            if (dx == 8 && Interlocked.Increment(ref corrections) > 10)
                Volatile.Write(ref current, current with { Position = new Point(208, 470) });
            return OperationResult.Ok();
        };
        var reads = 0;
        var mover = new FeedbackMouseMover(input, async ct =>
        {
            if (++reads == 1) return current;
            await Task.Delay(75, ct).ConfigureAwait(false);
            if (reads == 2) Volatile.Write(ref current, current with { Position = new Point(199, 470) });
            return Volatile.Read(ref current);
        }, movementMode: PointMouseMovementMode.Natural, logger: log, context: "auction")
        { AuctionWindowFeedback = true, Motion = MouseMotionSettings.Default with { BudgetMs = 950 } };
        await ExpectAsync<MouseMovementTimeoutException>(() => mover.MoveAsync(new Point(208, 470), arrivalTolerance: 3));
        var fields = log.Entries.Single().Fields!;
        Require(Equals(fields["outcome"], "deadline") && (double)fields["elapsedMs"]! < 1000,
            "A saved 950 ms budget still limits slow reads and corrections.");
    }

    public static async Task NaturalPointMouseSettlesWithSlowAuctionFeedbackAsync()
    {
        var bounds = new Rectangle(0, 0, 1280, 720);
        var target = new Point(208, 470);
        var origin = new CursorSnapshot(new Point(242, 463), bounds);
        var near = origin with { Position = new Point(209, 470) };
        var input = new TimedRecordingInput((_, _) => throw new InvalidOperationException());
        var log = new InMemoryAppLogger();
        var reads = 0;
        var mover = new FeedbackMouseMover(input, async ct =>
        {
            if (++reads == 1) return origin;
            await Task.Delay(75, ct).ConfigureAwait(false);
            return near;
        }, movementMode: PointMouseMovementMode.Natural, logger: log, context: "auction")
        { AuctionWindowFeedback = true };
        await mover.MoveAsync(target, arrivalTolerance: 3);
        var fields = log.Entries.Single(e => e.EventName == "mouse.move").Fields!;
        Console.WriteLine($"Auction feedback 75 ms, movement {fields["elapsedMs"]} ms, paused {fields["pausedMs"]} ms");
        Require(reads >= 4 && Equals(fields["outcome"], "arrived") && (double)fields["pausedMs"]! > 0,
            "Slow auction reads must allow stable arrival and a final position check.");
    }

    public static async Task NaturalPointMousePausesAndRejectsChangedSurfaceAsync()
    {
        var bounds = new Rectangle(0, 0, 1280, 720);
        var position = new CursorSnapshot(new(300, 300), bounds);
        var input = new RecordingInput();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new InMemoryAppLogger();
        var reads = 0;
        var mover = new FeedbackMouseMover(input, async ct =>
        {
            if (Interlocked.Increment(ref reads) == 1) return position;
            entered.TrySetResult();
            await resume.Task.WaitAsync(ct).ConfigureAwait(false);
            return position with { Bounds = new Rectangle(0, 0, 1200, 720) };
        }, movementMode: PointMouseMovementMode.Natural, logger: log);
        var pending = mover.MoveAsync(new Point(900, 350));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        await Task.Delay(90).ConfigureAwait(false);
        var count = input.Moves.Count;
        await Task.Delay(40).ConfigureAwait(false);
        Require(input.Moves.Count == count, "Do not chase the path while a cursor read is blocked.");
        resume.SetResult();
        await ExpectAsync<MouseMovementTimeoutException>(() => pending).ConfigureAwait(false);
        var fields = log.Entries.Single(e => e.EventName == "mouse.move").Fields!;
        Require(Equals(fields["stage"], "surface_changed") && (double)fields["readMaxMs"]! >= 90 &&
            (double)fields["pausedMs"]! > 0, "Blocked read and changed surface remain distinguishable.");
        Require(input.Moves.Count == count, "A changed viewport stops movement before correction.");
    }

    public static async Task PointMouseModePlansBoundedMovementAsync()
    {
        var standard = await MoveAsync(segmented: false, new Point(210, 105), new Size(24, 24));
        Require(standard.Moves.SequenceEqual([new(70, 70), new(70, 35), new(70, 0)]),
            "The standard mode retains the existing axis-by-axis commands.");

        var close = await MoveAsync(segmented: true, new Point(24, -12), new Size(24, 24));
        Require(close.Moves.SequenceEqual([new(24, -12)]), "Short moves need one command.");

        var planned = await MoveAsync(segmented: true, new Point(210, -105), new Size(24, 24));
        var peak = planned.Moves.Max(step => Math.Abs(step.X));
        Require(planned.Moves.Count is >= 4 and <= 7 && planned.Moves[0].X < peak && planned.Moves[^1].X < peak &&
            planned.Moves.All(step => Math.Abs(step.X) <= 70 && Math.Abs(step.Y) <= 70),
            "A longer move accelerates and decelerates in a handful of bounded steps.");
        var side = 0;
        foreach (var step in planned.Moves)
            side += step.X + 2 * step.Y;
        Require(Math.Abs(side) <= 2 && PeakSideOffset(planned.Moves) >= 5,
            "The trajectory must bend away from the direct line and return to the requested endpoint.");

        var edge = await MoveAsync(segmented: true, new Point(210, 0), new Size(24, 24), bounds: new Rectangle(0, 0, 240, 30));
        var edgeY = 0;
        var highestY = 0;
        foreach (var step in edge.Moves)
        {
            edgeY += step.Y;
            Require(edgeY is >= 0 and < 30, "Edge movements must bend into the visible surface.");
            highestY = Math.Max(highestY, edgeY);
        }
        Require(highestY >= 4 && edgeY <= 1, "The edge trajectory bends inward and returns to the target.");

        var smallTarget = await MoveAsync(segmented: true, new Point(210, -105), new Size(5, 5));
        Require(smallTarget.Elapsed > planned.Elapsed, "A smaller target receives a longer movement budget.");

        var corrected = await MoveAsync(segmented: true, new Point(210, -105), new Size(24, 24), undershoot: true);
        Require(corrected.Moves.Count > planned.Moves.Count, "A short device move is corrected from its observed landing point.");

        static int PeakSideOffset(IEnumerable<Point> moves)
        {
            var side = 0;
            var peak = 0;
            foreach (var step in moves)
            {
                side += step.X + 2 * step.Y;
                peak = Math.Max(peak, Math.Abs(side));
            }
            return peak;
        }

        static async Task<(List<Point> Moves, TimeSpan Elapsed)> MoveAsync(bool segmented, Point target, Size size,
            bool undershoot = false, Rectangle? bounds = null)
        {
            var input = new RecordingInput();
            var clock = new StepClock();
            var position = Point.Empty;
            input.Move = (dx, dy) =>
            {
                var divisor = undershoot ? 2 : 1;
                position.Offset(dx / divisor, dy / divisor);
                return OperationResult.Ok();
            };
            var surface = bounds ?? new Rectangle(-500, -500, 1000, 1000);
            Func<CancellationToken, Task<CursorSnapshot>> read = _ => Task.FromResult(new CursorSnapshot(position, surface));
            Func<TimeSpan, CancellationToken, Task> delay = (duration, token) =>
            {
                token.ThrowIfCancellationRequested();
                clock.Advance(duration);
                return Task.CompletedTask;
            };
            var start = clock.GetTimestamp();
            var mode = segmented ? PointMouseMovementMode.Segmented : PointMouseMovementMode.Standard;
            var mover = new FeedbackMouseMover(input, read, timeProvider: clock, delay: delay, movementMode: mode);
            await mover.MoveAsync(target, targetSize: size);
            Require(Math.Abs(position.X - target.X) <= 1 && Math.Abs(position.Y - target.Y) <= 1,
                "Both modes must arrive within the existing tolerance.");
            return (input.Moves, clock.GetElapsedTime(start));
        }
    }

    public static async Task TimedPointMouseCurveWaitsAndCorrectsAsync()
    {
        var clock = new StepClock();
        var target = new Point(850, 75);
        var position = Point.Empty;
        var movingUntil = TimeSpan.Zero;
        var pending = Point.Empty;
        var input = new TimedRecordingInput((offset, durationMs) =>
        {
            Require(clock.GetElapsedTime(0) >= movingUntil, "A correction cannot overlap the preceding curve.");
            pending = new Point((int)Math.Round(offset.X * 0.66), (int)Math.Round(offset.Y * 0.66));
            movingUntil = clock.GetElapsedTime(0) + TimeSpan.FromMilliseconds(durationMs);
        });
        input.Move = (dx, dy) =>
        {
            position.Offset(dx, dy);
            return OperationResult.Ok();
        };
        var mover = new FeedbackMouseMover(input, _ =>
        {
            if (clock.GetElapsedTime(0) >= movingUntil)
            {
                position.Offset(pending);
                pending = Point.Empty;
            }
            return Task.FromResult(new CursorSnapshot(position, new Rectangle(-100, -100, 1200, 500)));
        }, timeProvider: clock, delay: (duration, token) =>
        {
            token.ThrowIfCancellationRequested();
            clock.Advance(duration);
            return Task.CompletedTask;
        }, movementMode: PointMouseMovementMode.Segmented);

        await mover.MoveAsync(target, targetSize: new Size(18, 18));
        Require(input.Curves.Count == 2 && input.Curves[0].Offset == target &&
            Math.Abs(target.X * input.Curves[0].First.Y - target.Y * input.Curves[0].First.X) >= 1000 &&
            input.Curves[1].Offset.X >= 400 && input.Moves.Count <= 2,
            "The device executes the main curve and corrects under-travel using its observed displacement.");
        Require(Math.Abs(position.X - target.X) <= 1 && Math.Abs(position.Y - target.Y) <= 1 &&
            clock.GetElapsedTime(0) < TimeSpan.FromSeconds(1), "The simulated cursor must reach the requested point within one second.");
    }

    public static async Task NoReplayOnUnconfirmedMovementAsync()
    {
        var input = new RecordingInput();
        var pendingReadCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mover = new FeedbackMouseMover(input, async token =>
        {
            if (input.Moves.Count == 0) return new CursorSnapshot(Point.Empty, new Rectangle(0, 0, 300, 300));
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) pendingReadCancelled.TrySetResult(); }
            throw new InvalidOperationException("The held read must be cancelled.");
        }, confirmationTimeout: TimeSpan.FromMilliseconds(150), delay: (_, _) => Task.CompletedTask);

        await ExpectAsync<MouseMovementTimeoutException>(() => mover.MoveAsync(new Point(180, 90)));
        await pendingReadCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Require(input.Moves.Count == 1, "A pending cursor read is cancelled and the unconfirmed movement is not replayed.");

        using var stop = new CancellationTokenSource();
        var next = new RecordingInput { Move = (_, _) => { stop.Cancel(); return OperationResult.Ok(); } };
        var cancelled = new FeedbackMouseMover(next, _ =>
            Task.FromResult(new CursorSnapshot(Point.Empty, new Rectangle(0, 0, 300, 300))));
        await ExpectAsync<OperationCanceledException>(() => cancelled.MoveAsync(new Point(180, 90), stop.Token));
        Require(next.Moves.Count == 1, "Caller cancellation stops after the outstanding report.");
    }

    public static async Task FeedbackMovementAcceptsLatePreciseReadAsync()
    {
        var input = new RecordingInput();
        var target = new Point(43, 29);
        var bounds = new Rectangle(0, 0, 300, 300);
        var mover = new FeedbackMouseMover(input, async token =>
        {
            if (input.Moves.Count == 0) return new CursorSnapshot(Point.Empty, bounds);
            await Task.Delay(TimeSpan.FromMilliseconds(2400), token);
            return new CursorSnapshot(target, bounds);
        });

        var move = mover.MoveAsync(target);
        Require(!move.IsCompleted, "Waiting for cursor feedback must yield to the caller.");
        await move;
        Require(input.Moves.SequenceEqual([target]), "A late exact observation confirms the original command without replay.");
    }

    public static async Task ForegroundFocusAsync()
    {
        var keys = new List<Keys[]>();
        var validated = 0;
        const uint target = 5;
        Task Switch(Keys[] chord, CancellationToken _) { keys.Add(chord); return Task.CompletedTask; }
        Task Validate(CancellationToken _) { validated++; return Task.CompletedTask; }
        await ForegroundWindowFocus.EnsureAsync(target, _ => Task.FromResult(keys.Count == 20 ? target : 1),
            Validate, Switch, _ => Task.CompletedTask);
        Require(keys.Count == 20 && validated == 20 && keys[0].SequenceEqual([Keys.Menu, Keys.Tab]) &&
            keys[1].SequenceEqual([Keys.Menu, Keys.Escape]) && keys[4].SequenceEqual([Keys.Menu, Keys.Tab]),
            "Focus restoration periodically uses Alt+Tab, validates each switch, and confirms the final attempt.");

        keys.Clear();
        await ForegroundWindowFocus.EnsureAsync(target, _ => Task.FromResult(target),
            _ => throw new InvalidOperationException("Already foreground"), Switch, _ => Task.CompletedTask);
        Require(keys.Count == 0, "Already focused processes require no input.");
        await ExpectAsync<InvalidOperationException>(() => ForegroundWindowFocus.EnsureAsync(target,
            _ => Task.FromResult(1u), _ => throw new InvalidOperationException("Target was replaced"), Switch, _ => Task.CompletedTask));
        Require(keys.Count == 0, "Validation must succeed before the first switch.");

        using var stop = new CancellationTokenSource();
        await ExpectAsync<OperationCanceledException>(() => ForegroundWindowFocus.EnsureAsync(target,
            _ => Task.FromResult(1u), _ => { stop.Cancel(); return Task.CompletedTask; }, Switch, _ => Task.CompletedTask, stop.Token));
        Require(keys.Count == 0, "Cancellation after validation prevents switching.");
        await ExpectAsync<InvalidOperationException>(() => ForegroundWindowFocus.EnsureAsync(target,
            _ => Task.FromResult(1u), Validate, Switch, _ => Task.CompletedTask));
        Require(keys.Count == 20, "An unreachable window exhausts the bounded switches.");
    }

    public static async Task InterruptedInputAsync()
    {
        var actions = 0;
        var releases = 0;
        var logger = new InMemoryAppLogger();
        var recovery = new InputRecovery(error => error is IOException, logger,
            (duration, _) => { Require(duration.TotalMilliseconds == 300, "Recovery uses the expected retry interval."); return Task.CompletedTask; });
        var completing = await recovery.ExecuteAsync(_ => { actions++; throw new IOException("partially sent"); }, _ =>
        {
            releases++;
            if (releases == 1) return Task.FromResult(OperationResult.Fail("busy"));
            if (releases == 2) throw new IOException("release interrupted");
            return Task.FromResult(OperationResult.Ok());
        }, CancellationToken.None, awaitingOutcome: () => true);
        Require(completing && actions == 1 && releases == 3 && logger.Entries.Count == 1,
            "Wait for the original action only after releasing state, and throttle repetitive diagnostics.");

        using var stop = new CancellationTokenSource();
        await ExpectAsync<OperationCanceledException>(() => recovery.ExecuteAsync(_ => throw new IOException("interrupted"), _ =>
        {
            stop.Cancel();
            return Task.FromResult(OperationResult.Fail("still held"));
        }, stop.Token));
        await ExpectAsync<FormatException>(() => recovery.ExecuteAsync(_ => throw new FormatException(), _ =>
            throw new InvalidOperationException("Unexpected release"), CancellationToken.None));
    }

    public static async Task KmBoxTextAndChordAsync()
    {
        var device = DispatchProxy.Create<IKmBoxDevice, RecordingDevice>();
        var recording = (RecordingDevice)device;
        using var input = new KmBoxNetKeyboardInput(new(), device);
        Require((await input.TypeTextAsync("fixture")).Success &&
            (await input.HotkeyAsync([Keys.Menu, Keys.Tab], holdMilliseconds: 55)).Success,
            "Public input operations reach the mock device.");
        Require(recording.Calls.SequenceEqual(["ConnectAsync", "TypeTextAsync:fixture", "HotkeyAsync:Menu+Tab:55"]),
            "Text and hotkeys reuse the existing connection and preserve their contents.");
        recording.Calls.Clear();
        Require((await input.PressKeyAsync("Ctrl+OemPlus", TimeSpan.FromMilliseconds(10))).Success,
            "A selected chord is executable through the adapter.");
        Require(recording.Calls.SequenceEqual(["KeyDownAsync:224", "KeyDownAsync:46", "KeyUpAsync:46", "KeyUpAsync:224"]),
            "The chord sends separately acknowledged reports and releases both keys.");
    }

    public static async Task DiagnosticPlanAsync()
    {
        var device = DispatchProxy.Create<IKmBoxDevice, RecordingDevice>();
        var recording = (RecordingDevice)device;
        var samples = new List<KmBoxDiagnosticSample>();
        var cursor = new Point(20, 5);
        var reads = 0;
        Point ReadCursor() { reads++; return cursor; }

        await KmBoxDiagnostics.RunAsync(device, new KmBoxDiagnosticPlan
        {
            Steps =
            [
                new() { Action = KmBoxDiagnosticAction.ScreenMove, X = 100, Y = 120, DurationMs = 12 },
                new() { Action = KmBoxDiagnosticAction.OriginMove, X = 35, Y = 50, Origin = new() { ResetCount = 2 } },
                new() { Action = KmBoxDiagnosticAction.Click, Repeat = 2 },
                new() { Action = KmBoxDiagnosticAction.Wheel, WheelDelta = -25 },
                new() { Action = KmBoxDiagnosticAction.Text, Text = "fixture", PressEnter = true }
            ]
        }, ReadCursor, samples.Add);
        Require(recording.Calls[0] == "ConnectAsync" && recording.Calls[1] == "MoveMouseSmoothAsync:80:115:12" &&
            recording.Calls[2].StartsWith("MoveMouseToAsync:35:50:") &&
            recording.Calls.Count(call => call == "MouseDownAsync:Left") == 2 &&
            recording.Calls.Count(call => call == "MouseUpAsync:Left") == 2 &&
            recording.Calls.Contains("WheelAsync:-25") && recording.Calls.Contains("TypeTextAsync:fixture") &&
            recording.Calls.Any(call => call.StartsWith("PressKeyAsync:" + KmBoxKeyCodes.KEY_ENTER)) &&
            recording.Calls.TakeLast(2).SequenceEqual(["ReleaseAllAsync", "DisconnectAsync"]),
            "A calibration plan dispatches each requested action and releases input before disconnecting.");
        Require(samples.Count == 6 && reads == samples.Count * 2 && samples[0].Before == cursor &&
            samples[0].After == cursor && samples[3].Iteration == 2,
            "Each action reports the observed cursor position, elapsed time, and iteration.");

        recording.Calls.Clear();
        await ExpectAsync<InvalidDataException>(() => KmBoxDiagnostics.RunAsync(device, new()
        {
            Steps = [new() { Action = KmBoxDiagnosticAction.ScreenMove, X = 10, Y = 20 }]
        }));
        Require(recording.Calls.Count == 0, "An invalid or unsupported calibration plan never contacts the device.");

        using var stop = new CancellationTokenSource();
        recording.OnCall = name => { if (name == "MoveMouseAsync") stop.Cancel(); };
        await ExpectAsync<OperationCanceledException>(() => KmBoxDiagnostics.RunAsync(device, new()
        {
            HoldRightButton = true,
            RightWarmupMs = 0,
            Steps = [new() { Action = KmBoxDiagnosticAction.RelativeMove, X = -30, Y = 5, Repeat = 2 }]
        }, token: stop.Token));
        Require(recording.Calls.SequenceEqual(["ConnectAsync", "MouseUpAsync:Right", "MouseDownAsync:Right",
            "MoveMouseAsync:-30:5", "ReleaseAllAsync", "DisconnectAsync"]),
            "Cancelling while a button is held releases the device and stops future reports.");
    }

    public static async Task HardwareVerificationSessionAsync()
    {
        var path = @"Software\WOWwow.HardwareTest." + Guid.NewGuid().ToString("N");
        try
        {
            var lookups = Enumerable.Range(0, 4).Select(_ =>
                Task.Run(() => new WindowsHardwareVerificationSession(path).CurrentId)).ToArray();
            var sessions = await Task.WhenAll(lookups);
            var first = sessions[0];
            Require(Guid.TryParseExact(first, "N", out _) && sessions.All(session => session == first),
                "Concurrent clients share a single volatile registry identity.");
            var current = new WindowsHardwareVerificationSession(path);
            Require(current.IsCurrent(first), "The current boot identity validates saved proofs.");
            Registry.CurrentUser.DeleteSubKey(path);
            var restarted = new WindowsHardwareVerificationSession(path);
            Require(restarted.CurrentId != first && !restarted.IsCurrent(first) &&
                !WindowsHardwareVerificationSession.IsCurrent(string.Empty, string.Empty),
                "Removing the volatile record revokes saved proofs, and unavailable storage fails closed.");
        }
        finally { Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false); }
    }

    public static void WinFormsSelectors()
    {
        var previous = SynchronizationContext.Current;
        try { TestSelectors(); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void TestSelectors()
    {
        using (var picker = new KeyboardPickerDialog("Ctrl+OemPlus") { Opacity = 0 })
        {
            picker.Shown += (_, _) =>
            {
                var keys = picker.Controls.OfType<Button>().Where(button => button.Tag is string).ToArray();
                Require(keys.Length == 63 && keys.Select(button => button.Tag).Distinct().Count() == 63,
                    "The picker displays the source layout's distinct executable choices.");
                keys.Single(button => button.Text == "A+1").PerformClick();
            };
            Require(picker.ShowDialog() == DialogResult.OK && picker.SelectedKey == "Alt+D1",
                "Modal selection returns the canonical value.");
        }
        using (var picker = new KeyboardPickerDialog("Ctrl+OemPlus") { Opacity = 0 })
        {
            picker.Shown += (_, _) => ((Button)picker.CancelButton!).PerformClick();
            Require(picker.ShowDialog() == DialogResult.Cancel && picker.SelectedKey is null,
                "Cancelling leaves the prior selection to the caller.");
        }
        using var grid = new DataGridView { AllowUserToAddRows = false };
        grid.Columns.Add(new DataGridViewTextBoxColumn());
        var column = new DataGridViewCheckBoxColumn();
        grid.Columns.Add(column);
        grid.Rows.Add("first", true);
        grid.Rows.Add("second", false);
        grid.Rows.Add("hidden", false);
        grid.Rows[2].Visible = false;
        using var header = new GridSelectionHeader(column);
        Require(header.CheckState == CheckState.Indeterminate, "A partially selected grid is indeterminate.");
        var click = typeof(GridSelectionHeader).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!;
        click.Invoke(header, [EventArgs.Empty]);
        Require(header.CheckState == CheckState.Checked && grid.Rows[0].Cells[1].Value is true &&
            grid.Rows[1].Cells[1].Value is true && grid.Rows[2].Cells[1].Value is false,
            "The header applies to the target column and leaves hidden rows alone.");
        click.Invoke(header, [EventArgs.Empty]);
        Require(header.CheckState == CheckState.Unchecked, "A second click clears the selected rows.");
    }

    private static async Task ExpectAsync<TException>(Func<Task> action) where TException : Exception
    {
        try { await action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private class RecordingInput : IKeyboardInput
    {
        public List<Point> Moves { get; } = [];
        public Func<int, int, OperationResult> Move { get; set; } = (_, _) => OperationResult.Ok();
        public Task<OperationResult> MoveMouseRelativeAsync(int deltaX, int deltaY, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Moves.Add(new(deltaX, deltaY));
            return Task.FromResult(Move(deltaX, deltaY));
        }
        public Task<OperationResult> PressKeyAsync(string key, TimeSpan holdDuration, CancellationToken cancellationToken) => Unexpected();
        public Task<OperationResult> KeyDownAsync(string key, CancellationToken cancellationToken) => Unexpected();
        public Task<OperationResult> KeyUpAsync(string key, CancellationToken cancellationToken) => Unexpected();
        public Task<OperationResult> MouseDownAsync(InputMouseButton button, CancellationToken cancellationToken) => Unexpected();
        public Task<OperationResult> MouseUpAsync(InputMouseButton button, CancellationToken cancellationToken) => Unexpected();
        public Task<OperationResult> ScrollMouseAsync(int wheelDelta, CancellationToken cancellationToken) => Unexpected();
        private static Task<OperationResult> Unexpected() => throw new InvalidOperationException("Unexpected input.");
    }

    private sealed class TimedRecordingInput(Action<Point, int> onCurve) : RecordingInput, ITimedMouseCurveInput
    {
        public List<(Point Offset, Point First)> Curves { get; } = [];

        public Task<OperationResult> MoveMouseCurveAsync(Point offset, Point firstControl, Point secondControl, int durationMs,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Curves.Add((offset, firstControl));
            onCurve(offset, durationMs);
            return Task.FromResult(OperationResult.Ok());
        }
    }

    private sealed class StepClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan interval) => _ticks += interval.Ticks;
    }

    public class RecordingDevice : DispatchProxy
    {
        public List<string> Calls { get; } = [];
        public Action<string>? OnCall { get; set; }

        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            var name = method!.Name;
            if (name == nameof(IKmBoxDevice.ConnectAsync))
            {
                Calls.Add(name);
                return Task.FromResult(true);
            }
            var parameters = (args ?? []).Where(argument => argument is not CancellationToken).ToArray();
            if (parameters.Length == 0) Calls.Add(name);
            else if (parameters[0] is IReadOnlyList<Keys> keys)
                Calls.Add(name + ":" + string.Join("+", keys) + ":" + parameters[1]);
            else Calls.Add(name + ":" + string.Join(":", parameters));
            OnCall?.Invoke(name);
            return Task.CompletedTask;
        }
    }
}
