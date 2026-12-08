using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal enum HuntLife { Alive, Dead, Ghost }
internal enum HuntInput { SelectEnemy, ReleaseSpirit, ReclaimCorpse, ConfirmSpiritHealer, SelectSpiritHealerOption, AcceptSpiritHealerWarning }
internal enum HuntLootAction { Loot, Skin }
internal enum HuntMove { Arrived, Interrupted, Died, Blocked }
internal sealed class HuntSnapshotTimeoutException(string channel, Guid subject, DateTimeOffset? lastRead, bool sessionAvailable)
    : TimeoutException($"等待挂机快照 {channel} 超时。")
{
    internal string Channel { get; } = channel;
    internal Guid Subject { get; } = subject;
    internal DateTimeOffset? LastRead { get; } = lastRead;
    internal bool SessionAvailable { get; } = sessionAvailable;
}

internal sealed class HuntInputReleaseException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

internal enum HuntState
{
    Acquire, Patrol, Approach, Fight, Loot, ReturnHome, ReleaseSpirit, ReachCorpse, ReclaimCorpse, ReviveReturn,
    TravelToStart, Explore, SummonPet, TravelToMerchant, MerchantMaintenance, MaintenanceReturn, MaintenanceBlocked, Care,
    HearthstoneReturn, SpiritHealer
}

internal sealed record HuntTarget(Guid Id, long Health, bool Eligible, bool Lootable, HuntRoutePoint? Position = null,
    int? Level = null, bool Defending = false)
{
    public string? Name { get; init; }
}
internal sealed record HuntPetCombat(Guid Pet, Guid Target, bool InCombat = true)
{
    internal static int Priority(IReadOnlyList<HuntPetCombat> pets, Guid enemy, Guid enemyTarget)
    {
        if (enemy == Guid.Empty) return 0;
        var defending = false;
        foreach (var pet in pets)
        {
            if (pet.InCombat && pet.Target == enemy) return 2;
            defending |= enemyTarget != Guid.Empty && pet.Pet == enemyTarget;
        }
        return defending ? 1 : 0;
    }

    internal static bool TargetsLocalSide(Guid target, Guid player, IReadOnlyList<HuntPetCombat> pets) =>
        target != Guid.Empty && (target == player || pets.Any(pet => pet.Pet == target));
}

internal sealed record HuntWorld(SkillGameSession Session, RoutePosition Position, HuntLife Life,
    HuntTarget Target, RoutePosition? Corpse, string? SelectKey, string? InteractKey, int? PlayerLevel = null)
{
    internal const int SkillReach = 35;
    internal const int RangedStopDistance = 32;
    internal const int PetMinimumLevel = 10;
    private const int PetReviveManaPercent = 80;
    public IReadOnlyList<HuntPetCombat> LocalPets { get; init; } = [];
    public bool HasActivePet { get; init; }
    public bool PlayerCastingOrChanneling { get; init; }
    public CareResource? PlayerMana { get; init; }
    internal double? ForwardYaw { get; init; }
    internal bool? OnTaxi { get; init; }
    internal bool MeetsPetLevelRequirement => PlayerLevel is >= PetMinimumLevel;
    internal bool CanSummonPet => MeetsPetLevelRequirement && Life == HuntLife.Alive && !HasActivePet && !PlayerCastingOrChanneling;
    internal bool CanRevivePet => CanSummonPet && PlayerMana is { Maximum: > 0 } mana && !mana.Below(PetReviveManaPercent);
    internal bool CanOrderPetAttack => Life == HuntLife.Alive && HasActivePet && Target.Id != Guid.Empty &&
        Target is { Eligible: true, Health: > 0 };
    internal double? TargetDistance => Target.Position is { } point ? PathRecordingBuffer.Distance(Position.Point, point) : null;
    internal bool TargetWithinSkillReach => TargetDistance is < SkillReach;
    internal bool MatchesGhostCorpse(HuntWorld expected) => Session == expected.Session && Life == HuntLife.Ghost &&
        expected.Life == HuntLife.Ghost && Corpse is { } corpse && expected.Corpse is { } original &&
        corpse.MapId == Position.MapId && original.MapId == corpse.MapId && original.Point == corpse.Point;
    internal int PetCombatPriority(NearbyMonster unit) => HuntPetCombat.Priority(LocalPets, unit.Id, unit.Target);
    internal bool IsPetAttacking(Guid enemy) => HuntPetCombat.Priority(LocalPets, enemy, Guid.Empty) > 0;
    internal bool IsDefenseTarget(NearbyMonster unit) => HuntPetCombat.TargetsLocalSide(unit.Target, Session.Player, LocalPets);
    internal int CombatPriority(NearbyMonster unit)
    {
        var petPriority = PetCombatPriority(unit);
        return IsDefenseTarget(unit) ? (petPriority == 2 ? 4 : 3) : petPriority;
    }
}
// Identity and position are verified while the faction relationship is unresolved.
internal sealed record HuntContact(Guid Id, HuntRoutePoint Position, Guid? Target);
internal sealed record HuntMonsters(SkillGameSession Session, IReadOnlyList<NearbyMonster> Units)
{
    public IReadOnlyList<HuntContact> Contacts { get; init; } = [];
    internal ImmutableHashSet<Guid> UnverifiedIds { get; init; } = ImmutableHashSet<Guid>.Empty;
    internal bool Complete { get; init; } = true;
    internal bool RevivalCoverageComplete { get; init; }
    internal IReadOnlyList<NearbyMonster> VerifiedUnits => UnverifiedIds.Count == 0
        ? Units : Units.Where(unit => !UnverifiedIds.Contains(unit.Id)).ToArray();
}
internal sealed record HuntLootCorpse(HuntRoutePoint Position, bool Lootable, bool Skinnable);
internal sealed record HuntLoot(SkillGameSession Session, RoutePosition Position, HuntLife Life, Guid Id,
    Guid Selected, Guid SoftInteract, HuntLootCorpse? Corpse, string? InteractKey,
    bool WindowOpen, bool OwnWindow, bool Busy, bool Skinning)
{
    internal const decimal Reach = 3;
    internal bool TargetAlive { get; init; }
    internal bool CorpseWithinReach => Corpse is { } corpse &&
        PathRecordingBuffer.Distance(Position.Point, corpse.Position) <= (double)Reach;

    internal bool CanDirectInteraction(HuntLootAction action) =>
        (Selected == Guid.Empty || Selected == Id) &&
        (SoftInteract == Id || action == HuntLootAction.Loot && SoftInteract == Guid.Empty && Selected == Id);
}

