using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private DateTimeOffset _breakAfter;
    private HuntRoutePoint? _breakOrigin;
    private Guid _restEpisode;
    private int _restFailures;
    private bool _restedLastTick;

    private void CancelBreak()
    {
        if (actions?.BreakActive == true) actions.Breaks.Schedule(actions.NowMs, retry: true);
        _breakOrigin = null;
        _restFailures = 0;
    }

    private async Task<bool> TickBreakAsync(HuntWorld frame, HuntMonsters survey, CancellationToken token)
    {
        if (actions is null || _maintenanceTrip != null || _recoveryState != null || _pointTaxi != null ||
            _hearthstoneAttempt != null || _careRecovery != null || _engaged != Guid.Empty || _nominated != Guid.Empty ||
            frame.OnTaxi == true || frame.PlayerCastingOrChanneling || frame.Target is { Defending: true, Health: > 0 } ||
            _clock.GetUtcNow() < _breakAfter) return false;

        var tempo = actions.Breaks.RestTempo(actions.Behavior.Current.Profile);
        if (!actions.Breaks.BeginIfDue(actions.NowMs, tempo)) return false;
        var position = frame.Position.Point;
        var danger = HuntMonsterObstacles.ForBreak(survey);
        if (_breakOrigin is null)
        {
            _breakOrigin = position;
            _restEpisode=Guid.NewGuid();
            logger.Info("hunt.break.started", new Dictionary<string, object?> { ["minSeconds"] = tempo.RestMin, ["maxSeconds"] = tempo.RestMax });
        }
        if (danger == null) return Failed();
        var relocating = !danger.CoversDanger(position);
        static bool Peaceful(HuntWorld w) => w.PeaceConfirmed && w.PlayerInCombat==false && !w.LocalPets.Any(p=>p.InCombat);
        if (relocating && Peaceful(frame) && !survey.Incomplete &&
            AvoidRespawn(frame,_restEpisode,"rest","site",position))
            danger=danger.WithForecasts(ActiveRespawnZones(frame).ToList());
        if (!danger.CoversDanger(position))
        {
            if (State != HuntState.Resting)
            {
                await game.ReleaseAsync(token).ConfigureAwait(false);
                SetState(HuntState.Resting);
            }
            _restFailures = 0;
            _restedLastTick = true;
            progressMonitor?.Waiting();
            if (!actions.Breaks.Wait(actions.NowMs, tempo)) return true;
            actions.Breaks.Schedule(actions.NowMs);
            var origin = _breakOrigin.Value;
            _breakOrigin = null;
            logger.Info("hunt.break.finished");
            if (!IsAtNavigationPoint(position, origin, 3) &&
                !AvoidRespawn(frame,_restEpisode,"rest","return",origin))
            {
                SetState(HuntState.ReturnHome);
                await MoveToPlannedPointAsync(frame, origin, 3, DefenseMovementGuard(), token,
                    useStairNavigation: true).ConfigureAwait(false);
            }
            return true;
        }

        actions.Breaks.Pause();
        SetState(HuntState.TravelToRest);
        if (navigation is null) return Failed();
        var candidates = new List<HuntRoutePoint>();
        foreach (var radius in new[] { 12, 26, 44, 58, 66 })
        for (var step = 0; step < 16; step++)
        {
            var angle = step * Math.PI / 8;
            var point = position with { X = position.X + radius * (decimal)Math.Cos(angle),
                Y = position.Y + radius * (decimal)Math.Sin(angle) };
            if (!danger.CoversDanger(point)) candidates.Add(point);
        }
        if (candidates.Count == 0) return Failed();
        // Score the actual landing after ground projection. Prefer a buffer against a moving patrol,
        // then the shortest safe route. A smaller buffer is still useful in a confined area.
        var route = navigation.PlanLocal(frame.Position, candidates, true, token, danger)
            .OfType<CoordinateRoute>().Where(r => r.Waypoints.Count > 0 && r.MapId == frame.Position.MapId &&
                !danger.CoversDanger(r.Waypoints[^1]) && !danger.Blocks(r) &&
                (!relocating || InsideHuntArea(frame,r.Waypoints[^1]) &&
                    !AvoidRespawn(frame,_restEpisode,"rest","move",r.Waypoints[^1],r.Waypoints)))
            .Select(r => (Route: r, Clearance: danger.Clearance(r.Waypoints[^1])))
            .OrderByDescending(r => Math.Min(12, r.Clearance))
            .ThenBy(r => Math.Round(r.Route.Length, 2))
            .ThenByDescending(r => r.Clearance)
            .Select(r => r.Route).FirstOrDefault();
        if (route == null) return Failed();

        var progress = new HuntRouteProgress();
        var nextScan = DateTimeOffset.MinValue;
        var moved = await MoveAsync(frame, progress.Track(route.ToWalkRequest(settings.NavigationReach)), SafeAsync, token).ConfigureAwait(false);
        if (moved == HuntMove.Blocked || moved == HuntMove.Interrupted && !token.IsCancellationRequested)
            return Failed();
        if (moved == HuntMove.Arrived) _restFailures = 0;
        return true;

        async Task<bool> SafeAsync(HuntWorld next, CancellationToken cancellation)
        {
            if (next.Session != frame.Session || next.Life != HuntLife.Alive ||
                next.Target is { Defending: true, Health: > 0 }) return false;
            if (relocating && (!Peaceful(next) || AvoidRespawn(next,_restEpisode,"rest","move",route.Waypoints[^1],progress.Points,progress.NextPoint)))
                return false;
            if (_clock.GetUtcNow() < nextScan) return true;
            nextScan = _clock.GetUtcNow() + MovingScanInterval;
            var fresh = await game.ReadMonstersInSessionAsync(next.Session, cancellation).ConfigureAwait(false);
            return fresh?.Session == next.Session && !fresh.Units.Any(next.IsDefenseTarget) &&
                HuntMonsterObstacles.ForBreak(fresh) is { } hazards && !hazards.CoversDanger(route.Waypoints[^1]) &&
                !progress.Blocks(next, hazards);
        }

        bool Failed()
        {
            actions.Breaks.Pause();
            if (++_restFailures >= 3)
            {
                CancelBreak();
                logger.Info("hunt.break.deferred");
            }
            return true;
        }
    }
}
