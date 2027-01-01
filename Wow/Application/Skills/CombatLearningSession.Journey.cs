using System.Text.Json;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Application.Paths;

namespace Wow.Application.Skills;

internal sealed partial class CombatLearningSession
{
    private CombatProgress _progress = new();
    private string ProfileVersion => _classId==4 ? CombatProgress.BaselineVersion : CombatProgress.BuiltInVersion;
    private CombatEvolution _policy = new();
    private BattleTimeline _timeline = new();
    private string? _profile;
    private long _revision;
    private bool _frozen;
    private Guid _battleId = Guid.NewGuid(), _nominated, _ratedTarget;
    internal bool AllowsTrail => ActiveModel && _mode==CombatLearningMode.Adaptive;
    internal bool AllowsPack => ActiveModel && _mode==CombatLearningMode.Adaptive;
    internal bool AllowsChain => ActiveModel && _mode==CombatLearningMode.Adaptive && _classId==4;
    internal Guid? ActiveBattle => _target != Guid.Empty ? _battleId : null;
    private long? _searchAt, _selectedAt, _waitAt;
    private CombatRecord? _settling;
    private long _diedAt, _phaseStart;
    private HuntState _phase;
    private bool _outsideCycle;
    private CharacterSkill[] _catalog = [];
    private string? _skillMode;
    private string _loadout = "unknown";
    private string? _loadoutSignature;
    private int? _loadoutLevel;
    private string? _equipment;
    private int? _mainPage;
    private (uint Tick, bool? Value)? _receipt;
    private HuntRoutePoint? _previousPosition;
    private (uint Tick, long? Health, int? Energy, int? Points, double? Distance) _state;
    private bool _surveyed, _crowded;
    private int _attackers;
    private bool Enabled => _mode != CombatLearningMode.Off && !_faulted;
    private bool ActiveModel => Enabled && !_frozen && _mode is CombatLearningMode.Adaptive or CombatLearningMode.Shadow;
    private bool CanCompareActions => ActiveModel && _profile is not null &&
        _classId == 4 && _exclusion is null && !_timeline.AddedEnemy && _surveyed && !_crowded;
    internal bool CanExplore => CanCompareActions && _mode == CombatLearningMode.Adaptive;
    internal bool SafeToExperiment(SkillCombatFrame frame) => CanCompareActions && Matches(frame) && frame.CanFight &&
        !frame.BlockedByClaim && !frame.Busy && !_timeline.HighHistoricalLoss &&
        frame.PlayerHealth is { Maximum: > 0 } health && !health.Below(75);

    internal void Attach(string? key, long revision, byte[]? saved, bool frozen)
    {
        if (_scope is null || string.IsNullOrEmpty(key) || !Enabled) { _frozen = true; return; }
        _profile = key;
        _revision = revision;
        _frozen = frozen;
        try
        {
            _progress = CombatProgress.Read(saved);
            if (_classId == 4 && ActiveModel) StartSequences();
            _policy = CombatEvolution.Restore(saved is null ? null : _progress.Policy);
            if (_policy.LoadFailed) throw new InvalidDataException("Invalid role policy.");
            Log("combat.learning.profile", new() { ["version"] = CombatEvolution.Version, ["revision"] = revision,
                ["frozen"] = frozen, ["battles"] = _progress.Battles, ["samples"] = _policy.Samples,
                ["promotions"] = _policy.Promotions, ["rollbacks"] = _policy.Rollbacks });
        }
        catch (Exception e)
        {
            _progress = new();
            _policy = new();
            _frozen = true;
            Log("combat.learning.profile_rejected", new() { ["error"] = e.GetType().Name });
        }
    }

    private static uint SkillLabel(CharacterSkill skill) =>
        Enum.TryParse<RogueAction>(skill.Role, out var role) ? SkillLabel(role, skill.Id) : skill.Id;

