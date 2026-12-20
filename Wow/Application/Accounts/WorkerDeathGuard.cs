using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Config;

namespace Wow.Application.Accounts;

internal static class WorkerDeathGuard
{
    internal static bool IsStopped(string folder) =>
        new WorkerWorkflowStore(folder).Read<DeathWindow>("death")?.Stopped == true;

    internal static HuntDeathCounter Create(string folder, Guid workerId, IAppLogger logger, Action stop)
    {
        // Publication may run concurrently with the controller's trade workflows.
        var store = new WorkerWorkflowStore(folder);
        var previous = store.Read<DeathWindow>("death");
        return new(previous: previous) { Changed = Record };

        void Record(DeathWindow window)
        {
            try { store.Save("death", window); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.Error("worker.death_save_failed", error);
            }
            finally
            {
                if (window.Stopped) stop();
            }
            logger.Warn(window.Stopped ? "worker.repeated_death_stop" : "worker.death_recorded",
                new Dictionary<string, object?> { ["workerId"] = workerId, ["deathAt"] = window.LastDeath,
                    ["previousDeathAt"] = previous?.LastDeath, ["windowMinutes"] = 30 });
            previous = window;
        }
    }
}
