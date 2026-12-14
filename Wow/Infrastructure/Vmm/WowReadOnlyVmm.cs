using System.Runtime.InteropServices;
using Wow.Core.Configuration;
using Wow.Core.Diagnostics;
using NativeVmm = Vmmsharp.Vmm;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowReadOnlyVmm : NativeVmm
{
    private readonly VmmReadCache _readCache;
    private readonly object _readCacheGate = new();
    private readonly Func<long, int>? _readCachePeriod;
    internal IAppLogger Diagnostics { get; }

    internal WowReadOnlyVmm(string endpoint, IAppLogger? logger = null, Func<long, int>? readCachePeriod = null)
        : base(["-device", endpoint])
    {
        Diagnostics = logger ?? NoOpAppLogger.Instance;
        _readCache = new(GetConfig, SetConfig, Diagnostics, endpoint);
        _readCachePeriod = readCachePeriod;
        RefreshReadCache();
    }

    internal void RefreshReadCache()
    {
        lock (_readCacheGate)
        {
            var now = Environment.TickCount64;
            _readCache.Apply(_readCachePeriod?.Invoke(now) ?? ManagerSettings.DefaultReadCacheMs, now);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (LeechCore is not null)
        {
            base.Dispose(disposing);
            return;
        }

        // Vmmsharp can finalize an instance whose constructor failed before creating LeechCore.
        var handle = Interlocked.Exchange(ref hVMM, IntPtr.Zero);
        if (handle != IntPtr.Zero) CloseNativeHandle(handle);
    }

    [DllImport("vmm", EntryPoint = "VMMDLL_Close", ExactSpelling = true)]
    private static extern void CloseNativeHandle(IntPtr handle);
}