    private static uint SkillLabel(RogueAction role, uint id) => role switch
    {
        RogueAction.Build => CombatStep.BuilderLabel,
        RogueAction.Finish => CombatStep.FinisherLabel,
        _ => id
    };

    internal void Configure(AccountSkillSettings settings, SkillCatalog? catalog, int? level)
    {
        if (!Enabled || catalog is not null && catalog.Session != _scope) return;
        _mainPage = catalog?.MainPage;
        _skillMode = settings.SelectionMode.ToString();
        var configured = settings.Priority.Concat(settings.Melee)
            .Concat(settings.OpeningEnabled ? settings.Opening : []).ToArray();
        var enabled = configured.Select(x => x.SpellId).ToHashSet();
        _skillGroups.Clear();
        if (_classId != 4)
            foreach (var skill in configured)
                if (!settings.IsDisabled(skill) && RecentSkillLoss.Group(skill) is {} group)
                    _skillGroups[skill.SpellId] = group;
        var learned = catalog?.Learned.Where(x => !x.Pet).Select(x => new ConfiguredSkill(x.SpellId, x.Name)) ?? [];
        var bindings = catalog?.BoundPlayerSkills().Select(s => s.SpellId).ToHashSet() ?? [];
        _catalog = configured.Concat(settings.Disabled).Concat(learned.OrderByDescending(s => bindings.Contains(s.SpellId)))
            .DistinctBy(x => x.SpellId).Take(96).Select(skill =>
        {
            var role = _classId == 4 ? RoguePlanner.Identify(skill) : RogueAction.Unknown;
            var bound = bindings.Contains(skill.SpellId);
            var source = settings.IsDisabled(skill) ? "disabled" :
                settings.Discovered.Contains(skill.SpellId) ? "discovered" :
                enabled.Contains(skill.SpellId) ? "configured" : bound ? "observe" : "unbound";
            return new CharacterSkill(skill.SpellId, skill.SpellId == 2764 ? "throw" : role.ToString(),
                role is RogueAction.Finish or RogueAction.Build or RogueAction.Gouge or RogueAction.Kick or RogueAction.Expose
                    ? RoguePlanner.EnergyCost(role, settings.Rogue) : (int?)null,
                bound, settings.Enabled && enabled.Contains(skill.SpellId))
            {
                Learned = catalog is { ActionBarOnly: false }
                    ? catalog.Learned.Any(x => !x.Pet && x.SpellId == skill.SpellId) : null,
                SelectionSource = source,
                CatalogAvailable = catalog is not null,
                Description = CombatSkillFacts.For(_classId, SkillLabel(role, skill.SpellId))
            };
        }).ToArray();
        // Use the actually configured ranks and costs. Rebinding a key is not a new combat ability.
        var signature = string.Join(",", _catalog.Where(s => s.Enabled).Select(s => $"{SkillLabel(s)}/{s.EnergyCost}"));
        _loadoutSignature = $"{signature}-{settings.Rogue.FinishAt}-{settings.Rogue.DamagePerPoint}";
        RefreshLoadout(level);
        Log("combat.learning.catalog", new() { ["classId"] = _classId, ["level"] = level, ["loadout"] = _loadout,
            ["known"] = _catalog.Length, ["enabled"] = enabled.Count, ["bound"] = _catalog.Count(s => s.Bound) });
    }

    // A level-up does not restart the worker. Only advance the loadout at a
    // battle boundary, after the previous fight has been committed.
    private void SetBattleLevel(int? level)
    {
        _playerLevel = level;
        if (_loadoutSignature != null && level is > 0 and <= byte.MaxValue && level != _loadoutLevel)
            RefreshLoadout(level);
    }

