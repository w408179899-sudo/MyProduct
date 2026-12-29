using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    // Defer resetting the rotation until the movement/input callback has unwound.
    private bool _openingRejected;

    private bool CheckingOpening(HuntWorld frame) =>
        IsFreeHunt && _engaged != Guid.Empty && frame.Target.Id == _engaged &&
        !InAvoidanceCombat(frame) && !frame.IsPetAttacking(_engaged) && frame.Target.Health > 0;

    private bool OpeningStillSafe(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles,
        bool approaching = false)
    {
        if (_openingRejected) return false;
        if (!CheckingOpening(frame)) return true;
        if (frame.Target.Position is not { } target) return false;
        if (nearby.Any(unit => unit.Id == _engaged && frame.IsDefenseTarget(unit))) return true;
        // A guarded approach can go around a blocked straight line. Reject a covered
        // endpoint here, then check the actual legs during movement and the full line before attacking.
        var from = approaching ? target : frame.Position.Point;
        var reason = nearby.Any(unit => frame.IsDefenseTarget(unit)) ? "defense" :
            obstacles.Contains(_engaged) || obstacles.Blocks(from, target) ? "monster_obstacle" :
            !SelectedMatchesLowAggressorPriority(frame, nearby, obstacles) ? "low_aggressor_priority_changed" : null;
        if (reason is null) return true;
        _openingRejected = true;
        logger.Info("hunt.opening.cancelled", new Dictionary<string, object?>
        {
            ["targetId"] = _engaged, ["reason"] = reason, ["distance"] = frame.TargetDistance
        });
        return false;
    }

    private Guid _nominatedClearsFor;
    private bool _engagedClearingAggressor;
    private Guid _clearedLowAggressor;

    private FreeCandidate? FindFreeTargetWithLowAggressor(HuntWorld frame, IReadOnlyList<NearbyMonster> candidates,
        IReadOnlyList<NearbyMonster> nearby, CancellationToken token, HuntMonsterObstacles obstacles, MonsterView? view,
        bool excludeUnreachable = true, bool scoreTargets = false)
    {
        while (FindFreeTarget(frame, candidates, token, obstacles, view, excludeUnreachable,
            environment:scoreTargets ? nearby : null) is { } choice)
        {
            var original = choice.Monster;
            if (frame.CombatPriority(original) > 0) return choice;
            var blockers = nearby.Where(unit => IsNearbyAggressor(frame, unit, original.Id, original.Position!.Value)).ToArray();
            if (blockers.Length == 0) return choice;

            var available = blockers.Where(unit => IsSelectable(frame, unit, allowBelowLevel: true) &&
                !obstacles.BlocksTarget(unit.Id, unit.Position)).ToArray();
            if (FindFreeTarget(frame, available, token, obstacles, view, excludeUnreachable) is { } clear)
                return clear with { ClearsFor = original.Id };

            if (excludeUnreachable) Skip(original.Id);
            candidates = candidates.Where(unit => unit.Id != original.Id).ToArray();
        }
        return null;
    }

    private bool IsNearbyAggressor(HuntWorld frame, NearbyMonster unit, Guid originalId, HuntRoutePoint original)
    {
        if (!_monsterAvoidance.LowAggressorPriority || frame.PlayerLevel is not (> 0) || unit is not { Aggressive: true, Level: > 0, Position: { } position } ||
            unit.Id == _clearedLowAggressor || frame.Target.Id == unit.Id && frame.Target.Health == 0 ||
            unit.Id == originalId || unit.IsElite || _confirmedDead.Contains(unit.Id) ||
            _excludedNames.Contains(unit.Name) || _skipped.ContainsKey(unit.Id) ||
            Math.Abs(position.Z - original.Z) > _monsterAvoidance.FloorTolerance) return false;
        var dx = position.X - original.X;
        var dy = position.Y - original.Y;
        return dx * dx + dy * dy <= _monsterAvoidance.LowAggressorRadius * _monsterAvoidance.LowAggressorRadius;
    }

    private bool MatchesLowAggressorPriority(HuntWorld frame, NearbyMonster target, Guid clearsFor,
        IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles)
    {
        if (clearsFor == Guid.Empty)
            return frame.CombatPriority(target) > 0 || !nearby.Any(unit => IsNearbyAggressor(frame, unit, target.Id, target.Position!.Value));

        return SelectFreeHuntCandidates(frame, nearby, obstacles).Any(original => original.Id == clearsFor &&
            IsNearbyAggressor(frame, target, original.Id, original.Position!.Value));
    }

    private bool SelectedMatchesLowAggressorPriority(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles)
    {
        if (frame.Target.Position is not { } position) return _nominatedClearsFor == Guid.Empty;
        var observed = nearby.FirstOrDefault(unit => unit.Id == frame.Target.Id);
        if (observed is null)
            return _nominatedClearsFor == Guid.Empty && (frame.Target.Defending || frame.IsPetAttacking(frame.Target.Id) ||
                !nearby.Any(unit => IsNearbyAggressor(frame, unit, frame.Target.Id, position)));

        var current = observed with { Position = position, Level = frame.Target.Level };
        return (_nominatedClearsFor == Guid.Empty || IsSelectable(frame, current, allowBelowLevel: true)) &&
            MatchesLowAggressorPriority(frame, current, _nominatedClearsFor, nearby, obstacles);
    }
}
