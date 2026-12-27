using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal enum CombatLearningMode { Off, Collect, Shadow, Adaptive }

// One owner on the worker's combat loop. Never retains a live snapshot or reads the device.
// Only immutable, completed records cross to the asynchronous writer.
internal sealed partial class CombatLearningSession
{
    private readonly byte _classId;
    private readonly ICombatSink _sink;
    private readonly IAppLogger _logger;
    private readonly TimeProvider _time;
    private readonly RecentSkillLoss _recentLoss;
    private readonly CombatLearningMode _mode;
    private RogueLearningModel? _model;
    private string? _historyKey;
    private SkillGameSession? _scope;
    private Guid _target;
    private uint _entry;
    private int? _level, _playerLevel;
    private string? _exclusion;
    private long _start;
    private readonly List<CombatStep> _steps = [];
    private readonly Dictionary<Guid, (CombatRecord Record, long Start)> _deferred = [];
    private bool _faulted;
    internal Action<SkillGameSession,Guid,HuntSkill>? SkillObserved { get; set; }

    internal CombatLearningSession(byte classId, ICombatSink sink, IAppLogger logger,
        CombatLearningMode mode, TimeProvider? clock = null, RogueLearningModel? model = null,
        SkillGameSession? owner = null, string? historyKey = null)
    {
        _classId = classId;
        _sink = sink;
        _logger = logger;
        _time = clock ?? TimeProvider.System;
        _recentLoss = new(_time);
        _mode = mode;
        _scope = owner;
        _historyKey = owner.HasValue ? historyKey : null;
        if (classId == 4 && mode is CombatLearningMode.Shadow or CombatLearningMode.Adaptive)
            _model = model ?? LoadModel();
        Log("combat.learning.started", new() { ["classId"] = classId, ["mode"] = mode.ToString(),
            ["samples"] = _model?.Samples ?? 0, ["policy"] = _model is null ? "none" : RogueLearningModel.ModelName });
    }

    private RogueLearningModel? LoadModel()
    {
        try { return RogueLearningModel.Load(); }
        catch (Exception error) { Fault(error); return null; }
    }

    internal void Begin(HuntWorld world, NearbyMonster? monster, bool exclude)
    {
        if (_scope is { } previous && previous != world.Session)
            ObserveWorld(world, HuntState.Acquire);
        End();
        FinishCycle(false);
        ResetThrow();
        if (_mode == CombatLearningMode.Off || _faulted || world.Target.Id == Guid.Empty) return;
        FinishDeferred(world.Target.Id, killed: false);
        _scope = world.Session;
        _target = world.Target.Id;
        _start = _time.GetTimestamp();
        if (monster?.Id != _target) monster = null;
        _entry = monster?.EntryId ?? 0;
        _level = monster?.Level ?? world.Target.Level;
        SetBattleLevel(world.PlayerLevel);
        _exclusion = exclude ? "defense_or_contest" : world.Target.BlockedByClaim || monster is { Tapped: true }
            ? "claimed" : monster is { IsElite: true } ? "elite" : world.IsPetAttacking(_target) ? "pet" : null;
        StartCycle(world, monster);
    }

    private bool Matches(SkillCombatFrame frame) => _target != Guid.Empty &&
        frame.Target == _target && _scope == frame.Session && !_faulted;
    private int Offset => (int)Math.Clamp(_time.GetElapsedTime(_start).TotalMilliseconds, 0, int.MaxValue);

    internal void CheckReceipt(SkillCombatFrame frame, bool? acknowledged)
    {
        if (!Matches(frame)) return;
        _receipt = (frame.GameTick, acknowledged);
        if (acknowledged == true) return;
        _exclusion ??= "input_unacknowledged";
        Log("combat.learning.excluded", new() { ["gameTick"] = frame.GameTick, ["reason"] = "input_unacknowledged" });
    }

