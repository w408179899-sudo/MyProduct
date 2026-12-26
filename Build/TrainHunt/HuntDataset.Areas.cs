using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    internal sealed record AreaFirstKill(string Result,long? FromDepartureMs=null,long? FromArrivalSearchMs=null,
        bool? InitialTarget=null);

    internal sealed record AreaVisit(FieldKey Field,Guid Run,int Seq,HuntAreaSite From,HuntAreaSite To,
        string Departure,string Result,long? SearchMs,bool SawCombat,bool Escaped,int Kills,
        bool? FoundTarget,int? Eligible,bool? Unproductive,AreaForecast? Forecast,AreaForecast? Alternative,AreaTrial? Trial,AreaRouteCheck? Routes)
    {
        public AreaFirstKill? FirstKill {get;init;}
        // Require a continuous negative observation at or beyond the deadline for a
        // late confirmation. A single increment spanning the deadline is censored.
        internal bool ObservedWithoutKill {get;init;}
        public bool? NoTimelyKill=>Unproductive switch
        {
            true=>true,
            false when FirstKill is {Result:"left" or "death"} || ObservedWithoutKill=>true,
            false when FirstKill is {Result:"kill",FromDepartureMs:<=AreaForecast.FirstKillBudgetMs}=>false,
            _=>null
        };
        internal HuntTrainingFrame Start {get;init;}=null!;
    }

    private static HuntAreaSearch VerifyAreaForecast(HuntTrainingFrame frame,HuntLossModel model)
    {
        if (frame.Policy!.AreaPayoff!=(model.Model==AreaForecast.Payoff)) throw new InvalidDataException("Area objective mismatch");
        var area=frame.Search!.Area!;
        if (area.Forecast!=AreaForecast.Score(frame.ClassId,area.Current,area.Next!,model,frame.Search) ||
            area.Alternative is {} other && other!=AreaForecast.Score(frame.ClassId,area.Current,other.Destination,model,frame.Search))
            throw new InvalidDataException("Area forecast mismatch");
        return area;
    }

    internal sealed record AreaRoute(HuntAreaSite From,HuntAreaSite To,string Survey);
    internal sealed class RouteEvidence(AreaRoute route)
    {
        public AreaRoute Route=>route;
        public int Proposed {get;internal set;}
        public double? FailureRate=>Labelled==0?null:Adverse/(double)Labelled;
        public int Observed {get;private set;}
        public int Labelled {get;private set;}
        public int Adverse {get;private set;}
        private readonly HashSet<Guid> runs=[];
        public int Runs=>runs.Count;
        internal void Record(AreaVisit visit)
        {
            Observed++;
            if (visit.NoTimelyKill is not {} loss) return;
            runs.Add(visit.Run);
            Labelled++;
            if (loss) Adverse++;
        }
    }

    internal sealed class RouteComparison(RouteEvidence original,RouteEvidence alternative)
    {
        public RouteEvidence Original=>original;
        public RouteEvidence Alternative=>alternative;
        public int Suggestions {get;internal set;}
        public double? FailureChange=>Alternative.FailureRate-Original.FailureRate;
        public bool NeedsReview=>Original.Labelled<40 || Alternative.Labelled<40 ||
            Original.Runs<2 || Alternative.Runs<2 || FailureChange is not <0;
    }

    internal sealed class AreaGroup(FieldKey field,bool independent,bool knownClass,double prior)
    {
        public FieldKey Field=>field;
        public bool Independent=>independent;
        public bool KnownClass=>knownClass;
        public RiskAudit Calibration {get;}=new(prior);
        public int Departures {get;private set;}
        public int Unsupported {get;private set;}
        public int Thin {get;private set;}
        public int Alternatives {get;private set;}
        public int UnsupportedAlternatives {get;private set;}
        public int LowerRisk {get;private set;}
        public int StrongAdvantage {get;private set;}
        private readonly Dictionary<AreaRoute,RouteEvidence> routes=[];
        private readonly Dictionary<(RouteEvidence,RouteEvidence),RouteComparison> pairs=[];
        public RouteComparison[] Comparisons=>pairs.Values.ToArray();
        public RouteEvidence[] ProposedRoutes=>routes.Values.Where(r=>r.Proposed>0).ToArray();
        public int WithoutOutcome=>ProposedRoutes.Where(r=>r.Labelled==0).Sum(r=>r.Proposed);
        public bool NeedsReview=>!KnownClass || Unsupported>0 || Thin>0 || UnsupportedAlternatives>0 ||
            Calibration.Reasons.Length>0 || StrongAdvantage==0 || Comparisons.Any(r=>r.NeedsReview);

        internal void Observe(AreaVisit visit,HuntAreaSearch area)
        {
            // Site index describes the configured rotation, not the physical destination.
            RouteEvidence Route(HuntAreaSite to)
            {
                var key=new AreaRoute(visit.From with {Index=0},to with {Index=0},visit.Departure);
                if (!routes.TryGetValue(key,out var row)) routes.Add(key,row=new(key));
                return row;
            }
            Departures++;
            var actual=Route(visit.To);
            actual.Record(visit);
            var forecast=area.Forecast!;
            if (forecast.Risk is {} risk)
            {
                if (forecast.Support<40) Thin++;
                Calibration.Add(visit.Start,risk,visit.NoTimelyKill);
            }
            else Unsupported++;
            if (area.Alternative is not {} alt) return;
            Alternatives++;
            if (alt.Risk==null) UnsupportedAlternatives++;
            if (!(alt.Risk<forecast.Risk) || alt.Destination with {Index=0} == visit.To with {Index=0}) return;
            LowerRisk++;
            var proposed=Route(alt.Destination);
            proposed.Proposed++;
            var pair=(actual,proposed);
            if (!pairs.TryGetValue(pair,out var comparison)) pairs.Add(pair,comparison=new(actual,proposed));
            comparison.Suggestions++;
            if (forecast.Support>=40 && alt.Support>=40 && forecast.Risk>=.5 && alt.Risk<=.35 &&
                forecast.Risk-alt.Risk>=.2) StrongAdvantage++;
        }
    }

    internal sealed record AreaReport(string Client,string Revision,string ArchiveSha256,bool CompleteHistory,
        int MissingOrigin,int OtherClient,int BeforeRelease,int OtherRevision,int PartialOrCrossMap,AreaGroup[] Groups)
    {
        public int IndependentCustomers=>Groups.Where(g=>g.Independent).Select(g=>g.Field.Source).Distinct().Count();
        public bool NeedsReview=>MissingOrigin>0 || IndependentCustomers<2 || Groups.Any(g=>g.NeedsReview);
    }

    internal static AreaReport AreaEvidence(string receipt,string trainingRoot,string after)
    {
        var (release,models)=VerifyRelease(receipt,trainingRoot);
        if (!models.TryGetValue("Area",out var entry) || entry.Model.Model!=AreaForecast.Payoff)
            throw new InvalidDataException("Expected a released area payoff model");
        var trial=entry.Trial;
        var (complete,reused)=ReviewSources(entry,after);
        var groups=new Dictionary<FieldKey,AreaGroup>();
        int missing=0,other=0,before=0,revision=0,partial=0;
        foreach (var visit in Areas(after))
        {
            var f=visit.Start;
            if (f.Origin==null) {missing++;continue;}
            if (f.Origin.Client!=release.Client) {other++;continue;}
            if (f.Search!.Started<release.CreatedUtc.ToUnixTimeMilliseconds()) {before++;continue;}
            if (f.Policy?.AreaModel!=trial.Version) {revision++;continue;}
            if (!f.Policy.AreaPayoff || visit.Trial!=null) throw new InvalidDataException("Expected shadow payoff");
            if (!f.Search.Complete || visit.To.Map!=f.Map) {partial++;continue;}
            var area=VerifyAreaForecast(f,entry.Model);
            if (!groups.TryGetValue(visit.Field,out var group))
                groups.Add(visit.Field,group=new(visit.Field,complete && !reused.Contains(visit.Field.Source),
                    trial.TrainingClasses.Contains(f.ClassId) && trial.TestedClasses.Contains(f.ClassId),entry.Model.Prior));
            group.Observe(visit,area);
        }
        return new(release.Client,trial.Version,release.ArchiveSha256,complete,missing,other,before,revision,partial,
            groups.Values.ToArray());
    }

    private static (bool Complete,HashSet<string> Reused) ReviewSources(VerifiedTrial entry,string after)
    {
        var trial=entry.Trial;
        var data=Path.Combine(entry.Folder,Frozen);
        var run=System.Text.Json.JsonSerializer.Deserialize<TrainingRun>(File.ReadAllBytes(Path.Combine(entry.Folder,Manifest)));
        if (run==null || run.Snapshot!=Digest(data) || File.Exists(data+"-wal") || File.Exists(data+"-journal"))
            throw new InvalidDataException("Training snapshot changed");
        CheckPartitions(after);
        var reused=new HashSet<string>(run.Training,StringComparer.OrdinalIgnoreCase){run.Validation,run.Reserved};
        var history=new HashSet<(string,Guid)>();
        bool complete=trial.SplitEvidence=="installation-checked";
        foreach (var (_,f) in PartitionRows(data))
        {
            complete &= f.Origin!=null;
            history.UnionWith(Identities(f));
        }
        var sources=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source,f) in PartitionRows(after))
        {
            if (!sources.TryAdd(source,source) && sources[source]!=source)
                throw new InvalidDataException("Ambiguous source aliases");
            if (f.Origin==null || Identities(f).Any(history.Contains)) reused.Add(source);
        }

        return (complete,reused);
    }

    internal sealed class AreaArm
    {
        public int Assigned {get;private set;}
        public int Unknown {get;private set;}
        public int Deaths {get;private set;}
        public int Combat {get;private set;}
        public int Candidates {get;private set;}
        public int Empty {get;private set;}
        public int Arrivals=>Candidates+Empty;
        public int FirstKills {get;private set;}
        public int InitialTargetFirst {get;private set;}
        public int OtherTargetFirst {get;private set;}
        public int UnidentifiedFirst {get;private set;}
        public int LeftWithoutKill {get;private set;}
        public int DeathsAfterArrivalBeforeKill {get;private set;}
        public int UnknownFirstKills=>Unknown+Candidates-FirstKills-LeftWithoutKill-DeathsAfterArrivalBeforeKill;
        private long firstMs;
        public double? MeanFirstKillMs=>FirstKills==0?null:firstMs/(double)FirstKills;
        public double? InitialTargetFirstRate=>FirstKillRate.HasValue && UnidentifiedFirst==0 ? InitialTargetFirst/(double)Assigned:null;
        public double? FirstKillRate=>Assigned==0 || UnknownFirstKills!=0 ? null : FirstKills/(double)Assigned;
        private long duration;
        private double planned;
        public int RouteChecks {get;private set;}
        public double? MeanPlannedYards=>RouteChecks==0?null:planned/RouteChecks;
        public double? MeanSearchMs=>Arrivals==0?null:duration/(double)Arrivals;
        public double? FailureRate=>Assigned==Unknown?null:(Empty+Deaths)/(double)(Assigned-Unknown);
        internal void Add(AreaVisit visit)
        {
            Assigned++;
            if (visit.Routes is {Result:"paired"} routes)
            {
                RouteChecks++;
                planned+=(visit.Trial!.Applied?routes.Alternative:routes.Original)!.Value;
            }
            if (visit.FirstKill is {Result:"kill",FromDepartureMs:{} elapsed} hit)
            {
                FirstKills++;
                firstMs+=elapsed;
                if (hit.InitialTarget==true) InitialTargetFirst++;
                else if (hit.InitialTarget==false) OtherTargetFirst++;
                else UnidentifiedFirst++;
            }
            else if (visit.FirstKill?.Result=="left") LeftWithoutKill++;
            else if (visit.FirstKill?.Result=="death") DeathsAfterArrivalBeforeKill++;
            if (visit.SawCombat) Combat++;
            if (visit.Result=="death") Deaths++;
            else if (visit.SearchMs is {} ms && visit.FoundTarget is {} found)
            {
                duration+=ms;
                if (found) Candidates++; else Empty++;
            }
            else Unknown++;
        }
    }
    internal sealed record AreaPair(FieldKey Field,HuntAreaSite From,HuntAreaSite Original,HuntAreaSite Alternative,
        AreaArm Control,AreaArm Switched)
    {
        public bool Incomplete=>Control.Assigned==0 || Switched.Assigned==0 || Control.Unknown+Switched.Unknown!=0;
        public double? PlannedYardsChange=>Incomplete?null:Switched.MeanPlannedYards-Control.MeanPlannedYards;
        public double? InitialTargetFirstRateChange=>Switched.InitialTargetFirstRate-Control.InitialTargetFirstRate;
        public double? FirstKillRateChange=>Switched.FirstKillRate-Control.FirstKillRate;
        public double? FirstKillMsChange=>FirstKillRateChange.HasValue?Switched.MeanFirstKillMs-Control.MeanFirstKillMs:null;
        public double? FailureChange=>Incomplete?null:Switched.FailureRate-Control.FailureRate;
        public double? ArrivalMsChange=>Incomplete?null:Switched.MeanSearchMs-Control.MeanSearchMs;
    }

    internal static IEnumerable<AreaPair> AreaTrials(string dataset,HuntLossModel model)
    {
        if (model.Model!=AreaForecast.Family || model.Revision==null) throw new InvalidDataException("Expected area model");
        var groups=new Dictionary<(FieldKey,HuntAreaSite,HuntAreaSite,HuntAreaSite),AreaPair>();
        foreach (var visit in Areas(dataset))
        {
            if (visit.Trial is not {} trial || visit.Field.Policy?.AreaModel!=model.Revision) continue;
            if (visit.Field.Origin==null) throw new InvalidDataException("Missing area trial identity");
            var original=visit.Forecast!.Destination;
            var alternative=visit.Alternative!.Destination;
            if (visit.Forecast!=AreaForecast.Score(visit.Field.ClassId,visit.From,original,model) ||
                visit.Alternative!=AreaForecast.Score(visit.Field.ClassId,visit.From,alternative,model))
                throw new InvalidDataException("Area trial prediction mismatch");
            var key=(visit.Field,visit.From,original,alternative);
            if (!groups.TryGetValue(key,out var pair))
                groups[key]=pair=new(visit.Field,visit.From,original,alternative,new(),new());
            (trial.Applied?pair.Switched:pair.Control).Add(visit);
        }
        if (groups.Count==0) throw new InvalidDataException("No area trials for this model");
        return groups.Values;
    }

    private static bool AreaGap(HuntTrainingFrame previous,HuntTrainingFrame f,string source,FieldKey field) =>
        previous.Seq+1!=f.Seq || previous.Publication>=f.Publication ||
        f.At-previous.At is <0 or >6000 || f.ConfirmedKills-previous.ConfirmedKills is <0 or >1 ||
        field!=FieldIdentity(source,f);

    private static bool AreaMaintenance(HuntTrainingFrame f)=>f.Phase is "TravelToMerchant" or
        "MerchantMaintenance" or "MaintenanceReturn" or "MaintenanceBlocked" or "TravelToAuction" or
        "AuctionMaintenance" or "HearthstoneReturn";

    // The first arrival publication already includes travel kills. Only a later increment
    // can settle the visit. A kill spanning a second departure has ambiguous timing.
    private static AreaFirstKill? FollowArea(AreaVisit visit,HuntTrainingFrame arrival,HuntTrainingFrame previous,
        HuntTrainingFrame f,string source,HuntSearch latest)
    {
        if (previous.Run!=f.Run) return new("incomplete");
        if (AreaGap(previous,f,source,visit.Field)) return new("gap");
        if (AreaMaintenance(f)) return new("maintenance");
        bool gained=f.ConfirmedKills>previous.ConfirmedKills;
        if (f.Life!="Alive") return new(gained?"ambiguous":"death");
        if (f.Search is {Area:{} area} search)
        {
            if (search.Survey<=latest.Survey || search.Started<=latest.Started ||
                area.Current!=visit.To || area.Count!=arrival.Search!.Area!.Count) return new("boundary");
            if (area.Next!=null) return new(gained?"ambiguous":"left");
        }
        if (!gained) return null;
        if (f.LastKill<=0 || f.At<=arrival.At) return new("ambiguous");
        return new("kill",f.At-visit.Start.Search!.Started,f.At-arrival.Search!.Started,
            arrival.Intended is >0 ? arrival.Intended==f.LastKill : null);
    }

    // Only two published searches can bound a visit. Never infer arrival from proximity alone.
    internal static IEnumerable<AreaVisit> Areas(string dataset)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=cmd.ExecuteReader();
        HuntTrainingFrame? start=null,previous=null,arrival=null;
        AreaVisit? pending=null;
        HuntSearch? latest=null;
        bool combat=false,escape=false;
        var decisions=new HashSet<Guid>();
        string owner="";
        AreaVisit Finish(string reason,HuntSearch? last=null)
        {
            var first=start!.Search!;
            var area=first.Area!;
            bool? target=last==null?null:last.Area!.Next==null;
            bool? unproductive=reason=="death"?true:first.Complete && target.HasValue ? !target.Value:null;
            return new(FieldIdentity(owner,start),start.Run,start.Seq,area.Current,area.Selected!,first.Kind,reason,
                last?.Started-first.Started,combat,escape,previous!.ConfirmedKills-start.ConfirmedKills,target,
                last?.Eligible,unproductive,area.Forecast,area.Alternative,area.Trial,area.Routes){Start=start};
        }

        while(rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (f.Search?.Area?.Trial is {} trial && !decisions.Add(trial.Id))
                throw new InvalidDataException("Repeated area assignment");
            var source=rows.GetString(0);
            if (pending!=null)
            {
                var hit=FollowArea(pending,arrival!,previous!,f,source,latest!);
                if (hit==null && f.At-pending.Start.Search!.Started>=AreaForecast.FirstKillBudgetMs && !pending.ObservedWithoutKill)
                    pending=pending with {ObservedWithoutKill=true};
                latest=f.Search??latest;
                previous=f;
                if (hit==null) continue;
                yield return pending with {FirstKill=hit};
                pending=null;
                arrival=null;
            }
            if (start!=null)
            {
                string? reason=null;
                HuntSearch? end=null;
                if (previous!.Run!=f.Run) reason="incomplete";
                else if (AreaGap(previous,f,source,FieldIdentity(owner,start)))
                    reason="gap";
                else
                {
                    previous=f;
                    combat|=f.Combat==true;
                    escape|=f.Escaping;
                    if (f.Life!="Alive") reason=f.Life is "Dead" or "Ghost"?"death":"interrupted";
                    else if (AreaMaintenance(f))
                        reason="maintenance";
                    else if (f.Search is {Area:{} area} search)
                    {
                        var first=start.Search!;
                        if (search.Survey<=first.Survey || search.Started<=first.Started) reason="stale";
                        else if (area.Count!=first.Area!.Count || area.Current!=first.Area.Selected) reason="redirected";
                        else if (!search.Complete) reason="partial";
                        else
                        {
                            end=search;
                            reason=area.Next==null?"candidate":"next";
                        }
                    }
                }
                if (reason!=null)
                {
                    var visit=Finish(reason,end);
                    if (reason=="candidate")
                    {
                        pending=visit with {ObservedWithoutKill=f.At-visit.Start.Search!.Started>=AreaForecast.FirstKillBudgetMs};
                        arrival=f;
                        latest=end;
                    }
                    else yield return visit;
                    start=null;
                    if (reason=="stale") continue;
                }
            }
            if (f.Life=="Alive" && f.Search is {Area.Next:not null} departure)
            {
                owner=source;
                previous=start=f;
                combat=f.Combat==true;
                escape=f.Escaping;
                if (departure.Area.Next.Map!=f.Map)
                {
                    yield return Finish("otherMap");
                    start=null;
                }
            }
        }
        if (pending!=null) yield return pending with {FirstKill=new("incomplete")};
        if (start!=null) yield return Finish("incomplete");
    }
}
