using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal enum HuntLife { Alive, Dead, Ghost }
internal enum HuntInput { SelectEnemy, ReleaseSpirit, ReclaimCorpse, ConfirmSpiritHealer, SelectSpiritHealerOption, AcceptSpiritHealerWarning, SelectEnemyTab }
internal enum HuntLootAction { Loot, Skin, StepAway }
internal sealed record LootPossessionLimit(uint EntryId, long Carried, int Maximum);
internal enum HuntMove { Arrived, Interrupted, Died, Blocked }
internal sealed class HuntSnapshotTimeoutException(string channel, Guid subject, bool awaitingFirstPublication = false)
    : TimeoutException($"等待挂机快照 {channel} 超时。")
{
    internal long? ReadId { get; init; }
    internal bool AwaitingFirstPublication { get; } = awaitingFirstPublication;
    internal string Channel { get; } = channel;
    internal bool MissingInitialWorldObjects => AwaitingFirstPublication && Channel is "hunt.world" or "hunt.monsters";
    internal Guid Subject { get; } = subject;
}

internal sealed class HuntInputReleaseException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

internal enum HuntState
{
    Acquire, Patrol, Approach, Fight, Loot, ReturnHome, ReleaseSpirit, ReachCorpse, ReclaimCorpse, ReviveReturn,
    TravelToStart, Explore, SummonPet, TravelToMerchant, MerchantMaintenance, MaintenanceReturn, MaintenanceBlocked, Care,
    HearthstoneReturn, SpiritHealer, TravelToAuction, AuctionMaintenance, Resting, TravelToRest, TravelToCityBuff, WaitingForCityBuff
}

