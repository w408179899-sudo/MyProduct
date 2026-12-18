using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Application.Accounts;

// One writer in the automation loop. Status requests read the name and timestamp together.
internal sealed class WorkerActivityTracker(TimeProvider clock)
{
    private WorkerActivity? _current;
    private sealed record Receipt(long Stamp, bool Pending, bool Failed);
    private Receipt? _receipt;
    internal void Settings(long stamp, bool pending, bool failed) =>
        Volatile.Write(ref _receipt, new(stamp, pending, failed));

    internal WorkerActivity? Current
    {
        get
        {
            var current = Volatile.Read(ref _current);
            return current is not null && Volatile.Read(ref _receipt) is { } status
                ? current with { SettingsStamp = status.Stamp, SettingsPending = status.Pending, SettingsFailed = status.Failed }
                : current;
        }
    }

    internal void Report(string name)
    {
        if (Volatile.Read(ref _current)?.Name != name)
            Volatile.Write(ref _current, new WorkerActivity(name, clock.GetUtcNow()));
    }
}
