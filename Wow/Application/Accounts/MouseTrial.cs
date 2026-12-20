using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Common;
using Wow.Core.Input;

namespace Wow.Application.Accounts;

internal sealed class MouseTrial(MouseMotionSettings settings, Point from, Point target, bool auction, int latency)
{
    internal static readonly Rectangle View = new(0, 0, 1280, 720);
    internal readonly ConcurrentQueue<(Point Position, double Ms)> Trace = new();
    internal double ElapsedMs { get; private set; }
    internal int Attempts { get; private set; }
    internal Point Target => target;

    internal Task SimulateAsync(CancellationToken token)
    {
        var device = new VirtualPointer(from);
        return RunAsync(device, async ct =>
        {
            await Task.Delay(latency, ct).ConfigureAwait(false);
            return new CursorSnapshot(device.Position, View);
        }, token);
    }

    internal async Task RunAsync(IKeyboardInput input, Func<CancellationToken, Task<CursorSnapshot>> read, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        var profile = settings.Normalize();
        var mover = new FeedbackMouseMover(input, async ct =>
        {
            var snapshot = await read(ct).ConfigureAwait(false);
            if (snapshot.Bounds != View || !View.Contains(snapshot.Position))
                throw new InvalidOperationException("Mouse test requires a 1280 × 720 viewport.");
            Trace.Enqueue((snapshot.Position, timer.Elapsed.TotalMilliseconds));
            return snapshot;
        }, movementMode: PointMouseMovementMode.Natural) { Motion = profile, AuctionWindowFeedback = auction };
        try
        {
            for (Attempts = 1; ; Attempts++)
            {
                try
                {
                    await mover.MoveAsync(target, token, arrivalTolerance: 3).ConfigureAwait(false);
                    return;
                }
                catch (MouseMovementTimeoutException e) when (auction && e.DeadlineExpired && Attempts <= profile.Retries && !token.IsCancellationRequested)
                {
                    // Only the pointer moves. The next attempt reads its current position.
                }
            }
        }
        finally { ElapsedMs = timer.Elapsed.TotalMilliseconds; }
    }

    private sealed class VirtualPointer(Point start) : IKeyboardInput
    {
        private long _position = Pack(start.X, start.Y);
        private static long Pack(int x, int y) => ((long)x << 32) | (uint)y;
        internal Point Position
        {
            get
            {
                var p = Interlocked.Read(ref _position);
                return new((int)(p >> 32), (int)p);
            }
        }

        public Task<OperationResult> MoveMouseRelativeAsync(int dx, int dy, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var p = Position;
            Interlocked.Exchange(ref _position, Pack(Math.Clamp(p.X + dx, 0, View.Width - 1), Math.Clamp(p.Y + dy, 0, View.Height - 1)));
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult> PressKeyAsync(string key, TimeSpan hold, CancellationToken ct) => throw new NotSupportedException();
        public Task<OperationResult> KeyDownAsync(string key, CancellationToken ct) => throw new NotSupportedException();
        public Task<OperationResult> KeyUpAsync(string key, CancellationToken ct) => throw new NotSupportedException();
        public Task<OperationResult> MouseDownAsync(InputMouseButton button, CancellationToken ct) => throw new NotSupportedException();
        public Task<OperationResult> MouseUpAsync(InputMouseButton button, CancellationToken ct) => throw new NotSupportedException();
        public Task<OperationResult> ScrollMouseAsync(int delta, CancellationToken ct) => throw new NotSupportedException();
    }
}
