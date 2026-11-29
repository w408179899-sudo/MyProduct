namespace Wow.Application.Shell;

/// <summary>Tracks UI work so closing cannot dispose its workspace underneath an unfinished operation.</summary>
internal sealed class MainWindowOperations : IDisposable
{
    private readonly object _sync = new();
    private readonly HashSet<Task> _pending = new();
    private CancellationTokenSource _cancellation = new();
    private Task _shutdown = Task.CompletedTask;
    private bool _closing;
    private bool _disposed;

    public CancellationToken Token { get { lock (_sync) return _cancellation.Token; } }
    public bool IsClosing { get { lock (_sync) return _closing; } }

    public Task RunAsync(Func<CancellationToken, Task> action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token;
        lock (_sync)
        {
            if (_closing || _disposed) return Task.FromCanceled(new CancellationToken(true));
            token = _cancellation.Token;
            _pending.Add(completion.Task);
        }
        _ = ExecuteAsync();
        return completion.Task;

        async Task ExecuteAsync()
        {
            try
            {
                await action(token).ConfigureAwait(true);
                lock (_sync) { _pending.Remove(completion.Task); completion.TrySetResult(); }
            }
            catch (OperationCanceledException)
            {
                lock (_sync) { _pending.Remove(completion.Task); completion.TrySetCanceled(); }
            }
            catch (Exception exception)
            {
                lock (_sync) { _pending.Remove(completion.Task); completion.TrySetException(exception); }
            }
        }
    }

    public void BeginShutdown()
    {
        lock (_sync) BeginShutdownCore();
    }

    public async Task DrainAsync()
    {
        Task[] pending;
        lock (_sync) pending = [.. _pending, _shutdown];
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch { /* Originating UI handlers report failures; closing still drains every operation. */ }
    }

    public void Resume()
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MainWindowOperations));
            if (_pending.Count != 0 || !_shutdown.IsCompleted)
                throw new InvalidOperationException("界面操作尚未结束，不能恢复操作。");
            _cancellation.Dispose();
            _cancellation = new();
            _shutdown = Task.CompletedTask;
            _closing = false;
        }
    }

    public void Dispose()
    {
        CancellationTokenSource cancellation;
        lock (_sync)
        {
            if (_disposed) return;
            BeginShutdownCore();
            _disposed = true;
            cancellation = _cancellation;
        }
        _ = DisposeAfterDrainAsync(cancellation);
    }

    private void BeginShutdownCore()
    {
        if (_closing) return;
        _closing = true;
        _shutdown = _cancellation.CancelAsync();
    }

    private async Task DisposeAfterDrainAsync(CancellationTokenSource cancellation)
    {
        await DrainAsync().ConfigureAwait(false);
        cancellation.Dispose();
    }
}
