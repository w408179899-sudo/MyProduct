using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

// Distinguish retreat from the first approach and from the player backing away.
// A repeated game tick cannot establish another leg of motion.
internal sealed class RogueFlight
{
    private readonly record struct Leg(SkillGameSession Scope, Guid Target, uint Tick,
        HuntRoutePoint Player, HuntRoutePoint Monster, long Health, double Distance);
    private Leg? _last;
    private uint? _near;
    private int _outward;
    internal double Speed { get; private set; }

    internal bool Observe(HuntWorld world, SkillCombatFrame combat)
    {
        if (world.Session != combat.Session || world.Target.Id != combat.Target ||
            world.Target.Position is not { } target || world.Life != HuntLife.Alive ||
            world.Target is not { Eligible: true, BlockedByClaim: false, Health: > 0 } ||
            !combat.CanFight || combat.BlockedByClaim || combat.Rogue is not { Health: > 0, MaximumHealth: > 0 } state)
        {
            _last = null;
            _near = null;
            _outward = 0;
            return false;
        }
        var current = new Leg(combat.Session, combat.Target, combat.GameTick, world.Position.Point, target,
            state.Health, PathRecordingBuffer.Distance(world.Position.Point, target));
        var previous = _last;
        if (previous is not { } prior || prior.Scope != current.Scope || prior.Target != current.Target ||
            current.Health > prior.Health || unchecked((int)(current.Tick - prior.Tick)) > 1800)
        {
            _last = current;
            _near = current.Distance <= HunterCombatDistance.MeleeReach ? current.Tick : null;
            _outward = 0;
            return false;
        }
        var elapsed = unchecked((int)(current.Tick - prior.Tick));
        if (elapsed < 70) return false;
        if (current.Distance <= HunterCombatDistance.MeleeReach) _near = current.Tick;
        var motion = PathRecordingBuffer.Distance(prior.Monster, target);
        var outward = PathRecordingBuffer.Distance(prior.Player, target) - prior.Distance;
        var opening = current.Distance - prior.Distance;
        // Fast position polling can see identical positions before a movement update.
        if (motion < .12 && elapsed < 250 && Math.Abs(opening) < .25) return false;
        _last = current;
        Speed = 1000 * motion / elapsed;
        if (motion >= .12 && outward >= .6 * motion && opening >= .1 &&
            Speed is >= .75 and <= 16 && Math.Abs(target.Z - prior.Monster.Z) <= 2)
            _outward++;
        else _outward = 0;
        return _outward >= 2 && current.Distance > HunterCombatDistance.MeleeReach &&
            _near is { } close && unchecked(current.Tick - close) <= 9000 &&
            current.Health <= state.MaximumHealth / 3;
    }
}

internal sealed partial class CombatLearningSession
{
    internal bool FreshOpeningThrow(SkillCombatFrame frame) =>
        Matches(frame) && !_frozen && _mode==CombatLearningMode.Adaptive && _classId==4 &&
        _steps is [{ SpellId:2764,Reason:"opening",Feedback:"confirmed",Acknowledged:true,FeedbackMs:int ms } first] &&
        _timeline.Observations is [{ RetryCount:0,After:not null }] &&
        Offset-first.OffsetMs-ms is >=0 and <=800;

    private RogueFlight _flight = new();
    private bool _openingCompared, _pursuitCompared;
    private (string Stage, string Action, uint Tick, HuntRoutePoint Player)? _moving;
    private (uint Tick, HuntRoutePoint Monster, double Distance, RogueState State, bool Gap)? _finishing;
    private readonly record struct GapWatch(uint Start, uint Last, long Publication, uint MeleeTick, int Frames,
        HuntRoutePoint Player, HuntRoutePoint Monster, double Distance, RogueState State, int InitialEnergy);
    private GapWatch? _gap;
    private (uint Tick, HuntRoutePoint Player)? _tracking;
    private (HuntRoutePoint Player, double Distance, int Offset)? _openingStart;

