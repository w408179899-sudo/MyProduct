using System.Diagnostics;

namespace Wow.Application.Paths;

internal sealed partial class RouteFollower
{
    // One sleeping worker per guarded walk, created on first use. A pool timer can be
    // queued behind the same blocked work as the read and then cancelled by a late result.
    private sealed class ForwardBrake(RouteFollower owner) : IDisposable
    {
        private readonly object _gate = new();
        private Thread? _worker;
        private bool _disposed, _armed;
        private int _window, _age;
        private long _start;
        private Task _release = Task.CompletedTask;

        public void Arm(int window, int age)
        {
            lock (_gate)
            {
                _start = Stopwatch.GetTimestamp();
                _window = window;
                _age = age;
                _armed = true;
                _release = Task.CompletedTask;
                if (_worker is null)
                {
                    _worker = new Thread(Watch) { IsBackground = true, Name = "Route forward brake" };
                    _worker.Start();
                }
                if (age >= window) Release();
                Monitor.Pulse(_gate);
            }
        }

        // Serialized against the worker. Even if the reader wins a race after the
        // deadline, it must observe a completed key-up before issuing another input.
        public Task DisarmAsync()
        {
            lock (_gate)
            {
                if (_armed && Remaining <= 0) Release();
                _armed = false;
                return _release;
            }
        }

        private double Remaining => _window - _age - Stopwatch.GetElapsedTime(_start).TotalMilliseconds;

        private void Watch()
        {
            lock (_gate)
            {
                while (!_disposed)
                {
                    if (!_armed) Monitor.Wait(_gate);
                    else if (Remaining is > 0 and var ms) Monitor.Wait(_gate, (int)Math.Ceiling(ms));
                    else Release();
                }
            }
        }

        private void Release()
        {
            _armed = false;
            _release = owner.BrakeForwardAsync(_window, _age, _start);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _disposed = true;
                Monitor.Pulse(_gate);
            }
            _worker?.Join();
        }
    }

    private async Task BrakeForwardAsync(int window, int age, long start)
    {
        var sent = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await StopForwardAsync(release.Token, window < 500 ? "ground_limit" : "guard_timeout").ConfigureAwait(false);
        logger?.Info("route.forward.brake", new Dictionary<string, object?>
        {
            ["windowMs"] = window, ["poseAgeMs"] = age, ["dueMs"] = Math.Max(0, window - age),
            ["sentMs"] = sent, ["ackMs"] = Stopwatch.GetElapsedTime(start).TotalMilliseconds
        });
    }
}