    private void RefreshLoadout(int? level)
    {
        string Loadout(int? atLevel) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{_classId}-{atLevel}-{_loadoutSignature}")))[..12];
        _loadoutLevel = level;
        _loadout = Loadout(level);
        // Keep the original level-specific keys for writes, credits and comparisons.
        // Resolve compatible saved sequence observations once, outside the action loop.
        if (_progress.Sequences is {} model)
        {
            var inherited=model.ConfigureHistory(_loadout,level is >0 and <=byte.MaxValue && _classId==4
                ? Enumerable.Range(1,byte.MaxValue).Select(n=>Loadout(n)) : []);
            if(inherited>0) Log("combat.learning.sequence_history",new() { ["level"]=level,["compatibleKits"]=inherited });
        }
    }

    internal void ObserveEquipment(SkillGameSession session, string? signature)
    {
        if (!Enabled || session != _scope || signature == _equipment) return;
        if (_target != Guid.Empty) _exclusion ??= "equipment_changed";
        _equipment = signature;
        _recentLoss.Clear();
        Log("combat.learning.equipment", new() { ["available"] = signature is not null,
            ["inCombat"] = _target != Guid.Empty });
    }

    internal void ObserveWorld(HuntWorld world, HuntState phase, long publicationVersion = 0)
    {
        if (!Enabled) return;
        if (_scope is { } prior && prior != world.Session)
        {
            End("session_changed");
            StopCycle();
            _recentLoss.Clear();
            CloseDeferred();
            ResetThrow();
            _surveyed = false;
            if (prior.Player != world.Session.Player)
            {
                _profile = _historyKey = null;
                _frozen = true;
                _progress = new();
                _policy = new();
                _catalog = [];
                _skillGroups.Clear();
                _equipment = null;
                _mainPage = null;
                _loadout = "unknown";
                _loadoutSignature = null;
                _loadoutLevel = null;
                _model = null;
            }
        }
        _scope = world.Session;
        if (_settling is not null)
        {
            AccountPhase();
            if (phase is HuntState.MerchantMaintenance or HuntState.TravelToMerchant or HuntState.Resting
                or HuntState.TravelToRest or HuntState.MaintenanceBlocked
                or HuntState.TravelToCityBuff or HuntState.WaitingForCityBuff || world.Life != HuntLife.Alive)
                _outsideCycle = true;
            _phase = phase;
        }
        if (_settling is null) _timeline.Publication = publicationVersion;
        if (_target == Guid.Empty) return;
        if (world.PlayerHealth is { } hp) _timeline.FinalHealth = hp.Current;
        if (_previousPosition is { } p)
        {
            var d = RouteFollower.Distance(world.Position.Point, p);
            if (d <= 100) _timeline.TravelYards += d;
        }
        _previousPosition = world.Position.Point;
        if (world.Target.Id == _target && world.Target.BlockedByClaim) _exclusion ??= "claimed";
        if (_target != Guid.Empty && world.IsPetAttacking(_target)) _exclusion ??= "pet";
    }

    internal void ObserveSight(bool inRange, bool? clear)
    {
        if (_target == Guid.Empty) return;
        if (inRange) _timeline.InRangeMs ??= Offset;
        if (clear == false) _timeline.ObstructedFrames++;
    }

    internal void RecordPublishedCombat(SkillCombatFrame frame, CombatPreferences style)
    {
        if (!Matches(frame)) return;
        CaptureEffects(frame);
        _timeline.Finisher = style.Enabled ? style.Finisher : null;
        _timeline.Opener = style.Enabled ? style.Opener : null;
        if (frame.PlayerHealth is { } hp)
        {
            _timeline.FinalHealth = hp.Current;
            if ((frame.Rogue?.MaximumHealth ?? frame.EnemyHealth?.Maximum) is >0 and {} maximum && hp.Maximum > 0 &&
                _progress.Prior(_entry, _playerLevel, _level, maximum, _timeline.Aggressive)
                    ?.ExcessiveLoss(hp.Maximum) == true) _timeline.HighHistoricalLoss = true;
        }
        _state = (frame.GameTick, frame.Rogue?.Health ?? frame.EnemyHealth?.Current, frame.Rogue?.Energy, frame.Rogue?.Points,
            frame.TargetDistance ?? frame.MeleeDistance);
        if (_state.Distance is { } d && !double.IsFinite(d)) _state.Distance = null;
    }