    internal void ResetThrow()
    {
        _flight = new();
        _openingCompared = _pursuitCompared = false;
        _moving = null;
        _finishing = null;
        _gap = null;
        _tracking = null;
        _openingStart = null;
    }

    internal bool CompareOpening(HuntWorld world, SkillCombatFrame combat, CombatPreferences style, bool walking = false)
    {
        if (_openingCompared || !Matches(combat) || _exclusion is not null || _classId != 4 ||
            world.Session != combat.Session || world.Target.Id != combat.Target ||
            world.Life != HuntLife.Alive || !world.Target.Eligible || world.PlayerCastingOrChanneling ||
            world.TargetDistance is not > HunterCombatDistance.MeleeReach || world.Target.BlockedByClaim ||
            combat.Rogue is not { Health: > 0 } target || world.Target.Health != target.Health) return false;
        _openingCompared = true;
        RecordPublishedCombat(combat, style);
        _state.Distance = world.TargetDistance;
        var distance = world.TargetDistance.Value;
        var travel = _openingStart is { } start ? PathRecordingBuffer.Distance(start.Player, world.Position.Point) : 0;
        var approached = walking || travel > .5 && _openingStart?.Distance > distance + .5;
        _timeline.ThrowOpening = new(_openingStart?.Distance ?? distance, distance, travel,
            _openingStart is { } first ? Offset - first.Offset : 0, approached, walking);
        var safe = style.Enabled && style.Opener > 0 && SafeToExperiment(combat) && !world.Target.Defending;
        var context = $"d{(distance <= 12 ? 1 : distance <= 20 ? 2 : 3)}h{Math.Min(5, target.MaximumHealth / 150)}a{(approached ? 1 : 0)}";
        var result = Decide("opening", "throw", ["throw", "approach"], context, safe);
        if (!safe || result != "approach") return false;
        _moving = ("opening", "approach", combat.GameTick, world.Position.Point);
        Outcome("opening", "approach", "pending");
        return true;
    }

    internal void InvalidateGap()
    {
        _gap = null;
        if (_finishing is { Gap: true }) ThrowFeedback(true, "aborted");
    }

