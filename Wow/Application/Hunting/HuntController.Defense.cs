using Wow.Core.Accounts;
using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private static readonly TimeSpan DefenseSelectionLogInterval = TimeSpan.FromSeconds(5);
    private readonly Dictionary<(Guid Target, string Stage, string Reason), long> _defenseSelectionLogTimes = [];
    private Guid _travelPetEnemy;
    private PetDefenseSelection? _petDefenseSelection;
    private Guid _stalledAttacker;
    private DateTimeOffset _nextUrgentDefenseScan;

    internal async Task<bool> DefendDuringRestAsync(HuntWorld frame, CancellationToken token)
    {
        if (_engaged != Guid.Empty && await ContinueCombatAsync(frame, token).ConfigureAwait(false)) return true;
        var survey = await ReadNearbySnapshotAsync(frame, token).ConfigureAwait(false);
        if (survey?.Session != frame.Session) return true;
        var attackers = survey.Units.Where(unit => IsLivingAttacker(frame, unit)).ToArray();
        if (attackers.Length == 0 && !frame.Target.Defending) return false;
        return await TickDefenseAsync(frame, attackers, token, MonsterObstacles(frame, survey.Units)).ConfigureAwait(false);
    }

    private async Task<bool> TickDefenseAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, CancellationToken token,
        HuntMonsterObstacles monsterObstacles)
    {
        if (!frame.IsPetAttacking(_travelPetEnemy)) _travelPetEnemy = Guid.Empty;
        if (_petDefenseSelection is { } selection && !frame.IsPetAttacking(selection.Enemy))
            _petDefenseSelection = null;

        var selected = frame.Target;
        var attackers = nearby.Where(unit => IsLivingAttacker(frame, unit)).ToArray();
        if (_stalledAttacker != Guid.Empty && !attackers.Any(unit => unit.Id != _stalledAttacker && IsSelectable(frame, unit)))
            _stalledAttacker = Guid.Empty;
        var threats = attackers.Length > 0
            ? attackers.Where(unit => unit.Id != _stalledAttacker).ToArray()
            : nearby.Where(unit => IsPriorityCombatTarget(frame, unit, monsterObstacles)).ToArray();
        var selectedThreat = selected is { Eligible: true, Health: > 0 } && selected.Id != _stalledAttacker &&
            (selected.Defending || threats.Any(unit => unit.Id == selected.Id) || attackers.Length == 0 &&
                !monsterObstacles.BlocksTarget(selected.Id, selected.Position) && IsConfirmedPetEnemy(frame));
        if (threats.Length == 0 && !selectedThreat)
        {
            if (await TryTravelPetSelectionAsync(frame, nearby, token).ConfigureAwait(false)) return true;
            if (_nominatedDefense) ResetEngagement();
            return false;
        }

        var pressedAt = (_nominated == selected.Id ? _selectedAt : null) ??
            (_petDefenseSelection is { } tab && tab.Enemy == selected.Id ? tab.SentAt : null);
        var respondingToPull = selectedThreat && selected.Id != Guid.Empty && _initiatedTarget == selected.Id;
        if (_huntLoot.Active is { Phase: LootPhase.WaitSkin } skin) skin.DefenseInterrupted = true;
        PauseLoot();
        if (!_nominatedDefense) ResetEngagement();
        if (selectedThreat)
        {
            _stalledAttacker = Guid.Empty;
            await EngageAsync(frame, pressedAt, defense: true, token,
                monster: nearby.FirstOrDefault(unit => unit.Id == selected.Id),
                respondingToPull: respondingToPull).ConfigureAwait(false);
            return true;
        }

        if (_selectedAt is { } pressed)
        {
            if (_clock.GetUtcNow() - pressed < InputWait) return true;
            _selectedAt = null;
            if (IsFreeHunt) FinishFreeSelectionAttempt(frame, pressed);
        }

        var available = new List<NearbyMonster>(threats.Length);
        foreach (var unit in threats)
        {
            if (IsSelectable(frame, unit)) available.Add(unit);
            else if (IsFreeHunt) LogFreeDefenseSelectionBlocked(frame, unit.Id, unit.Position, "candidate",
                unit.Position is null ? "position_unavailable" : "not_selectable");
        }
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
        (_excludedNames.Count == 0 || frame.Target.Name is { } name && !_excludedNames.Contains(name)) &&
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
        SetState(HuntState.Acquire, "选择目标");
        logger.Info("hunt.pet.travel_select", new Dictionary<string, object?> { ["targetId"] = _travelPetEnemy });
        return true;
    }

    private async Task<bool> SelectEnemyAsync(HuntWorld frame, CancellationToken token, Guid travelPetEnemy = default,
        Guid candidate = default, decimal? selectionReach = null, bool requireAttacker = false, bool directShot = false,
        Action<HuntSelectionVeto>? onSelectionBlocked = null)
    {
        if (candidate == Guid.Empty && travelPetEnemy == Guid.Empty) candidate = _nominated;
        if (_snap.UseLeftClick || candidate != Guid.Empty && candidate == _selectingTarget)
            selectionReach = AcquisitionLimit(candidate);
        var mixed = _snap.Hybrid && candidate != Guid.Empty && candidate == _selectingTarget;
        var action = mixed && _hybridTab ? HuntInput.SelectEnemyTab : HuntInput.SelectEnemy;
        var checkArea = Limited && !_nominatedDefense && candidate != Guid.Empty;
        bool CheckSelection(HuntWorld current, MonsterView? view, HuntRoutePoint point, CancellationToken cancellation) =>
            (!checkArea || InsideHuntArea(current, point)) &&
            (!directShot || CanShootDirectly(current, view, point, cancellation));
        var sent = await game.TryInputAsync(frame, action, token, travelPetEnemy, candidate,
            selectionReach, requireAttacker, directShot || checkArea ? CheckSelection : null,
            onSelectionOutOfRange: _selectingTarget != Guid.Empty && candidate == _selectingTarget
                ? () => _selectingTarget = Guid.Empty : null,
            onMouseMiss: mixed ? () => _hybridTab = true : null, onSelectionBlocked: onSelectionBlocked).ConfigureAwait(false);
        // The next attempt is only allowed after the existing target-confirmation wait.
        if (mixed && sent) _hybridTab = true;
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
        _defenseSelectionLogTimes.Clear();
    }

    private void LogFreeDefenseSelectionBlocked(HuntWorld frame, Guid target, HuntRoutePoint? position,
        string stage, string reason, HuntMove? result = null)
    {
        var key = (target, stage, reason);
        var now = _clock.GetTimestamp();
        if (_defenseSelectionLogTimes.TryGetValue(key, out var last) &&
            _clock.GetElapsedTime(last, now) < DefenseSelectionLogInterval) return;

        foreach (var expired in _defenseSelectionLogTimes.Where(entry =>
            _clock.GetElapsedTime(entry.Value, now) >= DefenseSelectionLogInterval).Select(entry => entry.Key).ToArray())
            _defenseSelectionLogTimes.Remove(expired);
        _defenseSelectionLogTimes[key] = now;
        logger.Info("hunt.free.defense_selection_blocked", new Dictionary<string, object?>
        {
            ["targetId"] = target, ["selectedId"] = frame.Target.Id,
            ["stage"] = stage, ["reason"] = reason, ["result"] = result?.ToString(),
            ["distance"] = position is { } point ? Distance(frame, point) : null,
            ["targetAcquireDistance"] = settings.TargetAcquireDistance,
            ["petAttacking"] = frame.IsPetAttacking(target), ["key"] = _snap.UseLeftClick &&
                !(_snap.Hybrid && _selectingTarget == target && _hybridTab) ? "MouseLeft" : HuntWorld.SelectEnemyKey
        });
    }

    private sealed record PetDefenseSelection(Guid Enemy, DateTimeOffset? SentAt);

    private bool CanAssistPet(HuntWorld frame, NearbyMonster unit) => frame.PetCombatPriority(unit) > 0 &&
        IsSelectable(frame, unit) && (frame.IsDefenseTarget(unit) || !_excludedNames.Contains(unit.Name));

    private bool IsLivingAttacker(HuntWorld frame, NearbyMonster unit) =>
        !_confirmedDead.Contains(unit.Id) && frame.IsDefenseTarget(unit);

    private bool IsPriorityCombatTarget(HuntWorld frame, NearbyMonster unit, HuntMonsterObstacles? monsterObstacles = null) =>
        !_confirmedDead.Contains(unit.Id) && (frame.IsDefenseTarget(unit) ||
            monsterObstacles?.BlocksTarget(unit.Id, unit.Position) != true && CanAssistPet(frame, unit));

    private async Task<bool> ShouldDefendAsync(HuntWorld frame, Guid currentEngagement, CancellationToken token)
    {
        if (frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return frame.Target.Id != currentEngagement;

        var now = _clock.GetUtcNow();
        if (now < _nextUrgentDefenseScan) return false;
        _nextUrgentDefenseScan = now + MovingScanInterval;
        var snapshot = await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
        if (snapshot?.Session != frame.Session) return false;
        learning?.Survey(frame, snapshot.Units);
        var attackers = snapshot.Units.Where(unit => IsLivingAttacker(frame, unit)).ToArray();
        if (attackers.Any(unit => unit.Id == currentEngagement) || !attackers.Any(unit =>
            (currentEngagement == Guid.Empty || unit.Target == frame.Session.Player) && IsSelectable(frame, unit))) return false;

        // Walking can stop on this observation. Let the next tick check again before choosing the attacker.
        _nextUrgentDefenseScan = default;
        return true;
    }

    private bool HasPriorityCombatTarget(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles? monsterObstacles = null)
    {
        monsterObstacles ??= MonsterObstacles(frame, nearby);
        return (frame.Target is { Eligible: true, Health: > 0 } &&
                (frame.Target.Defending || !monsterObstacles.BlocksTarget(frame.Target.Id, frame.Target.Position) && IsConfirmedPetEnemy(frame))) ||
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
        Func<HuntWorld, HuntMonsterObstacles, bool>? routeClear = null, Action<string>? onStop = null)
    {
        var nextScan = DateTimeOffset.MinValue;
        bool Stop(string reason) { onStop?.Invoke(reason); return false; }
        return async (frame, token) =>
        {
            if (frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return Stop("defense");
            if (PauseTravelForPet(frame)) return Stop("pet");
            if (_clock.GetUtcNow() < nextScan) return true;
            var (pending, survey) = await PollNearbyAsync(frame, token).ConfigureAwait(false);
            if (pending) return true;
            if (game is not ITravelSurveySource) nextScan = _clock.GetUtcNow() + MovingScanInterval;
            if (survey?.Session != frame.Session) return Stop("survey_session_changed");
            var monsterObstacles = MonsterObstacles(frame, survey.Units);
            var verified = survey.Units;
            if (HasPriorityCombatTarget(frame, verified, monsterObstacles)) return Stop("priority_target");
            if (routeClear?.Invoke(frame, monsterObstacles) == false) return Stop("route_blocked");
            if (Limited) return true;
            if (IsFreeHunt && _travelTrace is { } trace)
            {
                // During continuous travel only nominate a stop on the resident surface.
                // Full shot, target ranking and approach planning run after releasing W.
                var from = frame.Position.Point;
                foreach (var unit in SelectFreeHuntCandidates(frame, verified, monsterObstacles))
                {
                    token.ThrowIfCancellationRequested();
                    if (unit.Position is { } to && !monsterObstacles.Blocks(from, to) &&
                        trace(from, to) is { } hit && Math.Abs(hit.End.Z - to.Z) < 1)
                        return Stop("target_found");
                }
                return true;
            }
            var clear = IsFreeHunt ? await FindFreeTravelTargetAsync(frame, verified, monsterObstacles, token).ConfigureAwait(false) is null
                : Nominate(frame, verified, monsterObstacles) is null;
            return clear || Stop("target_found");
        };
    }

    private async Task<bool> HasDefenseTargetsAsync(HuntWorld frame, CancellationToken token)
    {
        if (frame.Target is { Defending: true, Eligible: true, Health: > 0 }) return true;
        var snapshot = await ReadNearbySnapshotAsync(frame, token).ConfigureAwait(false);
        return snapshot?.Session != frame.Session || HasPriorityCombatTarget(frame, snapshot.Units);
    }
}
