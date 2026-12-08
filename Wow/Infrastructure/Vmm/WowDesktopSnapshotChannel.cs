using Wow.Core.Diagnostics;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowDesktopSnapshotChannel<TScope, T>(string name, Func<TScope> readScope,
    Func<TScope, Guid, CancellationToken, Task<T>> observe, IAppLogger logger, Action<T>? onPublish = null) : IDisposable
    where TScope : struct, IEquatable<TScope>
    where T : class
{
    private readonly SemaphoreSlim _gate = new(1);
    private TScope? _scope;
    private T? _published;
    private Guid _generation;
    private long _lastWarning;

    internal async Task<T> ReadAsync(CancellationToken token)
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var current = await CaptureAsync(token).ConfigureAwait(false);
                if ((current ?? _published) is { } published) return published;
            }
            finally { _gate.Release(); }
            await Task.Delay(80, token).ConfigureAwait(false);
        }
    }

    internal async Task<bool> VerifyAsync(Func<T, bool> matches, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return await CaptureAsync(token).ConfigureAwait(false) is { } current && matches(current); }
        finally { _gate.Release(); }
    }

    private async Task<T?> CaptureAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var scope = readScope();
            ChangeScope(scope);
            var current = await observe(scope, _generation, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var confirmed = readScope();
            ChangeScope(confirmed);
            if (!scope.Equals(confirmed)) return null;
            _published = current;
            onPublish?.Invoke(current);
            return current;
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
        {
            try { ChangeScope(readScope()); }
            catch (Exception scopeError) when (WowSkillMemory.IsReadIssue(scopeError)) { }
            token.ThrowIfCancellationRequested();
            var now = Environment.TickCount64;
            if (_lastWarning == 0 || now - _lastWarning >= 5000)
            {
                _lastWarning = now;
                logger.Warn("skill.snapshot.read", new Dictionary<string, object?> { ["channel"] = name, ["reason"] = error.Message });
            }
            return null;
        }
    }

    private void ChangeScope(TScope scope)
    {
        if (_scope is { } current && current.Equals(scope)) return;
        _scope = scope;
        _generation = Guid.NewGuid();
        _published = null;
        _lastWarning = 0;
    }

    public void Dispose() => _gate.Dispose();
}
