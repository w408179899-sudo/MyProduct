using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private async Task<bool> TickDefenseAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token)
    {
        var threats = nearby.Where(frame.IsDefenseTarget).ToArray();
        var selected = frame.Target;
        var selectedThreat = selected is { Eligible: true, Health: > 0 } &&
            (selected.Defending || threats.Any(unit => unit.Id == selected.Id));
        if (threats.Length == 0 && !selectedThreat)
        {
            if (_nominatedDefense) ResetEngagement();
            return false;
        }

        PauseLoot();
        if (!_nominatedDefense) ResetEngagement();
        if (selectedThreat && !_skipped.ContainsKey(selected.Id))
        {
            await EngageAsync(frame, _selectedAt, defense: true, token).ConfigureAwait(false);
            return true;
        }

        if (_selectedAt is { } pressed)
        {
            if (_clock.GetUtcNow() - pressed < InputWait) return true;
            _selectedAt = null;
            if (IsFreeHunt) FinishFreeSelectionAttempt(frame, pressed);
        }

        var available = threats.Where(unit => IsSelectable(frame, unit)).ToArray();
        if (IsFreeHunt)
            await TickFreeTargetAsync(frame, available, defense: true, token).ConfigureAwait(false);
        else if (available.OrderByDescending(frame.CombatPriority).ThenBy(unit => Distance(frame, unit.Position!.Value))
                     .FirstOrDefault() is { } candidate)
            await ApproachCandidateAsync(frame, candidate, defense: true, token).ConfigureAwait(false);
        else
            SetState(HuntState.Acquire);
        return true;
    }

    private Func<HuntWorld, CancellationToken, Task<bool>> DefenseMovementGuard()
    {
        var nextScan = DateTimeOffset.MinValue;
        return async (frame, token) =>
        {
            if (_clock.GetUtcNow() < nextScan) return true;
            nextScan = _clock.GetUtcNow() + MovingScanInterval;
            return !await HasDefenseTargetsAsync(frame, token).ConfigureAwait(false);
        };
    }

    private Func<HuntWorld, CancellationToken, Task<bool>> HuntTravelMovementGuard()
    {
        var nextScan = DateTimeOffset.MinValue;
        return async (frame, token) =>
        {
            if (frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return false;
            if (_clock.GetUtcNow() < nextScan) return true;
            nextScan = _clock.GetUtcNow() + MovingScanInterval;
            var survey = await ReadNearbySnapshotAsync(frame, token).ConfigureAwait(false);
            if (survey.Session != frame.Session || survey.Units.Any(frame.IsDefenseTarget)) return false;
            return IsFreeHunt ? FindFreeTravelTarget(frame, survey.Units, token) is null :
                Nominate(frame, survey.Units) is null;
        };
    }

    private async Task<bool> HasDefenseTargetsAsync(HuntWorld frame, CancellationToken token)
    {
        if (frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return true;
        var snapshot = await ReadNearbySnapshotAsync(frame, token).ConfigureAwait(false);
        return snapshot.Session != frame.Session || snapshot.Units.Any(frame.IsDefenseTarget);
    }
}
