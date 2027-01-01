using Wow.Core.Input;
using Wow.Core.Skills;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

// Compile the two possible sets of action slots from configuration before sampling.
internal sealed class StatusReadPlan(IReadOnlyList<StatusSkill>? configured)
{
    internal readonly StatusSkill[] InCombat = configured?.Where(skill => skill.Allows(true)).ToArray() ?? [];
    internal readonly StatusSkill[] OutOfCombat = configured?.Where(skill => skill.Allows(false)).ToArray() ?? [];
}

internal sealed partial class WowSkillSnapshotProvider : IStatusSkillSession
{
    private static readonly Channel<CityBuffState> CityBuffs = new("hunt.city_buffs",
        (source, session, _, token) => ((IWowCityBuffSource)source).ObserveCityBuffs(session, token));

    internal Task<CityBuffState?> ReadCityBuffsAsync(CancellationToken token) =>
        ReadHuntSampleAsync(CityBuffs, ct => CapturePublication(CityBuffs, ct)?.Value, token);

    private static readonly Channel<StatusAuraFeedback> StatusFeedback = new("skill.status_feedback",
        (source, session, _, token) => ((IWowStatusObservationSource)source).ObserveStatusFeedback(session, token));

    public Task<StatusAuraFeedback?> ReadStatusFeedbackAsync(CancellationToken token) =>
        ReadHuntSampleAsync(StatusFeedback, ct => Capture(StatusFeedback, ct, requireComplete: true), token);

    private static readonly Channel<StatusSkillFrame> Status = new("skill.status",
        (source, session, _, token) => ((IWowStatusObservationSource)source).ObserveStatus(session, token));

    public async Task<StatusSkillFrame?> ReadStatusAsync(CancellationToken token) =>
        await ReadAsync(Status, token).ConfigureAwait(false);

    // Status maintenance is optional to both attack loops. A later tick can sample it again.
    internal Task<StatusSkillFrame?> ReadStatusForMaintenanceAsync(CancellationToken token) =>
        ReadHuntSampleAsync(Status, ct => CapturePublication(Status, ct)?.Value, token);

    public async Task<bool> TryStatusSkillAsync(StatusSkillFrame expected, StatusSkill skill, StatusSkillAction action,
        CancellationToken token)
    {
        if (keyboard is null || !KmBoxNetKeyboardInput.SupportsKey(action.Key)) return false;
        await EnterSkillInputAsync(expected.Session, Guid.Empty, action.SpellId, token).ConfigureAwait(false);
        try
        {
            var current = Capture(Status, token);
            if (current is null || current.Session != expected.Session || current.ReadyAction(skill) != action) return false;
            token.ThrowIfCancellationRequested();
            MarkSkillPress(current.Session, Guid.Empty, action.SpellId);
            var result = await keyboard.PressKeyAsync(action.Key, InputTiming.Care(), token).ConfigureAwait(false);
            if (!result.Success) logger.Warn("skill.status.input_unacknowledged");
            return true;
        }
        finally { _gate.Release(); }
    }
}
