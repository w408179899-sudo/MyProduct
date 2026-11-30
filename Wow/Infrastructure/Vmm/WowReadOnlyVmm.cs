using System.Runtime.InteropServices;
using NativeVmm = Vmmsharp.Vmm;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowReadOnlyVmm(string endpoint) : NativeVmm(["-device", endpoint])
{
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
