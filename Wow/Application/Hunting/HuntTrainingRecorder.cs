using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed record SearchEvidence(Guid Generation,HuntSearch Search);
internal sealed record ApproachChange(Guid Generation, Guid Previous, string Reason, double? PreviousWalk = null, bool? SurveyComplete = null, Guid? Trial = null);
internal sealed record ApproachObservation(Guid Generation, Guid Target, ApproachPlan Plan);
internal sealed record RetainedObservation(Guid Generation, Guid Target, RetainedApproach Costs, bool? SurveyComplete = null, Guid? Trial = null);
internal sealed record ApproachCandidates(Guid[] Ids,double Range,Guid Generation,
    (Guid Id,string Reason,double Distance)[] Filtered,int? Suggestion=null,string? Revision=null);

internal sealed record PatrolObservation(Guid Generation,Guid Enemy,PatrolDecision Decision);
internal readonly record struct HuntTrainingContext(HuntState Phase, bool LeavingDanger, Guid? Battle,
    Guid Nominated = default, Guid Engaged = default, int ConfirmedKills = 0, ExitDecision? Exit = null,
    SkillGameSession? ExitSession = null, RetreatEvent? Retreat = null, SkillGameSession? Owner = null,
    TargetChoice? Choice = null, Guid ChoiceId = default, Guid LastKill = default, Guid Intended = default,
    PullWait? Pull = null,PullShift? Shift = null,ChainTrace? Chain = null,
    Guid ChainOriginal = default,Guid ChainNext = default,SupplyCounts? Supplies = null,PackMove? Formation = null,
    HuntPlaceMemory? Places=null,int? Blocks=null,RespawnMonitor? Respawns=null,HuntReturnDecision? ReturnPath=null,Guid ReturnGeneration=default,HuntReturnResult? ReturnResult=null,ApproachCandidates? Candidates=null,SearchEvidence? Evidence=null,PatrolObservation? Patrol=null, ApproachChange? Change=null, ApproachObservation? Planned=null, RetainedObservation? Retained=null, FightEstimate? Fight=null, Guid FightTarget=default);

