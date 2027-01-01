namespace AIEngine.Runtime;
// Reader leases protect old native models until all outstanding calls have returned.
public sealed class ModelHandle<T> : IDisposable where T : class, IDisposable
{
    sealed class Entry(T value) { public T Model = value; public int Readers; public bool Retired; }
    readonly object sync = new();
    Entry? active;
    bool closed;
    public void Swap(T next)
    {
        T? release;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (ReferenceEquals(active?.Model, next)) return;
            release = Retire(); active = new(next);
        }
        release?.Dispose();
    }
    T? Retire()
    {
        if (active == null) return null;
        var old = active; active = null; old.Retired = true;
        return old.Readers == 0 ? old.Model : null;
    }
    public async ValueTask<R> WithAsync<R>(Func<T, ValueTask<R>> use)
    {
        Entry slot;
        lock (sync) { slot = active ?? throw new InvalidOperationException("No model"); slot.Readers++; }
        try { return await use(slot.Model).ConfigureAwait(false); }
        finally
        {
            bool release;
            lock (sync) { release = --slot.Readers == 0 && slot.Retired; }
            if (release) slot.Model.Dispose();
        }
    }
    public void Dispose()
    {
        T? release;
        lock (sync) { closed = true; release = Retire(); }
        release?.Dispose();
    }
}
