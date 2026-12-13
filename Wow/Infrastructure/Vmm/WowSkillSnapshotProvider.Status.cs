using Wow.Core.Skills;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider : IStatusSkillSession
{
    private static readonly Channel<StatusSkillFrame> Status = new("skill.status",
        (source, session, _, token) => ((IWowStatusObservationSource)source).ObserveStatus(session, token));

    public async Task<StatusSkillFrame?> ReadStatusAsync(CancellationToken token) =>
        await ReadAsync(Status, token).ConfigureAwait(false);

    internal async Task<StatusSkillFrame?> ReadStatusForMaintenanceAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Status maintenance is optional to both attack loops. A later tick can sample it again.
            var current = CapturePublication(Status, token);
            token.ThrowIfCancellationRequested();
            return (current ?? GetPublication(Status))?.Value;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> TryStatusSkillAsync(StatusSkillFrame expected, StatusSkill skill, StatusSkillAction action,
        CancellationToken token)
    {
        if (keyboard is null || !KmBoxNetKeyboardInput.SupportsKey(action.Key)) return false;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var current = Capture(Status, token);
            if (current is null || current.Session != expected.Session || current.ReadyAction(skill) != action) return false;
            token.ThrowIfCancellationRequested();
            var result = await keyboard.PressKeyAsync(action.Key, TimeSpan.FromMilliseconds(45), token).ConfigureAwait(false);
            if (!result.Success) logger.Warn("skill.status.input_unacknowledged");
            return true;
        }
        finally { _gate.Release(); }
    }
}