    internal void Survey(HuntWorld frame, IReadOnlyList<NearbyMonster> units)
    {
        if (!Enabled || frame.Session != _scope) return;
        _surveyed = true;
        _attackers = units.Count(frame.IsDefenseTarget);
        _crowded = units.Any(x => x.Id != frame.Target.Id && (frame.IsDefenseTarget(x) ||
            (x.IsElite || x.Aggressive) && x.Position is { } p && RouteFollower.Distance(frame.Position.Point, p) < 12));
        if (_target != Guid.Empty && units.Any(x => x.Id != _target && frame.IsDefenseTarget(x)))
        {
            _timeline.AddedEnemy = true;
            _exclusion ??= "additional_attacker";
        }
    }

    internal void Search(HuntWorld frame, IReadOnlyList<NearbyMonster> all, IReadOnlyList<NearbyMonster> eligible)
    {
        if (!Enabled || _target != Guid.Empty || frame.Session != _scope) return;
        FinishCycle(true);
        _searchAt ??= _time.GetTimestamp();
        SetBattleLevel(frame.PlayerLevel);
        _timeline.Nearby = all.Count;
        _timeline.Eligible = eligible.Count;
        if (eligible.Count == 0) _timeline.EmptySearches++;
        if (_timeline.Options.Length == 0 || eligible.Count > 0)
            _timeline.Options = eligible.Concat(all).DistinctBy(x => x.Id).Take(12).Select(x =>
                new CombatSearchOption(x.EntryId, x.Level, x.Aggressive,
                    x.Position is { } p ? Math.Round(RouteFollower.Distance(frame.Position.Point, p),1) : null,
                    eligible.Any(m => m.Id == x.Id) ? "allowed" : x.Tapped ? "claimed" :
                    x.Position is null ? "position" : x.IsElite ? "elite" : "filtered")).ToArray();
    }

    internal void Nominate(HuntWorld frame, NearbyMonster unit)
    {
        if (!Enabled || frame.Session != _scope || _target != Guid.Empty || unit.Id == _nominated) return;
        if (_nominated != Guid.Empty)
        {
            _timeline.Abandoned++;
            foreach (var action in _timeline.Actions) action.Result = "aborted";
        }
        _nominated = unit.Id;
        _selectedAt = _time.GetTimestamp();
    }

    // Both choices have already passed the same rank/priority, walk, turn, danger
    // and configuration envelope in PreferredTarget. Do not nominate a new route.
    internal bool PreferAlternative(HuntWorld frame, NearbyMonster baseline, NearbyMonster alternative, bool direct)
    {
        if (frame.Session != _scope || !CanCompareActions || _target != Guid.Empty || _nominated != Guid.Empty ||
            _searchAt is null || frame.PlayerHealth is not { Maximum: > 0 } hp || hp.Below(85) ||
            _attackers != 0 || baseline.Tapped || alternative.Tapped || baseline.IsElite || alternative.IsElite ||
            baseline.EntryId == 0 || alternative.EntryId == 0 || baseline.Id == alternative.Id ||
            baseline.Position is not { } a || alternative.Position is not { } b ||
            baseline.Level is null || alternative.Level is null || baseline.Level != alternative.Level ||
            baseline.Aggressive != alternative.Aggressive) return false;
        var da = RouteFollower.Distance(frame.Position.Point, a);
        var db = RouteFollower.Distance(frame.Position.Point, b);
        var byType = baseline.EntryId != alternative.EntryId;
        if (!byType && Math.Abs(da - db) < .25) return false;
        var first = byType ? "type_" + baseline.EntryId : da <= db ? "near" : "far";
        var second = byType ? "type_" + alternative.EntryId : da <= db ? "far" : "near";
        var context = $"{baseline.Level}-{(int)(Math.Min(da,db)/10)}-{(baseline.Aggressive ? 1 : 0)}";
        var result = Decide(direct ? "target" : "approach", first, [first,second], context, true);
        var useSecond = result == second;
        _ratedTarget = useSecond ? alternative.Id : baseline.Id;
        return useSecond;
    }

