using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal static class HuntReviveArea
{
    private const double EliteClearance = (double)HuntMonsterObstacles.EliteRadius;
    private const double AggressiveClearance = 25;

    internal static bool CanLand(HuntWorld ghost, HuntMonsters? survey) =>
        HasCoverage(ghost, survey) && Clearance(ghost.Position.Point, survey!) > 0;

    internal static bool HasCoverage(HuntWorld ghost, HuntMonsters? survey) =>
        survey is not null && survey.Session == ghost.Session && (survey.Complete || survey.RevivalCoverageComplete);

    internal static double Clearance(HuntRoutePoint point, HuntMonsters survey)
    {
        var clearance = double.PositiveInfinity;
        foreach (var unit in survey.Units)
        {
            if (survey.RevivalCoverageComplete && survey.UnverifiedIds.Contains(unit.Id)) continue;
            var hostile = unit.Aggressive || unit.Target == survey.Session.Player;
            var radius = unit.IsElite || unit.Rank is null ? EliteClearance : hostile ? AggressiveClearance : 0;
            if (radius == 0) continue;
            if (unit.Position is not { } position) return double.NegativeInfinity;
            clearance = Math.Min(clearance, PathRecordingBuffer.Distance(point, position) - radius);
        }
        foreach (var contact in survey.Contacts)
            clearance = Math.Min(clearance, PathRecordingBuffer.Distance(point, contact.Position) - EliteClearance);
        return clearance;
    }
}
