using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private Guid _travelPetEnemy;
    private PetDefenseSelection? _petDefenseSelection;
    private Guid _stalledAttacker;
    private DateTimeOffset _nextUrgentDefenseScan;

    private async Task<bool> TickDefenseAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token,
        HuntMonsterObstacles monsterObstacles)
    {
        if (!frame.IsPetAttacking(_travelPetEnemy)) _travelPetEnemy = Guid.Empty;
        if (_petDefenseSelection is { } selection && !frame.IsPetAttacking(selection.Enemy))
            _petDefenseSelection = null;

        var selected = frame.Target;
        var attackers = nearby.Where(frame.IsDefenseTarget).ToArray();
        if (_stalledAttacker != Guid.Empty && !attackers.Any(unit => unit.Id != _stalledAttacker && IsSelectable(frame, unit)))
            _stalledAttacker = Guid.Empty;
        var threats = attackers.Length > 0
            ? attackers.Where(unit => unit.Id != _stalledAttacker).ToArray()
            : nearby.Where(unit => IsPriorityCombatTarget(frame, unit, monsterObstacles)).ToArray();
        var selectedThreat = selected is { Eligible: true, Health: > 0 } && selected.Id != _stalledAttacker &&
            (selected.Defending || threats.Any(unit => unit.Id == selected.Id) || attackers.Length == 0 &&
                !monsterObstacles.Contains(selected.Id) && IsConfirmedPetEnemy(frame));
        if (threats.Length == 0 && !selectedThreat)
        {
            if (await TryTravelPetSelectionAsync(frame, nearby, token).ConfigureAwait(false)) return true;
            if (_nominatedDefense) ResetEngagement();
            return false;
        }

        var pressedAt = (_nominated == selected.Id ? _selectedAt : null) ??
            (_petDefenseSelection is { } tab && tab.Enemy == selected.Id ? tab.SentAt : null);
        PauseLoot();
        if (!_nominatedDefense) ResetEngagement();
        if (selectedThreat)
        {
            _stalledAttacker = Guid.Empty;
            await EngageAsync(frame, pressedAt, defense: true, token).ConfigureAwait(false);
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
        if (_nominated == Guid.Empty) _stalledAttacker = Guid.Empty;
        return true;
    }

    private bool IsConfirmedPetEnemy(HuntWorld frame) =>
        (frame.Target.Id == _travelPetEnemy || frame.Target.Id == _petDefenseSelection?.Enemy) &&
        frame.IsPetAttacking(frame.Target.Id) && !_skipped.ContainsKey(frame.Target.Id) &&
        frame.Target.Position is { } position && InsideHuntArea(frame, position) &&
        ((settings.TargetNames.Count == 0 && _excludedNames.Count == 0) ||
            frame.Target.Name is { } name && MatchesTargetName(name)) &&
        (!IsFreeHunt || settings.FreeHunt.Allows(frame.PlayerLevel, frame.Target.Level));

    private bool PauseTravelForPet(HuntWorld frame)
    {
        if (frame.IsPetAttacking(_travelPetEnemy)) return false;
        var pet = frame.LocalPets.FirstOrDefault(pet => pet.InCombat && pet.Target != Guid.Empty &&
            pet.Target != _petDefenseSelection?.Enemy && !_skipped.ContainsKey(pet.Target));
        if (pet is null) return false;
        _travelPetEnemy = pet.Target;
        return true;
    }

    private async Task<bool> TryTravelPetSelectionAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token)
    {
        if (_petDefenseSelection?.SentAt is { } sentAt && _clock.GetUtcNow() - sentAt < InputWait)
            return true;
        if (_travelPetEnemy == Guid.Empty || frame.Target.Id == _travelPetEnemy || _petDefenseSelection?.Enemy == _travelPetEnemy ||
            _skipped.ContainsKey(_travelPetEnemy) || nearby.Any(unit => unit.Id == _travelPetEnemy))
            return false;

        if (!await SelectEnemyAsync(frame, token, _travelPetEnemy).ConfigureAwait(false)) return false;
        SetState(HuntState.Acquire);
        logger.Info("hunt.pet.travel_select", new Dictionary<string, object?> { ["targetId"] = _travelPetEnemy });
        return true;
    }

    private async Task<bool> SelectEnemyAsync(HuntWorld frame, CancellationToken token, Guid travelPetEnemy = default)
    {
        var sent = await game.TryInputAsync(frame, HuntInput.SelectEnemy, token, travelPetEnemy).ConfigureAwait(false);
        if (travelPetEnemy != Guid.Empty)
            _petDefenseSelection = new(travelPetEnemy, sent ? _clock.GetUtcNow() : null);
        else if (sent && _nominatedDefense && frame.IsPetAttacking(_nominated))
            _petDefenseSelection = new(_nominated, _clock.GetUtcNow());
        return sent;
    }

    private void ResetPetDefenseSelection()
    {
        _travelPetEnemy = Guid.Empty;
        _petDefenseSelection = null;
        _stalledAttacker = Guid.Empty;
    }

    private sealed record PetDefenseSelection(Guid Enemy, DateTimeOffset? SentAt);

    private bool CanAssistPet(HuntWorld frame, NearbyMonster unit) => frame.PetCombatPriority(unit) > 0 &&
        IsSelectable(frame, unit) && (frame.IsDefenseTarget(unit) || MatchesTargetNames(unit));

    private bool IsPriorityCombatTarget(HuntWorld frame, NearbyMonster unit, HuntMonsterObstacles? monsterObstacles = null) =>
        frame.IsDefenseTarget(unit) || monsterObstacles?.Contains(unit.Id) != true && CanAssistPet(frame, unit);

    private async Task<bool> ShouldDefendAsync(HuntWorld frame, Guid currentEngagement, CancellationToken token)
    {
        if (frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return frame.Target.Id != currentEngagement;

        var now = _clock.GetUtcNow();
        if (now < _nextUrgentDefenseScan) return false;
        _nextUrgentDefenseScan = now + MovingScanInterval;
        var snapshot = await game.TryReadCurrentMonstersAsync(token).ConfigureAwait(false);
        if (snapshot?.Session != frame.Session) return false;
        var attackers = snapshot.VerifiedUnits.Where(frame.IsDefenseTarget).ToArray();
        if (attackers.Any(unit => unit.Id == currentEngagement) || !attackers.Any(unit =>
            (currentEngagement == Guid.Empty || unit.Target == frame.Session.Player) && IsSelectable(frame, unit))) return false;

        // Walking can stop on this observation. Let the next tick check again before choosing the attacker.
        _nextUrgentDefenseScan = default;
        return true;
    }

    private bool HasPriorityCombatTarget(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles? monsterObstacles = null)
    {
        monsterObstacles ??= IsFreeHunt ? HuntMonsterObstacles.From(nearby) : HuntMonsterObstacles.Empty;
        return (frame.Target is { Eligible: true, Health: > 0 } &&
                (frame.Target.Defending || !monsterObstacles.Contains(frame.Target.Id) && IsConfirmedPetEnemy(frame))) ||
            nearby.Any(unit => IsPriorityCombatTarget(frame, unit, monsterObstacles));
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

    private Func<HuntWorld, CancellationToken, Task<bool>> HuntTravelMovementGuard(
        Func<HuntWorld, HuntMonsterObstacles, bool>? routeClear = null)
    {
        var nextScan = DateTimeOffset.MinValue;
        return async (frame, token) =>
        {
            if (frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return false;
            if (PauseTravelForPet(frame)) return false;
            if (_clock.GetUtcNow() < nextScan) return true;
            nextScan = _clock.GetUtcNow() + MovingScanInterval;
            var survey = await ReadNearbySnapshotAsync(frame, token).ConfigureAwait(false);
            var monsterObstacles = IsFreeHunt ? HuntMonsterObstacles.From(survey.Units) : HuntMonsterObstacles.Empty;
            var verified = survey.VerifiedUnits;
            if (survey.Session != frame.Session || HasPriorityCombatTarget(frame, verified, monsterObstacles)) return false;
            if (!IsFreeHunt) return Nominate(frame, verified) is null;
            return routeClear?.Invoke(frame, monsterObstacles) != false &&
                FindFreeTravelTarget(frame, verified, monsterObstacles, token) is null;
        };
    }

    private async Task<bool> HasDefenseTargetsAsync(HuntWorld frame, CancellationToken token)
    {
        if (frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return true;
        var snapshot = await ReadNearbySnapshotAsync(frame, token).ConfigureAwait(false);
        return snapshot.Session != frame.Session || HasPriorityCombatTarget(frame, snapshot.VerifiedUnits);
    }
}
