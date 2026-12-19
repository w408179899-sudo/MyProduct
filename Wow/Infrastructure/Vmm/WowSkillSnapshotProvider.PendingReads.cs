using Wow.Core.Hunting;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    // Only one capture per channel and partition may compete for this reader's device.
    // The capture owns both leases, even if its caller has already timed out.
    private readonly Dictionary<(object Channel, Guid Partition), PendingRead> _pendingReads = [];

    private sealed class PendingRead
    {
        internal readonly SemaphoreSlim Turn = new(1, 1);
        internal int Users;
    }

    // Keep the channel and device owned by the actual read until it unwinds. The caller
    // can leave on its own deadline, including callers with a dedicated confirmation timer.
    private async Task<T> RunCaptureAsync<T>(Func<Task<T>> capture, CancellationToken token,
        ReadTrace trace, bool budgeted)
    {
        // Confirmation waits use the caller's deadline. Report without acquiring the device.
        await using var watch = budgeted ? null : new System.Threading.Timer(_ =>
        {
            try { logger.Warn("skill.snapshot.waiting", WaitFields(trace)); }
            catch (Exception) { /* A failed diagnostic cannot escape a timer callback. */ }
        }, null, 3000, 30000);
        try
        {
            var result = token.CanBeCanceled
                ? await AwaitCaptureAsync(Task.Run(capture, token), token).ConfigureAwait(false)
                : await capture().ConfigureAwait(false);
            if (trace.ElapsedMs >= 500) logger.Info("skill.snapshot.read_completed", trace.Fields());
            return result;
        }
        catch (OperationCanceledException) when (!budgeted && token.IsCancellationRequested)
        {
            logger.Info("skill.snapshot.wait_cancelled", WaitFields(trace));
            throw;
        }
    }

    private static async Task<T> AwaitCaptureAsync<T>(Task<T> pending, CancellationToken token)
    {
        try { return await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!pending.IsCompleted)
            {
                try { await pending.WaitAsync(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false); }
                catch (Exception)
                {
                    _ = pending.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
            throw;
        }
    }

    private async Task<TResult> ReadHuntSampleAsync<T, TResult>(Channel<T> channel, Func<CancellationToken, TResult> poll,
        CancellationToken token) where T : class
    {
        if (!InHuntStep || HasActiveTrade())
            return await ReadOnceAsync(channel, Guid.Empty, () => poll(token), token).ConfigureAwait(false);

        var wait = new PublicationWait(channel.Name, Guid.Empty);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HuntReadTimeout);
        var stop = deadline.Token;
        try
        {
            return await ReadOnceAsync(channel, Guid.Empty, () => poll(stop), stop, wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            LogWaitEnd(wait, token);
            throw new HuntSnapshotTimeoutException(channel.Name, Guid.Empty) { ReadId = wait.Trace.Id };
        }
    }

    private static long _nextReadId;
    private volatile ReadTrace? _deviceRead;

    // Timeout reporting must never queue behind the device it is diagnosing.
    private sealed class ReadTrace(string channel, Guid partition, WowSnapshotStamp? submitted = null)
    {
        private readonly long _start = Environment.TickCount64;
        private string _stage = "scheduled";
        private long _channelMs, _deviceMs, _captureMs, _retryMs;
        private long _stageStart = Environment.TickCount64;
        private int _attempts;
        private string? _lastStage, _lastReason, _lastErrorType;
        private ulong? _lastAddress;
        private int _issues;
        internal void RecordIssue(string stage, string reason, Exception? error, ulong? address)
        {
            lock (this)
            {
                _issues++;
                _lastStage = stage;
                _lastReason = reason;
                _lastErrorType = error?.GetType().Name;
                _lastAddress = address;
            }
        }
        internal readonly long Id = Interlocked.Increment(ref _nextReadId);
        internal readonly string Channel = channel;
        internal long ElapsedMs => Environment.TickCount64 - _start;
        internal long StageMs => Environment.TickCount64 - Volatile.Read(ref _stageStart);

        internal void ChangeStage(string stage)
        {
            lock (this)
            {
                var now = Environment.TickCount64;
                var elapsed = now - _stageStart;
                switch (_stage)
                {
                    case "channel": _channelMs += elapsed; break;
                    case "device": _deviceMs += elapsed; break;
                    case "capture": _captureMs += elapsed; break;
                    case "retry": _retryMs += elapsed; break;
                }
                if (stage == "capture") _attempts++;
                Volatile.Write(ref _stageStart, now);
                _stage = stage;
            }
        }

        internal Dictionary<string, object?> Fields()
        {
            lock (this)
            {
                var ms = StageMs;
                return new()
                {
                    ["readId"] = Id, ["channel"] = Channel, ["targetId"] = partition,
                    ["waitStage"] = _stage, ["stageMs"] = ms,
                    ["channelWaitMs"] = _channelMs + (_stage == "channel" ? ms : 0),
                    ["deviceWaitMs"] = _deviceMs + (_stage == "device" ? ms : 0),
                    ["captureMs"] = _captureMs + (_stage == "capture" ? ms : 0),
                    ["retryMs"] = _retryMs + (_stage == "retry" ? ms : 0),
                    ["attempts"] = _attempts, ["elapsedMs"] = ElapsedMs, ["lastIssueStage"] = _lastStage,
                    ["issueCount"] = _issues, ["lastReason"] = _lastReason, ["lastErrorType"] = _lastErrorType,
                    ["lastReadAddress"] = _lastAddress.HasValue ? $"0x{_lastAddress:X}" : null,
                    ["submittedVersion"] = submitted?.Version, ["sessionGeneration"] = submitted?.Generation
                };
            }
        }
    }

    private Dictionary<string, object?> WaitFields(ReadTrace trace)
    {
        var owner = _deviceRead;
        var fields = trace.Fields();
        fields["deviceReadId"] = owner?.Id;
        fields["deviceChannel"] = owner?.Channel;
        fields["deviceHeldMs"] = owner?.StageMs;
        fields["lastReadAt"] = _lastHuntRead.TryGetValue(trace.Channel, out var last) ? last : null;
        fields["sessionAvailable"] = _sessionAvailable;
        return fields;
    }

    private void LogWaitEnd(PublicationWait wait, CancellationToken caller)
    {
        var fields = WaitFields(wait.Trace);
        fields["budgetMs"] = HuntReadTimeout.TotalMilliseconds;
        if (caller.IsCancellationRequested)
        {
            logger.Info("skill.snapshot.wait_cancelled", fields);
            caller.ThrowIfCancellationRequested();
        }
        logger.Warn("skill.snapshot.wait_timeout", fields);
    }

    // Only a single observation or a confirmation poll may run here. Never dispatch input
    // or start a retry loop in a capture that can outlive its caller.
    private Task<T> ReadOnceAsync<T>(INamedChannel channel, Guid partition, Func<T> poll, CancellationToken token,
        PublicationWait? wait = null, ReadTrace? confirmation = null)
    {
        var trace = wait?.Trace ?? confirmation ?? new ReadTrace(channel.Name, partition);
        return RunCaptureAsync(async () =>
        {
            var pending = await EnterReadAsync(channel, partition, trace, token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                var sample = poll();
                token.ThrowIfCancellationRequested();
                return sample;
            }
            finally { ExitRead(channel, partition, pending, trace, token); }
        }, token, trace, wait is not null);
    }

    private void ExitRead(object channel, Guid partition, PendingRead pending, ReadTrace trace,
        CancellationToken token)
    {
        var cancelled = token.IsCancellationRequested;
        _deviceRead = null;
        _gate.Release();
        pending.Turn.Release();
        DropRead((channel, partition), pending);
        if (cancelled && trace.StageMs >= 100)
            logger.Info("skill.snapshot.read_released", trace.Fields());
    }

    private async ValueTask<PendingRead> EnterReadAsync(object channel, Guid partition, ReadTrace trace,
        CancellationToken token)
    {
        var key = (channel, partition);
        PendingRead pending;
        lock (_pendingReads)
        {
            if (!_pendingReads.TryGetValue(key, out pending!))
                _pendingReads.Add(key, pending = new());
            pending.Users++;
        }
        try
        {
            trace.ChangeStage("channel");
            await pending.Turn.WaitAsync(token).ConfigureAwait(false);
            try
            {
                trace.ChangeStage("device");
                await _gate.WaitAsync(token).ConfigureAwait(false);
            }
            catch
            {
                pending.Turn.Release();
                throw;
            }
            trace.ChangeStage("capture");
            _deviceRead = trace;
            return pending;
        }
        catch
        {
            DropRead(key, pending);
            throw;
        }
    }

    private void DropRead((object Channel, Guid Partition) key, PendingRead pending)
    {
        lock (_pendingReads)
        {
            if (--pending.Users != 0) return;
            _pendingReads.Remove(key);
            pending.Turn.Dispose();
        }
    }
}
