using Wow.Core.Hunting;
using Wow.Core.Accounts;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private HuntMonsterCircle RespawnZone(RespawnForecast warning)=>
        new(new((decimal)warning.X,(decimal)warning.Y,(decimal)warning.Z),
            _monsterAvoidance.LowAggressorRadius,_monsterAvoidance.FloorTolerance,true) {Predicted=true};

    private HuntMonsterCircle[] ActiveRespawnZones(HuntWorld frame)
    {
        if (respawnModel==null || _respawns==null || frame.Session!=_scope ||
            frame.Session.Map!=frame.Position.MapId || frame.Life!=HuntLife.Alive) return [];
        return _respawns.Warnings(game.WorldGeneration,frame.Position.MapId,_clock.GetUtcNow().ToUnixTimeMilliseconds())
            .Select(RespawnZone).ToArray();
    }

    // These decisions only restrict optional actions. Never block defense, retreat or restoring a target.
    private bool AvoidRespawn(HuntWorld frame,Guid episode,string action,string stage,HuntRoutePoint target,
        IReadOnlyList<HuntRoutePoint>? waypoints=null,int index=0,HuntRoutePoint? second=null)
    {
        if (_respawns==null || respawnModel==null || _scope!=frame.Session || episode==Guid.Empty ||
            frame.Position.MapId!=frame.Session.Map || frame.Life!=HuntLife.Alive) return false;
        var now=_clock.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var warning in _respawns.Warnings(game.WorldGeneration,frame.Position.MapId,now))
        {
            var zone=RespawnZone(warning);
            bool Hit(HuntRoutePoint a,HuntRoutePoint b,bool intermediate=false)
            {
                if (!HuntMonsterObstacles.Intersects(a,b,zone) && (intermediate || !HuntMonsterObstacles.Intersects(b,b,zone)) &&
                    (action is not ("wait" or "chain") || !HuntMonsterObstacles.Intersects(a,a,zone))) return false;
                _respawns.Record(episode,action,stage,warning,now,(float)a.X,(float)a.Y,(float)a.Z,
                    (float)b.X,(float)b.Y,(float)b.Z,CanApplyRespawn);
                return true;
            }
            var from=frame.Position.Point;
            if (waypoints!=null)
                for (int i=index;i<waypoints.Count;i++)
                {
                    if (Hit(from,waypoints[i],action=="rest")) return CanApplyRespawn;
                    from=waypoints[i];
                }
            if (Hit(from,target) || second is { } point && Hit(from,point)) return CanApplyRespawn;
        }
        return false;
    }
}