// Only receives values already published for the hunt. It cannot request reads or issue input.
internal sealed class HuntTrainingRecorder(Guid player, byte classId, string mode,
    Action<HuntTrainingFrame> submit, Func<HuntTrainingContext> context,
    TimeProvider clock, MonsterAvoidanceSettings? avoidance = null, HuntPolicy? policy = null,
    HuntLossModel? capacityModel = null, HuntLossModel? finishModel = null,HuntLossModel? packModel = null,HuntLossModel? approachModel=null,HuntLossModel? cycleModel=null,HuntLossModel? patrolModel=null,HuntLossModel? clearanceModel=null,HuntLossModel? routeLossModel=null, HuntLossModel? switchRiskModel=null)
{
    internal ChainSignal? CurrentChain { get; private set; }
    internal PackSignal? CurrentPack { get; private set; }
    private readonly PackReadiness? _pack=policy?.ApplyPack==true && packModel!=null ? new() : null;
    private PackMove? _lastFormation;
    private ChainTrace? _lastChain;
    private readonly HuntCapacity? _capacity=capacityModel==null ? null : new();
    private readonly HuntRules? _rules = avoidance == null ? null : new(avoidance.DangerRadius,
        avoidance.DangerLevelDifference, avoidance.GroupDistance, avoidance.GroupRadius, avoidance.LowAggressorRadius);
    private readonly Dictionary<Guid,int> _tokens = [];
    private readonly List<HuntSkill> _skills = [];
    internal void Skill(SkillGameSession session,Guid target,HuntSkill action)
    {
        if (_session!=session || target==Guid.Empty || _skills.Count>=8) return;
        var current=context();
        var sample=action with { Token=Token(target),Proactive=current.Owner==session && current.Battle==action.Battle
            ? current.Intended==target : null };
        if (sample.Valid() && !_skills.Any(s=>s.Battle==sample.Battle && s.Step==sample.Step)) _skills.Add(sample);
    }
    private SkillGameSession? _session;
    private HuntReturnDecision? _lastReturn;
    private HuntReturnResult? _lastReturnResult;
    private Guid _run, _generation;
    private long _version, _last, _surveyAt;
    private int _seq;
    private Guid _observedIntent;
    private ApproachChange? _lastChange;
    private ApproachObservation? _lastPlan;
    private RetainedObservation? _lastRetained;
    private ExitDecision? _lastExit;
    private long _lastPatrolSurvey;
    private RetreatEvent? _lastRetreat;
    private TargetChoice? _lastChoice;
    private long _searchSurvey;
    private string? _searchKind;
    private HuntAreaSearch? _lastArea;
    private PullWait? _lastPull;
    private PullShift? _lastShift;
    private HuntMonsters? _survey;
    private HuntMonsters? _previousSurvey, _oldestSurvey;
    private long _previousAt, _oldestAt;
    private (HuntTrainingContext, HuntLife, bool?, Guid) _prior;

    internal void Survey(HuntMonsters? value)
    {
        if (ReferenceEquals(_survey, value)) return;
        var now = clock.GetTimestamp();
        if (value == null || value.Session != _session || _survey == null)
            _oldestSurvey = _previousSurvey = null;
        else if (_previousSurvey == null || clock.GetElapsedTime(_previousAt,_surveyAt).TotalMilliseconds >= 300)
        {
            (_oldestSurvey, _oldestAt) = (_previousSurvey, _previousAt);
            (_previousSurvey, _previousAt) = (_survey, _surveyAt);
        }
        _survey = value?.Session == _session ? value : null;
        _surveyAt = now;
    }

    // Use exactly the survey which produced the candidate list. Do not sample again
    // when the choice is later written alongside the next published world.
    internal ClearanceChoice? CaptureClearance(HuntWorld world,Guid generation,long survey,long observed,
        TargetChoice pick,Guid[] ids)
    {
        if (generation==Guid.Empty || generation!=_generation || _session!=world.Session ||
            policy?.HuntMode!="Free" || _rules==null || world.PlayerInCombat!=false || !world.PeaceConfirmed ||
            world.Life!=HuntLife.Alive || world.Target.Defending || world.LocalPets.Any(p=>p.InCombat) ||
            world.PlayerLevel is not >0 || ids.Length is <2 or >3 || ids.Length!=pick.Options.Length ||
            ids.Contains(Guid.Empty) || ids.Distinct().Count()!=ids.Length ||
            pick.Started-observed is <0 or >500 || survey<=_version ||
            _oldestSurvey is not {Publication:>0} oldest || _previousSurvey is not {} previous ||
            _survey is not {} latest || latest.Publication!=survey ||
            oldest.Publication>=previous.Publication || previous.Publication>=survey ||
            clock.GetElapsedTime(_surveyAt,clock.GetTimestamp()).TotalMilliseconds is <0 or >500 ||
            latest.Units.Any(world.IsDefenseTarget) || !Clear(latest) || !Clear(previous) || !Clear(oldest)) return null;
        static bool Clear(HuntMonsters s)=>!s.Incomplete && s.Contacts.Count==0;
        var a=clock.GetElapsedTime(_oldestAt,_previousAt).TotalSeconds;
        var b=clock.GetElapsedTime(_previousAt,_surveyAt).TotalSeconds;
        if (a is <=0 or >2 || b is <=0 or >2 || a+b<.6) return null;
        var radius=(double)_rules.LowAggressorRadius;
        int incoming=-1;
        var motions=new CandidateMotion[ids.Length];
        var origin=world.Position.Point;
        for(int i=0;i<ids.Length;i++)
        {
            NearbyMonster? Find(HuntMonsters s)
            {
                NearbyMonster? match=null;
                foreach(var unit in s.Units)
                {
                    if (unit.Id!=ids[i]) continue;
                    if (match!=null || unit.Rank==null || !unit.Aggressive || unit.Tapped ||
                        unit.IsElite || unit.Level is not >0 || unit.Position==null) return null;
                    match=unit;
                }
                return match;
            }
            var first=Find(oldest);
            var middle=Find(previous);
            var last=Find(latest);
            if (first==null || middle==null || last==null || first.EntryId!=last.EntryId ||
                middle.EntryId!=last.EntryId || last.Level-world.PlayerLevel!=pick.Options[i].LevelGap ||
                pick.Options[i].LevelGap>=_rules.DangerLevelDifference || world.IsPetAttacking(last.Id)) return null;
            var start=first.Position!.Value;
            var end=last.Position!.Value;
            var tracked=Track(last,new(1,last.EntryId,last.Level,(int?)last.Rank,true,false,null,null,null));
            if (tracked.VelocityX==null && (DistanceSq(start,end)>.01 || DistanceSq(middle.Position!.Value,end)>.01))
                return null;
            var motion=motions[i]=new(last.EntryId,(double)(end.X-origin.X),(double)(end.Y-origin.Y),
                (double)(end.Z-origin.Z),tracked.VelocityX??0,tracked.VelocityY??0);
            if (!motion.Valid(pick.Options[i])) return null;
            if (motion.Enters(radius)==null) continue;
            if (incoming>=0) return null;
            incoming=i;
        }
        if (incoming<0) return null;
        var result=new ClearanceChoice(world.Position.MapId,survey,observed,radius,motions,incoming,null);
        return clearanceModel==null ? result:result with {Scores=result.Score(classId,pick,clearanceModel)};
    }

    private int Token(Guid id)
    {
        if (id == Guid.Empty) return 0;
        if (!_tokens.TryGetValue(id, out var token)) _tokens.Add(id, token = _tokens.Count + 1);
        return token;
    }

    internal void Observe(HuntWorld world, Guid generation, long version, bool moving,
        CombatPressure? pressure = null, HuntMonsters? publishedSurvey = null, int publishedAgeMs = -1)
    {
        CurrentChain=null;
        CurrentPack=null;
        if (world.Session != _session || generation != _generation)
        {
            _session = world.Session;
            _generation = generation;
            _oldestSurvey = _previousSurvey = _survey = null;
            _skills.Clear();
            _version = 0;
            _searchSurvey=0;
            _lastPatrolSurvey=0;
            _searchKind=null;
            _lastArea=null;
            _seq = 0;
        }
        if (world.Session.Player != player || generation == Guid.Empty || version <= _version) return;
        _version = version;
        var current = context();
        var returnPath=current.Owner==world.Session && current.ReturnGeneration==generation &&
            current.ReturnPath!=_lastReturn ? current.ReturnPath : null;
        _lastReturn=current.ReturnPath;
        var returnResult=current.Owner==world.Session && current.ReturnGeneration==generation &&
            current.ReturnResult!=_lastReturnResult ? current.ReturnResult : null;
        _lastReturnResult=current.ReturnResult;
        var choice = current.Owner == world.Session && current.ChoiceId != Guid.Empty &&
            !ReferenceEquals(current.Choice,_lastChoice) ? current.Choice : null;
        _lastChoice = current.Choice;
        var pull = current.Owner==world.Session && current.Pull!=_lastPull ? current.Pull : null;
        _lastPull=current.Pull;
        var chain=current.Owner==world.Session && current.Chain!=_lastChain ? current.Chain : null;
        _lastChain=current.Chain;
        var formation=current.Owner==world.Session && current.Formation!=_lastFormation ? current.Formation : null;
        _lastFormation=current.Formation;
        var shift=current.Owner==world.Session && current.Shift!=_lastShift ? current.Shift : null;
        _lastShift=current.Shift;
        var retreat = current.Owner == world.Session && current.Retreat != _lastRetreat ? current.Retreat : null;
        _lastRetreat = current.Retreat;
        if (retreat?.FirstPlan is {} retreatPlan && retreatPlan.Survey>=version) retreat=retreat with {FirstPlan=null};
        var exit = current.ExitSession == world.Session && current.Exit != _lastExit ? current.Exit : null;
        _lastExit = current.Exit;
        var phase = current.Phase;
        var escaping = current.LeavingDanger;
        var at=clock.GetUtcNow().ToUnixTimeMilliseconds();
        PatrolDecision? patrol=null;
        if (current.Owner==world.Session && current.Patrol is {} observationPatrol &&
            observationPatrol.Generation==generation && observationPatrol.Decision.Survey>_lastPatrolSurvey &&
            observationPatrol.Decision.Survey<version && observationPatrol.Decision.Map==world.Position.MapId &&
            at-observationPatrol.Decision.At is >=0 and <=6000 && policy?.Reposition==true)
        {
            patrol=observationPatrol.Decision with {Enemy=Token(observationPatrol.Enemy)};
            if (routeLossModel!=null && policy.RouteLossModel==routeLossModel.Revision &&
                patrol.EscapePreview is {Complete:true,ClearSeparation:>0})
                patrol=patrol with {RouteLoss=patrol.ScoreRoute(classId,routeLossModel)};
            if (policy.RouteTrial!=true || patrol.RouteLoss==null) patrol=patrol with {Trial=null};
            _lastPatrolSurvey=patrol.Survey;
        }
        var search=current.Owner==world.Session &&
            current.Evidence is { } observation && observation.Generation==generation &&
            (observation.Search.Area is {} area ? policy?.HuntMode=="Path" && area.Valid(world.Position.MapId) :
                policy?.HuntMode=="Free") &&
            observation.Search.Survey>_searchSurvey && observation.Search.Survey<version &&
            at-observation.Search.Started is >=0 and <=1500 ? observation.Search : null;
        // A new survey number alone must not force a frame on every controller tick.
        var state = (current with {Evidence=null, Retained=null}, world.Life, world.PlayerInCombat, world.Target.Id);
        var now = clock.GetTimestamp();
        var urgent = current.Places?.Pending==true || escaping || current.Retreat?.Result == "running" || world.PlayerInCombat == true || phase == HuntState.Fight;
        bool pendingVeto = current.Retained is { Costs.ModelVeto: true } veto &&
            !ReferenceEquals(veto, _lastRetained) && veto.Generation == generation &&
            veto.Target == _observedIntent && current.Intended == veto.Target;
        if (!pendingVeto && patrol==null && current.Respawns?.HasActions!=true && _skills.Count==0 && pressure == null && _seq > 0 && state == _prior && (search==null || search.Kind==_searchKind && search.Area==_lastArea) && clock.GetElapsedTime(_last, now).TotalMilliseconds < (urgent ? 1000 : 4000))
            return;
        if (_seq == 0 || _tokens.Count > 4096)
        {
            _run = Guid.NewGuid();
            _seq = 0;
            _tokens.Clear();
            _skills.Clear();
        }
        if (choice?.Respawn?.Forecast.KillSeq>_seq || _seq==0 && choice?.Respawn!=null) choice=null;
        if(search!=null) { _searchSurvey=search.Survey; _searchKind=search.Kind; _lastArea=search.Area; }
        _prior = state;
        _last = now;

        var p = world.Position.Point;
        int? age = null, visible = null, threats = null, confirmedThreats = null;
        HuntUnit[]? units = null;
        // A published survey can be useful even when the pressure monitor has no result.
        var usePublished = publishedSurvey?.Session == world.Session &&
            publishedSurvey.Publication > 0 && publishedSurvey.Publication < version;
        var source = usePublished || pressure != null ? publishedSurvey : _survey;
        double elapsedMs = pressure?.SurveyMs ?? (usePublished
            ? publishedAgeMs
            : clock.GetElapsedTime(_surveyAt, now).TotalMilliseconds);
        long? surveyVersion=null;
        if (source is { } survey && survey.Session == world.Session && elapsedMs is >= 0 and <= 1500)
        {
            age = (int)elapsedMs;
            visible = survey.Units.Count;
            if (survey.Publication>0 && survey.Publication<version) surveyVersion=survey.Publication;
            threats = survey.Units.Count(world.IsDefenseTarget);
            if (survey.SurveyIssue != null)
            {
                confirmedThreats = threats;
                if (threats > 0 && (survey.CarriedUnits.Count > 0 || survey.InheritedTargets.Count > 0))
                    confirmedThreats = survey.Units.Count(u => world.IsDefenseTarget(u) &&
                        !survey.CarriedUnits.Contains(u.Id) && !survey.InheritedTargets.Contains(u.Id));
            }
            units = survey.Units.Where(u => u.Id != Guid.Empty)
                .OrderByDescending(u => world.IsDefenseTarget(u))
                .ThenByDescending(u => u.Id == world.Target.Id || u.Id == current.Nominated)
                .ThenBy(u => u.Position is { } pos ? DistanceSq(pos, p) : double.MaxValue)
                .Take(24).Select(u => Describe(u)).ToArray();
            HuntUnit Describe(NearbyMonster u)
            {
                var observed=surveyVersion!=null && !survey.Incomplete && survey.Contacts.Count==0 &&
                    world.IsDefenseTarget(u) && u.Health>0 && u.MaxHealth>=u.Health;
                var unit = new HuntUnit(Token(u.Id), u.EntryId, u.Level, (int?)u.Rank,
                    u.Aggressive, world.IsDefenseTarget(u), (float?)u.Position?.X, (float?)u.Position?.Y,
                    (float?)u.Position?.Z)
                {
                    ThreatSide = !world.IsDefenseTarget(u) ? null :
                        u.Target == world.Session.Player ? "player" : "pet",
                    PetAttacking = world.IsPetAttacking(u.Id),Tapped=u.Tapped,
                    Carried = survey.CarriedUnits.Contains(u.Id),
                    InheritedFaction = survey.InheritedFactions.Contains(u.Id),
                    InheritedTarget = survey.InheritedTargets.Contains(u.Id),
                    Health=observed ? u.Health : null,Maximum=observed ? u.MaxHealth : null
                };
                return ReferenceEquals(survey,_survey) ? Track(u,unit) : unit;
            }
        }
        if (choice!=null && current.Candidates is { } candidates && candidates.Generation==generation &&
            candidates.Ids.Length==choice.Options.Length && candidates.Ids[choice.Selected]==current.ChoiceId &&
            candidates.Ids.Distinct().Count()==candidates.Ids.Length && !candidates.Ids.Contains(Guid.Empty))
        {
            var trace=new ApproachTrace(candidates.Ids.Select(Token).ToArray(),candidates.Range)
            {
                Filtered=candidates.Filtered.Length==0?null:candidates.Filtered.Select(x=>
                    new FilteredTarget(Token(x.Id),x.Reason,x.Distance)).ToArray()
            };
            if (policy?.ApproachModel==null) choice=choice with {Approach=trace};
            else if (approachModel?.Revision==policy.ApproachModel && approachModel.Model==ApproachTrace.Family)
                choice=choice with {Approach=trace with {Scores=trace.Score(classId,choice,approachModel),
                    Suggested=candidates.Revision==approachModel.Revision?candidates.Suggestion:null}};
        }
        if (choice?.Clearance is {} clearance && (choice.Approach==null || clearance.Survey>=version ||
            clearance.Map!=world.Position.MapId || at-choice.Started is <0 or >6000 ||
            clearanceModel?.Revision!=policy?.ClearanceModel ||
            clearance.Draw is {} draw && draw.Trial!=policy?.ClearanceTrial))
            choice=clearance.Draw is {Trial:true}?null:choice with {Clearance=null};
        if (choice?.Cycle is { } cycle && (choice.Approach==null || cycle.Map!=world.Position.MapId || cycle.Survey>=version ||
            cycleModel?.Revision!=policy?.CycleModel || policy?.CycleModel==null || cycle.Trial!=policy.CycleTrial))
            choice=null;
        if (choice is {Selected:>0,Suggested:0} && choice.Places?.Applied!=true &&
            choice.Respawn?.Applied!=true && choice.Approach?.Suggested!=choice.Selected && choice.Cycle?.Applied!=true &&
            choice.Clearance?.Draw?.Applied!=true) choice=null;
        var hp = Valid(world.PlayerHealth);
        var mp = Valid(world.PlayerMana);
        var frame = new HuntTrainingFrame(3, _run, ++_seq, at, version,
            classId, world.PlayerLevel, world.Position.MapId, (float)p.X, (float)p.Y, (float)p.Z,
            phase.ToString(), world.Life.ToString(), world.PlayerInCombat, world.HasActivePet, moving, escaping,
            hp?.Current, hp?.Maximum, mp?.Current, mp?.Maximum, Token(world.Target.Id),
            world.Target.Id == Guid.Empty ? null : world.Target.Health, current.Battle, mode, age, visible, threats, units)
        {
            ReturnPath=returnPath,ReturnResult=returnResult,
            Search=search,SurveyVersion=surveyVersion,Blocks=current.Owner==world.Session?current.Blocks:null,
            Supplies=current.Owner==world.Session ? current.Supplies : null,
            TargetMaximum = world.Target.Id!=Guid.Empty && world.Target.MaximumHealth>0 &&
                world.Target.Health>=0 && world.Target.Health<=world.Target.MaximumHealth ? world.Target.MaximumHealth : null,
            Nominated = Token(current.Nominated), Engaged = Token(current.Engaged),
            Intended = current.Owner == world.Session ? Token(current.Intended) : null,
            RetainedApproach = _seq > 1 && current.Owner == world.Session && current.Retained is { } retained &&
                !ReferenceEquals(retained, _lastRetained) && retained.Generation == generation &&
                retained.Target == _observedIntent && current.Intended == retained.Target &&
                current.Engaged == Guid.Empty && world.PlayerInCombat == false ? retained.Costs : null,
            PlannedApproach = current.Owner == world.Session && current.Planned is { } approachPlan &&
                !ReferenceEquals(approachPlan, _lastPlan) && approachPlan.Generation == generation &&
                approachPlan.Target == current.Intended && current.Intended != Guid.Empty && approachPlan.Plan.Valid
                ? approachPlan.Plan : null,
            ApproachChangeReason = _seq > 1 && current.Owner == world.Session &&
                current.Change is { } change && !ReferenceEquals(change, _lastChange) &&
                change.Generation == generation && change.Previous == _observedIntent &&
                current.Intended != _observedIntent ? change.Reason : null,
            Skills = _skills.Count==0 ? null : _skills.ToArray(),
            Pull = pull,
            Shift = shift, Formation=formation,
            Chain = chain==null ? null : chain with { Original=Token(current.ChainOriginal),Next=Token(current.ChainNext) },
            LastKill = current.Owner == world.Session ? Token(current.LastKill) : 0,
            Choice = choice == null ? null : choice with { Token=Token(current.ChoiceId) },
            Fight = current.Owner==world.Session && world.PlayerInCombat==true && current.FightTarget==world.Target.Id
                ? current.Fight : null,
            ConfirmedKills = current.ConfirmedKills, Rules = _rules, PatrolDecision=patrol, Exit = exit, Retreat = retreat,
            ConfirmedThreats = confirmedThreats,
            Policy = policy, SurveyComplete = units == null ? null : !source!.Incomplete && source.Contacts.Count == 0,
            SurveyIssue=source switch
            {
                null=>null,
                _ when units==null=>"stale",
                _=>source.SurveyIssue
            },
            Pressure = current.Retreat?.Result == "running" ? null : pressure
        };
        if (frame.ApproachChangeReason == "movingSwitch" && frame.PlannedApproach?.Walk != null &&
            current.Change?.PreviousWalk is >= 0 and < 100000)
            frame = frame with { PreviousWalk = current.Change.PreviousWalk, SwitchSurveyComplete = current.Change.SurveyComplete, SwitchTrialId = current.Change.Trial };
        if (frame.RetainedApproach != null)
            frame = frame with { SwitchSurveyComplete = current.Retained?.SurveyComplete, SwitchTrialId = current.Retained?.Trial };
        if (switchRiskModel is { Model: RetainedApproach.Family, Revision: not null } &&
            (frame.RetainedApproach?.DecisionCost != null || frame.PreviousWalk != null && frame.PlannedApproach?.DecisionCost != null))
            frame = frame with { SwitchRisk = SwitchForecast.Score(frame, switchRiskModel) };
        _observedIntent = current.Owner == world.Session ? current.Intended : Guid.Empty;
        _lastChange = current.Change;
        _lastPlan = current.Planned;
        _lastRetained = current.Retained;
        if (hp != null && world.Life == HuntLife.Alive && HuntLossModel.Embedded is { } model &&
            (policy == null || policy.Shadow == model.Revision))
            frame = frame with { ShadowModel = model.Revision, ShadowLoss = model.Predict(frame) };
        if (_capacity!=null) frame=_capacity.Forecast(frame,capacityModel!);
        if (finishModel!=null) frame=FinishForecast.Score(frame,finishModel);
        if (frame.Choice!=null && cycleModel is {Model:CycleForecast.Family,Revision:not null} &&
            policy?.CycleModel==cycleModel.Revision)
            frame=frame with {CycleScores=CycleForecast.Score(frame,cycleModel)};
        if (packModel!=null) frame=PackForecast.Score(frame,packModel);
        if (_pack?.Observe(frame,packModel!) is { } evidence && current.Owner==world.Session && source!=null)
            CurrentPack=new(world,generation,version,source,evidence);
        if (policy?.ChainPull==true && frame.Finish is {Risk:double risk} finish && frame.TargetPercent<=20 &&
            finish.Assessment(frame)=="consider" && frame.Capacity?.Options[0].Risk is double capacity &&
            frame.Battle is { } battle && frame.Mode=="Adaptive" && current.Owner==world.Session)
            CurrentChain=new(world,generation,version,battle,capacity,risk);
        _skills.Clear();
        if (frame.ReturnPath is {Forecast:{} prediction} plan &&
            (!prediction.Valid(frame,plan) || plan.Choice is { } comparison && !comparison.Valid(frame,plan)))
            frame=frame with {ReturnPath=plan.Reason=="hold"?null:plan with {Forecast=null,Choice=null}};
        if (current.Owner==world.Session)
        {
            if (current.Respawns?.TakeActions(generation,_run) is { } pending && pending.All(a=>a.Valid(frame)))
                frame=frame with {RespawnActions=pending};
            if (current.Respawns?.Observe(frame,generation) is { } forecasts)
                frame=frame with {Respawns=forecasts};
            current.Places?.Observe(generation,frame);
        }
        if (patrolModel!=null && PatrolForecast.Score(frame,patrolModel) is {} scores)
            frame=frame with {PatrolScores=scores};
        submit(frame);
    }

    private HuntUnit Track(NearbyMonster unit, HuntUnit result)
    {
        if (result.Carried || _previousSurvey == null || _oldestSurvey == null || unit.Position is not { } end ||
            !(unit.Aggressive || unit.IsElite || result.Threat)) return result;
        var a = clock.GetElapsedTime(_oldestAt,_previousAt).TotalSeconds;
        var b = clock.GetElapsedTime(_previousAt,_surveyAt).TotalSeconds;
        if (a is <= 0 or > 2 || b is <= 0 or > 2 || a+b < 0.6) return result;
        HuntRoutePoint? Find(HuntMonsters survey) =>
            survey.CarriedUnits.Contains(unit.Id) ? null :
                survey.Units.FirstOrDefault(x => x.Id == unit.Id && x.EntryId == unit.EntryId)?.Position;
        if (Find(_oldestSurvey) is not { } start || Find(_previousSurvey) is not { } middle)
            return result;
        var first = Math.Sqrt(DistanceSq(start,middle));
        var second = Math.Sqrt(DistanceSq(middle,end));
        var length = Math.Sqrt(DistanceSq(start,end));
        if (first < .1 || second < .1 || first > 12*a || second > 12*b ||
            length < .95*(first+second) || length < 1) return result;
        return result with
        {
            VelocityX = (float)(((double)end.X - (double)start.X)/(a+b)),
            VelocityY = (float)(((double)end.Y - (double)start.Y)/(a+b))
        };
    }

    private static CareResource? Valid(CareResource? value) =>
        value is { Maximum: > 0, Current: >= 0 } v && v.Current <= v.Maximum ? v : null;

    private static double DistanceSq(HuntRoutePoint a, HuntRoutePoint b)
    {
        var x = (double)a.X - (double)b.X;
        var y = (double)a.Y - (double)b.Y;
        var z = (double)a.Z - (double)b.Z;
        return x*x + y*y + z*z;
    }
}
