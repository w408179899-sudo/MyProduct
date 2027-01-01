using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private readonly MonsterSnapSettings _snap = settings.MonsterSnap.ForCombat;
    private static readonly TimeSpan ExplorationRetry = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FreeSelectionTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReplacementSelectionDeferral = TimeSpan.FromSeconds(15);
    private static readonly (int X, int Y)[] ExplorationDirections =
        [(1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1)];
    private const int ExplorationCellSize = 24;
    private const int RecentExplorationLimit = 48;
    private const int ApproachBatchSize = 4;
    // Local routes can end at the projected ground point or within the empty-route tolerance.
    private const double RouteEndpointAllowance = 5;
    private const int DefenseSelectAttemptLimit = 3;
    private const double TargetDriftLimit = 3;
    private const double ApproachRouteDriftLimit = 20;
    private const decimal FreeCenterReach = 2.25m;
    private readonly Queue<(decimal X, decimal Y)> _recentExploration = new();
    private DateTimeOffset _nextExploration;
    private DateTimeOffset _nextFreeCenterRetry;

    private HuntRoutePoint? _freeCenterLanding;
    private bool _freeStarted;
    private int _freeSelectAttempts;
    private static readonly TimeSpan SelectionDeferral = TimeSpan.FromSeconds(5);
    private (SkillGameSession Session, Guid Id, long Started, long? LastVeto, TimeSpan Retry)? _blockedSelection;
    private readonly Dictionary<Guid, long> _selectionDeferred = [];
    private SkillGameSession? _selectionScope;
    private (NearbyMonster Unit, long Started, int Count)? _pursuitVeto;
    private readonly Dictionary<Guid, NearbyMonster> _pausedPursuits = [];
    private (SkillGameSession Session, Guid Generation)? _pursuitScope;
    private DateTimeOffset _freeTargetStartedAt;
    private TimeSpan _freeApproachProgressTimeout;
    private (Guid Target, string Result)? _reportedPetCandidate;
    // The worker supplies navigation for all three modes.
    private bool IsFreeHunt => navigation is not null || settings.Mode == HuntMode.Free;
    private bool Limited => settings.Mode != HuntMode.Free;
    private bool UseStartingPosition => settings.Mode switch
    {
        HuntMode.Stationary => settings.StationaryCenter is null,
        HuntMode.Path => settings.HuntAreas.Count == 0,
        _ => false
    };
    private int _areaIndex;
    private int _areaRotationRemaining;
    private bool CanTrialArea=>areaTrial && collectTargets && targetClass>0 && settings.Mode==HuntMode.Path &&
        settings.HuntAreas.Count>2 && learning?.AllowsTrail==true &&
        areaModel is {Model:AreaForecast.Family,Revision:not null};

    private AreaTrial? DrawAreaTrial(HuntWorld frame,SearchEvidence evidence,HuntAreaSearch area,
        HuntMonsterObstacles obstacles,IReadOnlyList<NearbyMonster>? nearby,CancellationToken token,
        out AreaRouteCheck? routes)
    {
        routes=null;
        if (!CanTrialArea || _areaRotationRemaining>0 || areaRecording?.Invoke()!=true ||
            evidence.Search is not {Complete:true,Eligible:0} || nearby==null ||
            nearby.Any(u=>u.Id==Guid.Empty || u.Position==null || u.Level is not >0 || u.Rank==null || frame.IsDefenseTarget(u)) ||
            frame.Life!=HuntLife.Alive || frame.PlayerCastingOrChanneling || frame.Target.Defending || frame.OnTaxi==true ||
            _leavingDanger || frame.PlayerInCombat!=false || !frame.PeaceConfirmed || frame.LocalPets.Any(p=>p.InCombat) ||
            frame.PlayerHealth is not {Maximum:>0} health || settingsPending?.Invoke()==true ||
            area.Alternative==null || area.Next==null || _scope!=frame.Session ||
            game.WorldGeneration!=evidence.Generation || game.LastWorldVersion<=0 ||
            game.LastWorldVersion>=evidence.Search.Survey ||
            _clock.GetUtcNow().ToUnixTimeMilliseconds()-evidence.Search.Started is <0 or >500) return null;
        var start=frame.Position.Point;
        var original=settings.HuntAreas[area.Next.Index].Center.Point;
        var candidate=settings.HuntAreas[area.Alternative.Destination.Index].Center.Point;
        double hp=100d*health.Current/health.Maximum;
        double distance=PathRecordingBuffer.Distance(start,original);
        double other=PathRecordingBuffer.Distance(start,candidate);
        if (!AreaTrial.Eligible(area,hp,distance,other) || Math.Abs(candidate.Z-start.Z)>8 ||
            obstacles.Blocks(start,candidate)) return null;
        routes=CompareAreaRoutes(frame,evidence,original,candidate,WithBlocks(obstacles),token);
        if (routes.Result!="paired") return null;
        var id=Guid.NewGuid();
        return new(id,CycleDecision.Switch(id),hp,distance,other);
    }
    private HuntArea? _area;
    private FreeHuntStart? CurrentCenter => Limited ? _area?.Center : settings.FreeHunt.Start;

    private void SetArea(HuntWorld frame, int index)
    {
        ResetAreaRetry();
        _areaIndex = index;
        _area = settings.Mode == HuntMode.Path && settings.HuntAreas.Count > 0
            ? settings.HuntAreas[index]
            : new(settings.Mode == HuntMode.Stationary && settings.StationaryCenter is { } center
                ? center : new(frame.Position.MapId, frame.Position.Point),
                settings.Mode == HuntMode.Path ? settings.PathRadius : settings.StationaryRadius);
        _home = _area.Center.Point;
        _homeMap = _area.Center.MapId;
        _freeStarted = false;
        _freeCenterLanding = null;
        _nextFreeCenterRetry = default;
        _stationaryRecovery = null;
        logger.Info("hunt.area.selected", new Dictionary<string, object?>
        {
            ["index"] = index, ["center"] = _area.Center, ["radius"] = _area.Radius
        });
    }

    private bool OutsideArea(HuntWorld frame) => Limited && !frame.Target.Defending &&
        (frame.Target.Position is not { } point || !InsideHuntArea(frame, point));
    private IHuntNavigation FreeNavigation => navigation ?? throw new InvalidOperationException("自由打怪缺少地面寻路服务。");

    private async Task<bool> ReachFreeStartAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles monsterObstacles, CancellationToken token)
    {
        if (_freeStarted) return true;
        if (CurrentCenter is not { } start)
        {
            _freeStarted = true;
            return true;
        }

        if (Limited) return await ReachAreaAsync(frame, start, token).ConfigureAwait(false);
        var started = _clock.GetTimestamp();
        if (await FindFreeTravelTargetAsync(frame, nearby, monsterObstacles, token).ConfigureAwait(false) is { } target)
        {
            _freeStarted = true;
            logger.Info("hunt.free.start_local", new Dictionary<string, object?>
            {
                ["mapId"] = frame.Position.MapId, ["targetId"] = target.Monster.Id,
                ["distance"] = Math.Round(PathRecordingBuffer.Distance(frame.Position.Point, target.Monster.Position!.Value), 1)
            });
            await StartFreeTargetAsync(frame, target, defense: false, started, monsterObstacles, token).ConfigureAwait(false);
            return false;
        }
        await ReturnToFreeCenterAsync(frame, start, monsterObstacles, token, allowFlight: true).ConfigureAwait(false);
        return false;
    }

    private async Task<bool> ReachAreaAsync(HuntWorld frame, FreeHuntStart center, CancellationToken token)
    {
        SetState(HuntState.TravelToStart);
        if (center.MapId != frame.Position.MapId)
        {
            TrackStartup("area_map_mismatch", center.MapId);
            if (_clock.GetUtcNow() < _nextFreeCenterRetry) return false;
            logger.Warn("hunt.area.map_mismatch", new Dictionary<string, object?>
                { ["mapId"] = frame.Position.MapId, ["areaMap"] = center.MapId });
            if (settings.Mode == HuntMode.Path && settings.HuntAreas.Count > 1)
            {
                var next = Enumerable.Range(1, settings.HuntAreas.Count - 1)
                    .Select(offset => (_areaIndex + offset) % settings.HuntAreas.Count)
                    .FirstOrDefault(i => settings.HuntAreas[i].Center.MapId == frame.Position.MapId, -1);
                if (next >= 0) { SetArea(frame, next); return false; }
            }
            _nextFreeCenterRetry = _clock.GetUtcNow() + ExplorationRetry;
            return false;
        }
        if (IsAtNavigationPoint(frame.Position.Point, center.Point, AreaReach))
        {
            FinishTaxiLeg("area");
            WaitAtFreeCenter();
            return true;
        }
        var moved = await MoveAreaPointAsync(frame, center.Point, token).ConfigureAwait(false);
        if (moved == HuntMove.Arrived)
        {
            FinishTaxiLeg("area");
            ResetAreaRetry();
            WaitAtFreeCenter();
        }
        else if (moved == HuntMove.Blocked)
        {
            FinishTaxiLeg("area");
            if (settings.Mode == HuntMode.Path && settings.HuntAreas.Count > 1)
                SetArea(frame, (_areaIndex + 1) % settings.HuntAreas.Count);
            else
            {
                ResetAreaRetry();
                _nextAreaAttempt = _clock.GetUtcNow() + ExplorationRetry;
            }
        }
        return false;
    }

    private const decimal AreaReach = 1m;

    private async Task ReturnToFreeCenterAsync(HuntWorld frame, FreeHuntStart center,
        HuntMonsterObstacles monsterObstacles, CancellationToken token, bool allowFlight = false)
    {
        var point = frame.Position.Point;
        if (center.MapId == frame.Position.MapId && (IsAtNavigationPoint(point, center.Point, FreeCenterReach) ||
            _freeCenterLanding is { } landing && IsAtNavigationPoint(point, landing, FreeCenterReach)))
        {
            _blocks.Arrived(center.Point);
            _stationaryRecovery = null;
            if (_escape is not null) ResetEscape("center_reached", point);
            WaitAtFreeCenter();
            if (!allowFlight && observeIdle is not null) await observeIdle(frame, token).ConfigureAwait(false);
            return;
        }

        SetState(HuntState.TravelToStart);
        if (_clock.GetUtcNow() < _nextFreeCenterRetry) return;
        _nextFreeCenterRetry = _clock.GetUtcNow() + ExplorationRetry;
        if (center.MapId != frame.Position.MapId)
        {
            logger.Warn("hunt.free.start_map_mismatch", new Dictionary<string, object?>
                { ["currentMap"] = frame.Position.MapId, ["startMap"] = center.MapId });
            return;
        }

        if (game is IHuntMovementReadiness movement &&
            !await movement.PrepareMovementPlanAsync(frame, token).ConfigureAwait(false)) return;
        var dynamicObstacles = monsterObstacles;
        monsterObstacles = WithBlocks(monsterObstacles);
        var routeChanged = false;
        var routeProgress = new HuntRouteProgress(WithBlocks);
        var keepMoving = HuntTravelMovementGuard((next, observed) =>
        {
            routeChanged = routeProgress.Blocks(next, observed);
            return !routeChanged;
        });
        CoordinateRoute? PlanGround(HuntMonsterObstacles obstacles)
        {
            if (Math.Abs(point.Z - center.Point.Z) > 2.5m &&
                FreeNavigation.PlanTravelLeg(frame.Position, center.Point, (double)FreeCenterReach, token, obstacles) is { } leg)
                return leg;
            return FreeNavigation.PlanStart(frame.Position, center.Point, token, obstacles);
        }
        var ground = new Lazy<CoordinateRoute?>(() => PlanGround(monsterObstacles));
        if (allowFlight && await TryTravelByTaxiAsync("free_start", frame, center.Point, FreeCenterReach, ground, monsterObstacles,
                HuntTravelMovementGuard(), token).ConfigureAwait(false) is not null) return;
        var route = ground.Value;
        if (route is not null && monsterObstacles.Blocks(route)) route = null;
        if (route is null)
        {
            // Probe only after a failed plan. The route without monsters is never executed.
            var cooling = _blocks.CoolingDown(point, _clock.GetUtcNow());
            var waiting = cooling ||
                dynamicObstacles.Circles.Count > 0 && PlanGround(WithBlocks(HuntMonsterObstacles.Empty)) is not null;
            var attempt = waiting || _clock.GetUtcNow() < _nextNavigationRecovery || frame.PlayerCastingOrChanneling ||
                frame.Target.Defending ? 0 : _blocks.Record(point, center.Point, null, _clock.GetUtcNow());
            // A block site spans ten yards. Only escalate short recoveries that actually stayed within one.
            var stationary = attempt > HuntBlockMemory.Limit && _stationaryRecovery is { Failures: HuntBlockMemory.Limit } recovery &&
                PathRecordingBuffer.Distance(recovery.Origin, point) < 1;
            if (attempt > 0 && (_escape is not null || attempt > HuntBlockMemory.Limit) &&
                (stationary || _escapingStationaryBlock || FreeNavigation.IsOutsideWalkableGround(frame.Position, token)))
            {
                if (stationary && _escape is null)
                    logger.Warn("hunt.free.stationary_escape", new Dictionary<string, object?>
                    {
                        ["mapId"] = center.MapId, ["start"] = point, ["goal"] = center.Point,
                        ["recoveryAttempts"] = HuntBlockMemory.Limit, ["origin"] = _stationaryRecovery?.Origin
                    });
                await EscapeGroundAsync(frame, center.Point, monsterObstacles, token).ConfigureAwait(false);
                if (stationary) _escapingStationaryBlock = _escape is not null;
                return;
            }
            var canRecover = attempt is > 0 and <= HuntBlockMemory.Limit;
            logger.Warn("hunt.free.start_unreachable", new Dictionary<string, object?>
            {
                ["mapId"] = center.MapId, ["recoveryAttempts"] = Math.Clamp(attempt - 1, 0, HuntBlockMemory.Limit),
                ["retryOnly"] = !canRecover, ["start"] = point, ["goal"] = center.Point,
                ["reason"] = cooling ? "block_cooldown" : waiting ? "monster_detour" :
                    _clock.GetUtcNow() < _nextNavigationRecovery ? "recovery_cooldown" :
                    frame.PlayerCastingOrChanneling ? "casting" : frame.Target.Defending ? "defense" :
                    canRecover ? "short_recovery" : "outside_not_confirmed",
                ["escapeId"] = _escape?.Id
            });
            // A short step can get us back onto the mesh. It does not prove the destination is connected.
            if (canRecover)
            {
                if (attempt == 1) _stationaryRecovery = null;
                var result = await TryRecoverNavigationAsync(frame, center.Point, HuntTravelMovementGuard(), token,
                    recoverStart: !allowFlight).ConfigureAwait(false);
                _stationaryRecovery = result == HuntMove.Blocked
                    ? (_stationaryRecovery?.Origin ?? point, (_stationaryRecovery?.Failures ?? 0) + 1)
                    : null;
            }
            _nextFreeCenterRetry = _clock.GetUtcNow() + ExplorationRetry;
            return;
        }

        _stationaryRecovery = null;
        LogEscapeRoute(route);
        HuntRoutePoint? blockedWaypoint = null;
        var moved = await FollowFreeRouteAsync(frame, route, keepMoving, token, routeProgress: routeProgress,
            navigationReach: Math.Min(settings.NavigationReach, FreeCenterReach),
            onBlockedWaypoint: point => blockedWaypoint = point).ConfigureAwait(false);
        if (routeChanged) _nextFreeCenterRetry = default;
        if (moved == HuntMove.Blocked)
            await TryRecoverNavigationAsync(frame, center.Point, HuntTravelMovementGuard(), token, blockedWaypoint).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive) return;
        var arrival = route.ProjectedGoal ?? center.Point;
        if (!IsAtNavigationPoint(current.Position.Point, arrival, FreeCenterReach))
        {
            await TryRecoverNavigationAsync(frame, center.Point, HuntTravelMovementGuard(), token).ConfigureAwait(false);
            return;
        }

        // Travel can include looting or a map transition. Recheck before the first new pull.
        if (!_freeStarted) _nextBagSpaceCheck = default;
        _freeCenterLanding = route.ProjectedGoal;
        if (_escape is not null) ResetEscape("center_reached", current.Position.Point);
        _blocks.Arrived(center.Point);
        WaitAtFreeCenter();
        logger.Info("hunt.free.start_reached", new Dictionary<string, object?> { ["mapId"] = center.MapId });
    }

    private void WaitAtFreeCenter()
    {
        progressMonitor?.WaitingForTargets();
        FinishTaxiLeg("free_start");
        _freeStarted = true;
        _nextFreeCenterRetry = default;

        SetState(HuntState.Acquire);
    }

    private async Task<FreeCandidate?> FindFreeTravelTargetAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles monsterObstacles, CancellationToken token)
    {
        var units = SelectFreeHuntCandidates(frame, nearby, monsterObstacles).ToArray();
        learning?.Search(frame, nearby, units);
        var view = units.Length == 0 ? null : await SelectionViewAsync(frame, token).ConfigureAwait(false);
        return FindFreeTargetWithLowAggressor(frame, units, nearby, token, monsterObstacles, view, excludeUnreachable: false);
    }

    private Guid _straightShotTarget;
    private bool StraightShot => _engaged != Guid.Empty && _engaged == _straightShotTarget;

    private int MousePreference => actions?.MousePreference(_snap.MousePercent) ?? _snap.MousePercent;

    private Task<MonsterView?> SelectionViewAsync(HuntWorld frame, CancellationToken token) =>
        _snap.UseLeftClick && navigation is not null &&
        (!_snap.Hybrid || MousePreference > 0 || (_selectingTarget != Guid.Empty && !_hybridTab))
            ? game.ReadMonsterViewAsync(frame.Session, token) : Task.FromResult<MonsterView?>(null);

    private bool CanPlanShot(HuntWorld frame, MonsterView? view, HuntRoutePoint target, CancellationToken token,
        out bool mouseAvailable)
    {
        mouseAvailable = _snap.UseLeftClick && view is not null &&
            CanShootDirectly(frame, view, target, token);
        return mouseAvailable || ((!_snap.UseLeftClick || _snap.Hybrid) &&
            CanShootDirectly(frame, null, target, token));
    }

    private bool CanShootDirectly(HuntWorld frame, MonsterView? view, HuntRoutePoint target, CancellationToken token)
    {
        if (navigation is null || !game.IsDirectMovementClear(frame.Position, target)) return false;
        if (view is null)
            return navigation.HasClearShot(frame.Position, null, target, MonsterSnapSettings.DefaultHeight, token);
        var snap = _snap.Normalize();
        return view.Camera.Project(target, view.Bounds, snap) is not null &&
            navigation.HasClearShot(frame.Position, view.Camera, target, snap.Height, token);
    }

    private IEnumerable<NearbyMonster> SelectFreeHuntCandidates(HuntWorld frame, IReadOnlyList<NearbyMonster> nearby,
        HuntMonsterObstacles monsterObstacles) =>
        nearby.Where(unit => !monsterObstacles.BlocksTarget(unit.Id, unit.Position) && IsSelectable(frame, unit) &&
            (!ReferenceEquals(_pausedPursuits.GetValueOrDefault(unit.Id), unit) ||
             frame.CombatPriority(unit) > 0 || _engaged == unit.Id || IsSelectedFreeCandidate(frame, unit.Id)));

    private async Task TickFreeTargetAsync(HuntWorld frame, IReadOnlyList<NearbyMonster> units, bool defense, CancellationToken token,
        HuntMonsterObstacles? monsterObstacles = null, IReadOnlyList<NearbyMonster>? allUnits = null, bool scoreTargets = false,
        SearchEvidence? currentSearch=null)
    {
        SkipStalledFreeTarget(frame);

        var started = _clock.GetTimestamp();
        var obstacles = monsterObstacles ?? HuntMonsterObstacles.Empty;
        var view = units.Count == 0 ? null : await SelectionViewAsync(frame, token).ConfigureAwait(false);
        var choice = allUnits is null ? FindFreeTarget(frame, units, token, obstacles, view, defense: defense) :
            FindFreeTargetWithLowAggressor(frame, units, allUnits, token, obstacles, view,scoreTargets:scoreTargets);
        if (!defense && scoreTargets && settings.Mode == HuntMode.Free && currentSearch is
            { Search: { Complete: true, Eligible: > 1 } search } evidence &&
            evidence.Generation == game.WorldGeneration && search.Survey > game.LastWorldVersion)
        {
            string selection = choice switch
            {
                null => "unreachable",
                { ClearsFor: var blocker } when blocker != Guid.Empty => "clearance",
                { Decision.Options.Length: > 1 } => "multiple",
                { Decision: not null } => "single",
                _ when _nominated != Guid.Empty || _engaged != Guid.Empty => "retained",
                _ when !settings.SmartTargeting || settings.ContestMonster ||
                    frame.PlayerHealth is not { Current: > 0, Maximum: > 0 } => "inactive",
                _ when frame.CombatPriority(choice.Monster) > 0 => "priority",
                _ => "unscored"
            };
            _searchEvidence = evidence with { Search = search with { Selection = selection } };
        }
        HuntAreaSearch? rotation=null;
        if (settings.Mode == HuntMode.Path && currentSearch is { } pathSearch && pathSearch.Generation==game.WorldGeneration)
        {
            HuntAreaSite Site(int index)
            {
                var area=settings.HuntAreas[index];
                var p=area.Center.Point;
                return new(index,area.Center.MapId,(double)p.X,(double)p.Y,(double)p.Z,(double)area.Radius);
            }
            int count=settings.HuntAreas.Count;
            var area=new HuntAreaSearch(count,Site(_areaIndex),choice==null?Site((_areaIndex+1)%count):null);
            if (pathSearch.Search.Complete && area.Next is { } next && next.Map==area.Current.Map &&
                areaModel is {Model:AreaForecast.Family or AreaForecast.Payoff,Revision:not null})
            {
                AreaForecast? alternative=null;
                for (int offset=2;offset<Math.Min(count,18);offset++)
                {
                    var candidate=Site((int)(((long)_areaIndex+offset)%count));
                    if (candidate.Map!=next.Map) continue;
                    var score=AreaForecast.Score(targetClass,area.Current,candidate,areaModel,pathSearch.Search);
                    if (score.Risk!=null && (alternative==null || score.Risk<alternative.Risk)) alternative=score;
                }
                area=area with {Forecast=AreaForecast.Score(targetClass,area.Current,next,areaModel,pathSearch.Search),Alternative=alternative};
            }
            var trial=DrawAreaTrial(frame,pathSearch,area,obstacles,allUnits,token,out var routes);
            rotation=area with {Trial=trial,Routes=routes};
            _searchEvidence=pathSearch with {Search=pathSearch.Search with {Area=rotation}};
        }
        if (!defense)
            ReportStartupReady(allUnits?.Count ?? units.Count,
                choice is not null ? "target_candidate" :
                    settings.Mode == HuntMode.Path && settings.HuntAreas.Count > 1 ? "next_area" :
                    Limited && !settings.ReturnHomeWhenIdle ? "wait_for_target" :
                    CurrentCenter is not null ? "free_center" : "explore",
                choice?.Monster.Id, units.Count);
        if (choice is { } target)
        {
            await StartFreeTargetAsync(frame, target, defense, started, obstacles, token).ConfigureAwait(false);
            return;
        }

        _selectingTarget = Guid.Empty;
        _initiatedTarget = _nominated = Guid.Empty;
        _nominatedClearsFor = Guid.Empty;
        _freeSelectAttempts = 0;
        if (defense)
        {
            SetState(HuntState.Acquire);
            return;
        }
        if (settings.Mode == HuntMode.Path && settings.HuntAreas.Count > 1)
        {
            ResetEngagement();
            // Both assignments get the same cooldown. Always resume the configured order.
            if (rotation?.Trial!=null) _areaRotationRemaining=settings.HuntAreas.Count;
            else if (_areaRotationRemaining>0) _areaRotationRemaining--;
            SetArea(frame,rotation?.Selected?.Index ?? (_areaIndex + 1) % settings.HuntAreas.Count);
            SetState(HuntState.TravelToStart);
            return;
        }
        if (settings.Mode == HuntMode.Stationary && settings.ReturnHomeWhenIdle)
        {
            if (!await ReturnHomeAsync(frame, AreaReach, token, searchWhileMoving: true).ConfigureAwait(false))
            {
                SetState(HuntState.Acquire);
                if (observeIdle is not null) await observeIdle(frame, token).ConfigureAwait(false);
            }
            return;
        }
        if (Limited && !settings.ReturnHomeWhenIdle && InsideHuntArea(frame, frame.Position.Point))
        {
            progressMonitor?.WaitingForTargets();
            SetState(HuntState.Acquire);
            if (observeIdle is not null) await observeIdle(frame, token).ConfigureAwait(false);
            return;
        }
        if (CurrentCenter is { } center)
            await ReturnToFreeCenterAsync(frame, center, obstacles, token).ConfigureAwait(false);
        else
            await ExploreAsync(frame, obstacles, token).ConfigureAwait(false);
    }

    private void SkipStalledFreeTarget(HuntWorld frame)
    {
        if (_nominated == Guid.Empty || HasFreeTargetProgressTime) return;
        RecordApproachChange("stalled");
        LogFreeSelection("stalled", frame.Target.Id, _clock.GetUtcNow() - _lastProgress);
        Exclude(_nominated);
    }

    private bool HasFreeTargetProgressTime =>
        (!_nominatedDefense && _freeSelectAttempts > 0 && State == HuntState.Acquire) ||
        _clock.GetUtcNow() - _lastProgress < FreeTargetProgressTimeout;

    private TimeSpan FreeTargetProgressTimeout => _nominatedDefense ? TargetTimeout : _freeApproachProgressTimeout;

    internal Random ApproachTimeoutRandom { get; init; } = Random.Shared;

    internal static int SampleFreeApproachTimeoutMs(Random random)
    {
        while (true)
        {
            var milliseconds = Application.Input.NaturalMotion.SampleNormal(random, 4000, 1000);
            if (milliseconds is >= 1000 and <= 10000)
                return (int)Math.Round(milliseconds);
        }
    }

    private bool SkipExpiredFreeSelection(HuntWorld frame)
    {
        if (_nominated == Guid.Empty || _nominatedDefense) return false;
        var elapsed = _clock.GetUtcNow() - _freeTargetStartedAt;
        if (elapsed < FreeSelectionTimeout) return false;
        RecordApproachChange("timeout");
        LogFreeSelection("timeout", frame.Target.Id, elapsed);
        Exclude(_nominated);
        return true;
    }
    private FreeCandidate? FindFreeTarget(HuntWorld frame, IReadOnlyList<NearbyMonster> units, CancellationToken token,
        HuntMonsterObstacles monsterObstacles, MonsterView? view, bool excludeUnreachable = true, bool defense = false,
        IReadOnlyList<NearbyMonster>? environment = null)
    {
        var groups = units.Where(unit => frame.IsDefenseTarget(unit) || !_skipped.ContainsKey(unit.Id) &&
                (defense || !escapeEnabled || !applyPressureModel || !_race.AvoidPull(frame,unit,targetClass,retreatModel)))
            .OrderBy(unit => PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value)).ThenBy(unit => unit.Id)
            .GroupBy(unit => (Priority: frame.CombatPriority(unit),
                Rank: defense ? 0 : _monsterRanks.GetValueOrDefault(unit.Name, int.MaxValue),
                Aggressive: settings.PreferAggressiveMonster && unit.Aggressive))
            .OrderByDescending(group => group.Key.Priority).ThenBy(group => group.Key.Rank)
            .ThenByDescending(group => group.Key.Aggressive);
        foreach (var group in groups)
        {
            if (settings.SmartTargeting && !defense && group.Key.Priority == 0)
            {
                if (FindSmartTarget(frame, group, monsterObstacles, view, token, excludeUnreachable, environment:environment) is { } smart)
                    return smart;
                continue;
            }
            var retained = group.FirstOrDefault(unit => unit.Id == _nominated);
            var choice = (retained is null ? null : FindFreeCandidate(frame, [retained], token, monsterObstacles, excludeUnreachable, defense, view)) ??
                FindFreeCandidate(frame, group.Where(unit => unit.Id != _nominated).ToArray(), token, monsterObstacles, excludeUnreachable, defense, view);
            if (choice is not null) return choice;
        }
        return null;
    }

    private async Task StartFreeTargetAsync(HuntWorld frame, FreeCandidate choice, bool defense, long started,
        HuntMonsterObstacles monsterObstacles, CancellationToken token)
    {
        var position = choice.Monster.Position!.Value;
        var inStopRange = InAcquireRange(frame, position, choice.Monster.Id);
        if (choice.Route is not null && (!defense || inStopRange) &&
            CanReachFreeTargetDirectly(frame, position, monsterObstacles, token)) choice = choice with { Route = null };
        if (defense && !inStopRange && choice.Route is null && !choice.OffMeshDefense && !choice.DirectShot)
        {
            var route = FreeNavigation.PlanLocal(frame.Position, [position], projectGround: false, token, monsterObstacles)[0];
            if (route is null || monsterObstacles.Blocks(route))
            {
                if (defense) LogFreeDefenseSelectionBlocked(frame, choice.Monster.Id, position, "plan",
                    route is null ? "route_unavailable" : "route_blocked");
                if (monsterObstacles.Circles.Count == 0) Exclude(choice.Monster.Id);
                else ResetEngagement();
                return;
            }
            choice = choice with { Route = route };
        }

        if (choice.Decision?.Clearance is {Draw.Trial:true} motion)
        {
            if (defense || !CanTrialClearance || areaRecording?.Invoke()!=true ||
                !ClearanceCurrent(frame,motion,choice.Candidates) ||
                choice.Candidates!.Ids[choice.Decision.Selected]!=choice.Monster.Id ||
                _clock.GetUtcNow()<_nextClearance) return;
            _nextClearance=_clock.GetUtcNow().AddSeconds(30);
        }
        if (choice.Decision?.Cycle is {Trial:true} trial && (trial.Trial!=CanTrialCycle ||
            choice.Candidates?.Generation!=game.WorldGeneration || settingsPending?.Invoke()==true ||
            _cycleCheck?.Search.Survey!=trial.Survey || game.LastWorldVersion>=trial.Survey ||
            _clock.GetUtcNow().ToUnixTimeMilliseconds()-_cycleCheck.Search.Started is <0 or >500)) return;
        if (choice.Monster.Id != _initiatedTarget)
            RecordApproachChange(defense ? "defense" : "reselection");
        NominateFreeTarget(frame, choice, defense, started);
        await ApproachOrSelectFreeAsync(frame, choice, monsterObstacles, token).ConfigureAwait(false);
    }

    private void NominateFreeTarget(HuntWorld frame, FreeCandidate choice, bool defense, long started)
    {
        if (!defense) learning?.Nominate(frame, choice.Monster);
        if (!defense) _nextFreeCenterRetry = default;
        if (_nominated != choice.Monster.Id)
        {
            if (!defense && choice.Decision != null)
            {
                _targetChoice = choice.Decision;
                _approachCandidates=choice.Candidates;
                _targetChoiceId = choice.Monster.Id;
            }
            _blockedSelection = null;
            _pursuitVeto = null;
            var position = choice.Monster.Position!.Value;
            var inStopRange = InAcquireRange(frame, position, choice.Monster.Id) &&
                (defense || !_snap.Melee || AtMeleeRange(frame, position));
            _selectingTarget = Guid.Empty;
            _nominated = choice.Monster.Id;
            _initiatedTarget = defense ? Guid.Empty : choice.Monster.Id;
            _retainedApproach = null;
            if (collectTargets && !defense && game.WorldGeneration != Guid.Empty)
                _plannedApproach = new(game.WorldGeneration, choice.Monster.Id,
                    new(PathRecordingBuffer.Distance(frame.Position.Point, position), choice.AttackWalk,
                        choice.DirectShot, choice.Route != null) { DecisionCost = choice.DecisionCost });
            _lastProgress = _clock.GetUtcNow();
            _freeTargetStartedAt = _lastProgress;
            _freeApproachProgressTimeout = TimeSpan.FromMilliseconds(SampleFreeApproachTimeoutMs(ApproachTimeoutRandom));
            _freeSelectAttempts = 0;
            var fields = new Dictionary<string, object?>
            {
                ["targetId"] = _nominated, ["name"] = choice.Monster.Name,
                ["action"] = choice.DirectShot
                    ? _snap.Hybrid ? "mixed_direct" : _snap.UseLeftClick ? "mouse_direct" : "tab_direct"
                    : choice.Route is null && inStopRange ? "select" : "approach",
                ["petSupport"] = frame.PetCombatPriority(choice.Monster) > 0,
                ["defense"] = defense,
                ["progressTimeoutMs"] = FreeTargetProgressTimeout.TotalMilliseconds,
                ["clearsFor"] = choice.ClearsFor == Guid.Empty ? null : choice.ClearsFor,
                ["distance"] = Math.Round(PathRecordingBuffer.Distance(frame.Position.Point, position), 1),
                ["planningMs"] = _clock.GetElapsedTime(started).TotalMilliseconds
            };
            if (choice.AttackWalk is { } walk) fields["attackWalk"] = Math.Round(walk, 1);
            if (choice.Decision is { } decision)
            {
                fields["targetModel"] = decision.Model;
                fields["targetOptions"] = decision.Options.Length;
                fields["targetSuggested"] = decision.Suggested;
                fields["targetSelected"] = decision.Selected;
                fields["targetRisk"] = decision.Options[decision.Selected].Risk;
            }
            if (choice.OffMeshDefense) fields["groundFallback"] = "start_outside";
            logger.Info("hunt.free.target", fields);
        }

        _nominatedDefense = defense;
        _nominatedClearsFor = choice.ClearsFor;
    }

    private FreeCandidate? FindFreeCandidate(HuntWorld frame, NearbyMonster[] units, CancellationToken token,
        HuntMonsterObstacles monsterObstacles, bool excludeUnreachable, bool defense, MonsterView? view)
    {
        if (units.Length == 0) return null;
        if ((defense || !_snap.Melee) && (!_snap.UseLeftClick || _snap.Hybrid || view is not null))
        {
            foreach (var unit in units.OrderBy(unit => PathRecordingBuffer.Distance(frame.Position.Point, unit.Position!.Value) + Penalty(unit)))
                if (InAcquireRange(frame, unit.Position!.Value, unit.Id) &&
                    !monsterObstacles.Blocks(frame.Position.Point, unit.Position.Value) &&
                    CanPlanShot(frame, view, unit.Position.Value, token, out var mouseAvailable))
                    return new(unit, null, DirectShot: true, MouseAvailable: mouseAvailable);
        }
        var nearest = units[0];
        var nearestDirect = CanReachFreeTargetDirectly(frame, nearest.Position!.Value, monsterObstacles, token);
        if (!nearestDirect && defense && units.Any(frame.IsDefenseTarget) && FreeNavigation.IsOutsideWalkableGround(frame.Position, token) &&
            units.FirstOrDefault(unit => frame.IsDefenseTarget(unit) &&
                game.IsDirectMovementClear(frame.Position, unit.Position!.Value)) is { } attacker)
            return new(attacker, null, OffMeshDefense: true);

        FreeCandidate? best = nearestDirect ? new(nearest, null) : null;
        var bestDistance = nearestDirect ? PathRecordingBuffer.Distance(frame.Position.Point, nearest.Position!.Value) +
            Penalty(nearest) : double.PositiveInfinity;
        double Penalty(NearbyMonster unit) => defense ? 0 : monsterObstacles.PatrolPenalty(frame.Position.Point, unit.Position!.Value);
        for (var offset = nearestDirect ? 1 : 0; offset < units.Length;)
        {
            var end = Math.Min(offset + ApproachBatchSize, units.Length);
            var detours = new List<NearbyMonster>(ApproachBatchSize);
            for (; offset < end; offset++)
            {
                var unit = units[offset];
                var point = unit.Position!.Value;
                var directDistance = PathRecordingBuffer.Distance(frame.Position.Point, point);
                if (directDistance > bestDistance + RouteEndpointAllowance) break;
                if (offset != 0 && CanReachFreeTargetDirectly(frame, point, monsterObstacles, token))
                    Consider(unit, null, directDistance);
                else
                    detours.Add(unit);
            }

            if (detours.Count > 0)
            {
                var routes = FreeNavigation.PlanLocal(frame.Position, detours.Select(unit => unit.Position!.Value).ToArray(),
                    projectGround: false, token, monsterObstacles);
                for (var index = 0; index < detours.Count; index++)
                {
                    var unit = detours[index];
                    var route = routes[index];
                    if (route is not null && !monsterObstacles.Blocks(route))
                    {
                        Consider(unit, route, route.Length);
                        continue;
                    }

                    if (defense) LogFreeDefenseSelectionBlocked(frame, unit.Id, unit.Position, "plan",
                        route is null ? "route_unavailable" : "route_blocked");
                    if (excludeUnreachable && monsterObstacles.Circles.Count == 0) Skip(unit.Id);
                }
            }

            if (offset < end) break;
        }
        return best;

        void Consider(NearbyMonster unit, CoordinateRoute? route, double distance)
        {
            distance += Penalty(unit);
            if (best is not null && (distance > bestDistance ||
                distance == bestDistance && unit.Id.CompareTo(best.Monster.Id) >= 0)) return;
            best = new(unit, route);
            bestDistance = distance;
        }
    }

    private bool CanReachFreeTargetDirectly(HuntWorld frame, HuntRoutePoint position,
        HuntMonsterObstacles monsterObstacles, CancellationToken token) =>
        !monsterObstacles.Blocks(frame.Position.Point, position) && FreeNavigation.FindDirect(frame.Position, [position], token) >= 0;

    private bool AtMeleeRange(HuntWorld world, HuntRoutePoint point) =>
        PathRecordingBuffer.Distance(world.Position.Point, point) <= settings.MeleeReach;

    private async Task ApproachOrSelectFreeAsync(HuntWorld frame, FreeCandidate choice,
        HuntMonsterObstacles monsterObstacles, CancellationToken token)
    {
        var id = choice.Monster.Id;
        var position = choice.Monster.Position!.Value;
        var melee = _snap.Melee && !_nominatedDefense;
        var smart = choice.AttackWalk.HasValue && !_nominatedDefense && choice.ClearsFor == Guid.Empty;
        TimeSpan ScanInterval() => smart && _engaged == Guid.Empty && _selectedAt is null
            ? SmartScanInterval : MovingScanInterval;
        var nextScan = _clock.GetUtcNow() + (choice.OffMeshDefense ? TimeSpan.Zero : ScanInterval());
        var nextPlan = _clock.GetUtcNow() + SmartPlanInterval;
        HuntMonsters? published = null;
        HuntMonsters? compared = null;
        var comparedAt = frame.Position.Point;
        var plannedComparison = false;
        (HuntRoutePoint From, HuntRoutePoint To)? sightLine = null;
        var visible = false;
        bool Ready(HuntWorld world, HuntRoutePoint point)
        {
            if (!InAcquireRange(world, point, id)) return false;
            if (!smart || _engaged == id) return true;
            if (!melee && PathRecordingBuffer.Distance(world.Position.Point, point) > SmartRange) return false;
            if (sightLine != (world.Position.Point, point))
            {
                visible = FreeNavigation.CheckAttackSight(world.Position, point, token) == AttackSight.Clear;
                sightLine = (world.Position.Point, point);
            }
            return visible;
        }
        var latest = position;
        IReadOnlyList<NearbyMonster> nearby = [];
        var started = _clock.GetTimestamp();
        var facingScan = started;
        string? stopReason = null;
        if (!melee && choice.DirectShot)
        {
            if (SkipExpiredFreeSelection(frame)) return;
            SetState(HuntState.Acquire);
            var ready = await PrepareDirectSelectionAsync(frame, id, position, choice.MouseAvailable, token,
                TrackCandidateAsync, () => latest).ConfigureAwait(false);
            if (ready is null) return;
            await TryRequestFreeSelectionAsync(ready, id, started, token, directShot: true).ConfigureAwait(false);
            return;
        }
        var walkingDirect = choice.Route is null;
        if (choice.Route is not null || !Ready(frame, position) || melee && !AtMeleeRange(frame, position))
        {
            if (State == HuntState.Acquire && _freeSelectAttempts > 0) _lastProgress = _clock.GetUtcNow();
            SetState(HuntState.Approach);
            var moved = await WalkAsync(frame, choice.Route).ConfigureAwait(false);
            if (!choice.OffMeshDefense && walkingDirect &&
                (moved == HuntMove.Blocked || stopReason is "stalled" or "direct_path_unavailable"))
            {
                var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
                if (current.Session == frame.Session && current.Life == HuntLife.Alive &&
                    await RefreshTargetAsync(current, token).ConfigureAwait(false))
                {
                    if (!melee && _engaged != id && Ready(current, latest) &&
                        CanReachFreeTargetDirectly(current, latest, monsterObstacles, token))
                        return;
                    var detour = FreeNavigation.PlanLocal(current.Position, [latest], projectGround: false, token, monsterObstacles)[0];
                    if (detour is { Waypoints.Count: > 1 } && !monsterObstacles.Blocks(detour))
                    {
                        _lastProgress = _clock.GetUtcNow();
                        moved = await WalkAsync(current, detour, afterBlockedStraight: true).ConfigureAwait(false);
                    }
                }
            }
            if (_engaged == id)
            {
                if (!_openingRejected && stopReason is ("cast_distance" or "melee_distance"))
                    await ContinueCombatAsync(await game.ReadWorldAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);
            }
            else if (moved == HuntMove.Blocked)
            {
                if (id == _initiatedTarget) RecordApproachChange("blocked");
                Exclude(id);
            }
            return;
        }

        BeginSelection(id);
        SetState(HuntState.Acquire);
        var faced = await FaceMonsterAsync(frame, position, TrackCandidateAsync, token, () => latest).ConfigureAwait(false);
        if (faced != HuntMove.Arrived)
        {
            if (_nominatedDefense) LogFreeDefenseSelectionBlocked(frame, id, latest, "face",
                stopReason ?? "facing_not_arrived", faced);
            if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
            return;
        }

        var nowFacing = await game.ReadWorldAsync(token).ConfigureAwait(false);
        var rejected = nowFacing switch
        {
            _ when nowFacing.Session != frame.Session => "session_changed",
            { Life: not HuntLife.Alive } => "player_not_alive",
            _ when !await RefreshTargetAsync(nowFacing, token).ConfigureAwait(false) => stopReason ?? "target_unavailable",
            _ when !Ready(nowFacing, latest) => "outside_acquire_range",
            _ when !CheckTargetDrift(position, straight: true) => "target_moved",
            _ when monsterObstacles.Blocks(nowFacing.Position.Point, latest) => "route_blocked",
            _ when choice.OffMeshDefense && !CanContinueOffMeshDefense(nowFacing, latest, token) => "direct_path_unavailable",
            _ when !choice.OffMeshDefense && (latest != position || nowFacing.Position.Point != frame.Position.Point) &&
                FreeNavigation.FindDirect(nowFacing.Position, [latest], token) < 0 => "direct_path_unavailable",
            _ => null
        };
        if (rejected is not null)
        {
            if (_nominatedDefense) LogFreeDefenseSelectionBlocked(nowFacing, id, latest, "recheck", rejected);
            return;
        }
        if (SkipExpiredFreeSelection(nowFacing)) return;

        await TryRequestFreeSelectionAsync(nowFacing, id, started, token, requireAttacker: choice.OffMeshDefense)
            .ConfigureAwait(false);

        async Task<HuntMove> WalkAsync(HuntWorld start, CoordinateRoute? planned, bool afterBlockedStraight = false)
        {
            if (settings.SmoothNavigation && !_nominatedDefense && planned?.SmoothGround is not null)
                planned = FreeNavigation.RefineApproach(planned, monsterObstacles, token);
            var aim = latest;
            var route = planned ?? new(start.Position.MapId, start.Position.Point, [aim], Distance(start, aim));
            var straight = planned is null;
            var continuous = !_nominatedDefense;
            var nextTab = DateTimeOffset.MinValue;
            CoordinateRoute? replacement = null;
            var progress = start.Position.Point;
            var routeProgress = new HuntRouteProgress();
            var forecast = settings.SmoothNavigation && continuous ? new MovingHazards() : null;
            var live = monsterObstacles;
            var pursuitTrace = forecast is null ? null : planned is null
                ? FreeNavigation.OpenPursuitTrace(start.Position, aim, token) : planned.SmoothGround?.Open();
            // Steering and target validation run sequentially on the walk. Keep the
            // same resident surface for a direct leg and every subsequent aim update.
            if (straight && pursuitTrace is { } trace)
                route = route with { SmoothGround = new(() => trace, live, AllowReplan: false) };
            var surface = route.SmoothGround;
            forecast?.Observe(start, live, out _);
            stopReason = null;
            var moved = await FollowFreeRouteAsync(start, route, async (current, cancellation) =>
            {
                var now = _clock.GetUtcNow();
                if (Distance(current, progress) >= .5)
                {
                    progress = current.Position.Point;
                    _lastProgress = now;
                }
                if (now - _lastProgress >= FreeTargetProgressTimeout)
                {
                    stopReason = "stalled";
                    return false;
                }
                if (continuous && _engaged != id && SkipExpiredFreeSelection(current)) return false;
                var selectionReadyToCheck = continuous && _selectedAt is { } pressed &&
                    (IsSelectedFreeCandidate(current, id) || now - pressed >= InputWait);
                var canTryTab = continuous && _engaged != id && _selectedAt is null && now >= nextTab &&
                    Ready(current, latest) && (current.ForwardYaw is null || FacingFreeCandidate(current, latest));
                var nearUnconfirmed = melee && _engaged != id && AtMeleeRange(current, latest);
                if (now >= nextScan || selectionReadyToCheck || canTryTab || nearUnconfirmed)
                {
                    if (!await RefreshTargetAsync(current, cancellation).ConfigureAwait(false)) return false;
                    if (!melee && _engaged != id && _selectedAt is null &&
                        Ready(current, latest) && !monsterObstacles.Blocks(current.Position.Point, latest) &&
                        CanPlanShot(current, await SelectionViewAsync(current, cancellation).ConfigureAwait(false),
                            latest, cancellation, out _))
                    {
                        // Stop the approach before turning for Tab or aiming the mouse.
                        BeginSelection(id);
                        stopReason = "shot_available";
                        return false;
                    }
                    live = monsterObstacles;
                    var predict = forecast is not null && _engaged == Guid.Empty && current.PlayerInCombat == false;
                    if (predict) live = forecast!.Observe(current, live, out _);
                    if (smart && _engaged == Guid.Empty && _selectedAt is null && _selectingTarget == Guid.Empty &&
                        (!ReferenceEquals(compared, published) || comparedAt != current.Position.Point ||
                            !plannedComparison && now >= nextPlan) &&
                        nearby.FirstOrDefault(unit => unit.Id == id) is { } original && current.CombatPriority(original) == 0)
                    {
                        compared = published;
                        comparedAt = current.Position.Point;
                        var plan = now >= nextPlan;
                        plannedComparison = plan;
                        if (plan) nextPlan = now + SmartPlanInterval;
                        var comparing = _clock.GetTimestamp();
                        if (await BetterTargetAsync(current, original, nearby, monsterObstacles,
                            straight ? [latest] : routeProgress.Points, straight ? 0 : routeProgress.NextPoint,
                            plan, cancellation, published?.SurveyIssue == null).ConfigureAwait(false) is { } better)
                        {
                            if (predict && TrySwitchMoving(current, better, comparing)) return true;
                            _lastSmartChange = (current.Session, original.Id, better.Monster.Id, _clock.GetTimestamp());
                            stopReason = "faster_attack";
                            return false;
                        }
                    }
                    var inRange = Ready(current, latest);
                    if (choice.OffMeshDefense)
                    {
                        if (inRange) return false;
                        if (CanContinueOffMeshDefense(current, aim, cancellation)) return CheckTargetDrift(aim, straight: true);
                        stopReason = "direct_path_unavailable";
                        return false;
                    }
                    if (predict)
                    {
                        var nextPoint = straight || routeProgress.NextPoint >= routeProgress.Points.Count
                            ? latest : routeProgress.Points[routeProgress.NextPoint];
                        if (forecast!.Intercepts(current.Position.Point, nextPoint) || live.CoversDanger(latest))
                        {
                            stopReason = "moving_hazard";
                            return false;
                        }
                    }
                    var canCutDetour = !straight && continuous && (!afterBlockedStraight || routeProgress.PassedFirstWaypoint);
                    var needsNewAim = straight && continuous && PathRecordingBuffer.Distance(aim, latest) >= .5;
                    var direct = (canCutDetour || needsNewAim || inRange && (_engaged != id || !straight)) &&
                        (pursuitTrace is null ? CanReachFreeTargetDirectly(current, latest, live, cancellation) :
                            !live.Blocks(current.Position.Point, latest) &&
                            pursuitTrace(current.Position.Point, latest) is { } hit && Math.Abs(hit.End.Z - latest.Z) <= 1);
                    if (direct && (canCutDetour || needsNewAim))
                    {
                        aim = latest;
                        straight = true;
                        replacement = DirectLeg(current, aim);
                    }
                    else if (routeProgress.Blocks(current, live))
                    {
                        stopReason = "aggressive_group_blocked_route";
                        return false;
                    }
                    if (straight && !direct && (needsNewAim || inRange && _engaged != id))
                    {
                        stopReason = "direct_path_unavailable";
                        return false;
                    }
                    if (!continuous) return !(inRange && direct) && CheckTargetDrift(aim, straight);
                    if (!straight && !CheckTargetDrift(aim, straight: false)) return false;
                    if (selectionReadyToCheck)
                    {
                        await TryFinishSelectionAsync(current, nearby, cancellation, monsterObstacles, deferCombat: true)
                            .ConfigureAwait(false);
                        if (_nominated != id) return false;
                    }
                    if (direct && inRange && _engaged != id && _selectedAt is null && now >= nextTab)
                    {
                        BeginSelection(id);
                        if (!melee && current.ForwardYaw is null)
                        {
                            stopReason = "in_range";
                            return false;
                        }
                        if (FacingFreeCandidate(current, latest))
                        {
                            var allowRetryJitter = !_nominatedDefense && (!_snap.UseLeftClick || _hybridTab);
                            await TryRequestFreeSelectionAsync(current, id, started, cancellation).ConfigureAwait(false);
                            // A sent Tab already has its own deadline. Pace only attempts that did not send.
                            nextTab = now + (allowRetryJitter && _selectedAt is null ? InputTiming.TabRetry() : InputWait);
                            if (_nominated != id && _pausedPursuits.ContainsKey(id))
                            {
                                stopReason = "selection_paused";
                                return false;
                            }
                        }
                    }
                }
                if (_engaged != id)
                {
                    // Keep steering through Tab confirmation and retries, but never run past the target.
                    if (!melee || !AtMeleeRange(current, latest) || !Ready(current, latest)) return true;
                    stopReason = "melee_selection";
                    return false;
                }
                if (!IsSelectedFreeCandidate(current, id) || !_engagedDefense && OutsideArea(current))
                {
                    stopReason = "target_invalid";
                    return false;
                }
                if (melee)
                {
                    if (current.TargetDistance is not { } distance) return false;
                    if (distance > settings.MeleeReach) return true;
                    stopReason = "melee_distance";
                    if (_skills.HasSinisterStrike && !_skills.HasPendingAction)
                        await TryWalkingStrikeAsync(current, await game.ReadAsync(cancellation).ConfigureAwait(false), cancellation).ConfigureAwait(false);
                    return false;
                }
                stopReason = await CheckFreeSkillApproachAsync(current, cancellation).ConfigureAwait(false);
                return stopReason is null;
            }, token, !continuous && planned is { ThroughDoor: false } ? settings.TargetAcquireDistance : null,
                refreshRoute: continuous ? ReplaceRoute : null, routeProgress: routeProgress,
                chaseStartAngle: () => straight ? settings.ChaseStartAngle : null, liveObstacles: () => live,
                preciseProgressTimeout: _nominatedDefense ? null : _freeApproachProgressTimeout).ConfigureAwait(false);

            walkingDirect = straight;
            if (moved == HuntMove.Arrived)
            {
                var arrived = await game.ReadWorldAsync(token).ConfigureAwait(false);
                if (arrived.Session == frame.Session && arrived.Life == HuntLife.Alive && Distance(arrived, progress) >= .5)
                    _lastProgress = _clock.GetUtcNow();
            }
            logger.Info("hunt.free.approach", new Dictionary<string, object?>
            {
                ["targetId"] = id, ["result"] = moved.ToString(), ["waypoints"] = route.Waypoints.Count,
                ["movement"] = planned is null ? "straight" : "planned",
                ["straightAfterDetour"] = planned is not null && straight,
                ["reason"] = stopReason, ["elapsedMs"] = _clock.GetElapsedTime(started).TotalMilliseconds
            });
            return moved;

            CoordinateRoute DirectLeg(HuntWorld current, HuntRoutePoint goal) =>
                new(current.Position.MapId, current.Position.Point, [goal], Distance(current, goal))
                {
                    SmoothGround = surface
                };

            bool TrySwitchMoving(HuntWorld current, FreeCandidate better, long comparing)
            {
                // A change of nomination is not a target lock. Keep all selection,
                // defensive and shot checks on the next published observation.
                if (current.ForwardYaw is null || better.DirectShot || better.OffMeshDefense ||
                    better.ClearsFor != Guid.Empty || better.Monster.Position is not { } goal ||
                    surface is null || pursuitTrace is null || !route.CanReplanGround ||
                    better.Route is { CanReplanGround: false } || live.BlocksTarget(better.Monster.Id, goal) ||
                    HasHigherCombatPriority(current, better.Monster, nearby)) return false;
                var next = better.Route ?? DirectLeg(current, goal);
                if (next.Waypoints.Count == 0 || next.MapId != current.Position.MapId ||
                    next.SmoothGround is not { } ground || live.Blocks(next) ||
                    forecast!.Intercepts(current.Position.Point, next.Waypoints[0])) return false;
                var verify = better.Route is null ? pursuitTrace : ground.Open();
                var from = current.Position.Point;
                foreach (var point in next.Waypoints)
                {
                    if (verify(from, point) is not { } hit || Math.Abs(hit.End.Z - point.Z) > 1 ||
                        live.Blocks(from, hit.End)) return false;
                    from = hit.End;
                }
                Guid? trial = null;
                if (CanVetoSwitch && published is { SurveyIssue: null, Publication: > 0 } &&
                    current.PlayerHealth is { Current: > 0, Maximum: > 0 } hp && hp.Current >= .6 * hp.Maximum &&
                    !current.Target.Defending && !current.LocalPets.Any(pet => pet.InCombat) &&
                    !nearby.Any(current.IsDefenseTarget) && !live.CoversDanger(latest) &&
                    !live.Blocks(current.Position.Point, latest) &&
                    !forecast.Intercepts(current.Position.Point, latest) &&
                    better.PreviousWalk is double remaining && better.DecisionCost is double cost &&
                    better.AttackWalk is double alternative && remaining - alternative <= SmartReverseGain &&
                    RetainedApproach.ShouldKeep(switchRiskModel!, targetClass, current.Position.MapId, remaining, cost))
                {
                    if (_retainedApproach is { Costs.ModelVeto: true } earlier &&
                        earlier.Generation == game.WorldGeneration && earlier.Target == id) return true;
                    if (switchTrial && areaRecording?.Invoke() == true && _clock.GetUtcNow() >= _nextSwitchTrial)
                    {
                        trial = SwitchTrialId();
                        _nextSwitchTrial = _clock.GetUtcNow().AddSeconds(30);
                    }
                    if (!switchTrial || trial is { } draw && CycleDecision.Switch(draw))
                    {
                        _retainedApproach = new(game.WorldGeneration, id,
                            new(remaining, alternative) { DecisionCost = cost, ModelVeto = true }, true, trial);
                        logger.Info("hunt.smart.switch_veto", new Dictionary<string, object?>
                        {
                            ["model"] = switchRiskModel!.Revision, ["remaining"] = remaining, ["cost"] = cost
                        });
                        return true;
                    }
                }
                var previous = id;
                _lastSmartChange = (current.Session, previous, better.Monster.Id, _clock.GetTimestamp());
                choice = better;
                id = better.Monster.Id;
                aim = latest = goal;
                surface = ground;
                pursuitTrace = verify;
                straight = better.Route is null;
                replacement = next;
                sightLine = null;
                RecordApproachChange("movingSwitch", better.PreviousWalk, published?.SurveyIssue == null, trial);
                NominateFreeTarget(current, better, false, comparing);
                logger.Info("hunt.free.moving_switch", new Dictionary<string, object?>
                {
                    ["previousTarget"] = previous, ["targetId"] = id, ["waypoints"] = next.Waypoints.Count,
                    ["straight"] = straight
                });
                return true;
            }

            CoordinateRoute? ReplaceRoute(RoutePosition current, bool atEnd, CancellationToken cancellation)
            {
                var updated = replacement;
                replacement = null;
                return updated;
            }
        }

        async Task<bool> TrackCandidateAsync(HuntWorld current, CancellationToken cancellation)
        {
            if (_clock.GetUtcNow() < nextScan && _clock.GetElapsedTime(facingScan) < FacingScanInterval) return true;
            if (!await RefreshTargetAsync(current, cancellation).ConfigureAwait(false)) return false;
            facingScan = _clock.GetTimestamp();
            return CheckTargetDrift(position, straight: true);
        }

        bool CheckTargetDrift(HuntRoutePoint aim, bool straight)
        {
            var drift = RouteFollower.Distance(aim, latest);
            if (straight ? drift < TargetDriftLimit : drift <= ApproachRouteDriftLimit) return true;
            stopReason = "target_moved";
            return false;
        }

        async Task<bool> RefreshTargetAsync(HuntWorld current, CancellationToken cancellation)
        {
            nextScan = _clock.GetUtcNow() + ScanInterval();
            if (current.Session != frame.Session || current.Position.MapId != frame.Position.MapId)
            {
                stopReason = "session_changed";
                return false;
            }
            var snapshot = await game.ReadMonstersInSessionAsync(current.Session, cancellation).ConfigureAwait(false);
            if (snapshot is null || snapshot.Session != current.Session)
            {
                stopReason = "session_changed";
                return false;
            }
            var target = snapshot.Units.FirstOrDefault(unit => unit.Id == id);
            if (target is not null && IsSelectable(current, target, allowBelowLevel: choice.ClearsFor != Guid.Empty) &&
                (!_nominatedDefense || (choice.OffMeshDefense ? current.IsDefenseTarget(target) : IsPriorityCombatTarget(current, target))))
            {
                if (!_nominatedDefense)
                {
                    monsterObstacles = MonsterObstacles(current, snapshot.Units);
                    if (_engaged == id && !OpeningStillSafe(current, snapshot.Units, monsterObstacles, approaching: true))
                    {
                        stopReason = "opening_cancelled";
                        return false;
                    }
                    if (monsterObstacles.BlocksTarget(id, target.Position))
                    {
                        stopReason = monsterObstacles.CoversDanger(target.Position!.Value)
                            ? "dangerous_monster_nearby" : "aggressive_group";
                        return false;
                    }
                }
                published = snapshot;
                nearby = snapshot.Units;
                if (!_nominatedDefense && !MatchesLowAggressorPriority(current, target, choice.ClearsFor, nearby, monsterObstacles))
                {
                    stopReason = "low_aggressor_priority_changed";
                    return false;
                }
                if (HasHigherCombatPriority(current, target, nearby))
                {
                    stopReason = "defense_priority";
                    return false;
                }
                latest = target.Position!.Value;
                return true;
            }
            else
                stopReason = "target_unavailable";
            return false;
        }
    }

    private bool CanContinueOffMeshDefense(HuntWorld frame, HuntRoutePoint target, CancellationToken token) =>
        game.IsDirectMovementClear(frame.Position, target) &&
        (FreeNavigation.IsOutsideWalkableGround(frame.Position, token) || FreeNavigation.FindDirect(frame.Position, [target], token) >= 0);

    private async Task TryRequestFreeSelectionAsync(HuntWorld frame, Guid target, long started, CancellationToken token,
        bool requireAttacker = false, bool directShot = false)
    {
        if (Limited && !_nominatedDefense)
        {
            var survey = await ReadNearbySnapshotAsync(frame, token).ConfigureAwait(false);
            if (survey?.Session != frame.Session ||
                survey.Units.FirstOrDefault(unit => unit.Id == target)?.Position is not { } position ||
                !InsideHuntArea(frame, position) || frame.Target.Id == target && OutsideArea(frame)) return;
        }
        _straightShotTarget = Guid.Empty;
        if (IsSelectedFreeCandidate(frame, target))
        {
            _blockedSelection = null;
            if (directShot) _straightShotTarget = target;
            _selectedAt = _clock.GetUtcNow();
            return;
        }
        // Only pace a repeatedly vetoed fallback. New targets, defense and
        // existing selection confirmations continue on every normal tick.
        if (_blockedSelection is { LastVeto: { } last } pending && pending.Session == frame.Session &&
            pending.Id == target && CanDeferSelection(target) && _clock.GetElapsedTime(last) < pending.Retry)
            return;
        HuntSelectionVeto? blocked = null;
        if (!await SelectEnemyAsync(frame, token,
            selectionReach: _nominatedDefense && !requireAttacker ? null : settings.TargetAcquireDistance,
            requireAttacker: requireAttacker, directShot: directShot, onSelectionBlocked: veto => blocked = veto).ConfigureAwait(false))
        {
            if (blocked?.RetryAfterUpdate is { } unit && unit.Id == target && IsUncommittedPursuit(target))
                NotePursuitVeto(unit);
            else _pursuitVeto = null;
            if (blocked.HasValue && CanDeferSelection(target))
                NoteBlockedSelection(frame, target);
            else _blockedSelection = null;
            LogFreeSelection("input_rejected", frame.Target.Id, _clock.GetElapsedTime(started));
            if (_pausedPursuits.ContainsKey(target) && IsUncommittedPursuit(target))
                ResetEngagement();
            return;
        }
        _blockedSelection = null;
        _selectionDeferred.Remove(target);
        _pursuitVeto = null;
        _pausedPursuits.Remove(target);

        if (directShot) _straightShotTarget = target;
        _freeSelectAttempts++;
        _selectedAt = _clock.GetUtcNow();
        LogFreeSelection("sent", frame.Target.Id, _clock.GetElapsedTime(started));
    }

    private bool CombatSelectionEnabled => settings.SmartTargeting &&
        actions?.Behavior.Current.Profile.Combat is { Enabled: true, Targeting: true };

    private bool IsUncommittedPursuit(Guid target) => _nominated == target && !_nominatedDefense &&
        _nominatedClearsFor == Guid.Empty && _engaged == Guid.Empty && _selectedAt is null &&
        _freeSelectAttempts == 0;

    private bool CanDeferSelection(Guid target) => IsUncommittedPursuit(target) && CombatSelectionEnabled;

    private void NotePursuitVeto(NearbyMonster unit)
    {
        var now = _clock.GetTimestamp();
        if (_pursuitVeto is not { } previous || !ReferenceEquals(previous.Unit, unit))
        {
            _pursuitVeto = (unit, now, 1);
            return;
        }
        var count = previous.Count + 1;
        var elapsed = _clock.GetElapsedTime(previous.Started, now);
        if (count < 3 || elapsed < TimeSpan.FromSeconds(2))
        {
            _pursuitVeto = (unit, previous.Started, count);
            return;
        }
        _pausedPursuits[unit.Id] = unit;
        _pursuitVeto = null;
        logger.Info("hunt.free.pursuit_paused", new Dictionary<string, object?>
        {
            ["targetId"] = unit.Id, ["attempt"] = count, ["elapsedMs"] = elapsed.TotalMilliseconds
        });
    }

    private void ReconcilePursuits(HuntWorld frame, HuntMonsters survey)
    {
        var scope = (frame.Session, game.WorldGeneration);
        if (_pursuitScope != scope)
        {
            _pursuitScope = scope;
            _pausedPursuits.Clear();
            _pursuitVeto = null;
            _selectionDeferred.Clear();
            _blockedSelection = null;
        }
        if (_pursuitVeto is { } pending && !survey.RetainsSelectionVeto(pending.Unit))
            _pursuitVeto = null;
        foreach (var (id, unit) in _pausedPursuits)
        {
            if (!IsSelectedFreeCandidate(frame, id) && survey.RetainsSelectionVeto(unit)) continue;
            _pausedPursuits.Remove(id);
            _selectionDeferred.Remove(id);
            if (_blockedSelection?.Id == id) _blockedSelection = null;
        }
    }

    private bool HasDeferredSelections(HuntWorld frame)
    {
        if (_selectionScope != frame.Session || !CombatSelectionEnabled)
        {
            _selectionScope = frame.Session;
            _selectionDeferred.Clear();
            _blockedSelection = null;
        }
        if (_selectionDeferred.Count == 0) return false;
        // A reachable replacement may be more than five seconds away. Don't
        // reverse a live approach for the same unverified unit halfway there.
        // The original remains a fallback when no alternative is reachable.
        var now = _clock.GetTimestamp();
        var approaching = _nominated != Guid.Empty && CanDeferSelection(_nominated);
        foreach (var pair in _selectionDeferred)
        {
            var limit = approaching && pair.Key != _nominated ? ReplacementSelectionDeferral : SelectionDeferral;
            if (_clock.GetElapsedTime(pair.Value, now) >= limit) _selectionDeferred.Remove(pair.Key);
        }
        return _selectionDeferred.Count != 0;
    }

    private void NoteBlockedSelection(HuntWorld frame, Guid id)
    {
        var deferred = HasDeferredSelections(frame) && _selectionDeferred.ContainsKey(id);
        var now = _clock.GetTimestamp();
        if (_blockedSelection is not { } pending || pending.Session != frame.Session || pending.Id != id)
        {
            _blockedSelection = (frame.Session, id, now, null, default);
            return;
        }
        var elapsed = _clock.GetElapsedTime(pending.Started, now);
        if (elapsed < TimeSpan.FromSeconds(2)) return;
        var retry = InputTiming.SelectionVetoRetry();
        _blockedSelection = (frame.Session, id, pending.Started, now, retry);
        if (deferred) return;
        _selectionDeferred[id] = now;
        logger.Info("hunt.smart.selection_deferred", new Dictionary<string, object?>
        {
            ["targetId"] = id, ["elapsedMs"] = elapsed.TotalMilliseconds, ["deferMs"] = SelectionDeferral.TotalMilliseconds,
            ["approachLimitMs"] = ReplacementSelectionDeferral.TotalMilliseconds,
            ["retryMs"] = retry.TotalMilliseconds
        });
    }

    private static bool IsSelectedFreeCandidate(HuntWorld frame, Guid target) =>
        frame.Target.Id == target && frame.Target is { Eligible: true, Health: > 0 };

    private void FinishFreeSelectionAttempt(HuntWorld frame, DateTimeOffset pressed)
    {
        LogFreeSelection(frame.Target.Id == Guid.Empty ? "no_target" :
            frame.Target.Id == _nominated ? "target_invalid" : "wrong_target", frame.Target.Id, _clock.GetUtcNow() - pressed);
        if (_nominatedDefense && _freeSelectAttempts >= DefenseSelectAttemptLimit) Exclude(_nominated);
    }

    private void LogFreeSelection(string result, Guid selected, TimeSpan elapsed)
    {
        logger.Info("hunt.free.select", new Dictionary<string, object?>
        {
            ["targetId"] = _nominated, ["selectedId"] = selected, ["attempt"] = _freeSelectAttempts,
            ["result"] = result, ["elapsedMs"] = elapsed.TotalMilliseconds
        });
    }

    private async Task<HuntWorld?> PrepareDirectSelectionAsync(HuntWorld frame, Guid id,
        HuntRoutePoint position, bool mouseAvailable, CancellationToken token,
        Func<HuntWorld, CancellationToken, Task<bool>> track, Func<HuntRoutePoint> currentAim)
    {
        BeginSelection(id);
        if (_snap.Hybrid && !mouseAvailable) _hybridTab = true;
        if ((_snap.UseLeftClick && !_hybridTab) || IsSelectedFreeCandidate(frame, id)) return frame;
        var faced = await FaceMonsterAsync(frame, position,
            (current, ct) => Valid(current) ? track(current, ct) : Task.FromResult(false), token, currentAim).ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived) return null;
        var now = await game.ReadWorldAsync(token).ConfigureAwait(false);
        return Valid(now) ? now : null;

        bool Valid(HuntWorld current) => current.Session == frame.Session && current.Life == HuntLife.Alive &&
            (current.Target.Id == frame.Target.Id || IsSelectedFreeCandidate(current, id));
    }

    private Guid _selectingTarget;

    private bool _hybridTab;

    private void BeginSelection(Guid id)
    {
        if (_selectingTarget == id) return;
        _selectingTarget = id;
        _hybridTab = _snap.Hybrid && !_snap.ChooseMouse(Random.Shared.Next(100), MousePreference);
    }

    private decimal AcquisitionLimit(Guid id) =>
        settings.TargetAcquireDistance + (id != Guid.Empty && id == _selectingTarget ? 5m : 0m);

    private bool InAcquireRange(HuntWorld frame, HuntRoutePoint point, Guid id = default)
    {
        if (PathRecordingBuffer.Distance(frame.Position.Point, point) <= (double)AcquisitionLimit(id)) return true;
        if (id == _selectingTarget) _selectingTarget = Guid.Empty;
        return false;
    }

    private static double TargetBearing(HuntRoutePoint from, HuntRoutePoint point) =>
        Math.Atan2((double)(point.Y - from.Y), (double)(point.X - from.X)) * 180 / Math.PI;

    private static bool FacingFreeCandidate(HuntWorld frame, HuntRoutePoint point, double tolerance = RouteFollower.PreLockYawTolerance) =>
        frame.ForwardYaw is { } yaw && Math.Abs(RouteFollower.ShortestYaw(TargetBearing(frame.Position.Point, point) - yaw)) <= tolerance;

    private static double Distance(HuntWorld frame, HuntRoutePoint point) => RouteFollower.Distance(frame.Position.Point, point);

    private async Task<HuntMonsters?> ReadNearbySnapshotAsync(HuntWorld frame, CancellationToken token, bool planning = false)
    {
        var snapshot = planning ? await game.ReadMonstersAsync(token).ConfigureAwait(false)
            : await game.ReadMonstersInSessionAsync(frame.Session, token).ConfigureAwait(false);
        return ObserveNearby(frame, snapshot);
    }

    private async ValueTask<(bool Pending, HuntMonsters? Survey)> PollNearbyAsync(HuntWorld frame, CancellationToken token)
    {
        if (game is not ITravelSurveySource source)
            return (false, await ReadNearbySnapshotAsync(frame, token).ConfigureAwait(false));
        var result = await source.PollTravelSurveyAsync(frame, token).ConfigureAwait(false);
        return result.Pending ? result : (false, ObserveNearby(frame, result.Survey));
    }

    private HuntMonsters? ObserveNearby(HuntWorld frame, HuntMonsters? snapshot)
    {
        var now = _clock.GetUtcNow();
        foreach (var id in _skipped.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
            _skipped.Remove(id);
        if (snapshot?.Session == frame.Session)
        {
            ReconcilePursuits(frame, snapshot);
            _trailMemory?.Observe(frame,snapshot,game.WorldGeneration,_clock.GetUtcNow(),_monsterAvoidance,false);
            learning?.Survey(frame, snapshot.Units);
            if (_clearedLowAggressor != Guid.Empty && !snapshot.Units.Any(unit => unit.Id == _clearedLowAggressor))
                _clearedLowAggressor = Guid.Empty;
            ReportPetCandidate(frame, snapshot.Units);
        }
        return snapshot;
    }

    private void ReportPetCandidate(HuntWorld frame, IReadOnlyList<NearbyMonster> units)
    {
        if (frame.LocalPets.Count == 0)
        {
            _reportedPetCandidate = null;
            return;
        }

        var target = units.Where(unit => frame.PetCombatPriority(unit) > 0).MaxBy(frame.PetCombatPriority);
        var id = target?.Id ?? frame.LocalPets.FirstOrDefault(pet => pet.InCombat)?.Target ?? Guid.Empty;
        if (target is null && !frame.LocalPets.Any(pet => pet.InCombat))
        {
            _reportedPetCandidate = null;
            return;
        }
        var result = target switch
        {
            null => id == Guid.Empty ? "no_target" : "not_in_nearby_units",
            _ when target.Position is null => "position_unavailable",
            _ when frame.IsDefenseTarget(target) => "defense",
            _ when IsFreeHunt && !settings.FreeHunt.Allows(frame.PlayerLevel, target.Level) => "level_out_of_range",
            _ when _excludedNames.Contains(target.Name) => "name_filtered",
            _ when _skipped.ContainsKey(target.Id) => "temporarily_excluded",
            _ => IsSelectable(frame, target) ? "eligible" : "outside_hunt_area"
        };
        if (_reportedPetCandidate == (id, result)) return;
        _reportedPetCandidate = (id, result);
        logger.Info("hunt.pet.candidate", new Dictionary<string, object?>
        {
            ["targetId"] = id, ["name"] = target?.Name, ["playerLevel"] = frame.PlayerLevel,
            ["targetLevel"] = target?.Level, ["state"] = State.ToString(), ["result"] = result
        });
    }

    private void Skip(Guid target) => _skipped[target] = _clock.GetUtcNow().AddSeconds(settings.StalledTargetExclusionSeconds);

    private async Task ExploreAsync(HuntWorld frame, HuntMonsterObstacles monsterObstacles, CancellationToken token)
    {
        SetState(HuntState.Explore);
        if (_clock.GetUtcNow() < _nextExploration) return;
        var origin = ExplorationCell(frame.Position.Point);
        RememberExploration(origin);
        var destinations = (from distance in new[] { 1, 2, 3 }
            from direction in ExplorationDirections
            let cell = (X: origin.X + distance * direction.X, Y: origin.Y + distance * direction.Y)
            where !_recentExploration.Contains(cell)
            select new HuntRoutePoint((cell.X + .5m) * ExplorationCellSize, (cell.Y + .5m) * ExplorationCellSize,
                frame.Position.Point.Z)).ToArray();
        monsterObstacles = WithBlocks(monsterObstacles);
        var options = FreeNavigation.PlanLocal(frame.Position, destinations, projectGround: true, token, monsterObstacles);
        var nextScan = game is ITravelSurveySource ? DateTimeOffset.MinValue : _clock.GetUtcNow() + MovingScanInterval;
        HuntRouteProgress? routeProgress = null;
        var route = options.OfType<CoordinateRoute>()
            .Where(option => option.Waypoints.Count != 0 && option.Length >= 10 && !monsterObstacles.Blocks(option))
            .MinBy(option => (monsterObstacles.Patrols.Count == 0 ? (0, 0) :
                    DangerExit.Risk(option.Start, option.Waypoints, 0, monsterObstacles),
                option.Length + monsterObstacles.PatrolPenalty(option.Start, option.Waypoints[^1]) +
                    (option.AtFootOfSlope ? 0 : 8)));
        if (route is null)
        {
            _nextExploration = _clock.GetUtcNow() + ExplorationRetry;
            if (_recentExploration.Count > 1) _recentExploration.Dequeue();
            if (_blocks.CoolingDown(frame.Position.Point, _clock.GetUtcNow())) return;
            if (_escape is null && await TryRecoverNavigationAsync(frame, null, KeepExploringAsync, token)
                    .ConfigureAwait(false) != HuntMove.Blocked) return;
            if (!frame.PlayerCastingOrChanneling && !frame.Target.Defending &&
                FreeNavigation.IsOutsideWalkableGround(frame.Position, token))
                await EscapeGroundAsync(frame, null, monsterObstacles, token).ConfigureAwait(false);
            return;
        }

        if (settings.SmoothNavigation && route.SmoothGround is not null)
            route = FreeNavigation.RefineApproach(route, monsterObstacles, token);
        LogEscapeRoute(route);
        routeProgress = new(WithBlocks);
        var result = await FollowFreeRouteAsync(frame, route, KeepExploringAsync, token, routeProgress: routeProgress, navigationReach: settings.NavigationReach).ConfigureAwait(false);
        if (result == HuntMove.Arrived)
        {
            _blocks.Arrived(route.Waypoints[^1]);
            if (_escape is not null) ResetEscape("exploration_arrived");
        }
        if (result is HuntMove.Arrived or HuntMove.Blocked)
            RememberExploration(ExplorationCell(route.Waypoints[^1]));
        if (result == HuntMove.Blocked)
        {
            routeProgress = null;
            await TryRecoverNavigationAsync(frame, route.Waypoints[^1], KeepExploringAsync, token).ConfigureAwait(false);
        }

        async Task<bool> KeepExploringAsync(HuntWorld next, CancellationToken cancellation)
        {
            if (PauseTravelForPet(next)) return false;
            if (_clock.GetUtcNow() < nextScan) return true;
            var (pending, snapshot) = await PollNearbyAsync(next, cancellation).ConfigureAwait(false);
            if (pending) return true;
            if (game is not ITravelSurveySource) nextScan = _clock.GetUtcNow() + MovingScanInterval;
            if (snapshot?.Session != next.Session) return false;
            var obstacles = MonsterObstacles(next, snapshot.Units);
            var verified = snapshot.Units;
            return !HasPriorityCombatTarget(next, verified, obstacles) &&
                routeProgress?.Blocks(next, obstacles) != true && !SelectFreeHuntCandidates(next, verified, obstacles).Any();
        }
    }

    private static (decimal X, decimal Y) ExplorationCell(HuntRoutePoint point) =>
        (decimal.Floor(point.X / ExplorationCellSize), decimal.Floor(point.Y / ExplorationCellSize));

    private void RememberExploration((decimal X, decimal Y) cell)
    {
        if (_recentExploration.Contains(cell)) return;
        _recentExploration.Enqueue(cell);
        if (_recentExploration.Count > RecentExplorationLimit) _recentExploration.Dequeue();
    }

    private async Task FollowLockedTargetAsync(HuntWorld frame, HuntRoutePoint position, float range, CancellationToken token)
    {
        if (combatReposition && _lastCombatEnemy == frame.Target.Id && _lastCombatSurvey?.Session == frame.Session &&
            (_clock.GetUtcNow() < _holdExitUntil || _clock.GetUtcNow() - _combatSurveyAt <= TimeSpan.FromSeconds(2) &&
                _lastCombatHazards?.BlocksDanger(frame.Position.Point,position) == true))
        {
            SetState(HuntState.Fight);
            // The exit hold prevents walking back into danger. Face the pursuer in place
            // while it closes, using combat tolerance instead of a precision route turn.
            if (_clock.GetUtcNow() < _holdExitUntil && CanFacePursuer(frame) &&
                !FacingFreeCandidate(frame, position, (double)settings.CombatYawTolerance))
            {
                var result = await FaceLockedMonsterAsync(frame, position,
                    (next, _) => Task.FromResult(CanFacePursuer(next)), token).ConfigureAwait(false);
                if (result == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
            }
            return;

            bool CanFacePursuer(HuntWorld next) =>
                next.Session == frame.Session && next.Life == HuntLife.Alive &&
                !next.PlayerCastingOrChanneling && next.OnTaxi != true &&
                next.Target.Id == frame.Target.Id && next.Target is
                    { Eligible: true, Health: > 0, BlockedByClaim: false, Defending: true, Position: { } aim } &&
                Math.Abs(RouteFollower.ShortestYaw(TargetBearing(next.Position.Point, aim) -
                    TargetBearing(next.Position.Point, position))) <= (double)settings.CombatYawTolerance;
        }
        if (navigation is not { } planner) return;
        var target = frame.Target.Id;
        var latestPosition = position;
        HuntRouteProgress? activeRoute = null;
        string? reason = null;
        var replans = 0;
        var straightShot = StraightShot;
        var direct = (straightShot || IsFreeHunt) && (!Limited || _lastAttackSight != AttackSight.Blocked)
            ? await MoveStraightToLockedTargetAsync(frame, KeepApproachingAsync, token, requireDirectPath: !straightShot, predictHeading: true).ConfigureAwait(false)
            : null;
        if (direct is not (null or HuntMove.Blocked) || reason is not null)
        {
            LogApproach(direct ?? HuntMove.Interrupted, direct);
            return;
        }
        if (straightShot || direct == HuntMove.Blocked)
        {
            _straightShotTarget = Guid.Empty;
            var current = await ReadLockedApproachWorldAsync(frame, token).ConfigureAwait(false);
            if (current is null)
            {
                LogApproach(HuntMove.Blocked, direct);
                return;
            }
            frame = current;
            position = current.Target.Position!.Value;
            latestPosition = position;
        }

        var plannedPosition = position;
        var nextReplan = _clock.GetUtcNow() + MovingScanInterval;
        var monsterObstacles = await ReadMovementMonsterObstaclesAsync(frame, token).ConfigureAwait(false);
        if (monsterObstacles is null) return;
        if (monsterObstacles.CoversDanger(position))
        {
            ResetEngagement();
            return;
        }
        if (await TryLeaveDangerCircleAsync(frame, monsterObstacles, token).ConfigureAwait(false)) return;
        var route = PlanApproach(frame.Position, position, token);
        if (settings.SmoothNavigation && route?.SmoothGround is not null)
            route = planner.RefineApproach(route, monsterObstacles, token);
        SetState(HuntState.Approach);
        activeRoute = new HuntRouteProgress();
        var keepMoving = GuardMovementAgainstMonsterGroups(frame, KeepApproachingAsync, (next, observed) =>
        {
            monsterObstacles = observed;
            if (next.Target.Position is { } aim && !observed.CoversDanger(aim) && !activeRoute.Blocks(next, observed)) return true;
            reason = "aggressive_group_blocked_route";
            return false;
        });
        var moved = route is { Waypoints.Count: > 0 } && !monsterObstacles.Blocks(route)
            ? await FollowFreeRouteAsync(frame, route, keepMoving, token, refreshRoute: RefreshRoute, routeProgress: activeRoute, liveObstacles: () => monsterObstacles).ConfigureAwait(false)
            : HuntMove.Blocked;
        if (!straightShot && direct is null && _lastAttackSight is not (AttackSight.Blocked or AttackSight.Unavailable) &&
            moved is (HuntMove.Blocked or HuntMove.Arrived))
            direct = await MoveStraightToLockedTargetAsync(frame, KeepApproachingAsync, token, predictHeading: true).ConfigureAwait(false);
        LogApproach(moved, direct);

        void LogApproach(HuntMove result, HuntMove? directResult)
        {
            var fields = new Dictionary<string, object?>
            {
                ["targetId"] = target, ["distance"] = Distance(frame, position), ["skillRange"] = range,
                ["result"] = result.ToString(), ["reason"] = reason ?? result switch
                {
                    HuntMove.Arrived => "route_end",
                    HuntMove.Blocked => "route_blocked",
                    HuntMove.Died => "died",
                    _ => "movement_interrupted"
                },
                ["replans"] = replans
            };
            if (directResult is { } straightResult) fields["directResult"] = straightResult.ToString();
            logger.Info("hunt.combat.approach", fields);
        }

        async Task<bool> KeepApproachingAsync(HuntWorld current, CancellationToken cancellation)
        {
            var stop = await CheckRangedApproachAsync(current, frame.Session, cancellation).ConfigureAwait(false);
            if (stop is not null)
            {
                reason = stop;
                return false;
            }
            latestPosition = current.Target.Position!.Value;
            if (_lastAttackSight == AttackSight.Blocked && activeRoute is not null)
                ObserveDetourProgress(activeRoute.DistanceRemaining(current.Position.Point, fromCurrent: true));
            return true;
        }

        CoordinateRoute? PlanApproach(RoutePosition origin, HuntRoutePoint aim, CancellationToken cancellation)
        {
            var path = planner.PlanLocal(origin, [aim], projectGround: false, cancellation, monsterObstacles)[0];
            if (_lastAttackSight != AttackSight.Blocked ||
                path is { Waypoints.Count: > 0 } && !monsterObstacles.Blocks(path)) return path;

            // A ledge or wall may prevent walking to the monster even when a nearby firing position exists.
            var sides = ExplorationDirections.Select(d => origin.Point with
                { X = origin.Point.X + d.X * 4, Y = origin.Point.Y + d.Y * 4 }).ToArray();
            return planner.PlanLocal(origin, sides, projectGround: true, cancellation, monsterObstacles)
                .OfType<CoordinateRoute>()
                .Where(option => option.Waypoints.Count > 0 && !monsterObstacles.Blocks(option))
                .OrderBy(option => option.Length)
                .FirstOrDefault(option =>
                {
                    var end = option.Waypoints[^1];
                    return (_engagedDefense || InsideHuntArea(frame, end)) &&
                        PathRecordingBuffer.Distance(end, aim) <= range &&
                        planner.CheckAttackSight(origin with { Point = end }, aim, cancellation) == AttackSight.Clear;
                });
        }

        CoordinateRoute? RefreshRoute(RoutePosition current, bool atEnd, CancellationToken cancellation)
        {
            var drift = RouteFollower.Distance(latestPosition, plannedPosition);
            var now = _clock.GetUtcNow();
            if (atEnd ? drift < .5 : drift <= ApproachRouteDriftLimit || now < nextReplan) return null;

            plannedPosition = latestPosition;
            nextReplan = now + MovingScanInterval;
            replans++;
            var updated = PlanApproach(current, plannedPosition, cancellation);
            if (updated is { Waypoints.Count: > 0 } && !monsterObstacles.Blocks(updated)) return updated;
            reason = "replan_blocked";
            return new(current.MapId, current.Point, [], 0);
        }
    }

    private async Task<HuntMove> FollowFreeRouteAsync(HuntWorld frame, CoordinateRoute route,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token, decimal? targetRange = null,
        Func<RoutePosition, bool, CancellationToken, CoordinateRoute?>? refreshRoute = null, HuntRouteProgress? routeProgress = null,
        TimeSpan? preciseProgressTimeout = null, decimal navigationReach = .85m, Func<int?>? chaseStartAngle = null,
        Action<HuntRoutePoint>? onBlockedWaypoint = null, Func<HuntMonsterObstacles>? liveObstacles = null)
    {
        if (route.Waypoints.Count == 0) return HuntMove.Arrived;
        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            RouteFollower.Distance(current.Position.Point, route.Start) > 1.5)
            return HuntMove.Interrupted;
        var request = route.GroundWalk(navigationReach, settings.NavigationReach) with { RefreshRoute = refreshRoute, ChaseStartAngle = chaseStartAngle,
            CombatApproach = chaseStartAngle is not null || refreshRoute is not null,
            SmoothPursuit = settings.SmoothNavigation && (chaseStartAngle is not null || refreshRoute is not null),
            MovementObstacles = settings.SmoothNavigation ? liveObstacles : null,
            CombatYawTolerance = (double)settings.CombatYawTolerance, PreciseProgressTimeout = preciseProgressTimeout };
        if (targetRange is { } range)
        {
            var points = route.Waypoints.ToArray();
            var end = points[^1];
            var previous = points.Length == 1 ? route.Start : points[^2];
            var length = PathRecordingBuffer.Distance(previous, end);
            if (length > 1 && range > 2)
            {
                var fraction = (decimal)(Math.Min((double)range - 2, length - 1) / length);
                points[^1] = new(end.X + (previous.X - end.X) * fraction,
                    end.Y + (previous.Y - end.Y) * fraction, end.Z + (previous.Z - end.Z) * fraction);
                request = request with { Route = request.Route with { Points = points } };
            }
        }
        try
        {
            return await MoveAsync(current, routeProgress?.Track(request) ?? request, keepMoving, token,
                request.SmoothGround is null ? null : onBlockedWaypoint).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (!token.IsCancellationRequested &&
            error is not HuntInputReleaseException && error.InnerException is not AggregateException)
        {
            logger.Warn("hunt.free.move_blocked", new Dictionary<string, object?>
                { ["state"] = State, ["reason"] = error.Message });
            return HuntMove.Blocked;
        }
    }

    private sealed record FreeCandidate(NearbyMonster Monster, CoordinateRoute? Route, Guid ClearsFor = default,
        bool OffMeshDefense = false, bool DirectShot = false, bool MouseAvailable = false, double? AttackWalk = null,
        TargetChoice? Decision = null,ApproachCandidates? Candidates=null, double? PreviousWalk = null, double? DecisionCost = null);
}
