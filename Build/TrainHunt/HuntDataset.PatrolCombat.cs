using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record PreviewReport(FieldKey Field,int Decisions,int Attempts,int Completed,int TimedOut,
        int Unavailable,int Clear,int Blocked,int Risk,int Exposed,long? MaxMs,double? MeanMs);

    internal static IEnumerable<PreviewReport> PreviewCoverage(string dataset)
    {
        var groups=PartitionRows(dataset).Where(x=>x.Frame.PatrolDecision!=null)
            .GroupBy(x=>FieldIdentity(x.Owner,x.Frame));
        foreach(var group in groups)
        {
            var decisions=group.Select(x=>x.Frame.PatrolDecision!).ToArray();
            var attempts=decisions.Where(d=>d.PreviewMs!=null).ToArray();
            var complete=attempts.Where(d=>d.EscapePreview!=null).ToArray();
            int Count(string availability)=>complete.Count(d=>d.EscapePreview!.Availability==availability);
            yield return new(group.Key,decisions.Length,attempts.Length,complete.Length,
                attempts.Count(d=>d.PreviewMs>50),attempts.Count(d=>d.PreviewMs<=50 && d.EscapePreview==null),
                Count("clear"),Count("blocked"),Count("risk"),Count("exposed"),
                attempts.Max(d=>d.PreviewMs),attempts.Average(d=>d.PreviewMs));
        }
    }

    internal sealed class PreviewComparison(FieldKey field,HuntTrainingFrame start,HuntTrainingFrame? origin)
    {
        internal HuntTrainingFrame Start=>start;
        public FieldKey Field=>field;
        public Guid Run=>start.Run;
        public int Seq=>start.Seq;
        public PatrolDecision Decision=>start.PatrolDecision!;
        public string Result {get;private set;}="unfinished";
        public RetreatPlan? Actual {get;private set;}
        public Guid? Retreat {get;private set;}
        public long? DelayMs {get;private set;}
        public double? Displacement {get;private set;}
        public int? PursuerChange=>Actual?.Pursuers-Decision.EscapePreview!.Pursuers;
        public int? RiskChange=>Actual?.MinimumRisk-Decision.EscapePreview!.MinimumRisk;
        public bool? Agreed=>Result=="paired"?Decision.EscapePreview!.Availability==Actual!.Availability:null;
        public bool? LostClearRoute=>Result=="paired"?Decision.EscapePreview!.Availability=="clear" &&
            Actual!.Availability!="clear":null;
        public bool Moved {get;private set;}
        private HuntTrainingFrame? actualOrigin;
        internal void MarkAmbiguous()=>Result="ambiguous";

        internal bool Step(HuntTrainingFrame previous,HuntTrainingFrame current,bool gap)
        {
            if (current.Run!=start.Run) return true;
            if (gap || current.ConfirmedKills>previous.ConfirmedKills && current.LastKill==0) {Result="gap";return true;}
            if (current.At-Decision.At>10000) {Result="expired";return true;}
            if (current.Choice!=null || AreaMaintenance(current)) {Result="redirected";return true;}
            if (current.ConfirmedKills>previous.ConfirmedKills && current.LastKill==Decision.Enemy)
            {
                Result="kill";
                return true;
            }
            Moved|=previous.Moving;
            if (current.Retreat is {} flight)
            {
                if (Retreat!=null && Retreat!=flight.Id) {Result="redirected";return true;}
                Retreat=flight.Id;
                if (flight.FirstPlan is {} actual)
                {
                    Actual=actual;
                    if (actual.World<=Decision.Survey) {Result="order";return true;}
                    var point=previous.Publication==actual.World?previous:
                        actualOrigin?.Publication==actual.World?actualOrigin:null;
                    if (point!=null)
                    {
                        DelayMs=point.At-Decision.At;
                        if (origin!=null)
                        {
                            double dx=point.X-origin.X,dy=point.Y-origin.Y,dz=point.Z-origin.Z;
                            Displacement=Math.Sqrt(dx*dx+dy*dy+dz*dz);
                        }
                    }
                    Result=actual.Complete && Decision.EscapePreview!.Complete?"paired":"partial";
                    return true;
                }
                if (flight.Result!="running") {Result="noPlan";return true;}
            }
            else if (current.Life!="Alive") {Result="death";return true;}
            else if (current.Engaged!=0 && current.Engaged!=Decision.Enemy) {Result="redirected";return true;}
            if (Retreat==null) actualOrigin=current;
            if (current.PatrolDecision!=null) {Result="superseded";return true;}
            return false;
        }
    }

    internal sealed record PreviewEffects(FieldKey Field,int Previews,int Paired,int Agreed,int ClearPredicted,
        int LostClear,int AddedPursuers,int KnownDisplacement,int MovedOverOneYard,
        Dictionary<string,int> Outcomes)
    {
        public double? AgreementRate=>Paired==0?null:(double)Agreed/Paired;
        public double? ClearLossRate=>ClearPredicted==0?null:(double)LostClear/ClearPredicted;
    }

    internal static IEnumerable<PreviewEffects> PreviewEffectsByField(string dataset)
    {
        foreach(var group in PreviewComparisons(dataset).GroupBy(x=>x.Field))
        {
            var paired=group.Where(x=>x.Agreed.HasValue).ToArray();
            yield return new(group.Key,group.Count(),paired.Length,paired.Count(x=>x.Agreed==true),
                paired.Count(x=>x.Decision.EscapePreview!.Availability=="clear"),
                paired.Count(x=>x.LostClearRoute==true),paired.Count(x=>x.PursuerChange>0),
                paired.Count(x=>x.Displacement!=null),paired.Count(x=>x.Displacement>1),
                group.GroupBy(x=>x.Result).ToDictionary(x=>x.Key,x=>x.Count()));
        }
    }

    internal sealed class RouteAudit(FieldKey field,bool independent,bool knownClass,double prior)
    {
        public FieldKey Field=>field;
        public bool Independent=>independent;
        public bool KnownClass=>knownClass;
        public RiskAudit Calibration {get;}=new(prior);
        public int Decisions {get;private set;}
        public int NoPreview {get;private set;}
        public int TimedOut {get;private set;}
        public int Ineligible {get;private set;}
        public int Unsupported {get;private set;}
        public int Thin {get;private set;}
        public int Paired {get;private set;}
        public int Lost {get;private set;}
        public int Eligible=>Decisions-NoPreview-Ineligible;
        public int Scored=>Eligible-Unsupported;
        public double? Coverage=>Eligible==0?null:(double)Scored/Eligible;
        public double? PairedFraction=>Eligible==0?null:(double)Paired/Eligible;
        public Dictionary<string,int> Outcomes {get;}=[];
        public bool NeedsReview=>!KnownClass || Unsupported>0 || Thin>0 || Calibration.Reasons.Length>0 ||
            Calibration.LowRiskAdverse>0 || Calibration.FalseAlarms>0 || Lost==0 || Paired==Lost;

        internal void Count(HuntTrainingFrame f)
        {
            Decisions++;
            var decision=f.PatrolDecision!;
            if (decision.EscapePreview==null)
            {
                NoPreview++;
                if (decision.PreviewMs>50) TimedOut++;
            }
            else if (decision.EscapePreview is not {Complete:true,ClearSeparation:>0}) Ineligible++;
        }

        internal void Observe(PreviewComparison comparison,HuntLossModel model)
        {
            var decision=comparison.Decision;
            if (decision.EscapePreview is not {Complete:true,ClearSeparation:>0}) return;
            if (decision.Trial!=null) {Ineligible++;return;}
            if (decision.ScoreRoute(Field.ClassId,model)!=decision.RouteLoss)
                throw new InvalidDataException("Route loss prediction mismatch");
            Outcomes[comparison.Result]=Outcomes.GetValueOrDefault(comparison.Result)+1;
            if (comparison.LostClearRoute is {} lost)
            {
                Paired++;
                if (lost) Lost++;
            }
            if (decision.RouteLoss!.Risk is not {} risk) {Unsupported++;return;}
            if (decision.RouteLoss.Support<40) Thin++;
            Calibration.Add(comparison.Start,risk,comparison.LostClearRoute);
        }
    }

    internal sealed record RouteReport(string Client,string Revision,string ArchiveSha256,bool CompleteHistory,
        int MissingOrigin,int OtherClient,int BeforeRelease,int OtherRevision,RouteAudit[] Groups)
    {
        public int IndependentCustomers=>Groups.Where(g=>g.Independent && g.Calibration.Total.Labelled>0)
            .Select(g=>g.Field.Source).Distinct().Count();
        public bool NeedsReview=>MissingOrigin>0 || IndependentCustomers<2 || Groups.Any(g=>g.NeedsReview);
    }

    internal static RouteReport RouteLossEvidence(string receipt,string trainingRoot,string after)
    {
        var (release,models)=VerifyRelease(receipt,trainingRoot);
        if (!models.TryGetValue("RouteLoss",out var entry) || entry.Model.Model!=PatrolDecision.RouteLossFamily)
            throw new InvalidDataException("Expected released route loss model");
        var (complete,reused)=ReviewSources(entry,after);
        var groups=new Dictionary<FieldKey,RouteAudit>();
        int missing=0,other=0,before=0,revision=0;
        bool Matches(HuntTrainingFrame f)=>f.Origin?.Client==release.Client &&
            f.PatrolDecision!.At>=release.CreatedUtc.ToUnixTimeMilliseconds() &&
            f.Policy?.RouteLossModel==entry.Trial.Version;
        void Count(FieldKey field,HuntTrainingFrame f)
        {
            if (f.Origin==null) {missing++;return;}
            if (f.Origin.Client!=release.Client) {other++;return;}
            if (f.PatrolDecision!.At<release.CreatedUtc.ToUnixTimeMilliseconds()) {before++;return;}
            if (!Matches(f)) {revision++;return;}
            if (!groups.TryGetValue(field,out var group))
                groups.Add(field,group=new(field,complete && !reused.Contains(field.Source),
                    entry.Trial.TrainingClasses.Contains(f.ClassId) && entry.Trial.TestedClasses.Contains(f.ClassId),
                    entry.Model.Prior));
            group.Count(f);
        }
        foreach(var comparison in PreviewComparisons(after,Count))
            if (Matches(comparison.Start)) groups[comparison.Field].Observe(comparison,entry.Model);
        return new(release.Client,entry.Trial.Version,release.ArchiveSha256,complete,missing,other,before,revision,
            groups.Values.ToArray());
    }

    internal sealed class EscapeWarning(PreviewComparison comparison)
    {
        public FieldKey Field=>comparison.Field;
        public Guid Run=>comparison.Run;
        public int Seq=>comparison.Seq;
        public double Risk=>comparison.Decision.RouteLoss!.Risk!.Value;
        public int Support=>comparison.Decision.RouteLoss!.Support;
        public double Health=>comparison.Decision.Health;
        public string Decision=>comparison.Decision.Decision;
        public string Advice=>Support<40?"thin":Risk<.75?"observe":Health>=65?"healthy":
            Health<45?"urgent":Decision=="pending"?"pending":"reviewEscape";
        public EscapeTrial? Trial=>comparison.Decision.Trial;
        internal string TrialKey=>comparison.Decision.RouteKey(Field.ClassId);
        public string Comparison=>comparison.Result;
        public bool? LostClearRoute=>comparison.LostClearRoute;
        public string End {get;private set;}="unfinished";
        public long ObservedMs {get;private set;}
        public bool TrialStarted {get;private set;}
        public long? FirstRetreatMs {get;private set;}
        public long? OriginalKillMs {get;private set;}
        public double LowestHp {get;private set;}=comparison.Decision.Health;
        public bool? DroppedBelow45=>LowestHp<45?true:!missingHealth && End is "kill" or "safe" or "elapsed"?false:null;
        private bool missingHealth;
        public int ExitAttempts=>exits.Count;
        public bool? Repositioned=>exits.Count>0?true:End is "kill" or "safe" or "elapsed"?false:null;
        private readonly HashSet<Guid> exits=[];
        private Guid? retreat;

        internal bool Step(HuntTrainingFrame previous,HuntTrainingFrame current,bool gap)
        {
            if (current.Run!=Run) return true;
            if (gap || current.ConfirmedKills>previous.ConfirmedKills && current.LastKill==0)
            {
                End="gap";
                return true;
            }
            var elapsed=current.At-comparison.Decision.At;
            if (elapsed>10000) {End="expired";return true;}
            ObservedMs=elapsed;
            if (current.Hp is {} hp) LowestHp=Math.Min(hp,LowestHp);
            else missingHealth=true;
            if (current.Exit is {InCombat:true,Result:not "before_move"} exit) exits.Add(exit.Id);
            if (current.Retreat is {} flight)
            {
                if (retreat!=null && retreat!=flight.Id) {End="redirected";return true;}
                retreat=flight.Id;
                FirstRetreatMs??=elapsed;
                if (flight.RouteTrialId!=null && flight.RouteTrialId!=Trial?.Id)
                    throw new InvalidDataException("Unmatched route trial retreat");
                if (flight.RouteTrialId!=null)
                {
                    if (Trial?.Applied!=true) throw new InvalidDataException("Control assigned to route trial retreat");
                    TrialStarted=true;
                }
                if (flight.Result is "safe" or "stuck" or "timeout" or "died")
                {
                    End=flight.Result;
                    return true;
                }
            }
            if (current.Life!="Alive") {End="death";return true;}
            if (current.ConfirmedKills>previous.ConfirmedKills && current.LastKill==comparison.Decision.Enemy)
            {
                OriginalKillMs=elapsed;
                End="kill";
                return true;
            }
            if (current.Choice!=null || AreaMaintenance(current) ||
                retreat==null && current.Engaged!=0 && current.Engaged!=comparison.Decision.Enemy)
            {
                End="redirected";
                return true;
            }
            if (current.PatrolDecision!=null && current.Seq!=Seq) {End="superseded";return true;}
            if (elapsed==10000) {End="elapsed";return true;}
            return false;
        }
    }

    internal sealed class EscapeFollow(HuntTrainingFrame start)
    {
        public Guid Id=>start.PatrolDecision!.Trial!.Id;
        public string End {get;private set;}="unfinished";
        public int? Kills=>End=="complete"?kills:null;
        public int Deaths {get;private set;}
        public long? SafeMs {get;private set;}
        public long? ResumedMs {get;private set;}
        public long? FirstKillMs {get;private set;}
        public long? OriginalKillMs {get;private set;}
        public long? FirstChoiceMs {get;private set;}
        public bool Started {get;private set;}
        private int kills;
        private Guid? retreat;

        internal bool Step(HuntTrainingFrame previous,HuntTrainingFrame current,bool gap)
        {
            if (current.Run!=start.Run) return true;
            var elapsed=current.At-start.PatrolDecision!.At;
            var gained=current.ConfirmedKills>previous.ConfirmedKills;
            if (gap || gained && current.LastKill==0) {End="gap";return true;}
            if (elapsed>30000)
            {
                End=gained || previous.Life!=current.Life?"deadline":"complete";
                return true;
            }
            if (current.Seq!=start.Seq && current.PatrolDecision?.Trial!=null)
            {
                End="overlap";
                return true;
            }
            if (previous.Life=="Alive" && current.Life is "Dead" or "Ghost") Deaths++;
            if (gained)
            {
                kills++;
                FirstKillMs??=elapsed;
                if (current.LastKill==start.PatrolDecision.Enemy) OriginalKillMs??=elapsed;
            }
            if (current.Retreat is {} flight)
            {
                if (flight.RouteTrialId==Id) Started=true;
                if (retreat==null && SafeMs==null) retreat=flight.Id;
                if (retreat==flight.Id && flight.Result=="safe" && current.Combat==false && !current.Escaping)
                    SafeMs??=elapsed;
            }
            if (current.Seq!=start.Seq && current.Choice!=null) FirstChoiceMs??=elapsed;
            if (SafeMs<elapsed && current.Life=="Alive" && !current.Escaping &&
                (current.Choice!=null || current.Combat==true && current.Engaged>0)) ResumedMs??=elapsed;
            if (elapsed==30000) {End="complete";return true;}
            return false;
        }
    }

    internal static IEnumerable<EscapeFollow> EscapeFollows(string dataset)
    {
        HuntTrainingFrame? previous=null;
        FieldKey? field=null;
        EscapeFollow? active=null;
        var ids=new HashSet<Guid>();
        foreach(var (source,frame) in PartitionRows(dataset,true))
        {
            if (active!=null && active.Step(previous!,frame,AreaGap(previous!,frame,source,field!)))
            {
                yield return active;
                active=null;
            }
            field=FieldIdentity(source,frame);
            if (frame.PatrolDecision?.Trial is {} trial)
            {
                if (!ids.Add(trial.Id)) throw new InvalidDataException("Repeated escape assignment");
                active=new(frame);
                if (active.Step(frame,frame,false)) {yield return active;active=null;}
            }
            previous=frame;
        }
        if (active!=null) yield return active;
    }

    internal sealed record EscapeArm(int Assigned,int Started,int Kills,int Safe,int Deaths,int Failures,int Unknown,
        int Below45,int MissingHealth,int Complete30s,int Kills30s,int Deaths30s,int Resumed,int OriginalKills30s,
        double? MeanResumeMs,int NotStarted);
    internal sealed record EscapePair(FieldKey Field,string Key,EscapeArm Control,EscapeArm Early)
    {
        public double? Kills30sChange=>Control.Complete30s==Control.Assigned && Early.Complete30s==Early.Assigned && !Incomplete ?
            Early.Kills30s/(double)Early.Assigned-Control.Kills30s/(double)Control.Assigned:null;
        public bool Incomplete=>Control.Assigned==0 || Early.Assigned==0 || Control.Unknown+Early.Unknown>0 || Early.Assigned!=Early.Started;
    }

    internal static IEnumerable<EscapePair> EscapeTrials(string dataset,HuntLossModel model,
        Func<PreviewComparison,bool>? include=null)
    {
        CheckPartitions(dataset);
        var follows=EscapeFollows(dataset).ToDictionary(x=>x.Id);
        EscapeArm Count(IEnumerable<EscapeWarning> group)
        {
            var rows=group.ToArray();
            var windows=rows.Select(x=>follows[x.Trial!.Id]).ToArray();
            return new(rows.Length,windows.Count(x=>x.Started),rows.Count(x=>x.End=="kill"),
                rows.Count(x=>x.End=="safe"),rows.Count(x=>x.End is "death" or "died"),
                rows.Count(x=>x.End is "stuck" or "timeout"),
                rows.Count(x=>x.End is not ("kill" or "safe" or "death" or "died" or "stuck" or "timeout" or "elapsed")),
                rows.Count(x=>x.DroppedBelow45==true),rows.Count(x=>x.DroppedBelow45==null),
                windows.Count(x=>x.Kills.HasValue),windows.Sum(x=>x.Kills??0),windows.Sum(x=>x.Deaths),
                windows.Count(x=>x.ResumedMs!=null),windows.Count(x=>x.OriginalKillMs!=null),
                windows.Average(x=>x.ResumedMs-x.SafeMs),rows.Count(x=>x.Trial!.Applied && !follows[x.Trial.Id].Started));
        }
        foreach(var group in EscapeWarnings(dataset,model,include).Where(x=>x.Trial!=null)
            .GroupBy(x=>(x.Field,Key:x.TrialKey)))
        {
            if (group.Key.Field.Origin==null) throw new InvalidDataException("Missing route trial origin");
            yield return new(group.Key.Field,group.Key.Key,Count(group.Where(x=>!x.Trial!.Applied)),
                Count(group.Where(x=>x.Trial!.Applied)));
        }
    }

    internal sealed record EscapeAudit(EscapePair Pair,bool Independent,bool TestedClass)
    {
        public bool NeedsReview=>!Independent || !TestedClass || Pair.Incomplete ||
            Pair.Control.Assigned<20 || Pair.Early.Assigned<20 || Pair.Kills30sChange is null or <0 ||
            Pair.Control.Deaths30s+Pair.Early.Deaths30s>0 || Pair.Early.Failures>0 ||
            Pair.Control.MissingHealth+Pair.Early.MissingHealth>0;
    }

    internal sealed record EscapeReport(string Client,string Revision,string ArchiveSha256,bool CompleteHistory,
        int MissingOrigin,int OtherClient,int BeforeRelease,int OtherRevision,int Reused,int UnknownClass,
        EscapeAudit[] Groups)
    {
        public int IndependentCustomers=>Groups.Where(g=>g.Independent && g.TestedClass && !g.Pair.Incomplete &&
            g.Pair.Kills30sChange.HasValue).Select(g=>g.Pair.Field.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        public bool NeedsReview=>MissingOrigin>0 || IndependentCustomers<2 || Groups.Any(g=>g.NeedsReview);
    }

    internal static EscapeReport EscapeEvidence(string receipt,string trainingRoot,string after)
    {
        var (release,models)=VerifyRelease(receipt,trainingRoot);
        if (!models.TryGetValue("RouteLoss",out var entry) || entry.Model.Model!=PatrolDecision.RouteLossFamily)
            throw new InvalidDataException("Expected released route loss model");
        var (complete,reused)=ReviewSources(entry,after);
        var trial=entry.Trial;
        int missing=0,other=0,before=0,revision=0,repeat=0,unknown=0,matched=0;
        bool Tested(byte id)=>trial.TrainingClasses.Contains(id) && trial.TestedClasses.Contains(id);
        bool Include(PreviewComparison comparison)
        {
            if (comparison.Decision.Trial==null) return false;
            var field=comparison.Field;
            if (field.Origin==null) {missing++;return false;}
            if (field.Origin.Client!=release.Client) {other++;return false;}
            if (comparison.Decision.At<release.CreatedUtc.ToUnixTimeMilliseconds()) {before++;return false;}
            if (field.Policy?.RouteLossModel!=trial.Version) {revision++;return false;}
            if (reused.Contains(field.Source)) repeat++;
            if (!Tested(field.ClassId)) unknown++;
            matched++;
            return true;
        }
        var groups=EscapeTrials(after,entry.Model,Include).Select(pair=>new EscapeAudit(pair,
            complete && !reused.Contains(pair.Field.Source),Tested(pair.Field.ClassId))).ToArray();
        if (groups.Sum(g=>g.Pair.Control.Assigned+g.Pair.Early.Assigned)!=matched)
            throw new InvalidDataException("Missing escape trial outcome");
        return new(release.Client,trial.Version,release.ArchiveSha256,complete,missing,other,before,revision,
            repeat,unknown,groups);
    }

    internal sealed record WarningSummary(FieldKey Field,string Advice,int Total,int OriginalKills,
        int KillsWithinThreeSeconds,int Retreats,int Safe,int Deaths,int Failed,int LostClear,
        int KnownRoutes,int Below45,int UnknownHealth,Dictionary<string,int> Endings);

    internal static IEnumerable<WarningSummary> WarningReport(string dataset,HuntLossModel model)
    {
        foreach(var group in EscapeWarnings(dataset,model).GroupBy(w=>(w.Field,w.Advice)))
        {
            var rows=group.ToArray();
            yield return new(group.Key.Field,group.Key.Advice,rows.Length,rows.Count(x=>x.OriginalKillMs!=null),
                rows.Count(x=>x.OriginalKillMs<=3000),rows.Count(x=>x.FirstRetreatMs!=null),
                rows.Count(x=>x.End=="safe"),rows.Count(x=>x.End is "death" or "died"),
                rows.Count(x=>x.End is "stuck" or "timeout"),rows.Count(x=>x.LostClearRoute==true),
                rows.Count(x=>x.LostClearRoute!=null),rows.Count(x=>x.DroppedBelow45==true),
                rows.Count(x=>x.DroppedBelow45==null),rows.GroupBy(x=>x.End).ToDictionary(g=>g.Key,g=>g.Count()));
        }
    }

    internal static IEnumerable<EscapeWarning> EscapeWarnings(string dataset,HuntLossModel model,
        Func<PreviewComparison,bool>? include=null)
    {
        if (model.Model!=PatrolDecision.RouteLossFamily || model.Revision==null)
            throw new InvalidDataException("Expected route loss model");
        EscapeWarning? active=null;
        var output=new Queue<EscapeWarning>();
        var ids=new HashSet<Guid>();
        void Open(PreviewComparison comparison)
        {
            if (include!=null && !include(comparison)) return;
            var d=comparison.Decision;
            if (comparison.Field.Policy?.RouteLossModel!=model.Revision ||
                d.EscapePreview is not {Complete:true,ClearSeparation:>0}) return;
            if (d.RouteLoss!=d.ScoreRoute(comparison.Field.ClassId,model))
                throw new InvalidDataException("Route loss prediction mismatch");
            if (d.RouteLoss?.Risk==null || comparison.Result=="ambiguous" && d.Trial==null) return;
            if (d.Trial!=null && !ids.Add(d.Trial.Id)) throw new InvalidDataException("Repeated route trial");
            active=new(comparison);
            if (active.Step(comparison.Start,comparison.Start,false))
            {
                output.Enqueue(active);
                active=null;
            }
        }
        void Advance(HuntTrainingFrame previous,HuntTrainingFrame current,bool gap)
        {
            if (active==null || !active.Step(previous,current,gap)) return;
            output.Enqueue(active);
            active=null;
        }
        foreach(var _ in PreviewComparisons(dataset,opened:Open,advance:Advance))
            while(output.Count>0) yield return output.Dequeue();
        while(output.Count>0) yield return output.Dequeue();
        if (active!=null) yield return active;
    }

    internal static IEnumerable<PreviewComparison> PreviewComparisons(string dataset,
        Action<FieldKey,HuntTrainingFrame>? observe=null,Action<PreviewComparison>? opened=null,
        Action<HuntTrainingFrame,HuntTrainingFrame,bool>? advance=null)
    {
        HuntTrainingFrame? previous=null;
        FieldKey? field=null;
        PreviewComparison? active=null;
        foreach(var (source,frame) in PartitionRows(dataset,true))
        {
            bool gap=previous!=null && AreaGap(previous,frame,source,field!);
            if (previous!=null) advance?.Invoke(previous,frame,gap);
            if (active!=null && active.Step(previous!,frame,gap))
            {
                yield return active;
                active=null;
            }
            field=FieldIdentity(source,frame);
            if (frame.PatrolDecision!=null) observe?.Invoke(field,frame);
            if (frame.PatrolDecision is {EscapePreview:not null} decision)
            {
                var origin=previous?.Run==frame.Run && previous.Publication==decision.World?previous:null;
                active=new(field,frame,origin);
                if (frame.Retreat!=null || frame.Life!="Alive" || frame.Choice!=null ||
                    previous?.Run==frame.Run && frame.ConfirmedKills>previous.ConfirmedKills && frame.LastKill==decision.Enemy ||
                    frame.Engaged!=0 && frame.Engaged!=decision.Enemy)
                {
                    active.MarkAmbiguous();
                    if (decision.Trial!=null) opened?.Invoke(active);
                    yield return active;
                    active=null;
                }
                else opened?.Invoke(active);
            }
            previous=frame;
        }
        if (active!=null) yield return active;
    }

    internal sealed class CombatEncounter(PatrolPass start)
    {
        public PatrolPass Approach=>start;
        public int OriginalTarget=>start.Start.Engaged;
        public PatrolDecision? Decision {get;private set;}=start.Start.PatrolDecision is {} initial &&
            initial.Enemy==start.Start.Engaged && initial.Survey==start.Start.SurveyVersion?initial:null;
        public int DecisionCount {get;private set;}=start.Start.PatrolDecision is {} first &&
            first.Enemy==start.Start.Engaged && first.Survey==start.Start.SurveyVersion?1:0;
        public int Approaching {get;internal set;}=1;
        public string Action {get;private set;}="unknown";
        public string End {get;private set;}="unfinished";
        public long ObservedMs {get;private set;}
        public long MovingMs {get;private set;}
        public double? LowestHp {get;private set;}=start.HealthPercent;
        public int ExtraThreats=>extra.Count;
        public bool SurveyGap {get;private set;}
        public bool OriginalResumed {get;private set;}
        public long? OriginalKillMs {get;private set;}
        public long? SafeMs {get;private set;}
        public int ExitAttempts=>exits.Count;
        public string? LastExit {get;private set;}
        public RetreatPlan? FirstPlan {get;private set;}
        public string? RetreatResult {get;private set;}
        public int Legs {get;private set;}
        public bool? Adverse=>End switch
        {
            "death" or "stuck" or "timeout"=>true,
            "kill" or "safe"=>false,
            _=>null
        };
        private readonly HashSet<int> extra=[];
        private readonly HashSet<Guid> exits=[];
        private Guid? retreat;
        private bool moved,arrived,escaping;
        private long survey=start.Start.SurveyVersion!.Value;
        private long lastSurvey=start.At-start.Start.SurveyAgeMs!.Value;

        internal bool Step(HuntTrainingFrame previous,HuntTrainingFrame f,bool boundary)
        {
            if (f.Run!=start.Run) return true;
            if (boundary || f.ConfirmedKills>previous.ConfirmedKills && f.LastKill==0)
            {
                End="gap";
                return true;
            }
            var elapsed=f.At-start.At;
            if (elapsed>30000) {End="deadline";return true;}
            if (f.PatrolDecision is {} decision && decision.Enemy==OriginalTarget &&
                decision.Survey>start.Start.SurveyVersion && decision.At>=start.At && retreat==null && exits.Count==0)
            {
                Decision??=decision;
                DecisionCount++;
            }
            ObservedMs=elapsed;
            if (previous.Moving) MovingMs+=f.At-previous.At;
            if (f.Hp is {} hp) LowestHp=Math.Min(LowestHp??hp,hp);
            if (f.Life is "Dead" or "Ghost")
            {
                if (f.Retreat is {Result:"died"} terminal)
                {
                    FirstPlan??=terminal.FirstPlan;
                    RetreatResult=terminal.Result;
                    Legs=terminal.Legs;
                    Action=Action is "reposition" or "reposition-escape"?"reposition-escape":"escape";
                }
                if (f.Exit is {InCombat:true,Result:"Died"} finalExit)
                {
                    exits.Add(finalExit.Id);
                    LastExit=finalExit.Result;
                    if (Action=="unknown") Action="reposition";
                }
                End="death";
                return true;
            }
            if (f.Choice!=null || AreaMaintenance(f)) {End="redirected";return true;}
            if (!PatrolInput.Complete(f)) SurveyGap=true;
            else if (f.SurveyVersion!=survey)
            {
                var at=f.At-f.SurveyAgeMs!.Value;
                if (f.SurveyVersion<survey || at-lastSurvey is <=0 or >5000) SurveyGap=true;
                survey=f.SurveyVersion!.Value;
                lastSurvey=at;
                foreach (var u in f.Units!)
                    if (u.Threat && u.Token!=OriginalTarget) extra.Add(u.Token);
            }
            if (f.At-lastSurvey>5000) SurveyGap=true;
            if (f.Exit is {InCombat:true} exit)
            {
                exits.Add(exit.Id);
                LastExit=exit.Result;
                if (exit.Result!="before_move") Action="reposition";
                if (exit.Result=="Arrived") arrived=true;
            }
            if (f.Retreat is {} flight)
            {
                if (retreat!=null && retreat!=flight.Id) {End="redirected";return true;}
                retreat=flight.Id;
                Legs=Math.Max(Legs,flight.Legs);
                FirstPlan??=flight.FirstPlan;
                RetreatResult=flight.Result;
                Action=Action is "reposition" or "reposition-escape"?"reposition-escape":"escape";
                if (flight.Result=="safe") SafeMs=elapsed;
                if (flight.Result is "died" or "stuck" or "timeout")
                {
                    End=flight.Result=="died"?"death":flight.Result;
                    return true;
                }
            }
            escaping|=f.Escaping;
            moved|=f.Moving || previous.Moving || Math.Abs(f.X-start.Start.X)>.6 ||
                Math.Abs(f.Y-start.Start.Y)>.6 || Math.Abs(f.Z-start.Start.Z)>.6;
            if (arrived && f.Exit==null && f.Combat==true && f.Engaged==OriginalTarget && !f.Escaping)
                OriginalResumed=true;
            if (f.ConfirmedKills>previous.ConfirmedKills && f.LastKill==OriginalTarget)
            {
                OriginalKillMs=elapsed;
                if (retreat==null && exits.Count==0 && !moved && !SurveyGap && !escaping) Action="stationary";
                End="kill";
                return true;
            }
            if (SafeMs!=null && f.Combat==false && !f.Escaping) {End="safe";return true;}
            if (f.Engaged!=0 && f.Engaged!=OriginalTarget && retreat==null) {End="redirected";return true;}
            if (elapsed==30000) {End="deadline";return true;}
            return false;
        }
    }

    internal sealed record CombatScene(FieldKey Field,bool Elite,bool HighLevel,int ArrivalBand,
        int ExistingThreats,bool LowHp,bool Multiple,string Action,string? Decision,bool? HasSafeRoute,string? EscapePreview,string? EscapePlan);
    internal sealed record CombatSummary(CombatScene Scene,int Encounters,int Unknown,int Deaths,
        int OriginalKills,int Resumed,int Safe,int FailedEscapes,int IncompleteSurveys,int WithExtraThreat,
        double? MeanKillMs,double? MeanSafeMs,double? MeanLowestHp);

    internal static IEnumerable<CombatSummary> CombatReport(string dataset)
    {
        foreach(var group in PatrolCombat(dataset).GroupBy(e=>new CombatScene(e.Approach.Field,e.Approach.Elite,
            e.Approach.HighLevel,e.Approach.EntrySeconds switch {<=2=>0,<=4=>1,_=>2},e.Approach.ExistingThreats,
            e.Approach.HealthPercent<60,e.Approaching>1,e.Action,e.Decision?.Decision,e.Decision?.SafeRoutes>0 ? true : e.Decision?.SafeRoutes==null ? null : false,
            e.Decision?.EscapePreview?.Availability,e.FirstPlan?.Availability)))
        {
            var rows=group.ToArray();
            yield return new(group.Key,rows.Length,rows.Count(e=>e.Adverse==null),rows.Count(e=>e.End=="death"),
                rows.Count(e=>e.OriginalKillMs!=null),rows.Count(e=>e.OriginalResumed),rows.Count(e=>e.End=="safe"),
                rows.Count(e=>e.End is "stuck" or "timeout"),rows.Count(e=>e.SurveyGap),
                rows.Count(e=>e.ExtraThreats>0),rows.Average(e=>e.OriginalKillMs),
                rows.Where(e=>e.End=="safe").Average(e=>e.SafeMs),rows.Average(e=>e.LowestHp));
        }
    }

    internal static IEnumerable<CombatEncounter> PatrolCombat(string dataset)
    {
        CombatEncounter? active=null;
        var finished=new Queue<CombatEncounter>();
        void Open(PatrolPass pass)
        {
            if (!pass.InCombat || pass.Start.Engaged<=0 || pass.Start.Escaping ||
                pass.Start.Retreat!=null || pass.Start.Exit!=null) return;
            if (active!=null) {active.Approaching++;return;}
            active=new(pass);
        }
        void Advance(HuntTrainingFrame previous,HuntTrainingFrame frame,bool boundary)
        {
            if (active==null || !active.Step(previous,frame,boundary)) return;
            finished.Enqueue(active);
            active=null;
        }
        foreach(var pass in Patrols(dataset,advance:Advance,opened:Open))
            while(finished.Count>0) yield return finished.Dequeue();
        while(finished.Count>0) yield return finished.Dequeue();
        if (active!=null) yield return active;
    }
}