    // A trial remains blocked until a newer, acknowledged result confirms it.
    private readonly HashSet<(SkillGameSession Session, uint Spell)> _blockedUtility = [];
    private readonly HashSet<(SkillGameSession Session, uint Spell)> _triedUtility = [];
    private readonly HashSet<(SkillGameSession Session, uint Spell)> _unconfirmedUtility = [];

    internal CombatPreferences GuardUtility(SkillCombatFrame frame, CombatPreferences style)
    {
        if (_unconfirmedUtility.Count == 0) return style;
        var spent = style.SpentUtility?.ToHashSet() ?? [];
        foreach (var (session, spell) in _unconfirmedUtility)
            if (frame.Session == session) spent.Add(spell);
        return style with { SpentUtility = spent };
    }

    internal CombatPreferences Propose(SkillCombatFrame frame, AccountSkillSettings skills, CombatPreferences style)
    {
        if (!Matches(frame) || !ActiveModel || _model is null || _exclusion is not null ||
            !style.Enabled)
            return style;
        try
        {
            if (CanExplore && skills.Enabled && skills.SelectionMode != SkillSelectionMode.Manual &&
                frame.Rogue is { } state)
            {
                foreach (var skill in skills.Priority)
                    if (skills.Discovered.Contains(skill.SpellId) && !skills.IsDisabled(skill) &&
                        !_triedUtility.Contains((frame.Session, skill.SpellId)) &&
                        RoguePlanner.CanTrial(frame, skill, skills.Rogue, style))
                        return style with { Advice = new(frame.Session, frame.Target, state, skill.SpellId)
                            { UtilityTrial = true, Tick = frame.GameTick } };
            }
            if (style.Finisher <= 0) return style;
            if (TrySequence(frame,skills,style,out var learned)) return learned;
            if (!RoguePlanner.CanCompare(frame, skills.Priority, skills.Rogue, out var builder, out var finisher)) return style;
            var s = frame.Rogue!;
            var prediction = _model.Predict(new(s.Health, s.MaximumHealth, s.Energy, s.Points, builder, finisher));
            if (_profile is not null && RoguePlanner.Choose(frame, skills.Priority, skills.Rogue, style).SpellId == builder)
            {
                var selected = Decide("melee", "build", ["build", "finish"],
                    $"{s.Points}-{(s.Health - 1)/12}-{s.MaximumHealth/100}-{s.Energy/40}",
                    SafeToExperiment(frame) && !(prediction.Trusted && prediction.SpellId == builder));
                return selected == "finish" ? style with { Advice = new(frame.Session, frame.Target, s, finisher) } : style;
            }
            if (_mode == CombatLearningMode.Adaptive && prediction.Trusted && prediction.SpellId == finisher)
                return style with { Advice = new(frame.Session, frame.Target, s, prediction.SpellId) };
        }
        catch (Exception error) { Fault(error); }
        return style;
    }