    private void StartCycle(HuntWorld frame, NearbyMonster? unit)
    {
        var same = _nominated == frame.Target.Id && _ratedTarget == frame.Target.Id;
        _timeline.SearchMs = _searchAt is { } s ? Elapsed(s, _selectedAt ?? _start) : 0;
        _timeline.SelectionMs = _selectedAt is { } a ? Elapsed(a, _start) : 0;
        _timeline.ObservationVersion=2;
        _timeline.InitialTargetHealth=frame.Target.Health;
        _timeline.EnemyRank=(byte?)unit?.Rank;
        _timeline.PetActive=frame.HasActivePet;
        _timeline.PetAttacking=frame.IsPetAttacking(frame.Target.Id);
        _timeline.InitialHealth = _timeline.FinalHealth = frame.PlayerHealth?.Current;
        _timeline.MaximumHealth = frame.PlayerHealth?.Maximum;
        _timeline.Aggressive = unit?.Aggressive == true;
        _timeline.Loadout = _loadout;
        _timeline.Equipment = _equipment;
        _timeline.Map = frame.Session.Map;
        _timeline.Mode = _mode.ToString();
        _timeline.MainPage = _mainPage;
        _timeline.SkillMode = _skillMode;
        _timeline.Skills = _catalog;
        _timeline.AddedEnemy = _attackers > 1;
        if (_timeline.AddedEnemy) _exclusion ??= "additional_attacker";
        _previousPosition = frame.Position.Point;
        foreach (var action in _timeline.Actions.Where(x => x.Choice.Stage is "target" or "approach" && x.Result == "planned"))
            action.Result = same && _exclusion is null ? "confirmed" : "aborted";
        _searchAt = _selectedAt = null;
        _nominated = Guid.Empty;
    }

    private long Elapsed(long from, long to) => (long)Math.Max(0, _time.GetElapsedTime(from,to).TotalMilliseconds);

    private void AccountPhase()
    {
        var now = _time.GetTimestamp();
        var ms = Elapsed(_phaseStart, now);
        if (_phase == HuntState.Loot) _timeline.LootMs += ms;
        if (_phase == HuntState.Care) _timeline.CareMs += ms;
        _phaseStart = now;
    }

    internal void Phase(HuntState state)
    {
        if (_settling is null || _phase == state) return;
        AccountPhase();
        _phase = state;
        if (state is HuntState.Resting or HuntState.TravelToRest or HuntState.MerchantMaintenance
            or HuntState.TravelToMerchant or HuntState.TravelToAuction
            or HuntState.TravelToCityBuff or HuntState.WaitingForCityBuff) _outsideCycle = true;
    }

    internal void StopCycle()
    {
        if (_searchAt is { } since)
            Log("combat.learning.search_closed", new() { ["battleId"] = _battleId,
                ["searchMs"] = Elapsed(since, _time.GetTimestamp()), ["empty"] = _timeline.EmptySearches,
                ["eligible"] = _timeline.Eligible, ["abandoned"] = _timeline.Abandoned + (_nominated == Guid.Empty ? 0 : 1) });
        FinishCycle(false);
        NewCycle();
    }

    private void FinishCycle(bool complete)
    {
        if (_settling is not { } record) return;
        _settling = null;
        AccountPhase();
        _timeline.PostMs = Elapsed(_diedAt,_time.GetTimestamp());
        _timeline.Complete = complete && !_outsideCycle;
        try { Commit(record, _timeline.Exclusion); }
        catch (Exception e) { Fault(e); }
        NewCycle();
    }

