using Wow.Application.Paths;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController(AccountAutomationSettings settings, IHuntSession game, IAppLogger logger,
    IReadOnlyList<string> excludedNames, IReadOnlyList<string> priorities, TimeProvider? timeProvider = null,
    IHuntNavigation? navigation = null)
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan TargetTimeout = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan InputWait = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan MovingScanInterval = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan ReviveRetry = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ReleaseDelay = TimeSpan.FromMilliseconds(600);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly SkillRotation _skills = new(settings.Skills, game, logger, timeProvider);
    private readonly HashSet<string> _excludedNames = new(excludedNames, MonsterSelection.Names);
    private readonly Dictionary<Guid, DateTimeOffset> _skipped = [];
    private (uint Pid, ulong Module, Guid Player)? _actor;
    private SkillGameSession? _scope;
    private HuntRoutePoint? _home;
    private uint _homeMap;
    private bool _recovering;
    private bool _reviveTravelActive;
    private bool _returnAfterFight;
    private Guid _engaged;
    private long _health;
    private DateTimeOffset _lastProgress;
    private Guid _nominated;
    private DateTimeOffset? _selectedAt;
    private DateTimeOffset _nextInput;
    private int? _pathPoint;
    private int _revivePoint;
    private int _direction = 1;
    private bool _patrolFinished;

    internal HuntState State { get; private set; }

    internal async Task RunAsync(Func<bool> authorized, CancellationToken token)
    {
        using var lifecycle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var check = MonitorAuthorizationAsync(lifecycle);
        try
        {
            logger.Info("hunt.started", new Dictionary<string, object?>
            {
                ["mode"] = settings.Mode.ToString(),
                ["radius"] = settings.Mode switch
                {
                    HuntMode.Stationary => settings.EffectiveStationaryRadius,
                    HuntMode.Path => settings.PathRadius,
                    _ => (decimal?)null
                },
                ["targetAcquireDistance"] = settings.TargetAcquireDistance
            });
            await RunLoopAsync(lifecycle.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && lifecycle.IsCancellationRequested)
        {
            throw new InvalidOperationException("主界面的授权会话已结束。");
        }
        finally
        {
            lifecycle.Cancel();
            await check.ConfigureAwait(false);
        }

        async Task MonitorAuthorizationAsync(CancellationTokenSource owner)
        {
            try
            {
                while (authorized())
                    await Task.Delay(TimeSpan.FromSeconds(1), _clock, owner.Token).ConfigureAwait(false);
                owner.Cancel();
            }
            catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        }
    }

    private async Task RunLoopAsync(CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(token);
            tick.CancelAfter(TimeSpan.FromSeconds(45));
            try { await TickAsync(tick.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && tick.IsCancellationRequested)
            {
                logger.Warn("hunt.step.timeout", new Dictionary<string, object?> { ["state"] = State });
            }
            catch (InvalidOperationException error) when (!token.IsCancellationRequested)
            {
                logger.Warn("hunt.step.failed", new Dictionary<string, object?> { ["state"] = State, ["reason"] = error.Message });
                await Task.Delay(TimeSpan.FromMilliseconds(500), _clock, token).ConfigureAwait(false);
            }
            await Task.Delay(PollInterval, _clock, token).ConfigureAwait(false);
        }
    }

    internal async Task TickAsync(CancellationToken token)
    {
        var frame = await game.ReadWorldAsync(token).ConfigureAwait(false);
        var actor = (frame.Session.ProcessId, frame.Session.Module, frame.Session.Player);
        if (_actor != actor)
        {
            _actor = actor;
            _home = null;
            _recovering = false;
            _reviveTravelActive = false;
            _returnAfterFight = false;
            _skipped.Clear();
            _pathPoint = null;
            _direction = 1;
            _patrolFinished = false;
            _freeStarted = false;
            ResetEngagement();
        }
        if (_scope != frame.Session)
        {
            _scope = frame.Session;
            _recentExploration.Clear();
            _nextExploration = default;
            if (IsFreeHunt) _skipped.Clear();
            ResetEngagement();
        }

        if (frame.Life != HuntLife.Alive || _recovering)
        {
            await RecoverAsync(frame, token).ConfigureAwait(false);
            return;
        }

        if (IsFreeHunt)
        {
            if (!await ReachFreeStartAsync(frame, token).ConfigureAwait(false)) return;
        }
        else
        {
            var route = settings.Mode == HuntMode.Path ? settings.HuntRoute : settings.ReviveRoute;
            if (route.Points.Count > 0 && route.MapId is { } assignedMap && assignedMap != frame.Position.MapId)
                return;
            SetHome(frame);
            if (_homeMap != frame.Position.MapId) return;
        }
        if (_engaged != Guid.Empty && await ContinueCombatAsync(frame, token).ConfigureAwait(false)) return;
        if (_returnAfterFight && await ReturnHomeAsync(frame, (double)settings.ReturnHomeDistance, token).ConfigureAwait(false)) return;
        _returnAfterFight = false;

        if (_selectedAt is { } pressed)
        {
            if (frame.Target.Id == _nominated && frame.Target is { Eligible: true, Health: > 0 })
            {
                if (IsFreeHunt && !settings.FreeHunt.Allows(frame.PlayerLevel, frame.Target.Level))
                {
                    LogFreeSelection("level_out_of_range", frame.Target.Id, _clock.GetUtcNow() - pressed);
                    Exclude(_nominated);
                    return;
                }
                _engaged = _nominated;
                _health = frame.Target.Health;
                _lastProgress = _clock.GetUtcNow();
                _selectedAt = null;
                if (IsFreeHunt) LogFreeSelection("confirmed", frame.Target.Id, _lastProgress - pressed);
                await ContinueCombatAsync(frame, token).ConfigureAwait(false);
                return;
            }
            if (_clock.GetUtcNow() - pressed < InputWait) return;
            _selectedAt = null;
            if (IsFreeHunt) FinishFreeSelectionAttempt(frame, pressed);
        }

        if (IsFreeHunt)
        {
            await TickFreeTargetAsync(frame, token).ConfigureAwait(false);
            return;
        }

        var candidate = await NominateAsync(frame, token).ConfigureAwait(false);
        if (candidate is { Position: { } position } unit)
        {
            if (_nominated != unit.Id)
            {
                _nominated = unit.Id;
                _lastProgress = _clock.GetUtcNow();
            }
            if (_clock.GetUtcNow() - _lastProgress >= TargetTimeout)
            {
                Exclude(unit.Id);
                return;
            }
            await ApproachOrSelectAsync(frame, unit.Id, position, token).ConfigureAwait(false);
            return;
        }

        _nominated = Guid.Empty;
        if (settings.Mode == HuntMode.Path)
            await PatrolAsync(frame, token).ConfigureAwait(false);
        else if (settings.ReturnHomeWhenIdle)
            await ReturnHomeAsync(frame, (double)settings.PathReachDistance, token).ConfigureAwait(false);
        else
            SetState(HuntState.Acquire);
    }

    private async Task ApproachOrSelectAsync(HuntWorld frame, Guid candidate, HuntRoutePoint position, CancellationToken token)
    {
        var closestDistance = RouteFollower.Distance(frame.Position.Point, position);
        var acquireDistance = (double)settings.TargetAcquireDistance;
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        if (closestDistance > acquireDistance || !game.IsDirectMovementClear(frame.Position, position))
        {
            SetState(HuntState.Approach);
            var moved = await MoveAsync(frame, SinglePoint(frame, position, settings.TargetAcquireDistance), MaintainCandidateAsync, token).ConfigureAwait(false);
            if (moved == HuntMove.Arrived) _lastProgress = _clock.GetUtcNow();
            if (moved == HuntMove.Blocked) Exclude(candidate);
            return;
        }

        SetState(HuntState.Acquire);
        var faced = await game.FaceAsync(frame, position, MaintainCandidateAsync, token).ConfigureAwait(false);
        if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        if (faced != HuntMove.Arrived) return;

        var current = await game.ReadWorldAsync(token).ConfigureAwait(false);
        if (current.Session != frame.Session || current.Life != HuntLife.Alive ||
            RouteFollower.Distance(current.Position.Point, position) > acquireDistance ||
            !game.IsDirectMovementClear(current.Position, position) ||
            !await CheckCandidateAsync(current, token).ConfigureAwait(false)) return;
        if (await game.TryInputAsync(current, HuntInput.SelectEnemy, token).ConfigureAwait(false))
            _selectedAt = _clock.GetUtcNow();
        else
            Exclude(candidate);

        Task<bool> MaintainCandidateAsync(HuntWorld current, CancellationToken cancellation) =>
            CheckCandidateAsync(current, cancellation);

        async Task<bool> CheckCandidateAsync(HuntWorld current, CancellationToken cancellation)
        {
            var now = _clock.GetUtcNow();
            var remaining = RouteFollower.Distance(current.Position.Point, position);
            if (closestDistance - remaining >= 0.5)
            {
                closestDistance = remaining;
                _lastProgress = now;
            }
            if (now < nextScan) return true;
            nextScan = now + MovingScanInterval;
            var snapshot = await game.ReadMonstersAsync(cancellation).ConfigureAwait(false);
            return snapshot.Session == current.Session && snapshot.Units.Any(unit => unit.Id == candidate &&
                IsSelectable(current, unit) && RouteFollower.Distance(unit.Position!.Value, position) < 3);
        }
    }

    private async Task<bool> ContinueCombatAsync(HuntWorld frame, CancellationToken token)
    {
        if (_lootSince is not null || frame.Target.Id != _engaged || !frame.Target.Eligible || frame.Target.Health == 0)
        {
            var dead = frame.Target.Id == _engaged && frame.Target.Health == 0;
            if (settings.EnableLoot && (_lootSince is not null || dead || frame.Target.Id == Guid.Empty))
            {
                var loot = await game.ReadLootAsync(_engaged, token).ConfigureAwait(false);
                dead |= _lootSince is not null || loot.Session == frame.Session && loot.Corpse is not null;
                if (dead && await LootAsync(frame, loot, token).ConfigureAwait(false)) return true;
            }
            if (!dead && frame.Target.Id == _engaged)
                Exclude(_engaged);
            ResetEngagement();
            _returnAfterFight = dead && settings.ReturnHomeAfterCombat && settings.Mode == HuntMode.Stationary;
            return dead;
        }

        if (IsFreeHunt && !settings.FreeHunt.Allows(frame.PlayerLevel, frame.Target.Level))
        {
            Exclude(_engaged);
            return true;
        }

        if (frame.Target.Health < _health)
            _lastProgress = _clock.GetUtcNow();
        _health = frame.Target.Health;
        if (_clock.GetUtcNow() - _lastProgress >= TargetTimeout)
        {
            Exclude(_engaged);
            return true;
        }

        var combat = await game.ReadAsync(token).ConfigureAwait(false);
        if (combat.Session != frame.Session || combat.Target != _engaged || !combat.CanFight) return true;
        if (combat.Busy || combat.Keys.Values.Any(key => key is not null) || _skills.HasPendingAction)
        {
            SetState(HuntState.Fight);
            if (!combat.Busy && !_skills.HasPendingAction && frame.Target.Position is { } face)
            {
                var faced = await game.FaceAsync(frame, face,
                    (current, _) => Task.FromResult(current.Target.Id == frame.Target.Id &&
                        current.Target is { Eligible: true, Health: > 0, Position: { } position } &&
                        RouteFollower.Distance(position, face) < 3), token).ConfigureAwait(false);
                if (faced == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
                if (faced != HuntMove.Arrived) return true;
            }
            await _skills.TickAsync(combat, token).ConfigureAwait(false);
            return true;
        }

        if (frame.Target.Position is not { } position || !InsideHuntArea(frame, position) ||
            RouteFollower.Distance(frame.Position.Point, position) <= 2.5) return true;
        if (combat.ShouldApproach is false) return true;

        SetState(HuntState.Approach);
        var moved = await MoveToCombatPointAsync(frame, position, 2.5m, async (next, cancellation) =>
        {
            if (next.Target.Id != _engaged || !next.Target.Eligible || next.Target.Health == 0 ||
                next.Target.Position is not { } moving || RouteFollower.Distance(moving, position) >= 3) return false;
            var skill = await game.ReadAsync(cancellation).ConfigureAwait(false);
            return skill.Session == next.Session && skill.Target == _engaged && !skill.Busy && skill.ShouldApproach;
        }, token).ConfigureAwait(false);
        if (IsFreeHunt && moved == HuntMove.Blocked) Exclude(_engaged);
        return true;
    }

    private async Task<NearbyMonster?> NominateAsync(HuntWorld frame, CancellationToken token)
    {
        var units = await ReadCandidatesAsync(frame, token).ConfigureAwait(false);
        var byDistance = units
            .OrderBy(unit => RouteFollower.Distance(frame.Position.Point, unit.Position!.Value)).ToArray();
        var name = MonsterSelection.OrderEligible(byDistance.Select(unit => unit.Name), _excludedNames,
            priorities, settings.TargetNames).FirstOrDefault();
        return name is null ? null : byDistance.First(unit => MonsterSelection.Names.Equals(unit.Name, name));
    }

    private bool IsSelectable(HuntWorld frame, NearbyMonster unit) => unit.Position is { } position &&
        (!unit.Tapped || settings.ContestMonster) && !_skipped.ContainsKey(unit.Id) && InsideHuntArea(frame, position) &&
        (!IsFreeHunt || settings.FreeHunt.Allows(frame.PlayerLevel, unit.Level) && !_excludedNames.Contains(unit.Name) &&
            (settings.TargetNames.Count == 0 || settings.TargetNames.Contains(unit.Name, MonsterSelection.Names)));

    private bool InsideHuntArea(HuntWorld frame, HuntRoutePoint position)
    {
        if (IsFreeHunt) return true;
        var center = settings.Mode == HuntMode.Stationary ? _home ?? frame.Position.Point : frame.Position.Point;
        var radius = settings.Mode == HuntMode.Stationary ? settings.EffectiveStationaryRadius : settings.PathRadius;
        return RouteFollower.Distance(center, position) <= (double)radius;
    }

    private async Task PatrolAsync(HuntWorld frame, CancellationToken token)
    {
        var route = settings.HuntRoute;
        if (_patrolFinished || route.Points.Count == 0 || (route.MapId ?? frame.Position.MapId) != frame.Position.MapId)
        {
            SetState(HuntState.Acquire);
            return;
        }
        var point = _pathPoint ??= Enumerable.Range(0, route.Points.Count)
            .MinBy(index => RouteFollower.Distance(frame.Position.Point, route.Points[index]));
        SetState(HuntState.Patrol);
        var nextScan = _clock.GetUtcNow() + MovingScanInterval;
        var moved = await MoveAsync(frame, SinglePoint(frame, route.Points[point], settings.PathReachDistance),
            async (next, cancellation) =>
            {
                if (_clock.GetUtcNow() < nextScan) return true;
                nextScan = _clock.GetUtcNow() + MovingScanInterval;
                return await NominateAsync(next, cancellation).ConfigureAwait(false) is null;
            }, token).ConfigureAwait(false);
        if (moved != HuntMove.Arrived) return;
        var subsequent = point + _direction;
        if (subsequent >= 0 && subsequent < route.Points.Count) _pathPoint = subsequent;
        else if (!route.Loop || route.Points.Count == 1) _patrolFinished = true;
        else if (route.ReverseAtEnd) _pathPoint = point + (_direction = -_direction);
        else _pathPoint = 0;
    }

    private async Task<bool> ReturnHomeAsync(HuntWorld frame, double threshold, CancellationToken token)
    {
        if (_home is not { } point || RouteFollower.Distance(frame.Position.Point, point) <= threshold &&
            game.IsDirectMovementClear(frame.Position, point)) return false;
        SetState(HuntState.ReturnHome);
        await MoveAsync(frame, SinglePoint(frame, point, (decimal)threshold), KeepMoving, token).ConfigureAwait(false);
        return true;
    }

    private async Task RecoverAsync(HuntWorld frame, CancellationToken token)
    {
        if (!_recovering || _reviveTravelActive && frame.Life != HuntLife.Alive)
            await BeginRecoveryAsync(token).ConfigureAwait(false);

        if (frame.Life == HuntLife.Dead)
        {
            SetState(HuntState.ReleaseSpirit);
            await ReviveInputAsync(frame, HuntInput.ReleaseSpirit, token).ConfigureAwait(false);
            return;
        }
        if (frame.Life == HuntLife.Ghost)
        {
            if (frame.Corpse is not { } corpse || corpse.MapId != frame.Position.MapId)
            {
                SetState(HuntState.ReachCorpse);
                return;
            }
            const decimal minimumReach = 5;
            if (RouteFollower.Distance(frame.Position.Point, corpse.Point) > (double)minimumReach)
            {
                SetState(HuntState.ReachCorpse);
                await MoveAsync(frame, SinglePoint(frame, corpse.Point, minimumReach), KeepMoving, token).ConfigureAwait(false);
                return;
            }
            SetState(HuntState.ReclaimCorpse);
            await ReviveInputAsync(frame, HuntInput.ReclaimCorpse, token).ConfigureAwait(false);
            return;
        }

        _reviveTravelActive = true;
        var route = settings.ReviveRoute;
        if (route.Points.Count > 0 && (!IsFreeHunt || (route.MapId ?? frame.Position.MapId) == frame.Position.MapId))
        {
            SetState(HuntState.ReviveReturn);
            if ((route.MapId ?? frame.Position.MapId) != frame.Position.MapId) return;
            var request = SinglePoint(frame, route.Points[_revivePoint], settings.PathReachDistance);
            if (await MoveAsync(frame, request, KeepMoving, token).ConfigureAwait(false) != HuntMove.Arrived) return;
            if (++_revivePoint < route.Points.Count) return;
        }
        else if (_home is not null && _homeMap == frame.Position.MapId &&
            await ReturnHomeAsync(frame, (double)settings.PathReachDistance, token).ConfigureAwait(false)) return;
        _recovering = false;
        _reviveTravelActive = false;
        _pathPoint = null;
        _direction = 1;
        _patrolFinished = false;
        if (!IsFreeHunt) SetHome(frame);
        SetState(HuntState.Acquire);
    }

    private async Task BeginRecoveryAsync(CancellationToken token)
    {
        _recovering = true;
        _reviveTravelActive = false;
        _revivePoint = 0;
        _nextInput = _clock.GetUtcNow() + ReleaseDelay;
        _returnAfterFight = false;
        ResetEngagement();
        logger.Info("hunt.death.observed");
        await game.ReleaseAsync(token).ConfigureAwait(false);
    }

    private async Task ReviveInputAsync(HuntWorld frame, HuntInput action, CancellationToken token)
    {
        if (_clock.GetUtcNow() < _nextInput) return;
        _nextInput = _clock.GetUtcNow() + ReviveRetry;
        if (await game.TryInputAsync(frame, action, token).ConfigureAwait(false))
            logger.Info(action == HuntInput.ReleaseSpirit ? "hunt.spirit.request" : "hunt.revive.request");
    }

    private async Task<HuntMove> MoveAsync(HuntWorld frame, RouteExecutionRequest request,
        Func<HuntWorld, CancellationToken, Task<bool>> keepMoving, CancellationToken token)
    {
        var result = await game.MoveAsync(frame, request, keepMoving, token).ConfigureAwait(false);
        if (result == HuntMove.Died) await BeginRecoveryAsync(token).ConfigureAwait(false);
        return result;
    }

    private static Task<bool> KeepMoving(HuntWorld _, CancellationToken __) => Task.FromResult(true);
    private static RouteExecutionRequest SinglePoint(HuntWorld frame, HuntRoutePoint point, decimal distance) =>
        new(new() { MapId = frame.Position.MapId, Points = [point], Loop = false }, distance, FromStart: true);

    private void SetHome(HuntWorld frame)
    {
        if (_home is not null) return;
        var route = settings.ReviveRoute;
        _home = route.Points.Count > 0 && (route.MapId ?? frame.Position.MapId) == frame.Position.MapId
            ? route.Points[^1] : frame.Position.Point;
        _homeMap = frame.Position.MapId;
    }

    private void Exclude(Guid target)
    {
        Skip(target);
        ResetEngagement();
    }

    private void ResetEngagement()
    {
        _engaged = _nominated = Guid.Empty;
        _selectedAt = null;
        _freeSelectAttempts = 0;
        _lootSince = null;
        _lootPhase = LootPhase.Find;
        _lootWindowSeen = false;
        _skinCastSeen = false;
        _skinResultAt = null;
        _lootFaced = false;
        _skills.Reset();
    }

    private void SetState(HuntState state)
    {
        if (State == state) return;
        State = state;
        logger.Info("hunt.state", new Dictionary<string, object?> { ["state"] = state.ToString() });
    }
}