    internal void RogueStep(SkillCombatFrame frame, AccountSkillSettings skills, CombatPreferences original,
        RogueDecision decision, bool submitted)
    {
        if (!Matches(frame) || frame.Rogue is not { } s) return;
        try
        {
            var baseline = RoguePlanner.Choose(frame, skills.Priority, skills.Rogue, original);
            var builder = skills.Priority.FirstOrDefault(x => RoguePlanner.Identify(x) == RogueAction.Build)?.SpellId ?? 0;
            var finish = skills.Priority.FirstOrDefault(x => RoguePlanner.Identify(x) == RogueAction.Finish)?.SpellId ?? 0;
            var ready = skills.Priority.Where(x => original.SpentUtility?.Contains(x.SpellId) != true && RoguePlanner.Available(frame, x, skills.Rogue,
                    utilityTrial: decision.Preference == "utility_trial" && x.SpellId == decision.SpellId))
                .Select(x => x.SpellId).ToArray();
            var prediction = _model?.Predict(new(s.Health, s.MaximumHealth, s.Energy, s.Points, builder, finish));
            var suggestion = prediction?.SpellId ?? 0;
            if (decision.Preference == "utility_trial")
            {
                suggestion = decision.SpellId;
                // Allow one retry for a transient pre-dispatch target change.
                if (submitted || !_blockedUtility.Add((frame.Session, suggestion)))
                    _triedUtility.Add((frame.Session, suggestion));
                if (submitted) _unconfirmedUtility.Add((frame.Session, suggestion));
            }
            var changed = submitted && decision.Preference is "learned_finish" or "learned_sequence" or "utility_trial" &&
                decision.SpellId != baseline.SpellId;
            if(_sequencePending is { } forecast) suggestion=forecast.Suggested;
            var step = new CombatStep(Offset, frame.GameTick, s.Health, s.MaximumHealth, s.Energy, s.Points,
                builder, finish, baseline.SpellId, suggestion, submitted ? decision.SpellId : 0,
                decision.Preference ?? decision.Reason, submitted ? "pending" : "blocked")
            {
                Candidates = ready, Prediction = prediction?.Reason, Intervened = changed,
                Distance = frame.RangedStatus(decision.SpellId)?.Distance ?? frame.MeleeDistance
            };
            var index=_steps.Count;
            Append(frame, step);
            if (_steps.Count==index) return;
            RecordSequence(index,step,frame,skills,original);
            if (decision.Action is RogueAction.Build or RogueAction.Finish)
                Outcome("melee", decision.Action == RogueAction.Finish ? "finish" : "build", submitted ? "pending" : "blocked");
            Outcome("wait", "strike", submitted ? "pending" : "blocked");
            if (prediction is { } p && (p.SpellId != 0 || s.Points is 2 or 3))
                Log("combat.learning.decision", new()
                {
                    ["gameTick"] = frame.GameTick, ["entryId"] = _entry, ["points"] = s.Points,
                    ["health"] = s.Health, ["energy"] = s.Energy, ["baseline"] = step.Baseline,
                    ["suggested"] = suggestion, ["spellId"] = step.SpellId, ["reason"] = p.Reason,
                    ["buildSamples"] = p.BuildCount, ["finishSamples"] = p.FinishCount,
                    ["buildMs"] = p.BuildMs, ["finishMs"] = p.FinishMs, ["intervened"] = changed
                });
        }
        catch (Exception error) { Fault(error); }
    }

    internal void OtherStep(SkillCombatFrame frame, uint spell, string reason, SkillClose? close=null)
    {
        if (!Matches(frame)) return;
        var s = frame.Rogue;
        // A missing combo-point snapshot is not a zero-point decision.
        if (_classId==4 && s is null) _exclusion ??= "missing_rogue_state";
        Append(frame, new(Offset, frame.GameTick, s?.Health ?? frame.EnemyHealth?.Current ?? 0, s?.MaximumHealth ?? frame.EnemyHealth?.Maximum ?? 0, s?.Energy ?? 0,
            s?.Points ?? 0, 0, 0, close?.Baseline ?? spell, close?.Suggested ?? 0, spell, reason, "pending")
            { Candidates = close is null ? [spell] : [close.Baseline,close.Suggested],
              Intervened = close != null && spell != close.Baseline,
              Distance = frame.RangedStatus(spell)?.Distance ?? frame.TargetDistance ?? frame.MeleeDistance });
        if (close != null) Outcome("closer",_skillGroups[spell],"pending");
    }

    private void Append(SkillCombatFrame frame, CombatStep step)
    {
        step = step with { Acknowledged = _receipt is { } r && r.Tick == step.Tick && step.SpellId != 0 ? r.Value : null,
            PlayerHealth = frame.PlayerHealth?.Current, MaxEnergy = frame.Rogue?.Maximum,
            Busy = frame.Busy, GlobalCooldown = frame.GlobalCooldown };
        _receipt = null;
        if (_steps.Count >= 128) { _exclusion ??= "step_limit"; return; }
        if (_steps.Count > 0 && _steps[^1].Tick == step.Tick && _steps[^1].SpellId == step.SpellId) return;
        if (_steps.Count!=0 && _steps[^1].Feedback=="pending") PublishSkill(_target);
        CaptureInput(frame,step);
        _steps.Add(step);
    }

