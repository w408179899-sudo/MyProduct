using Wow.Infrastructure.WorkerProcesses;
using Wow.Core.Diagnostics;

namespace Wow.Application.Accounts;

// One writer in the automation loop. Status requests read the name and timestamp together.
internal sealed class WorkerActivityTracker(TimeProvider clock)
{
    private WorkerActivity? _current;
    private volatile WorkerBehavior? _behavior;
    internal void ReportBehavior(WorkerBehavior? value) => _behavior = value;
    private sealed record Receipt(long Stamp, bool Pending, bool Failed);
    private Receipt? _receipt;
    internal void Settings(long stamp, bool pending, bool failed) =>
        Volatile.Write(ref _receipt, new(stamp, pending, failed));

    internal WorkerActivity? Current
    {
        get
        {
            var current = Volatile.Read(ref _current);
            if (current is null) return null;
            var model = _behavior;
            if (Volatile.Read(ref _receipt) is not { } status)
                return model is null ? current : current with { Behavior = model };
            return current with { Behavior = model, SettingsStamp = status.Stamp,
                SettingsPending = status.Pending, SettingsFailed = status.Failed };
        }
    }

    internal void Report(string name)
    {
        if (Volatile.Read(ref _current)?.Name != name)
            Volatile.Write(ref _current, new WorkerActivity(name, clock.GetUtcNow()));
    }
}
