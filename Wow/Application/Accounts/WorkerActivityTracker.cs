using Wow.Infrastructure.WorkerProcesses;

namespace Wow.Application.Accounts;

// One writer in the automation loop. Status requests read the name and timestamp together.
internal sealed class WorkerActivityTracker(TimeProvider clock)
{
    private WorkerActivity? _current;
    internal WorkerActivity? Current => Volatile.Read(ref _current);

    internal void Report(string name)
    {
        if (Current?.Name != name)
            Volatile.Write(ref _current, new WorkerActivity(name, clock.GetUtcNow()));
    }
}