    private void NewCycle()
    {
        _timeline = new();
        _battleId = Guid.NewGuid();
        _searchAt = _selectedAt = _waitAt = null;
        _nominated = Guid.Empty;
        _ratedTarget = Guid.Empty;
        _exclusion = null;
        _outsideCycle = false;
        _previousPosition = null;
        _receipt = null;
        _sequencePending = null;
        _sequenceExpected = null;
        _state = default;
    }

    // One opportunity per stage (or distinct sequence context) per encounter.
    // Unconfirmed alternatives do not earn credit for subsequent attempts.
    internal string Decide(string stage, string baseline, string[] candidates, string context, bool safe,
        double confidence = 1, bool allowChange = true, long? rankingStarted = null, bool discover = false)
    {
        if (!Enabled || _profile is null || _frozen ||
            stage != "sequence" && _timeline.Actions.Any(x => x.Choice.Stage == stage) ||
            _timeline.Actions.Count >= 8 || _target == Guid.Empty && stage is not "target" and not "approach")
            return baseline;
        try
        {
            var comparable = safe && _exclusion is null && _surveyed && !_crowded && !_timeline.AddedEnemy;
            // Keep the randomized control free of later interventions. Otherwise
            // changing the next action selectively drops observations from one arm.
            var canChange = allowChange && comparable && (CanExplore ||
                stage=="closer" && _classId!=4 && ActiveModel && _mode==CombatLearningMode.Adaptive) &&
                !_timeline.Actions.Any(x => x.Changed || x.Choice.Reason is "control" or "holdout");
            var environment = _equipment is null ? _loadout : $"{_loadout}-{_equipment}";
            if (_scope is { Map: > 0 } scope) environment += $"-m{scope.Map}";
            var scopeKey = $"{environment}.{_playerLevel}";
            var group = $"{scopeKey}.{context}";
            if (stage=="sequence" && _timeline.Actions.Any(x=>x.Choice.Stage==stage && x.Choice.Context==group))
                return baseline;
            var started = rankingStarted ?? System.Diagnostics.Stopwatch.GetTimestamp();
            var choice = _policy.Choose(stage, group, baseline, candidates,
                canChange, comparable, confidence, _battleId,discover,
                reserve:canChange && !discover && ReserveSequence(scopeKey));
            var inference = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var expired = choice.Selected != baseline && inference > 10;
            var action = new StageDecision(choice, _target == Guid.Empty ? 0 : Offset, _state.Tick,
                _state.Health, _state.Points, _state.Energy, _state.Distance)
                { Publication = _timeline.Publication, InferenceMs = inference, Result = expired ? "expired" : "planned" };
            _timeline.Actions.Add(action);
            Log("combat.learning.choice", new() { ["battleId"] = _battleId, ["stage"] = stage,
                ["context"] = choice.Context, ["baseline"] = baseline, ["suggested"] = choice.Suggested,
                ["selected"] = choice.Selected, ["trial"] = choice.Trial, ["probability"] = choice.Probability,
                ["guided"] = choice.Guided, ["credits"] = choice.SharedCredits,
                ["safe"] = comparable, ["reason"] = expired ? "inference_timeout" : choice.Reason,
                ["inferenceMs"] = inference, ["revision"] = choice.Revision });
            return expired ? baseline : choice.Selected;
        }
        catch (Exception e) { Fault(e); return baseline; }
    }

    internal void Outcome(string stage, string action, string result)
    {
        if (_timeline.Actions.FirstOrDefault(x => x.Choice.Stage == stage) is not { } current ||
            current.Result is not ("planned" or "pending") || current.Choice.Selected != action) return;
        current.Result = result;
        current.ResolvedMs = Offset;
    }