    internal bool ObserveThrowOpportunity(HuntWorld world, SkillCombatFrame combat, CombatPreferences style,
        bool clear, bool ready, long worldVersion = 0)
    {
        if (_classId != 4 || !Matches(combat) || world.Session != combat.Session || world.Target.Id != combat.Target ||
            world.Target.Position is not { } aim || world.TargetDistance is not { } distance ||
            combat.Rogue is not { } target)
        {
            InvalidateGap();
            return false;
        }
        if (!_openingCompared && _steps.Count == 0)
            _openingStart ??= (world.Position.Point, distance, Offset);
        if (_tracking is { } track && unchecked((int)(combat.GameTick - track.Tick)) > 0)
        {
            var elapsed = unchecked(combat.GameTick - track.Tick);
            var moved = PathRecordingBuffer.Distance(track.Player, world.Position.Point);
            if (elapsed <= 1800 && moved > .05 && moved <= 16 * elapsed / 1000d)
            {
                _timeline.PursuitMs += elapsed;
                _timeline.PursuitYards += moved;
            }
            _tracking = distance > HunterCombatDistance.MeleeReach ? (combat.GameTick, world.Position.Point) : null;
        }
        if (_moving is { } movement && unchecked((int)(combat.GameTick - movement.Tick)) > 0 &&
            PathRecordingBuffer.Distance(movement.Player, aim) > distance + .25)
        {
            Outcome(movement.Stage, movement.Action, "confirmed");
            _moving = null;
        }
        var escaping = _flight.Observe(world, combat);
        var canShoot = clear && ready && style.Enabled && style.Opener > 0 &&
            world.Life == HuntLife.Alive && world.Target.Eligible && world.Target.Health == target.Health &&
            distance > HunterCombatDistance.MeleeReach &&
            !world.Target.BlockedByClaim && !world.PlayerCastingOrChanneling && _exclusion is null;
        if (_finishing is { } pending)
        {
            // May have just stopped a moving pursuit. Never carry a recommendation across a turn-back.
            if (canShoot && target.Health == pending.State.Health && unchecked(combat.GameTick - pending.Tick) <= 1200 &&
                (!pending.Gap || target == pending.State && combat.GameTick != pending.Tick &&
                    worldVersion > _gap?.Publication && RoguePlanner.CanThrowAcrossGap(combat) &&
                    combat.TargetDistance >= pending.Distance - .75 && Math.Abs(distance - combat.TargetDistance.Value) <= .75) &&
                distance >= pending.Distance - .75 && PathRecordingBuffer.Distance(aim, pending.Monster) <= 8 &&
                SafeToExperiment(combat)) return true;
            ThrowFeedback(true, "aborted");
        }
        if (_pursuitCompared) return false;
        if (escaping) _gap = null;
        var gap = escaping ? null : ObserveGap(world, combat, target, aim, distance, canShoot, worldVersion);
        if (gap is null && (!escaping ||
            !_steps.Any(s => s is { Builder: > 0, SpellId: > 0, Feedback: "confirmed" }))) return false;
        _tracking ??= (combat.GameTick, world.Position.Point);
        var status = !clear ? "sight_or_area" : canShoot ? "ready" :
            combat.BusyReason?.ToString() ?? (combat.OpeningSkills?.TryGetValue(2764, out var spell) == true
                ? spell.Reason == SkillReadiness.Ready ? "excluded" : spell.Reason.ToString()
                : "not_configured");
        if (escaping && (_timeline.Retreat is null || canShoot))
            _timeline.Retreat = new(combat.GameTick, Offset, target.Health, target.MaximumHealth, distance, _flight.Speed, status);
        if (!canShoot) return false;
        _pursuitCompared = true;
        RecordPublishedCombat(combat, style);
        _state.Distance = distance;
        var safe = style.Enabled && style.Opener > 0 && SafeToExperiment(combat);
        var range = distance <= 10 ? 1 : distance <= 18 ? 2 : 3;
        // Preserve the historical low-health flight group. A sustained gap has separate
        // warmup, exploration credit, estimates and rollback for each confirmed prefix.
        var context = gap is null
            ? $"d{range}h{Math.Min(4, (target.Health - 1) / 24)}s{(_flight.Speed > 5 ? 2 : 1)}"
            : $"gap1.p{string.Join('-', gap.Prefix.TakeLast(2))}.d{range}.h{(target.Health - 1)/50}.m{target.MaximumHealth/100}.s{target.Points}.e{target.Energy/40}";
        var before = _timeline.Actions.Count;
        var action = Decide("pursuit", "chase", ["chase", "throw"], context, safe);
        if (gap is not null) _timeline.ThrowGap = gap with { ActionIndex = _timeline.Actions.Count > before ? before : null };
        Log("combat.learning.pursuit", new() { ["entryId"] = _entry, ["health"] = target.Health,
            ["condition"] = gap is null ? "retreat" : "sustained_gap", ["prefix"] = gap?.Prefix,
            ["frames"] = gap?.Frames, ["firstTick"] = gap?.FirstTick, ["gameTick"] = combat.GameTick,
            ["distance"] = distance, ["targetSpeed"] = _flight.Speed, ["action"] = action, ["safe"] = safe });
        if (action == "throw" && safe)
        {
            _finishing = (combat.GameTick, aim, distance, target, gap is not null);
            return true;
        }
        _moving = ("pursuit", "chase", combat.GameTick, world.Position.Point);
        Outcome("pursuit", "chase", "pending");
        return false;
    }

