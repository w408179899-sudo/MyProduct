using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private const decimal LowAggressorRadius = 20;
    private Guid _nominatedClearsFor;
    private bool _engagedClearingAggressor;
    private Guid _clearedLowAggressor;

    private FreeCandidate? FindFreeTargetWithLowAggressor(HuntWorld frame, IReadOnlyList<NearbyMonster> candidates,
        IReadOnlyList<NearbyMonster> nearby, CancellationToken token, HuntMonsterObstacles obstacles, bool excludeUnreachable = true)
    {
        while (FindFreeTarget(frame, candidates, token, obstacles, excludeUnreachable) is { } choice)
        {
            var original = choice.Monster;
            if (frame.CombatPriority(original) > 0) return choice;
            var blockers = nearby.Where(unit => IsLowAggressorNear(frame, unit, original.Position!.Value)).ToArray();
            if (blockers.Length == 0) return choice;

            var danger = FindDangerousMonsterPositions(frame, nearby);
            var available = blockers.Where(unit => IsSelectable(frame, unit, allowBelowLevel: true) && !obstacles.Contains(unit.Id) &&
                !IsInDangerousMonsterRange(unit.Position!.Value, danger)).ToArray();
            if (FindFreeTarget(frame, available, token, obstacles, excludeUnreachable) is { } clear)
                return clear with { ClearsFor = original.Id };

            if (excludeUnreachable) Skip(original.Id);
            candidates = candidates.Where(unit => unit.Id != original.Id).ToArray();
        }
        return null;
    }

    private bool IsLowAggressorNear(HuntWorld frame, NearbyMonster unit, HuntRoutePoint original)
    {
        if (frame.PlayerLevel is not (> 0) || unit is not { Aggressive: true, Level: > 0, Position: { } position } ||
            unit.Id == _clearedLowAggressor || frame.Target.Id == unit.Id && frame.Target.Health == 0 ||
            frame.PlayerLevel.Value - unit.Level.Value <= settings.FreeHunt.LevelsBelow ||
            Math.Abs(position.Z - original.Z) > HuntMonsterObstacles.FloorTolerance) return false;
        var dx = position.X - original.X;
        var dy = position.Y - original.Y;
        return dx * dx + dy * dy <= LowAggressorRadius * LowAggressorRadius;
    }

    private bool MatchesLowAggressorPriority(HuntWorld frame, NearbyMonster target, Guid clearsFor,
        IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles)
    {
        if (clearsFor == Guid.Empty)
            return frame.CombatPriority(target) > 0 || !nearby.Any(unit => IsLowAggressorNear(frame, unit, target.Position!.Value));

        return SelectFreeHuntCandidates(frame, nearby, obstacles).Any(original => original.Id == clearsFor &&
            IsLowAggressorNear(frame, target, original.Position!.Value));
    }

    private bool SelectedMatchesLowAggressorPriority(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby, HuntMonsterObstacles obstacles)
    {
        if (frame.Target.Position is not { } position) return _nominatedClearsFor == Guid.Empty;
        var observed = nearby.FirstOrDefault(unit => unit.Id == frame.Target.Id);
        if (observed is null)
            return _nominatedClearsFor == Guid.Empty && (frame.Target.Defending || frame.IsPetAttacking(frame.Target.Id) ||
                !nearby.Any(unit => IsLowAggressorNear(frame, unit, position)));

        var current = observed with { Position = position, Level = frame.Target.Level };
        return (_nominatedClearsFor == Guid.Empty || IsSelectable(frame, current, allowBelowLevel: true)) &&
            MatchesLowAggressorPriority(frame, current, _nominatedClearsFor, nearby, obstacles);
    }
}