    internal bool ShortWait(SkillCombatFrame frame, CombatPreferences style, RogueDecision decision)
    {
        if (!Matches(frame)) return false;
        // The rogue frame has no verified next-swing clock. A recent, separate
        // health drop after a confirmed strike is only evidence for trying a brief wait.
        var continuedDamage = frame.Attack is { Mode: > 0 } ||
            _steps.LastOrDefault() is { Builder: > 0, Feedback: "confirmed", AfterHealth: > 0 } prior && prior.SpellId == prior.Builder &&
            frame.Rogue?.Health < prior.AfterHealth && unchecked(frame.GameTick - prior.Tick) is > 0 and <= 2500;
        var inReach = (frame.TargetDistance ?? frame.MeleeDistance) is { } range && range > 0 && range <= frame.MeleeReach;
        if (_waitAt is { } start)
        {
            if (SafeToExperiment(frame) && decision.Action == RogueAction.Build && inReach && continuedDamage &&
                Elapsed(start, _time.GetTimestamp()) < 180) return true;
            CloseWait();
            return false;
        }
        if (decision.SpellId == 0)
        {
            _timeline.Skipped[decision.Reason] = _timeline.Skipped.GetValueOrDefault(decision.Reason) + 1;
            return false;
        }
        if (decision.Action != RogueAction.Build || !style.Enabled || style.Resource <= 0 ||
            frame.Rogue is not { Health: > 0 and <= 16, Points: <= 1 } s || !continuedDamage || !inReach ||
            !SafeToExperiment(frame) || _sequencePending != null ||
            _timeline.Actions.Any(x => x.Choice.Stage == "melee")) return false;
        if (Decide("wait", "strike", ["strike", "brief_wait"], $"{s.Health/8}-{s.Points}", true) != "brief_wait")
            return false;
        _waitAt = _time.GetTimestamp();
        Outcome("wait", "brief_wait", "pending");
        return true;
    }

    private void CloseWait()
    {
        if (_waitAt is not { } wait) return;
        _timeline.WaitMs += Elapsed(wait, _time.GetTimestamp());
        _waitAt = null;
        Outcome("wait", "brief_wait", "confirmed");
    }