internal interface IHuntSession : ISkillCombatSession
{
    Task<HuntWorld> ReadWorldAsync(CancellationToken token);
    Task<bool?> ReadReclaimButtonAsync(HuntWorld expected, CancellationToken token);
    Task<HuntMonsters> ReadMonstersAsync(CancellationToken token);
    Task<HuntMonsters?> TryReadCurrentMonstersAsync(CancellationToken token);
    Task<HuntLoot> ReadLootAsync(Guid id, CancellationToken token);
    async Task<HuntLoot?> ReadLootConfirmationAsync(Guid id, CancellationToken token) =>
        await ReadLootAsync(id, token).ConfigureAwait(false);
    Task<bool> TryLootAsync(HuntLoot expected, HuntLootAction action, CancellationToken token);
    Task<bool> TryInputAsync(HuntWorld expected, HuntInput action, CancellationToken token, Guid petEnemy = default);
    Task<bool> TrySummonPetAsync(HuntWorld expected, string key, CancellationToken token);
    Task<bool> TryRevivePetAsync(HuntWorld expected, string key, CancellationToken token);
    Task<bool> TryPetAttackAsync(HuntWorld expected, string key, CancellationToken token);
    Task<HuntMove> MoveAsync(HuntWorld expected, RouteExecutionRequest request, Func<HuntWorld, CancellationToken, Task<bool>> keepMoving,
        CancellationToken token);
    Task<HuntMove> FaceAsync(HuntWorld expected, HuntRoutePoint target, Func<HuntWorld, CancellationToken, Task<bool>> keepFacing,
        CancellationToken token);
    bool IsDirectMovementClear(RoutePosition position, HuntRoutePoint target) => true;
    Task ReleaseAsync(CancellationToken token);
}

internal interface IHuntNavigation
{
    CoordinateRoute? PlanStart(RoutePosition start, HuntRoutePoint destination, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null);
    CoordinateRoute? PlanNear(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null);
    CoordinateRoute? PlanTravelLeg(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null) => PlanNear(start, destination, reach, token, monsterObstacles);
    CoordinateRoute? PlanRecovery(RoutePosition start, HuntRoutePoint? goal, IReadOnlyCollection<HuntRoutePoint> tried,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles = null);
    // Returns the first directly reachable destination in input order, or -1.
    int FindDirect(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations, CancellationToken token);
    IReadOnlyList<CoordinateRoute?> PlanLocal(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations,
        bool projectGround, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null);
}