    private ThrowGapObservation? ObserveGap(HuntWorld world, SkillCombatFrame combat, RogueState state,
        HuntRoutePoint aim, double distance, bool ready, long worldVersion)
    {
        var tick = combat.GameTick;
        if (!ready || tick == 0 || worldVersion <= 0 || !SafeToExperiment(combat) ||
            state.Maximum <= 0 || state.Energy < 0 || state.Energy > state.Maximum ||
            _sequenceSeed is null || _progress.Sequences is null || !RoguePlanner.CanThrowAcrossGap(combat) ||
            world.PlayerHealth is not { Maximum: > 0 } hp || hp.Below(75) ||
            combat.TargetDistance is not { } range || Math.Abs(distance - range) > .75 ||
            _steps.LastOrDefault() is not { Feedback: "confirmed", Acknowledged: true, Exclusion: null,
                SpellId: > 0, Builder: > 0 } last || last.SpellId != last.Builder && last.SpellId != last.Finisher ||
            last.MaxHealth != state.MaximumHealth || state.Health > last.Health ||
            last.AfterPoints != state.Points || state.Health > last.AfterHealth ||
            unchecked(tick - last.Tick) is 0 or > 8000 || Offset - last.OffsetMs is <= 0 or > 8000)
        {
            _gap = null;
            return null;
        }
        var player = world.Position.Point;
        // Measure the enemy relative to the original player position. Normal chasing
        // closes the gap too, but must not be confused with the monster turning back.
        if (_gap is not { } prior || prior.MeleeTick != last.Tick || !ContinuesGap(prior, state, tick) ||
            PathRecordingBuffer.Distance(prior.Player, aim) < prior.Distance - .6 ||
            PathRecordingBuffer.Distance(player, prior.Monster) > prior.Distance + .6 ||
            PathRecordingBuffer.Distance(aim, prior.Monster) > 16 * unchecked(tick - prior.Start) / 1000d + .5)
        {
            _gap = new(tick, tick, worldVersion, last.Tick, 1, player, aim, distance, state, state.Energy);
            return null;
        }
        if (prior.Last == tick || worldVersion <= prior.Publication) return null;
        var current = prior with { Last = tick, Publication = worldVersion, Frames = prior.Frames + 1, State = state };
        _gap = current;
        if (current.Frames < 3 || unchecked(tick - current.Start) < 350) return null;
        var prefix = CombatSequenceModel.Prefix(_steps, _steps.Count);
        return prefix.Length == 0 ? null : new(current.Start, tick, current.Frames, worldVersion, prefix, state.Health,
            state.MaximumHealth, state.Points, state.Energy, distance);
    }

    // Keep the geometry through ordinary energy recovery only while observing.
    // Check each leg and the whole window so polling faster cannot buy more tolerance.
    // The decision uses the latest energy. Pending and submitted throws still require exact state.
    private static bool ContinuesGap(GapWatch prior, RogueState state, uint tick)
    {
        var leg = unchecked(tick - prior.Last);
        var span = unchecked(tick - prior.Start);
        if (leg > 800 || span > 1200) return false;
        var previous = prior.State;
        if (previous == state) return true;
        var gain = state.Energy - previous.Energy;
        var total = state.Energy - prior.InitialEnergy;
        return leg > 0 && gain > 0 && gain <= RecoveryLimit(leg) &&
            total <= 10 && total <= RecoveryLimit(span) &&
            state == previous with { Energy = state.Energy };

        static int RecoveryLimit(uint elapsed) => (int)((elapsed + 99) / 100) + 1;
    }

    // Consume before turning or awaiting input. A cancelled operation must not leave
    // a dispatchable recommendation behind for the next controller tick.
    internal bool TakePursuitThrow(SkillCombatFrame combat, out uint? gapTick)
    {
        gapTick = null;
        if (_finishing is not { } pending) return false;
        _finishing = null;
        if (!CanExplore || !SafeToExperiment(combat) || (pending.Gap && pending.State != combat.Rogue))
        {
            ThrowFeedback(true, "aborted");
            return false;
        }
        if (pending.Gap) gapTick = pending.Tick;
        return true;
    }

    internal void ThrowFeedback(bool finisher, string result)
    {
        if (finisher) _finishing = null;
        if (finisher ? _pursuitCompared : _openingCompared)
            Outcome(finisher ? "pursuit" : "opening", "throw", result);
    }
}
