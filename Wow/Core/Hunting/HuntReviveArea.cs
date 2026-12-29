using Wow.Core.Accounts;
using Wow.Core.Paths;

namespace Wow.Core.Hunting;

internal static class HuntReviveArea
{
    internal static bool CanLand(HuntWorld ghost, HuntRevivalSurvey? survey, MonsterAvoidanceSettings settings) =>
        !settings.ReviveAvoidance ||
        survey is not null && survey.Session == ghost.Session && Clearance(ghost.Position.Point, survey, settings) > 0;

    internal static double Clearance(HuntRoutePoint point, HuntRevivalSurvey survey, MonsterAvoidanceSettings settings)
    {
        var eliteClearance = (double)settings.ReviveEliteRadius;
        var aggressiveClearance = (double)settings.ReviveAggressiveRadius;
        var unidentifiedClearance = Math.Max(eliteClearance, aggressiveClearance);
        var clearance = double.PositiveInfinity;
        foreach (var unit in survey.Units)
        {
            var hostile = unit.Aggressive || unit.Target == survey.Session.Player;
            var radius = unit.IsElite ? eliteClearance : unit.Rank is null ? unidentifiedClearance :
                hostile ? aggressiveClearance : 0;
            if (radius == 0) continue;
            if (unit.Position is not { } position) return double.NegativeInfinity;
            clearance = Math.Min(clearance, PathRecordingBuffer.Distance(point, position) - radius);
        }
        foreach (var contact in survey.Contacts)
            clearance = Math.Min(clearance, PathRecordingBuffer.Distance(point, contact.Position) - unidentifiedClearance);
        return clearance;
    }
}
