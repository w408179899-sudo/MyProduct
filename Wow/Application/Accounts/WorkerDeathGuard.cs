using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Config;

namespace Wow.Application.Accounts;

internal static class WorkerDeathGuard
{
    internal static bool IsStopped(string folder) => ReadStopRule(folder) is not null;

    internal static DeathStopSettings? ReadStopRule(string folder)
    {
        var state = new WorkerWorkflowStore(folder).Read<DeathWindow>("death");
        return state is { Stopped: true } ? state.Rule ?? new() : null;
    }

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
                    ["previousDeathAt"] = previous?.LastDeath, ["windowMinutes"] = window.Rule?.Minutes,
                    ["deathLimit"] = window.Rule?.Count, ["enabled"] = window.Rule?.Enabled });
            previous = window;
        }
    }
}
