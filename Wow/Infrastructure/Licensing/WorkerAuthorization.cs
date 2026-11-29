using Wow.Application.Licensing;
using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Infrastructure.Licensing;

/// <summary>The live manager holds the authorization signal while it owns the license session.</summary>
internal sealed class WorkerAuthorization : IDisposable
{
    private readonly EventWaitHandle _signal;
    private readonly LicenseCoordinator _license;

    public WorkerAuthorization(string dataRoot, LicenseCoordinator license)
    {
        _license = license;
        _signal = new EventWaitHandle(false, EventResetMode.ManualReset, Name(dataRoot));
        _signal.Reset();
        _license.StateChanged += OnLicenseChanged;
    }

    private void OnLicenseChanged(object? sender, LicenseStateChangedEventArgs args)
    {
        if (args.State.IsAuthorized) _signal.Set();
        else _signal.Reset();
    }

    public static bool CanRun(string dataRoot)
    {
        if (!EventWaitHandle.TryOpenExisting(Name(dataRoot), out var signal)) return false;
        using (signal) return signal.WaitOne(0);
    }

    public void Dispose()
    {
        _license.StateChanged -= OnLicenseChanged;
        _signal.Reset();
        _signal.Dispose();
    }

    private static string Name(string dataRoot) =>
        @"Local\WOWwow.WorkerAuthorization." + WorkerProcessFiles.Identity(dataRoot);
}
