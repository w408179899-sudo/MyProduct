using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal enum HuntLife { Alive, Dead, Ghost }
internal enum HuntInput { SelectEnemy, ReleaseSpirit, ReclaimCorpse, Loot }
internal enum HuntMove { Arrived, Interrupted, Died, Blocked }
internal enum HuntState { Acquire, Patrol, Approach, Fight, Loot, ReturnHome, ReleaseSpirit, ReachCorpse, ReclaimCorpse, ReviveReturn }

internal sealed record HuntTarget(Guid Id, long Health, bool Eligible, bool Lootable, HuntRoutePoint? Position = null);
internal sealed record HuntWorld(SkillGameSession Session, RoutePosition Position, HuntLife Life,
    HuntTarget Target, RoutePosition? Corpse, string? SelectKey, string? InteractKey);
internal sealed record HuntMonsters(SkillGameSession Session, IReadOnlyList<NearbyMonster> Units);

internal interface IHuntSession : ISkillCombatSession
{
    Task<HuntWorld> ReadWorldAsync(CancellationToken token);
    Task<HuntMonsters> ReadMonstersAsync(CancellationToken token);
    Task<bool> TryInputAsync(HuntWorld expected, HuntInput action, CancellationToken token);
    Task<HuntMove> MoveAsync(HuntWorld expected, RouteExecutionRequest request, Func<HuntWorld, CancellationToken, Task<bool>> keepMoving,
        CancellationToken token);
    Task<HuntMove> FaceAsync(HuntWorld expected, HuntRoutePoint target, Func<HuntWorld, CancellationToken, Task<bool>> keepFacing,
        CancellationToken token);
    bool IsDirectMovementClear(RoutePosition position, HuntRoutePoint target) => true;
    Task ReleaseAsync(CancellationToken token);
}