    internal void Feedback(SkillCombatFrame frame, uint spell, string outcome, bool delayedCast=false)
    {
        if (!Matches(frame) || _steps.Count == 0) return;
        var step = _steps[^1];
        if (step.SpellId != spell || step.Feedback != "pending") return;
        var action=_timeline.Observations.LastOrDefault();
        var latest=action?.LastRetryTick ?? step.Tick;
        if (unchecked((int)(frame.GameTick-latest))<=0)
        {
            // A terminal failure without fresh telemetry must not later become a kill_pending label.
            if (outcome is "interrupted" or "no_effect")
            {
                _steps[^1]=step with {Feedback="stale_feedback"};
                _exclusion ??= "stale_feedback";
                PublishSkill(_target);
                ResolveSequence(_steps.Count-1,"interrupted");
            }
            return;
        }
        if (action is not null && action.StepIndex==_steps.Count-1)
        {
            action.After=Capture(frame);
            action.DelayedCast=delayedCast;
            action.AfterCooldownMs=RemainingCooldown(frame,spell);
        }
        _steps[^1] = step with { Feedback = outcome, AfterHealth = frame.Rogue?.Health ?? frame.EnemyHealth?.Current,
            AfterPoints = frame.Rogue?.Points, AfterEnergy = frame.Rogue?.Energy, FeedbackMs = Offset - step.OffsetMs };
        if (step.Reason == "utility_trial" && outcome == "confirmed" && step.Acknowledged == true)
            _unconfirmedUtility.Remove((frame.Session, spell));
        ResolveSequence(_steps.Count-1,outcome);
        if (_classId != 4 && step.Suggested != 0 && _skillGroups.TryGetValue(spell,out var group))
            Outcome("closer",group,outcome);
        if (spell != 0 && (spell == step.Finisher || spell == step.Builder))
        {
            Outcome("melee", spell == step.Finisher ? "finish" : "build", outcome);
            Outcome("wait", "strike", outcome);
        }
        if (frame.BlockedByClaim) _exclusion ??= "claimed";
        if ((frame.Rogue?.Health ?? frame.EnemyHealth?.Current) > step.Health && step.Health > 0) _exclusion ??= "health_increase";
        PublishSkill(_target);
    }

    internal void ObserveChase(SkillCombatFrame frame, int elapsedMs)
    {
        if (!Matches(frame) || elapsedMs <= 0 || _steps.Count == 0) return;
        var step = _steps[^1];
        // Initial approach after an opener is not evidence that a damaged monster fled.
        if (step.Builder == 0 || step.SpellId == 0) return;
        _steps[^1] = step with { ChaseMs = (int)Math.Min(int.MaxValue, (long)step.ChaseMs + elapsedMs),
            ChaseHealth = step.ChaseHealth ?? frame.Rogue?.Health };
    }

    internal void Kill(SkillGameSession session, Guid target)
    {
        if (session != _scope) return;
        if (target == _target) End("kill");
        else FinishDeferred(target, killed: true);
    }

    internal void CloseDeferred()
    {
        foreach (var target in _deferred.Keys.ToArray()) FinishDeferred(target, killed: false);
    }

    internal void FinishDeferred(Guid target, bool killed)
    {
        if (!_deferred.Remove(target, out var entry) || _faulted) return;
        try
        {
            var record = entry.Record;
            if (killed)
                record = record with { EndedAt = _time.GetUtcNow(), Outcome = "kill",
                    DurationMs = (long)_time.GetElapsedTime(entry.Start).TotalMilliseconds };
            Commit(record, "deferred_defense");
        }
        catch (Exception error) { Fault(error); }
    }

