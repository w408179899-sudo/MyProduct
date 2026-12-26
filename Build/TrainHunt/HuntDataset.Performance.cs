using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record FieldKey(string Source, HuntOrigin? Origin, byte ClassId, uint Map,
        string Mode, HuntRules? Rules, HuntPolicy? Policy);

    internal sealed class SearchTimes
    {
        public long Intervals {get;private set;}
        public long StillMs {get;private set;}
        public long MovingMs {get;private set;}
        public long MixedMotionMs {get;private set;}
        public long AvailableNext {get;private set;}
        public long TotalMs=>StillMs+MovingMs+MixedMotionMs;
        internal void Add(SearchTimes value)
        {
            Intervals+=value.Intervals;
            StillMs+=value.StillMs;
            MovingMs+=value.MovingMs;
            MixedMotionMs+=value.MixedMotionMs;
            AvailableNext+=value.AvailableNext;
        }
        internal void Observe(HuntTrainingFrame before,HuntTrainingFrame after,long ms)
        {
            if (after.Search!.Kind=="available") { AvailableNext++; return; }
            if (before.Search!.Kind!=after.Search.Kind) return;
            Intervals++;
            if (before.Moving!=after.Moving) MixedMotionMs+=ms;
            else if (before.Moving) MovingMs+=ms;
            else StillMs+=ms;
        }
    }
    internal sealed class CycleStats
    {
        public Dictionary<string,SearchTimes> EmptySearch {get;}=[];
        public int Completed { get; private set; }
        public long Ms { get; private set; }
        public long Kills { get; private set; }
        public int Deaths { get; private set; }
        public long CareMs { get; private set; }
        public double? KillsPerHour => Ms > 0 ? Kills * 3600000d / Ms : null;
        public double? DeathsPerHour => Ms>0 ? Deaths*3600000d/Ms : null;
        public long RecoveryMs { get; private set; }
        public long LootMs { get; private set; }
        public long MaintenanceMs { get; private set; }
        public long DeadMs { get; private set; }
        public long CombatMs { get; private set; }
        public long MultipleMs { get; private set; }
        public long SurveyedCombatMs { get; private set; }
        public long HealthPairMs { get; private set; }
        public double NetDropsPercent { get; private set; }
        public double? RecoverySecondsPerKill => Kills==0 ? null : RecoveryMs/(1000d*Kills);
        public double? ObservedCombatFraction => CombatMs==0 ? null : (double)SurveyedCombatMs/CombatMs;
        public double? SupplyCoverage => Ms==0 ? null : (double)SupplyMs/Ms;
        public int SupplyCycles { get; private set; }
        public long SupplyMs { get; private set; }
        public long PotionRequests { get; private set; }
        public long PotionFeedback { get; private set; }
        public long FoodRequests { get; private set; }
        public long FoodFeedback { get; private set; }
        public double? PotionRequestsPerHour => SupplyMs>0 ? PotionRequests*3600000d/SupplyMs : null;
        internal void Add(long ms,long kills,int deaths,long care,CycleCosts costs)
        {
            foreach(var (kind,times) in costs.EmptySearch)
            {
                if(!EmptySearch.TryGetValue(kind,out var row)) EmptySearch[kind]=row=new();
                row.Add(times);
            }
            Completed++;
            Ms += ms;
            Kills += kills;
            Deaths += deaths;
            CareMs += care;
            RecoveryMs+=costs.Recovery;
            LootMs+=costs.Loot;
            MaintenanceMs+=costs.Maintenance;
            DeadMs+=costs.Dead;
            CombatMs+=costs.Combat;
            MultipleMs+=costs.Multiple;
            SurveyedCombatMs+=costs.Surveyed;
            HealthPairMs+=costs.HealthMs;
            NetDropsPercent+=costs.Drops;
            if (!costs.SupplyComplete) return;
            SupplyCycles++;
            SupplyMs+=ms;
            PotionRequests+=costs.Potions;
            PotionFeedback+=costs.PotionFeedback;
            FoodRequests+=costs.Food;
            FoodFeedback+=costs.FoodFeedback;
        }
    }

    internal sealed class CycleCosts
    {
        internal TargetProgress? Target;
        internal readonly Dictionary<string,SearchTimes> EmptySearch=[];
        internal long Recovery,Loot,Maintenance,Dead,Combat,Multiple,Surveyed,HealthMs;
        internal long Potions,PotionFeedback,Food,FoodFeedback;
        internal bool SupplyComplete=true;
        internal double Drops;
        internal bool Attempted,Submitted,Overlap,Extra,Formation;
        internal void Step(HuntTrainingFrame before,HuntTrainingFrame after,long ms)
        {
            if (before.Search is {Complete:true,Eligible:0,Area:null} first && after.Search is {Complete:true} last &&
                before.Life=="Alive" && after.Life=="Alive" && before.Combat==false && after.Combat==false &&
                !before.Escaping && !after.Escaping && before.ConfirmedKills==after.ConfirmedKills &&
                ms is >0 and <=6000 && last.Survey>first.Survey && last.Started-first.Started is >0 and <=6000 &&
                (first.Kind==last.Kind || last.Kind=="available"))
            {
                if(!EmptySearch.TryGetValue(first.Kind,out var row)) EmptySearch[first.Kind]=row=new();
                row.Observe(before,after,Math.Min(ms,last.Started-first.Started));
            }
            if (before.Phase is "Care" or "Resting" or "TravelToRest") Recovery+=ms;
            if (before.Phase=="Loot") Loot+=ms;
            if (before.Phase is "TravelToMerchant" or "MerchantMaintenance" or "MaintenanceReturn" or
                "MaintenanceBlocked" or "TravelToAuction" or "AuctionMaintenance" or "HearthstoneReturn")
                Maintenance+=ms;
            if (before.Life!="Alive") Dead+=ms;
            if (before.Combat==true)
            {
                Combat+=ms;
                if (KnownThreats(before) && before.SurveyAgeMs<=750)
                {
                    long covered=Math.Min(ms,1500-before.SurveyAgeMs!.Value);
                    Surveyed+=covered;
                    if (before.Threats>1) Multiple+=covered;
                }
            }
            if (ms>0 && before.Life=="Alive" && before.MaxHealth==after.MaxHealth &&
                before.Hp is double hp && after.Hp is double next)
            {
                HealthMs+=ms;
                Drops+=Math.Max(0,hp-next);
            }
            if (before.Supplies is not { } a || after.Supplies is not { } b || !b.Follows(a))
            {
                SupplyComplete=false;
                return;
            }
            Potions+=b.Potions-a.Potions;
            PotionFeedback+=b.PotionFeedback-a.PotionFeedback;
            Food+=b.Food-a.Food;
            FoodFeedback+=b.FoodFeedback-a.FoodFeedback;
        }
    }

    internal sealed class FieldStats(FieldKey key)
    {
        public FieldKey Key => key;
        public long FirstAt { get; private set; } = long.MaxValue;
        public long LastAt { get; private set; }
        public int Frames { get; private set; }
        public int Segments { get; private set; }
        public long ObservedMs { get; private set; }
        public long Kills { get; private set; }
        public int Deaths { get; private set; }
        public long DeadOrGhostMs { get; private set; }
        public long MovingMs { get; private set; }
        public long CareMs => Care;
        public long LowHealthMs { get; private set; }
        public long HealthObservedMs { get; private set; }
        public Dictionary<string,long> PhaseMs { get; } = [];
        public double? KillsPerHour => ObservedMs > 0 ? Kills * 3600000d / ObservedMs : null;
        public double? DeathsPerHour => ObservedMs > 0 ? Deaths * 3600000d / ObservedMs : null;
        private readonly CycleCosts _allCosts=new();
        public Dictionary<string,long> SearchSamples {get;}=[];
        public Dictionary<string,long> AreaRouteResults {get;}=[];
        public long AreaRouteChecks {get;private set;}
        public long AreaRouteMs {get;private set;}
        public long MaxAreaRouteMs {get;private set;}
        public double? MeanAreaRouteMs=>AreaRouteChecks==0?null:(double)AreaRouteMs/AreaRouteChecks;
        public Dictionary<string,SearchTimes> EmptySearch=>_allCosts.EmptySearch;
        public long RecoveryMs => _allCosts.Recovery;
        public double? RecoverySecondsPerKill => Kills>0 ? RecoveryMs/(1000d*Kills) : null;
        public double? PotionRequestsPerHour => ObservedMs>0 && _allCosts.SupplyComplete
            ? _allCosts.Potions*3600000d/ObservedMs : null;
        public double? SafeRetreatSeconds => Safe>0 ? SafeDurationMs/(1000d*Safe) : null;
        public long ArrivalObservedMs { get; private set; }
        public double? OtherArrivalsPerObservedHour => ArrivalObservedMs>0
            ? (OtherPlayerArrivals+OtherPetArrivals)*3600000d/ArrivalObservedMs : null;
        public long PursuitComparableMs { get; private set; }
        public long UnplannedAdds { get; private set; }
        public double? UnplannedAddsPerPursuitHour => PursuitComparableMs>0
            ? UnplannedAdds*3600000d/PursuitComparableMs : null;
        public int Exits { get; private set; }
        public double? ExitChangeRate => Exits>0 ? (double)ExitChanges/Exits : null;
        public double? TargetChangeRate => Choices>0 ? (double)TargetChanges/Choices : null;
        internal Dictionary<string,(int Started,CycleStats Stats)> ApproachPairs {get;}=[];
        private string? _approachPair;
        public int AdjacentTrials {get;private set;}
        public int AdjacentControls {get;private set;}
        public int AdjacentConfirmedTrials {get;private set;}
        public int SequenceDecisions {get;private set;}
        public int SequenceRecommendations {get;private set;}
        public int SequenceSelections {get;private set;}
        public int SequenceChangedState {get;private set;}
        public int SequenceDiverged {get;private set;}
        public int SequenceSeedSupport {get;private set;}
        public int SequenceIssuedChanges {get;private set;}
        public int SequenceConfirmedChanges {get;private set;}
        public int SequenceConfirmedWithSeed {get;private set;}
        public int CycleRecommendations {get;private set;}
        public int ClearanceRecommendations {get;private set;}
        public int ClearanceTrials {get;private set;}
        public int ClearanceSwitches {get;private set;}
        public int CycleTrials {get;private set;}
        public int CycleSwitches {get;private set;}
        public int ApproachRecommendations {get;private set;}
        public int ApproachSwitches {get;private set;}
        public int Choices { get; private set; }
        public Dictionary<string,ReturnTimes> CompletedReturns { get; } = new();
        internal sealed class ReturnTimes
        {
            public int Trips {get;private set;}
            public long ElapsedMs {get;private set;}
            public double MeanSeconds => ElapsedMs/1000d/Trips;
            internal void Add(long ms) { Trips++; ElapsedMs+=ms; }
        }
        public int ReturnComparisons {get;private set;}
        public int ReturnSuggestions {get;private set;}
        public int ReturnTrialAlternatives {get;private set;}
        public int ReturnModelChanges {get;private set;}
        public int ReturnOptionalHolds {get;private set;}
        public int ReturnPlans { get; private set; }
        public int ReturnWaits { get; private set; }
        public int ReturnDetours { get; private set; }
        public int ReturnForecastDetours { get; private set; }
        public int ReturnUnavoidable { get; private set; }
        public double ReturnPlannedExtraYards { get; private set; }
        public int RespawnActionWarnings { get; private set; }
        public int RespawnActionVetoes { get; private set; }
        public int RespawnWarnings { get; private set; }
        public int RespawnSwitches { get; private set; }
        public int PlaceDecisions { get; private set; }
        public int PlaceSwitches { get; private set; }
        public int TargetChanges { get; private set; }
        public int ExitChanges { get; private set; }
        public int TimeTriggers {get;private set;}
        public int PressureTriggers { get; private set; }
        public double? PressureTriggerFraction => Retreats==0 ? null : (double)PressureTriggers/Retreats;
        public int WaitDecisions { get; private set; }
        public int WaitVetoes { get; private set; }
        public int ShiftDecisions { get; private set; }
        public int ShiftVetoes { get; private set; }
        public int ChainAttempts { get; private set; }
        public int ChainSubmissions { get; private set; }
        public int FormationAttempts { get; private set; }
        public double? FormationAttemptsPerHour => ObservedMs==0 ? null : FormationAttempts*3600000d/ObservedMs;
        public double? ChainAttemptsPerHour => ObservedMs==0 ? null : ChainAttempts*3600000d/ObservedMs;
        public double? WaitVetoRate => WaitDecisions==0 ? null : (double)WaitVetoes/WaitDecisions;
        public double? ShiftVetoRate => ShiftDecisions==0 ? null : (double)ShiftVetoes/ShiftDecisions;
        private Guid _waitId,_shiftId,_chainId,_sentId,_formationId;
        public Dictionary<string,int> PullWaitEvents { get; } = [];
        public Dictionary<string,int> PullShiftEvents { get; } = [];
        public Dictionary<string,int> FormationEvents { get; } = [];
        public Dictionary<string,int> ChainEvents { get; } = [];
        public long ChainArrivals { get; private set; }
        private (int Token,long At)? _chainTarget;
        public Dictionary<string,int> FinishChecks { get; } = [];
        public Dictionary<string,int> CapacityChecks { get; } = [];
        private (Guid Id,int Number) _lastLeg;
        public int LegDecisions { get; private set; }
        public int LegSwitches { get; private set; }
        public double? LegSwitchRate => LegDecisions==0 ? null : (double)LegSwitches/LegDecisions;
        public int TrailDecisions { get; private set; }
        public int TrailSwitches { get; private set; }
        public int ClearedRoutes { get; private set; }
        public double? TrailSwitchRate => TrailDecisions==0 ? null : (double)TrailSwitches/TrailDecisions;
        private Guid _trailId;
        public int Retreats { get; private set; }
        public int ConfirmedSafe {get;private set;}
        public int Safe { get; private set; }
        public int Failed { get; private set; }
        public int Unresolved => Retreats - Safe - Failed;
        public long SafeDurationMs { get; private set; }
        public long PursuitObservedMs { get; private set; }
        public long AdditionalPursuers { get; private set; }
        public long ContinuedThreatObservations { get; private set; }
        public long IntendedArrivals { get; private set; }
        public long OtherPlayerArrivals { get; private set; }
        public long OtherPetArrivals { get; private set; }
        public long PetAttackingBeforeArrival { get; private set; }
        public long UnknownArrivals { get; private set; }
        public Dictionary<string,CycleStats> Cycles { get; } = [];
        public Dictionary<string,CycleStats> Tactics { get; } = [];
        public CycleStats AllChainAttempts { get; } = new();
        private CycleCosts _costs=new();
        private ChainTrace? _trial;
        public int UnfinishedCycles => Choices - Cycles.Values.Sum(c => c.Completed);

        private Guid _exit, _retreat, _run;
        private bool _finished;
        private (long At,long Kills,int Deaths,long Care)? _cycle;
        private int _peak;
        private bool _elite;
        private long Care => PhaseMs.GetValueOrDefault("Care");

        internal void Observe(HuntTrainingFrame? previous, HuntTrainingFrame frame)
        {
            if (frame.Skills!=null)
                foreach (var skill in frame.Skills)
                {
                    if (skill.Sequence is not { } decision) continue;
                    SequenceDecisions++;
                    if (decision.AdjacentDraw)
                    {
                        if (decision.Selected==decision.Baseline) AdjacentControls++;
                        else AdjacentTrials++;
                    }
                    if (decision.Support>decision.Local) SequenceSeedSupport++;
                    if (decision.Suggested!=decision.Baseline) SequenceRecommendations++;
                    if (decision.Selected!=decision.Baseline) SequenceSelections++;
                    if (decision.StateChanged) { SequenceChangedState++; continue; }
                    if (decision.Selected!=skill.Spell) { SequenceDiverged++; continue; }
                    if (decision.Selected==decision.Baseline) continue;
                    SequenceIssuedChanges++;
                    if (!skill.Intervened || skill.Acknowledged!=true || skill.Feedback!="confirmed" ||
                        skill.Retries!=0 || skill.Mixed) continue;
                    SequenceConfirmedChanges++;
                    if (decision.AdjacentDraw) AdjacentConfirmedTrials++;
                    if (decision.Support>decision.Local) SequenceConfirmedWithSeed++;
                }
            if (frame.ReturnResult is { } done)
            {
                var kind=done.Taxi?"taxi":done.Crossings>0?"exposed":done.Held?"hold":done.Detours>0?"detour":done.Waits>0?"wait":"clear";
                if (!CompletedReturns.TryGetValue(kind,out var costs)) CompletedReturns[kind]=costs=new();
                costs.Add(done.ElapsedMs);
            }
            if (frame.ReturnPath is { } plan)
            {
                ReturnPlans++;
                if (plan.Reason=="hold") ReturnOptionalHolds++;
                if (plan.Choice is { } pair)
                {
                    ReturnComparisons++;
                    if (pair.Suggested) ReturnSuggestions++;
                    if (pair.Applied && pair.Trial) ReturnTrialAlternatives++;
                    if (pair.Applied && !pair.Trial) ReturnModelChanges++;
                }
                if (plan.Reason=="wait") ReturnWaits++;
                if (plan.Reason=="unavoidable") ReturnUnavoidable++;
                if (plan.Reason=="forecast") ReturnForecastDetours++;
                if (plan.Reason is "detour" or "forecast") ReturnDetours++;
                ReturnPlannedExtraYards+=Math.Max(0,(plan.Distance-plan.Original)??0);
            }
            if (frame.RespawnActions!=null)
            {
                RespawnActionWarnings+=frame.RespawnActions.Length;
                RespawnActionVetoes+=frame.RespawnActions.Count(a=>a.Applied);
            }
            Frames++;
            if (previous==null || frame.Choice!=null) _chainTarget=null;
            if (frame.Run!=_run) _waitId=_shiftId=_chainId=_sentId=_formationId=default;
            if (frame.Formation is { } move)
            {
                if (_formationId!=move.Id) FormationAttempts++;
                _formationId=move.Id;
                FormationEvents[move.Result]=FormationEvents.GetValueOrDefault(move.Result)+1;
            }
            if (frame.Chain is { } chain)
            {
                if (_chainId!=chain.Id) ChainAttempts++;
                _chainId=chain.Id;
                if (chain.Sent && _sentId!=chain.Id) { ChainSubmissions++; _sentId=chain.Id; }
                ChainEvents[chain.Result]=ChainEvents.GetValueOrDefault(chain.Result)+1;
                if (chain.Sent && _chainTarget?.Token!=chain.Next) _chainTarget=(chain.Next,frame.At);
            }
            if (frame.Finish is { } finish)
            {
                var reason=finish.Assessment(frame);
                FinishChecks[reason]=FinishChecks.GetValueOrDefault(reason)+1;
            }
            if (frame.Capacity is { } forecast)
            {
                var reason=forecast.OrdinaryAssessment(frame);
                CapacityChecks[reason]=CapacityChecks.GetValueOrDefault(reason)+1;
            }
            if (frame.Pull is { } wait)
            {
                if (_waitId!=wait.Id)
                {
                    WaitDecisions++;
                    if (wait.Result=="veto") WaitVetoes++;
                    _waitId=wait.Id;
                }
                PullWaitEvents[wait.Result]=PullWaitEvents.GetValueOrDefault(wait.Result)+1;
            }
            if (frame.Shift is { } shift)
            {
                if (_shiftId!=shift.Id)
                {
                    ShiftDecisions++;
                    if (shift.Result=="veto") ShiftVetoes++;
                    _shiftId=shift.Id;
                }
                PullShiftEvents[shift.Result]=PullShiftEvents.GetValueOrDefault(shift.Result)+1;
            }
            if (frame.Search is { } search)
                SearchSamples[search.Kind]=SearchSamples.GetValueOrDefault(search.Kind)+1;
            if (frame.Search?.Area?.Routes is {} routeCheck)
            {
                AreaRouteChecks++;
                AreaRouteResults[routeCheck.Result]=AreaRouteResults.GetValueOrDefault(routeCheck.Result)+1;
                AreaRouteMs=checked(AreaRouteMs+routeCheck.ElapsedMs);
                MaxAreaRouteMs=Math.Max(MaxAreaRouteMs,routeCheck.ElapsedMs);
            }
            FirstAt = Math.Min(FirstAt,frame.At);
            LastAt = Math.Max(LastAt,frame.At);
            if (previous == null)
            {
                Segments++;
                _cycle = null;
                if (frame.Run != _run) _exit = _retreat = default;
                _run = frame.Run;
            }
            else
            {
                long ms = frame.At - previous.At;
                _allCosts.Step(previous,frame,ms);
                if (_cycle!=null) _costs.Step(previous,frame,ms);
                ObservedMs += ms;
                if (previous.Moving) MovingMs += ms;
                if (previous.Life == "Alive" && previous.Hp is { } hp)
                {
                    HealthObservedMs += ms;
                    if (hp < 45) LowHealthMs += ms;
                }
                PhaseMs[previous.Phase] = PhaseMs.GetValueOrDefault(previous.Phase) + ms;
                if (previous.Life != "Alive") DeadOrGhostMs += ms;
                else if (frame.Life != "Alive") Deaths++;
                Kills += frame.ConfirmedKills - previous.ConfirmedKills;
                if (ms > 0 && previous.Life == "Alive" && frame.Life == "Alive" &&
                    KnownThreats(previous) && KnownThreats(frame))
                {
                    if (previous.Threats > 0) PursuitObservedMs += ms;
                    var comparable=previous.Intended.HasValue && frame.Intended.HasValue &&
                        ms<=2500 && frame.At-frame.SurveyAgeMs>previous.At-previous.SurveyAgeMs &&
                        frame.Choice==null;
                    var reliable=comparable && previous.Intended==frame.Intended &&
                        frame.Units!.All(u=>!u.Threat || u.ThreatSide!=null) &&
                        frame.SurveyVersion>previous.SurveyVersion;
                    if (reliable && previous.Threats>0) PursuitComparableMs+=ms;
                    if (comparable) ArrivalObservedMs+=ms;
                    foreach (var u in frame.Units!.Where(u => u.Threat))
                    {
                        var old = previous.Units!.FirstOrDefault(x => x.Token == u.Token);
                        if (old?.Threat == true) { ContinuedThreatObservations++; continue; }
                        if (previous.Threats > 0) AdditionalPursuers++;
                        if (!comparable || u.ThreatSide == null)
                            UnknownArrivals++;
                        else if (_chainTarget is { } planned && planned.Token==u.Token && frame.At-planned.At<=6000)
                            ChainArrivals++;
                        else if (previous.Intended == u.Token) IntendedArrivals++;
                        else if (frame.Intended != previous.Intended) UnknownArrivals++;
                        else
                        {
                            if (reliable && previous.Threats>0) UnplannedAdds++;
                            if (u.ThreatSide == "player") OtherPlayerArrivals++;
                            else OtherPetArrivals++;
                        }
                        if (old?.PetAttacking == true) PetAttackingBeforeArrival++;
                    }
                }
            }
            if (frame.Exit is { } exit && exit.Id != _exit)
            {
                _exit = exit.Id;
                Exits++;
                if (exit.Selected>0) ExitChanges++;
            }
            if (frame.Retreat is { } retreat)
            {
                if (retreat.Leg?.Choice is { } leg && _lastLeg!=(retreat.Id,leg.Number))
                {
                    _lastLeg=(retreat.Id,leg.Number);
                    LegDecisions++;
                    if (leg.Switched) LegSwitches++;
                }
                if (retreat.Trail is { } trail && _trailId!=retreat.Id)
                {
                    _trailId=retreat.Id;
                    TrailDecisions++;
                    if (trail.Switched) TrailSwitches++;
                    if (trail.Selected.Cleared) ClearedRoutes++;
                }
                if (_retreat != retreat.Id)
                {
                    _retreat = retreat.Id;
                    _finished = false;
                    Retreats++;
                    if (retreat.PressureTrigger != null) PressureTriggers++;
                    if (retreat.TimeTrigger!=null) TimeTriggers++;
                }
                if (!_finished && retreat.Result != "running")
                {
                    _finished = true;
                    if (retreat.Result == "safe") { if(retreat.Clearance!=null) ConfirmedSafe++; Safe++; SafeDurationMs += retreat.DurationMs; }
                    else if (retreat.Result != "unknown") Failed++;
                }
            }
            if (frame.Choice is { } pick)
            {
                Choices++;
                if (pick.Clearance?.Draw is {} draw)
                {
                    ClearanceRecommendations++;
                    if (draw.Trial) ClearanceTrials++;
                    if (draw.Applied) ClearanceSwitches++;
                }
                if (pick.Cycle is { } trial)
                {
                    CycleRecommendations++;
                    if (trial.Trial) CycleTrials++;
                    if (trial.Applied) CycleSwitches++;
                }
                if(pick.Approach?.Suggested>0) { ApproachRecommendations++; if(pick.Selected>0) ApproachSwitches++; }
                if (pick.Selected != 0) TargetChanges++;
                if (pick.Respawn!=null) RespawnWarnings++;
                if (pick.Respawn?.Applied==true) RespawnSwitches++;
                if (pick.Places!=null) PlaceDecisions++;
                if (pick.Places?.Applied==true) PlaceSwitches++;
                if (_cycle is { } start && start.At < frame.At)
                {
                    if (_approachPair!=null)
                        ApproachPairs[_approachPair].Stats.Add(frame.At-start.At,Kills-start.Kills,Deaths-start.Deaths,Care-start.Care,_costs);
                    var group = _peak == 0 ? "unknown" : (_peak == 1 ? "observedOne" : "observedMultiple")
                        + (_elite ? "Elite" : "");
                    if (!Cycles.TryGetValue(group,out var stats)) Cycles[group] = stats = new();
                    stats.Add(frame.At-start.At,Kills-start.Kills,Deaths-start.Deaths,Care-start.Care,_costs);
                    var tactic=(_costs.Formation ? _costs.Attempted ? "chainAndFormation" : "formationAttempts" :
                        _costs.Submitted ? _costs.Extra ? "chainExtra" : _costs.Overlap ? "chainOverlap" :
                        "chainUnverified" : _costs.Attempted ? "chainNotSent" :
                        _peak==0 ? "unknown" : _peak==1 ? "single" : "otherMultiple") + (_elite?"Elite":"");
                    if (!Tactics.TryGetValue(tactic,out var comparison)) Tactics[tactic]=comparison=new();
                    comparison.Add(frame.At-start.At,Kills-start.Kills,Deaths-start.Deaths,Care-start.Care,_costs);
                    if (_costs.Attempted)
                        AllChainAttempts.Add(frame.At-start.At,Kills-start.Kills,Deaths-start.Deaths,Care-start.Care,_costs);
                }
                _approachPair=null;
                if(pick.Approach is {Suggested:int alternative} trace && frame.Mode=="Adaptive" && frame.Origin!=null)
                {
                    var baseline=pick.Options[0];
                    var next=pick.Options[alternative];
                    _approachPair=trace.Key(frame.ClassId,baseline)+"->"+trace.Key(frame.ClassId,next)+
                        FormattableString.Invariant($"/{baseline.LevelGap}/{next.LevelGap}/{pick.Health>=pick.Maximum*.85}/{frame.Level}");
                    var pair=ApproachPairs.GetValueOrDefault(_approachPair);
                    ApproachPairs[_approachPair]=(pair.Started+1,pair.Stats??new());
                }
                _cycle = (frame.At,Kills,Deaths,Care);
                _costs=new();
                _trial=null;
                _peak = 0;
                _elite = false;
            }
            if (_cycle.HasValue && frame.Formation!=null) _costs.Formation=true;
            if (_cycle.HasValue && frame.Chain is { } action)
            {
                _costs.Attempted=true;
                _costs.Submitted|=action.Sent;
                _trial=action;
            }
            if (_cycle.HasValue && KnownThreats(frame) && frame.SurveyAgeMs<=750)
            {
                _peak=Math.Max(_peak,frame.Threats!.Value);
                _elite|=frame.Units!.Any(u=>u.Threat && u.Rank is 1 or 2 or 3);
                if (_trial is {Sent:true} trial && _chainTarget is { } issued &&
                    frame.At-frame.SurveyAgeMs>=issued.At && frame.At-issued.At<=6000)
                {
                    _costs.Overlap|=frame.Units!.Any(u=>u.Threat && u.Token==trial.Original) &&
                        frame.Units!.Any(u=>u.Threat && u.Token==trial.Next && u.Entry==trial.Entry);
                    _costs.Extra|=frame.Units!.Any(u=>u.Threat && u.Token!=trial.Original && u.Token!=trial.Next);
                }
            }
            if (_cycle.HasValue && frame.Pressure is { } p)
            {
                _peak = Math.Max(_peak,p.OnPlayer+p.OnPet);
                _elite |= p.Elites > 0;
            }
        }

    }

    private static bool KnownThreats(HuntTrainingFrame f) =>
        f.SurveyComplete == true && f.Units != null && f.Threats == f.Units.Count(u=>u.Threat)
        && f.Units.Select(u=>u.Token).Distinct().Count() == f.Units.Length;

    private static FieldKey FieldIdentity(string source,HuntTrainingFrame f) =>
        new(source,f.Origin,f.ClassId,f.Map,f.Mode,f.Rules,f.Policy);

    internal static IEnumerable<FieldStats> Performance(string dataset)
    {
        using var db = Open(dataset,SqliteOpenMode.ReadOnly);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows = command.ExecuteReader();
        var groups = new Dictionary<FieldKey,FieldStats>();
        var seenSequence=new HashSet<(Guid,int)>();
        HuntTrainingFrame? last = null;
        FieldStats? prior = null;
        while (rows.Read())
        {
            var f = HuntTrainingFrame.Parse((byte[])rows[1]);
            if (f.Skills!=null)
                foreach (var step in f.Skills)
                    if (step.Sequence!=null && !seenSequence.Add((step.Battle,step.Step)))
                        throw new InvalidDataException("Duplicate sequence decision across frames");
            var key = FieldIdentity(rows.GetString(0),f);
            if (!groups.TryGetValue(key,out var group)) groups[key] = group = new(key);
            bool continuous = prior == group && last != null && last.Run == f.Run && f.Seq == last.Seq+1 &&
                f.Publication > last.Publication && f.At-last.At is >= 0 and <= 6000 &&
                f.ConfirmedKills >= last.ConfirmedKills;
            group.Observe(continuous ? last : null,f);
            last = f;
            prior = group;
        }
        return groups.Values;
    }

    internal sealed record EfficiencyRow(FieldKey Key,int Unfinished,string Group,CycleStats? Single,CycleStats Candidate)
    {
        public double? KillsPerHourChange => Candidate.KillsPerHour-Single?.KillsPerHour;
        public double? DeathsPerHourChange => Candidate.DeathsPerHour-Single?.DeathsPerHour;
        public double? RecoverySecondsPerKillChange => Candidate.RecoverySecondsPerKill-Single?.RecoverySecondsPerKill;
        public double? PotionRequestsPerHourChange => Candidate.SupplyCycles==Candidate.Completed &&
            Single!=null && Single.SupplyCycles==Single.Completed
                ? Candidate.PotionRequestsPerHour-Single.PotionRequestsPerHour : null;
    }

    internal static IEnumerable<EfficiencyRow> Efficiency(string dataset)
    {
        foreach (var field in Performance(dataset))
        {
            var single=field.Tactics.GetValueOrDefault("single");
            if (field.AllChainAttempts.Completed>0)
                yield return new(field.Key,field.UnfinishedCycles,"allChainAttempts",
                    field.Tactics.Keys.Any(k=>k.StartsWith("chain") && k.EndsWith("Elite")) ? null : single,field.AllChainAttempts);
            foreach (var (group,stats) in field.Tactics.OrderBy(p=>p.Key,StringComparer.Ordinal))
            {
                if (group=="single") continue;
                var reference=group.StartsWith("formationAttempts",StringComparison.Ordinal)
                    ? field.Tactics.GetValueOrDefault(group.EndsWith("Elite",StringComparison.Ordinal)?"otherMultipleElite":"otherMultiple")
                    : group=="unknown" ? null : group.EndsWith("Elite",StringComparison.Ordinal)
                    ? field.Tactics.GetValueOrDefault("singleElite") : single;
                if (ReferenceEquals(reference,stats)) reference=null;
                yield return new(field.Key,field.UnfinishedCycles,group,reference,stats);
            }
            if (single!=null && field.Tactics.Count==1)
                yield return new(field.Key,field.UnfinishedCycles,"single",null,single);
        }
    }

    internal sealed record FieldComparison(FieldStats Before, FieldStats After)
    {
        public double? KillRateChange => After.KillsPerHour - Before.KillsPerHour;
        public double? DeathRateChange => After.DeathsPerHour - Before.DeathsPerHour;
        public double? OtherArrivalRateChange => After.OtherArrivalsPerObservedHour-Before.OtherArrivalsPerObservedHour;
        public double? UnplannedAddRateChange => After.UnplannedAddsPerPursuitHour-Before.UnplannedAddsPerPursuitHour;
        public double? SafeRetreatSecondsChange => After.SafeRetreatSeconds-Before.SafeRetreatSeconds;
        public double? RecoverySecondsPerKillChange => After.RecoverySecondsPerKill-Before.RecoverySecondsPerKill;
        public double? PotionRequestsPerHourChange => After.PotionRequestsPerHour-Before.PotionRequestsPerHour;
    }

    internal static IEnumerable<FieldComparison> FieldCompare(string before,string after)
    {
        static bool Eligible(FieldStats x) => x.Key.Origin != null && x.Key.Policy != null && x.ObservedMs > 0;
        return from a in Performance(before).Where(Eligible)
               join b in Performance(after).Where(Eligible) on BaselineIdentity(a) equals BaselineIdentity(b)
               where a.LastAt < b.FirstAt
               select new FieldComparison(a,b);
    }
}
