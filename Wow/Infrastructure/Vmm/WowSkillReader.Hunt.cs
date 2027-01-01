using System.Collections.Immutable;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowPositionObservationSource
{
    SkillObservation<RoutePosition> ObservePosition(SkillGameSession session, CancellationToken token);
}

internal interface IWowHuntObservationSource : IWowPositionObservationSource
{
    SkillObservation<HuntWorld> ObserveHuntWorld(SkillGameSession session, CancellationToken token);
    SkillObservation<HuntWorld> ObserveServiceWorld(SkillGameSession session, CancellationToken token) =>
        ObserveHuntWorld(session, token);
    SkillObservation<HuntCorpseApproach> ObserveCorpseApproach(SkillGameSession session, Guid id, CancellationToken token) =>
        throw new NotSupportedException();
    SkillObservation<HuntEngagement> ObserveEngagement(SkillGameSession session, Guid id, CancellationToken token) =>
        throw new NotSupportedException();
    SkillObservation<HuntLoot> ObserveHuntLoot(SkillGameSession session, Guid id, CancellationToken token);
    SkillObservation<HuntMonsters> ObserveCandidate(SkillGameSession session, Guid id, CancellationToken token) =>
        ObserveHuntMonsters(session, token);
    SkillObservation<HuntMonsters> ObserveHuntMonsters(SkillGameSession session, CancellationToken token);
    SkillObservation<HuntMonsters> ObserveRadarMonsters(SkillGameSession session, CancellationToken token) =>
        ObserveHuntMonsters(session, token);
    Func<SkillObservation<HuntMonsters>> PrepareMonsterScan(SkillGameSession session, CancellationToken token,
        bool radar, ScanDevice access) =>
        () => radar ? ObserveRadarMonsters(session, token) : ObserveHuntMonsters(session, token);
    SkillObservation<HuntPoseObservation> ObserveHuntPose(SkillGameSession session, CancellationToken token);
    SkillObservation<HuntCameraObservation> ObserveHuntCamera(SkillGameSession session, CancellationToken token);
    SkillObservation<HuntRecoveryUi> ObserveRecoveryUi(SkillGameSession session, CancellationToken token);
}

internal sealed record HuntPoseObservation(SkillGameSession Session, RouteFollowFields Fields);
internal sealed record HuntCameraObservation(SkillGameSession Session, RouteCamera Camera);

internal sealed partial class WowSkillReader
{
    private WowHuntLayout? _hunt;
    private SkillGameSession? _huntSession;
    private WowCorpseLayout? _corpse;
    private WowLootLayout? _loot;
    private WowUnitLevelLayout? _huntLevels;
    private WowPetCombatLayout? _petCombat;
    private WowRecoveryUi? _recoveryUi;
    private readonly WowRoutePositionProbe.PositionCapture _huntPose = new(vmm);
    private WowMonsterProbe.Capture _candidateMonsters = new(vmm, hunting: true, freeHunt);
    public SkillObservation<HuntMonsters> ObserveCandidate(SkillGameSession session, Guid id, CancellationToken token) =>
        MonsterObservation(session, _candidateMonsters.Prepare(token, false, null, id, _huntMonsters)());

    private WowMonsterProbe.Capture _huntMonsters = new(vmm, hunting: true, freeHunt);

    // Service movement still needs defense, taxi and session checks, but never selects a target by level.
    public SkillObservation<HuntWorld> ObserveServiceWorld(SkillGameSession session, CancellationToken token) =>
        _units.ReadHunt(session, HuntLayout(session), contest, token, petCombat: PetCombat(),
            readTargetLevel: false, taxi: TaxiLayout(), readPlayerCombat: ReadPlayerCombat);

    public SkillObservation<HuntWorld> ObserveHuntWorld(SkillGameSession session, CancellationToken token)
    {
        var layout = HuntLayout(session);
        if (_huntLevels is null)
        {
            try { _huntLevels = WowUnitLevelLayout.Resolve(_memory.Relative); }
            catch (Exception error) when (!freeHunt && IsReadIssue(error)) { }
        }
        var observation = _units.ReadHunt(session, layout, contest, token, _huntLevels, PetCombat(),
            checkPetSummon, readTargetLevel: freeHunt, taxi: TaxiLayout(), readPlayerCombat: ReadPlayerCombat);
        var world = observation.Value;
        var complete = observation.Complete && (!freeHunt || world.Life != HuntLife.Alive ||
            world.PlayerLevel is not null && world.Target is not { Eligible: true, Health: > 0, Level: null });
        return observation with { Complete = complete };
    }

    public SkillObservation<HuntEngagement> ObserveEngagement(SkillGameSession session, Guid id, CancellationToken token) =>
        _units.ReadEngagement(session, id, HuntLayout(session), token);

    public SkillObservation<HuntCorpseApproach> ObserveCorpseApproach(SkillGameSession session, Guid id, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        return _units.ReadCorpseApproach(session, id, hunt, CorpseLayout(hunt), token);
    }

    public SkillObservation<HuntLoot> ObserveHuntLoot(SkillGameSession session, Guid id, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        _loot ??= WowLootLayout.Resolve(_memory.Relative, CorpseLayout(hunt), SoftInteract);
        return _units.ReadLoot(session, id, hunt, _loot, token);
    }