    internal void End(string outcome = "interrupted", bool defer = false)
    {
        if (_target == Guid.Empty) return;
        var target = _target;
        _target = Guid.Empty;
        try
        {
            if (_faulted) return;
            int duration = Offset;
            if (outcome == "kill" && _steps.Count > 0 && _steps[^1].Feedback == "pending")
            {
                _steps[^1] = _steps[^1] with { Feedback = "kill_pending" };
                ResolveSequence(_steps.Count-1,"kill_pending");
            }
            var max = _steps.Count == 0 ? 0 : _steps.Max(x => x.MaxHealth);
            if (defer) _exclusion = "deferred_defense";
            if (outcome == "claimed") _exclusion ??= "claimed";
            if (_steps.Any(x => x.MaxHealth > 0 && x.MaxHealth != max)) _exclusion ??= "health_scale_changed";
            if (_exclusion is not null && _steps.Count != 0) _steps[0] = _steps[0] with { Exclusion = _exclusion };
            if (_steps.Count!=0 && _steps[^1].Feedback is "pending" or "kill_pending") PublishSkill(target);
            var mixed = _exclusion is not null;
            var record = new CombatRecord(_battleId, _time.GetUtcNow(), _classId, _playerLevel, _entry, _level,
                max, duration, outcome, mixed, _steps.ToArray());
            CloseWait();
            _timeline.Exclusion = _exclusion;
            if (_timeline.FinalHealth is { } final && _timeline.InitialHealth is { } initial)
                _timeline.HealthLoss = Math.Max(0, initial - final);
            if (defer && _deferred.Count < 16)
                _deferred[target] = (record with { Timeline = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(_timeline),
                    ProfileKey = _profile, ProfileRevision = _revision, ProfileVersion = ProfileVersion }, _start);
            else if (_profile is not null && outcome == "kill" && !mixed)
            {
                _settling = record;
                _phase = HuntState.Fight;
                _diedAt = _phaseStart = _time.GetTimestamp();
                return;
            }
            else Commit(record, _exclusion);
            NewCycle();
        }
        catch (Exception error) { Fault(error); }
        finally
        {
            _steps.Clear();
            _blockedUtility.Clear();
            _triedUtility.Clear();
            _unconfirmedUtility.Clear();
        }
    }

    private void Commit(CombatRecord record, string? exclusion)
    {
        var before = _model?.Samples ?? 0;
        if (record.Outcome == "kill" && !record.Contested && _model is not null && ActiveModel)
        {
            foreach (var sample in RogueLearningModel.TrainingRows(record.Steps, record.DurationMs))
                _model.Observe(sample.State, sample.SpellId, sample.RemainingMs);
            if (_model.Samples > before) record = record with { HistoryKey = _historyKey };
        }
        if (record.Timeline is null) record = FinalizeTimeline(record, (_model?.Samples ?? 0) - before);
        _sink.Enqueue(record);
        Log("combat.learning.battle", new() { ["battleId"] = record.BattleId, ["entryId"] = record.EntryId, ["outcome"] = record.Outcome,
            ["classId"] = record.ClassId, ["playerLevel"] = record.PlayerLevel, ["targetLevel"] = record.TargetLevel,
            ["maxHealth"] = record.MaxHealth, ["confirmedSteps"] = record.Steps.Count(s => s.Feedback=="confirmed"),
            ["pendingKillSteps"] = record.Steps.Count(s => s.Feedback=="kill_pending"),
            ["ineffectiveSteps"] = record.Steps.Count(s => s.Feedback=="no_effect"),
            ["durationMs"] = record.DurationMs, ["steps"] = record.Steps.Length, ["excluded"] = record.Contested,
            ["exclusion"] = exclusion, ["chaseMs"] = record.Steps.Sum(s => (long)s.ChaseMs),
            ["learned"] = (_model?.Samples ?? 0) - before, ["samples"] = _model?.Samples ?? 0,
            ["interventions"] = record.Steps.Count(s => s.Intervened) });
    }

    private void Fault(Exception error)
    {
        _faulted = true;
        try { _logger.Error("combat.learning.disabled", error); } catch { /* Keep combat independent of diagnostics. */ }
    }

    private void Log(string name, Dictionary<string, object?> fields)
    {
        try { _logger.Info(name, fields); } catch { /* A broken learning log cannot cancel a fight. */ }
    }
}