    private CombatRecord FinalizeTimeline(CombatRecord record, int learned)
    {
        var t = _timeline;
        t.Clean = record.Outcome == "kill" && !record.Contested && !t.AddedEnemy;
        if (t.Equipment == _equipment) _recentLoss.Learn(record, t);
        t.CycleMs = t.SearchMs + t.SelectionMs + record.DurationMs + t.PostMs;
        t.Learned = learned;
        if (ActiveModel && _profile is not null)
        {
            int promoted = _policy.Promotions, rolled = _policy.Rollbacks;
            var prior = _progress.KnownEnemy(record, t.Aggressive);
            var previousBattles = prior?.Battles ?? 0;
            FinishSequences(record,t);
            var intervention=t.Actions.FirstOrDefault(a=>a.Changed);
            if(_mode==CombatLearningMode.Adaptive && t.Clean)
                _progress.YieldSequenceTurn=t.Actions.Any(a=>a.Choice.Reason=="reserved" || a.Choice.Guided);
            foreach (var d in t.Actions)
            {
                var early = d.Choice.Stage is "target" or "approach";
                var timingOnly = d.Choice.Stage=="sequence" && t.Sequences.Any(x => x.TimingOnly &&
                    x.ActionIndex is {} i && ReferenceEquals(t.Actions[i],d));
                var resolved = d.Result == "confirmed" || timingOnly || d.Choice.Stage!="sequence" &&
                    d.Result == "pending" && record.Outcome == "kill" &&
                    record.Steps.LastOrDefault()?.Feedback == "kill_pending";
                var attributable=intervention is null || ReferenceEquals(d,intervention);
                var eligible = t.Clean && resolved && (!early || t.Complete) && attributable;
                // Follow time is already included in the combat clock. Don't charge it twice.
                double cost = early ? t.SelectionMs + record.DurationMs + t.PostMs :
                    record.DurationMs - d.AtMs + (t.Complete ? t.CareMs : 0);
                var adverse = record.Outcome is "death" or "unsafe_area" or "stalled" || t.AddedEnemy ||
                    t.Exclusion == "input_unacknowledged";
                d.ObservedMs = eligible ? Math.Max(1, cost) : null;
                var beforePromotion = _policy.Promotions;
                var beforeRollback = _policy.Rollbacks;
                // Keep time-only labels for the estimator. A comparison needs both
                // a confirmed action and the complete post-combat care window.
                var accepted = _policy.Observe(d.Choice, Math.Max(1, cost), adverse && attributable &&
                    d.Result is not ("aborted" or "blocked" or "planned" or "expired"), eligible,
                    t.HealthLoss is { } loss && t.MaximumHealth is > 0 ? Math.Min(1, loss/(double)t.MaximumHealth.Value) : null,
                    actionFailed: d.Result == "no_effect" && record.Contested == false,
                    comparisonEligible: d.Choice.Stage != "sequence" || t.Complete && d.Result == "confirmed");
                if (d.Choice is { Guided:true, Estimates:[var baseline, var candidate] } c)
                {
                    // The policy clears its test counts on promotion. Preserve the
                    // closing counts of the exact comparison in this battle's log.
                    d.Comparison = new(candidate.Compared + (accepted && c.Trial ? 1 : 0),
                        baseline.Compared + (accepted && !c.Trial ? 1 : 0), accepted,
                        _policy.Promotions != beforePromotion, _policy.Rollbacks != beforeRollback);
                    Log("combat.learning.comparison", new() { ["battleId"] = record.BattleId,
                        ["context"] = c.Context, ["entryId"] = record.EntryId, ["trial"] = c.Trial,
                        ["accepted"] = accepted, ["result"] = d.Result, ["complete"] = t.Complete,
                        ["trials"] = d.Comparison.TrialCount, ["controls"] = d.Comparison.ControlCount,
                        ["promoted"] = d.Comparison.Promoted, ["rejected"] = d.Comparison.Rejected });
                }
            }
            _progress.Learn(record, t);
            _progress.Trained += learned;
            byte[]? rogue = null;
            if (_model is not null && learned > 0)
            {
                using var buffer = new MemoryStream();
                _model.Save(buffer);
                rogue = buffer.ToArray();
            }
                record = record with { ProfileKey = _profile, ProfileVersion = ProfileVersion,
                ProfileRevision = ++_revision, EvolutionState = _progress.Save(_policy),
                RogueCheckpoint = rogue, HistoryKey = _historyKey };
            Log("combat.learning.cycle", new() { ["battleId"] = record.BattleId, ["entryId"] = record.EntryId,
                ["observationVersion"]=t.ObservationVersion, ["frames"]=t.Observations.Count,
                ["feedbackFrames"]=t.Observations.Count(x=>x.After is not null),
                ["powerFrames"]=t.Observations.Count(x=>x.Before.Power is not null),
                ["auraSamples"]=t.Effects.Count, ["eligible"] = t.Clean, ["cycleComplete"] = t.Complete, ["cycleMs"] = t.CycleMs,
                ["selectionMs"] = t.SelectionMs, ["searchMs"] = t.SearchMs, ["lootMs"] = t.LootMs,
                ["postMs"] = t.PostMs, ["careMs"] = t.CareMs, ["healthLoss"] = t.HealthLoss, ["waitMs"] = t.WaitMs,
                ["previousBattles"] = previousBattles, ["stageSamples"] = _policy.Samples, ["trials"] = _policy.Trials,
                ["promoted"] = _policy.Promotions - promoted, ["rolledBack"] = _policy.Rollbacks - rolled,
                ["offeredRevision"] = _revision, ["bytes"] = record.EvolutionState.Length });
        }
        return record with { Timeline = JsonSerializer.SerializeToUtf8Bytes(t), ProfileKey = _profile,
            ProfileRevision = _revision, ProfileVersion = ProfileVersion };
    }
}