    private WowCorpseLayout CorpseLayout(WowHuntLayout hunt)
    {
        _corpse ??= WowCorpseLayout.Resolve(_memory.Relative);
        Require(_corpse.DynamicFlags == hunt.DynamicFlagsOffset, "尸体动态标志布局不一致。");
        return _corpse;
    }

    public SkillObservation<HuntRecoveryUi> ObserveRecoveryUi(SkillGameSession session, CancellationToken token) =>
        new((_recoveryUi ??= new(_memory)).Read(session, token), true);

    private WowHuntLayout HuntLayout(SkillGameSession session)
    {
        if (_huntSession == session) return _hunt!;
        _hunt = WowHuntLayout.Resolve(_memory.Relative);
        _huntLevels = null;
        _petCombat = null;
        _huntSession = session;
        _corpse = null;
        _loot = null;
        _softInteract = null;
        return _hunt;
    }

    private uint? _softInteract;
    private uint SoftInteract => _loot?.SoftInteract ?? (_softInteract ??= WowLootLayout.ResolveSoftInteract(_memory.Relative));

    private WowPetCombatLayout PetCombat()
    {
        if (_petCombat != null) return _petCombat;
        var combat = WowPetCombatLayout.Resolve(_memory.Relative);
        Require(combat.ActivePetsRva == _memory.Layout.ActivePets && combat.CombatFlagsOffset == _hunt!.CombatFlagsOffset,
            "宠物与挂机战斗字段布局不一致。");
        return _petCombat = combat;
    }

    public SkillObservation<HuntMonsters> ObserveHuntMonsters(SkillGameSession session, CancellationToken token) =>
        ObserveMonsters(session, token, radar: false);

    public SkillObservation<HuntMonsters> ObserveRadarMonsters(SkillGameSession session, CancellationToken token) =>
        ObserveMonsters(session, token, radar: true);

    public Func<SkillObservation<HuntMonsters>> PrepareMonsterScan(SkillGameSession session, CancellationToken token,
        bool radar, ScanDevice access)
    {
        var collect = _huntMonsters.Prepare(token, radar, access);
        return () => MonsterObservation(session, collect());
    }

    private SkillObservation<HuntMonsters> ObserveMonsters(SkillGameSession session, CancellationToken token, bool radar) =>
        MonsterObservation(session, _huntMonsters.Observe(token, radar));

    private static SkillObservation<HuntMonsters> MonsterObservation(SkillGameSession session, MonsterCapture capture)
    {
        if (capture.Observations is null && capture.Issue is { } issue)
        {
            if (capture.SlotReadIssue is { } slots) throw new MonsterSlotReadException(issue, slots);
            throw new InvalidDataException(issue);
        }
        Require(!capture.Invalidated && capture.Session is { } scope && scope.Game == session &&
            (capture.Owner is null || capture.Owner == session) && capture.Observations is not null,
            "挂机怪物快照与当前角色会话不一致。");
        // Unread fields travel with the observed unit until the provider merges it.
        return new(new HuntMonsters(session, capture.Observations!.Where(row => row.Value is not null)
                .Select(row => row.Value!).ToImmutableArray()), capture.Complete)
        {
            RadarPlayers = capture.RadarPlayers,
            UnreadPlayers = capture.UnreadPlayers,
            TraversalVerified = capture.TraversalVerified,
            VerifiedRoster = capture.VerifiedRoster,
            RevivalCoverageVerified = capture.RevivalCoverageComplete,
            Removed = capture.Observations!.Where(row => row.Value is null).Select(row => row.Id).ToImmutableArray(),
            UnobservedMonsterFactions = capture.Observations!.Where(row => !row.FactionObserved)
                .Select(row => row.Id).ToImmutableHashSet(),
            UnobservedMonsterTargets = capture.Observations!.Where(row => !row.TargetObserved)
                .Select(row => row.Id).ToImmutableHashSet(),
            Issue = capture.Issue,
            SlotReadIssue = capture.SlotReadIssue
        };
    }

    public SkillObservation<HuntCameraObservation> ObserveHuntCamera(SkillGameSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (actor, camera) = _huntPose.ObserveCamera();
        Require(MatchesActor(actor, session), "镜头与当前角色会话不一致。");
        return new(new(session, camera), true);
    }

    public SkillObservation<HuntPoseObservation> ObserveHuntPose(SkillGameSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var capture = _huntPose.ObservePose(token);
        Require(!capture.SessionChanged && MatchesActor(capture.Actor, session) &&
            capture.Fields?.Position.MapId == session.Map, "挂机路径快照与当前角色会话不一致。");
        var fields = capture.Fields!;
        return new(new(session, fields), fields.Camera is not null && fields.IsDead is not null);
    }

    public SkillObservation<RoutePosition> ObservePosition(SkillGameSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var capture = _huntPose.Observe(token, propagateErrors: true);
        Require(!capture.Invalidated && MatchesActor(capture.Actor, session) && capture.Position?.MapId == session.Map,
            "角色坐标与当前会话不一致。");
        return new(capture.Position!, true);
    }

    private static bool MatchesActor(RouteActor? observed, SkillGameSession session)
    {
        Span<byte> guid = stackalloc byte[16];
        session.Player.TryWriteBytes(guid);
        return observed is { } actor && actor.Process == new RouteProcess(session.ProcessId, session.Module) &&
            actor.World == session.World && actor.Map == session.Map &&
            actor.GuidLow == ReadUInt64LittleEndian(guid) && actor.GuidHigh == ReadUInt64LittleEndian(guid[8..]);
    }
}