internal sealed record HuntTarget(Guid Id, long Health, bool Eligible, bool Lootable, HuntRoutePoint? Position = null,
    int? Level = null, bool Defending = false)
{
    public string? Name { get; init; }
    internal long? MaximumHealth { get; init; }
    internal bool BlockedByClaim { get; init; }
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

internal readonly record struct PetRecoveryKeys(string? Summon, string? Revive);

internal sealed record HuntWorld(SkillGameSession Session, RoutePosition Position, HuntLife Life,
    HuntTarget Target, RoutePosition? Corpse, int? PlayerLevel = null)
{
    internal const string SelectEnemyKey = "Tab";
    internal const string InteractionKey = "F";
    internal const int SkillReach = 35;
    internal const int PetMinimumLevel = 10;
    private const int PetReviveManaPercent = 80;
    internal ImmutableDictionary<Guid, HuntRoutePoint> OtherPlayers { get; init; } = ImmutableDictionary<Guid, HuntRoutePoint>.Empty;
    public IReadOnlyList<HuntPetCombat> LocalPets { get; init; } = [];
    internal string? StealthKey { get; init; }
    internal PetRecoveryKeys PetKeys { get; init; }
    public bool HasActivePet { get; init; }
    internal PetVitals? ObservedPets { get; init; }
    public bool PlayerCastingOrChanneling { get; init; }
    public CareResource? PlayerMana { get; init; }
    public CareResource? PlayerHealth { get; init; }
    public bool? PlayerInCombat { get; init; }
    internal bool PeaceConfirmed { get; init; }
    internal double? ForwardYaw { get; init; }
    internal bool? OnTaxi { get; init; }
    internal bool MeetsPetLevelRequirement => PlayerLevel is >= PetMinimumLevel;
    internal bool CanSummonPet => MeetsPetLevelRequirement && Life == HuntLife.Alive && !HasActivePet && !PlayerCastingOrChanneling;
    internal bool CanRevivePet => CanSummonPet && PlayerMana is { Maximum: > 0 } mana && !mana.Below(PetReviveManaPercent);
    internal double? TargetDistance => Target.Position is { } point ? PathRecordingBuffer.Distance(Position.Point, point) : null;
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
// A veto may apply to one immutable published monster instance only. A new
// observation replaces that instance even if the position and health are identical.
internal readonly record struct HuntSelectionVeto(NearbyMonster? RetryAfterUpdate);
internal sealed record HuntMonsters(SkillGameSession Session, IReadOnlyList<NearbyMonster> Units)
{
    internal bool RetainsSelectionVeto(NearbyMonster prior) =>
        CarriedUnits.Contains(prior.Id) && Units.Any(unit => ReferenceEquals(unit, prior));
    public bool Incomplete { get; init; }
    public IReadOnlyList<HuntContact> Contacts { get; init; } = [];
    internal ImmutableHashSet<Guid> InheritedFactions { get; init; } = ImmutableHashSet<Guid>.Empty;
    internal ImmutableHashSet<Guid> InheritedTargets { get; init; } = ImmutableHashSet<Guid>.Empty;
    internal ImmutableHashSet<Guid> CarriedUnits { get; init; } = ImmutableHashSet<Guid>.Empty;
    internal long Publication { get; init; }
    internal string? SurveyIssue => Incomplete ? (Contacts.Count > 0 ? "both" : "partial") :
        Contacts.Count > 0 ? "contacts" : null;
}
internal sealed record HuntRevivalSurvey(SkillGameSession Session, IReadOnlyList<NearbyMonster> Units,
    IReadOnlyList<HuntContact> Contacts);
internal sealed record HuntEngagement(SkillGameSession Session, Guid Id, Guid Selected, bool TargetAlive,
    HuntRoutePoint? CorpsePosition);
internal sealed record HuntLootCorpse(HuntRoutePoint Position, bool Lootable, bool Skinnable);
internal sealed record HuntCorpseApproach(SkillGameSession Session, RoutePosition Position, HuntLife Life,
    Guid Id, Guid Selected, HuntLootCorpse? Corpse);
internal sealed record HuntLoot(SkillGameSession Session, RoutePosition Position, HuntLife Life, Guid Id,
    Guid Selected, Guid SoftInteract, HuntLootCorpse? Corpse,
    bool WindowOpen, bool OwnWindow, bool Busy, bool Skinning)
{
    internal const decimal Reach = 3;
    internal const decimal CorpseRayHeight = .3m;
    internal LootPossessionLimit? Limit { get; init; }
    internal bool CanStepAway => WindowOpen && OwnWindow && !Busy && !Skinning && CorpseWithinReach &&
        Life == HuntLife.Alive && (Selected == Guid.Empty || Selected == Id) &&
        Limit is { EntryId: > 0, Maximum: > 0 } limit && limit.Carried >= limit.Maximum;
    internal bool TargetAlive { get; init; }
    internal bool CorpseWithinReach => Corpse is { } corpse &&
        PathRecordingBuffer.Distance(Position.Point, corpse.Position) <= (double)Reach;

    internal bool CanDirectInteraction(HuntLootAction action) =>
        (Selected == Guid.Empty || Selected == Id) &&
        (SoftInteract == Id || action == HuntLootAction.Loot && SoftInteract == Guid.Empty && Selected == Id);
}

internal delegate bool ShotGuard(HuntWorld world, MonsterView? view, HuntRoutePoint target, CancellationToken token);
internal sealed record MonsterView(CameraProjection Camera, System.Drawing.Rectangle Bounds);

internal sealed record PackSignal(HuntWorld World,Guid Generation,long Publication,HuntMonsters Survey,PackEvidence Evidence);
internal sealed record ChainSignal(HuntWorld World,Guid Generation,long Publication,Guid Battle,double CapacityRisk,double FinishRisk);

internal interface IHuntSession : ISkillCombatSession
{
    long LastWorldVersion => 0;
    Guid WorldGeneration => Guid.Empty;
    HuntMonsters? CombatSurvey => null;
    CombatPressure? CurrentPressure => null;
    ClearanceChoice? CaptureClearance(HuntWorld world,long survey,long observed,TargetChoice pick,Guid[] candidates)=>null;
    PackSignal? CurrentPack => null;
    ChainSignal? CurrentChain => null;
    Task RecoverCharacterAsync(SkillGameSession expected, CancellationToken token) => Task.CompletedTask;
    Task RunStepAsync(Func<CancellationToken, Task> step, CancellationToken token) => step(token);
    Task<MonsterView?> ReadMonsterViewAsync(SkillGameSession session, CancellationToken token) =>
        Task.FromResult<MonsterView?>(null);
    Task<HuntWorld> ReadWorldAsync(CancellationToken token);
    Task<HuntWorld> ReadSafetyWorldAsync(CancellationToken token) => ReadWorldAsync(token);
    Task<HuntWorld> ReadServiceWorldAsync(CancellationToken token) => ReadWorldAsync(token);
    Task<bool?> ReadReclaimButtonAsync(HuntWorld expected, CancellationToken token);
    Task<HuntMonsters> ReadMonstersAsync(CancellationToken token);
    Task<HuntMonsters?> ReadMonstersInSessionAsync(SkillGameSession session, CancellationToken token);
    Task<HuntRevivalSurvey?> ReadRevivalSurveyAsync(SkillGameSession session, CancellationToken token);
    Task<HuntCorpseApproach?> ReadCorpseApproachAsync(SkillGameSession session, Guid id, CancellationToken token);
    Task<HuntEngagement?> ReadEngagementAsync(SkillGameSession session, Guid id, CancellationToken token);
    Task<HuntLoot> ReadLootAsync(Guid id, CancellationToken token);
    async Task<HuntLoot?> ReadLootConfirmationAsync(Guid id, CancellationToken token) =>
        await ReadLootAsync(id, token).ConfigureAwait(false);
    Task<bool> TryLootAsync(HuntLoot expected, HuntLootAction action, CancellationToken token, Func<HuntLoot, bool>? canInteract = null);
    Task<bool> TryInputAsync(HuntWorld expected, HuntInput action, CancellationToken token, Guid petEnemy = default,
        Guid candidate = default, decimal? selectionReach = null, bool requireAttacker = false, ShotGuard? shotGuard = null,
        Action? onSelectionOutOfRange = null, Action? onMouseMiss = null, Action<HuntSelectionVeto>? onSelectionBlocked = null);
    Task<bool> ToggleStealthAsync(string key, CancellationToken token);
    Task<bool> TrySummonPetAsync(HuntWorld expected, string key, CancellationToken token);
    Task<bool> TryRevivePetAsync(HuntWorld expected, string key, CancellationToken token);
    Task<HuntMove> MoveAsync(HuntWorld expected, RouteExecutionRequest request, Func<HuntWorld, CancellationToken, Task<bool>> keepMoving,
        CancellationToken token);
    Task<HuntMove> FaceAsync(HuntWorld expected, HuntRoutePoint target, Func<HuntWorld, CancellationToken, Task<bool>> keepFacing,
        CancellationToken token, bool precise = false, double? combatYawTolerance = null, Func<HuntRoutePoint>? currentAim = null);
    bool IsDirectMovementClear(RoutePosition position, HuntRoutePoint target) => true;
    Task ReleaseAsync(CancellationToken token);
}

internal enum AttackSight { Unavailable, Blocked, Clear }

internal interface IHuntNavigation
{
    AttackSight CheckAttackSight(RoutePosition origin, HuntRoutePoint target, CancellationToken token);
    bool HasClearShot(RoutePosition origin, CameraProjection? camera, HuntRoutePoint target, decimal height,
        CancellationToken token) => false;
    bool AllowsFixedRoute(CoordinateRoute route) => true;
    CoordinateRoute? PlanCityArrival(RoutePosition start, HuntRoutePoint destination, RouteArrival arrival,
        HuntMonsterObstacles? obstacles, CancellationToken token) => PlanArrival(start, destination, arrival, token, obstacles);
    SmoothGround? PrepareFixedGround(CoordinateRoute route, HuntMonsterObstacles? obstacles, CancellationToken token) => null;
    ITaxiDirectory? Taxis => null;
    CoordinateRoute? PlanStart(RoutePosition start, HuntRoutePoint destination, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null);
    CoordinateRoute? PlanNear(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null);
    CoordinateRoute? PlanLootApproach(RoutePosition start, HuntRoutePoint corpse, HuntMonsterObstacles obstacles,
        Func<HuntRoutePoint, bool> acceptLanding, CancellationToken token)
        => PlanNear(start, corpse, (double)HuntLoot.Reach, token, obstacles);
    CoordinateRoute? PlanCorpseApproach(RoutePosition start, HuntRoutePoint corpse, double approachReach, double searchReach,
        IReadOnlyCollection<HuntRoutePoint> tried, CancellationToken token, HuntMonsterObstacles? exclusions = null) => PlanNear(start, corpse, approachReach, token, exclusions);
    CoordinateRoute? PlanArrival(RoutePosition start, HuntRoutePoint destination, RouteArrival arrival, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null, bool taxiLeg = false) => PlanTravelLeg(start, destination, arrival.Radius, token, monsterObstacles);
    CoordinateRoute? PlanTravelLeg(RoutePosition start, HuntRoutePoint destination, double reach, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null) => PlanNear(start, destination, reach, token, monsterObstacles);
    CoordinateRoute? PlanRecovery(RoutePosition start, HuntRoutePoint? goal, IReadOnlyCollection<HuntRoutePoint> tried,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles = null);
    CoordinateRoute? PlanStartRecovery(RoutePosition start, IReadOnlyCollection<HuntRoutePoint> tried,
        CancellationToken token, HuntMonsterObstacles? monsterObstacles = null) => null;
    CoordinateRoute? PlanBlockedSideStep(RoutePosition start, HuntRoutePoint blocked, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null, bool preferLeft = false) => null;
    GroundTrace? OpenPursuitTrace(RoutePosition start, HuntRoutePoint target, CancellationToken token) => null;
    // Refine only the selected walk, never every candidate considered by smart targeting.
    CoordinateRoute RefineApproach(CoordinateRoute route, HuntMonsterObstacles obstacles, CancellationToken token) => route;
    // Returns the first directly reachable destination in input order, or -1.
    int FindDirect(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations, CancellationToken token);
    bool IsOutsideWalkableGround(RoutePosition position, CancellationToken token);
    EscapeStep? PlanEscape(RoutePosition start, HuntRoutePoint? goal, HuntEscape memory,
        HuntMonsterObstacles obstacles, CancellationToken token) => null;
    IReadOnlyList<CoordinateRoute?> PlanFlight(RoutePosition start,IReadOnlyList<HuntRoutePoint> goals,
        CancellationToken token,HuntMonsterObstacles obstacles) => PlanLocal(start,goals,true,token,obstacles);
    IReadOnlyList<CoordinateRoute?> PlanLocal(RoutePosition start, IReadOnlyList<HuntRoutePoint> destinations,
        bool projectGround, CancellationToken token, HuntMonsterObstacles? monsterObstacles = null);
}
