using System.Collections.Immutable;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal interface IWowHuntObservationSource
{
    SkillObservation<HuntWorld> ObserveHuntWorld(SkillGameSession session, CancellationToken token);
    SkillObservation<HuntMonsters> ObserveHuntMonsters(SkillGameSession session, CancellationToken token);
    SkillObservation<HuntPoseObservation> ObserveHuntPose(SkillGameSession session, CancellationToken token);
}

internal sealed record HuntPoseObservation(SkillGameSession Session, RouteFollowFields Fields);

internal sealed partial class WowSkillReader
{
    private WowHuntLayout? _hunt;
    private SkillGameSession? _huntSession;
    private readonly WowRoutePositionProbe.PositionCapture _huntPose = new(vmm);
    private readonly WowMonsterProbe.Capture _huntMonsters = new(vmm, hunting: true);

    public SkillObservation<HuntWorld> ObserveHuntWorld(SkillGameSession session, CancellationToken token)
    {
        if (_huntSession != session)
        {
            _hunt = WowHuntLayout.Resolve(_memory.Relative);
            _huntSession = session;
        }
        return new(_units.ReadHunt(session, _hunt!, _bindings, contest, token), true);
    }

    public SkillObservation<HuntMonsters> ObserveHuntMonsters(SkillGameSession session, CancellationToken token)
    {
        var capture = _huntMonsters.Observe(token);
        Require(!capture.Invalidated && capture.Session is { } scope && scope.World == session.World &&
            scope.Process == new RouteProcess(session.ProcessId, session.Module) && scope.Actor == session.Player &&
            scope.Map == session.Map && capture.Observations is not null, "挂机怪物快照与当前角色会话不一致。");
        // Carry removal observations internally alongside the rows for the provider's partial merge.
        return new(new HuntMonsters(session, capture.Observations!.Where(row => row.Value is not null)
                .Select(row => row.Value!).ToImmutableArray()), capture.Complete)
            { Removed = capture.Observations!.Where(row => row.Value is null).Select(row => row.Id).ToImmutableArray() };
    }

    public SkillObservation<HuntPoseObservation> ObserveHuntPose(SkillGameSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var capture = _huntPose.ObservePose();
        Require(!capture.SessionChanged && capture.Actor is { } actor &&
            actor.Process == new RouteProcess(session.ProcessId, session.Module) &&
            actor.GuidLow == BitConverter.ToUInt64(session.Player.ToByteArray()) &&
            actor.GuidHigh == BitConverter.ToUInt64(session.Player.ToByteArray(), 8) &&
            capture.Fields?.Position.MapId == session.Map, "挂机路径快照与当前角色会话不一致。");
        var fields = capture.Fields!;
        return new(new(session, fields), fields.Camera is not null && fields.IsDead is not null);
    }
}
