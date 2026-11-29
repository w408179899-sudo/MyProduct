namespace Wow.Core.Common;

/// <summary>Runs one operation at a time and retires the executor if an operation outlives its deadline.</summary>
public sealed class SerialOperationExecutor
{
    private readonly object _sync = new();
    private readonly TimeSpan _timeout;
    private Task? _pending;
    private Task? _cleanup;
    private bool _retired;

    public SerialOperationExecutor(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        OperationBudget.ValidateTimeout(_timeout);
    }

    public Task<T> RunAsync<T>(Func<CancellationToken, T> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return RunTaskAsync(token => Task.FromResult(operation(token)), cancellationToken);
    }

    public async Task<T> RunTaskAsync<T>(Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        Task<T> pending;
        CancellationTokenSource deadline;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_retired, this);
            if (_pending is not null)
                throw new InvalidOperationException("An operation is already running.");
            deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_timeout);
            pending = Task.Run(() =>
            {
                deadline.Token.ThrowIfCancellationRequested();
                return operation(deadline.Token);
            });
            _pending = pending;
        }

        try
        {
            var value = await pending.WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return value;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            lock (_sync) _retired = true;
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"The operation exceeded its time limit of {_timeout}.");
        }
        finally
        {
            lock (_sync)
                if (!_retired) _pending = null;
            _ = pending.ContinueWith(completed =>
            {
                _ = completed.Exception;
                deadline.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>Retires the executor and runs cleanup once the active operation has returned.</summary>
    public Task CloseAsync(Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        lock (_sync)
        {
            _retired = true;
            var pending = _pending;
            return _cleanup ??= Task.Run(async () =>
            {
                if (pending is not null)
                {
                    try { await pending.ConfigureAwait(false); }
                    catch (Exception) { /* The operation caller or its continuation observes the error. */ }
                }
                cleanup();
            });
        }
    }
}
