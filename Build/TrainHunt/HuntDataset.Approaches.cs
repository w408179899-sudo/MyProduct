using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private sealed class ApproachWindow(string customer,HuntTrainingFrame start)
    {
        internal string Customer=>customer;
        internal HuntTrainingFrame Start=>start;
        internal TargetChoice Pick=>start.Choice!;
        internal ApproachTrace Trace=>Pick.Approach!;
        internal TargetOption Selected=>Pick.Options[Pick.Selected];
        internal string? Result;
        internal long? ContactMs;
        internal long MovingMs;
        internal bool? Delay=>Result switch {"prompt"=>false,"late" or "claimed" or "death"=>true,_=>null};
        internal string Reason=>Pick.Clearance?.Draw is {} draw?(draw.Applied?"clearance":draw.Trial?"clearanceControl":"clearanceShadow"):
            Pick.Cycle is { } cycle?(cycle.Applied?"cycle":cycle.Trial?"cycleControl":"cycleShadow"):
            Trace.Suggested>0?(Pick.Selected==0?"approachShadow":"approach"):
            Pick.Selected==0?"baseline":Pick.Respawn?.Applied==true?"respawn":
            Pick.Places?.Applied==true?"place":"target";
        internal readonly string?[] Events=new string?[start.Choice!.Options.Length+(start.Choice.Approach!.Filtered?.Length??0)];
        private readonly bool[] _local=new bool[6];
        private readonly long[] _tapAt=new long[6];
        private long _survey;
        private long _time;
        private int _kills=start.Choice!.Kills;
        private bool _closed;
        private bool _contact;

        internal void Observe(HuntTrainingFrame f,HuntTrainingFrame? previous)
        {
            long elapsed=f.At-Pick.Started;
            bool initial=ReferenceEquals(f,start);
            if (elapsed<0 || initial && elapsed>6000) {Result="stale";_closed=true;return;}
            if (elapsed>60000) {_closed=true;return;}
            if (f.Life!="Alive") {Result??="death";_closed=true;return;}
            if (f.ConfirmedKills<_kills || (long)f.ConfirmedKills-_kills>1 ||
                f.ConfirmedKills>_kills && f.LastKill==0)
            {
                Result??="gap";_closed=true;return;
            }
            bool added=f.ConfirmedKills>_kills;
            _kills=f.ConfirmedKills;
            bool fresh=f.SurveyComplete==true && f.Units!=null && f.Visible==f.Units.Length &&
                f.SurveyVersion>_survey && f.SurveyAgeMs is >=0 and <=1500 &&
                f.At-f.SurveyAgeMs>=Pick.Started && f.At-f.SurveyAgeMs>_time &&
                f.Units.Select(u=>u.Token).Distinct().Count()==f.Units.Length;
            if (fresh) {_survey=f.SurveyVersion!.Value;_time=f.At-f.SurveyAgeMs!.Value;}
            else if (f.Units!=null && f.SurveyVersion!=_survey) Array.Clear(_tapAt);
            if (!initial && previous!=null && Result==null && previous.Moving) MovingMs+=f.At-previous.At;

            bool contacted=false;
            for (int i=0;i<Events.Length;i++)
            {
                var token=i<Trace.Tokens.Length?Trace.Tokens[i]:Trace.Filtered![i-Trace.Tokens.Length].Token;
                bool killed=added && f.LastKill==token;
                var unit=fresh ? f.Units!.FirstOrDefault(u=>u.Token==token) : null;
                bool ours=killed || unit is {Threat:true} or {PetAttacking:true} ||
                    f.Engaged==token && f.Combat==true ||
                    f.Skills?.Any(s=>s.Token==token && s.Feedback=="confirmed" && s.Acknowledged==true)==true;
                if (ours)
                {
                    _local[i]=true;
                    if (Events[i]=="claimed")
                    {
                        Events[i]=null;
                        if (i==Pick.Selected && Result=="claimed") Result="unknown";
                    }
                }
                if (killed) Events[i]="kill";
                if (i==Pick.Selected && ours) contacted=true;
                if (!fresh || Events[i]!=null || _local[i]) continue;
                if (unit is not {Tapped:true}) {_tapAt[i]=0;continue;}
                if (_tapAt[i]>0 && _time-_tapAt[i]<=5000) Events[i]="claimed";
                else _tapAt[i]=_time;
            }
            if (_contact || Result is "replaced" or "other" or "unknown" or "claimed") return;
            if (!initial && f.Choice!=null && !(added && f.LastKill==Pick.Token)) {Result??="replaced";return;}
            if (added && f.LastKill!=Pick.Token || f.Engaged>0 && f.Engaged!=Pick.Token && !contacted)
            {Result??="other";return;}
            if (Events[Pick.Selected]=="claimed") {Result??="claimed";return;}
            double budget=5000+200*Selected.Walk;
            if (contacted)
            {
                ContactMs=elapsed;
                _contact=true;
                // A sparse interval straddling the deadline cannot establish a late first contact.
                Result??=elapsed<=budget?"prompt":"unknown";
            }
            else if (f.Engaged==Pick.Token || f.Nominated==Pick.Token || f.Target==Pick.Token)
            {
                if (_time-Pick.Started>budget && fresh && f.Combat==false && f.Units!.Any(u=>u.Token==Pick.Token))
                { Result??="late"; }
            }
            else Result??="unknown";
        }

        internal bool Closed=>_closed || Events.All(e=>e=="kill") && Result!=null;
    }

    private static IEnumerable<ApproachWindow> ApproachWindows(string dataset,bool legacyTrials=false)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=cmd.ExecuteReader();
        var windows=new List<ApproachWindow>();
        HuntTrainingFrame? previous=null;
        while (rows.Read())
        {
            var source=rows.GetString(0);
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            if (previous!=null && (f.Run!=previous.Run || f.Seq!=previous.Seq+1 || f.Publication<=previous.Publication ||
                f.At-previous.At is <0 or >6000 || FieldIdentity(source,f)!=FieldIdentity(source,previous)))
            {
                foreach (var pending in windows) yield return pending;
                windows.Clear();
            }
            if (f.Choice?.Approach!=null)
            {
                if (windows.Count>=64) {yield return windows[0];windows.RemoveAt(0);}
                windows.Add(new(source,f));
            }
            for(int i=windows.Count-1;i>=0;i--)
            {
                var w=windows[i];
                if (!legacyTrials && f.RouteIntervention)
                {
                    w.Result??="routeTrial";
                    windows.RemoveAt(i);
                    yield return w;
                    continue;
                }
                w.Observe(f,previous);
                if (w.Closed) {windows.RemoveAt(i);yield return w;}
            }
            previous=f;
        }
        foreach (var pending in windows) yield return pending;
    }

    internal sealed record ApproachComparison(FieldKey Context,string Scenario,int BaselineStarts,
        CycleStats? Baseline,int SwitchStarts,CycleStats? Switched)
    {
        public bool Paired=>Baseline?.Completed>0 && Switched?.Completed>0;
        public double? KillsPerHourChange=>Switched?.KillsPerHour-Baseline?.KillsPerHour;
        public double? DeathsPerHourChange=>Switched?.DeathsPerHour-Baseline?.DeathsPerHour;
        public double? RecoverySecondsPerKillChange=>Switched?.RecoverySecondsPerKill-Baseline?.RecoverySecondsPerKill;
    }

    internal static IEnumerable<ApproachComparison> ApproachCycles(string dataset)
    {
        var pairs=Performance(dataset).SelectMany(field=>field.ApproachPairs.Select(row=>
            (Context:field.Key with {Policy=field.Key.Policy! with {ApplyApproach=false}},Scenario:row.Key,
                Applied:field.Key.Policy!.ApplyApproach,row.Value.Started,row.Value.Stats)));
        foreach(var g in pairs.GroupBy(x=>(x.Context,x.Scenario)))
        {
            var original=g.SingleOrDefault(x=>!x.Applied);
            var switched=g.SingleOrDefault(x=>x.Applied);
            yield return new(g.Key.Context,g.Key.Scenario,original.Started,original.Stats,switched.Started,switched.Stats);
        }
    }

    internal sealed record FilteredReport(FieldKey Field,string Reason,bool Closer,int Observations,
        int LaterKills,int OtherClaims,int Unknown,int SelectedDelayed,int SelectedUnknown,double MeanDistanceGap,
        double MeanSelectedWalk,double MeanObservedMovingSeconds);

    internal static IEnumerable<FilteredReport> FilteredTargets(string dataset)
    {
        var samples=ApproachWindows(dataset).SelectMany(w=>(w.Trace.Filtered??[]).Select((x,i)=>
            (Field:FieldIdentity(w.Customer,w.Start),x.Reason,Gap:w.Selected.Distance-x.Distance,
             Outcome:w.Events[i+w.Trace.Tokens.Length],w.Delay,w.Selected.Walk,w.MovingMs)));
        foreach(var g in samples.GroupBy(x=>(x.Field,x.Reason,Closer:x.Gap>0)))
            yield return new(g.Key.Field,g.Key.Reason,g.Key.Closer,g.Count(),g.Count(x=>x.Outcome=="kill"),
                g.Count(x=>x.Outcome=="claimed"),g.Count(x=>x.Outcome==null),g.Count(x=>x.Delay==true),
                g.Count(x=>x.Delay==null),g.Average(x=>x.Gap),g.Average(x=>x.Walk),g.Average(x=>x.MovingMs/1000d));
    }

    internal sealed record ApproachReport(FieldKey Field,string Decision,bool Direct,bool ExtraWalk,int Choices,
        int Labelled,int Costly,int SelectedKills,int SelectedClaims,int Skipped,int LaterKills,int OtherClaims,
        int UnknownSkipped,int OriginalKilledAfterSwitch,int OriginalClaimedAfterSwitch,double MeanPlannedWalk,
        double MeanExtraWalk,double MeanWalkChange,double? MeanContactSeconds,double MeanObservedMovingSeconds);

    internal static IEnumerable<ApproachReport> Approaches(string dataset)
    {
        var samples=ApproachWindows(dataset).Select(w=>
        {
            var skipped=w.Events.Take(w.Trace.Tokens.Length).Where((_,i)=>i!=w.Pick.Selected).ToArray();
            return (Field:FieldIdentity(w.Customer,w.Start),w.Reason,w.Selected.Direct,Extra:w.Trace.Extra(w.Selected),
                w.Delay,Selected:w.Events[w.Pick.Selected],Original:w.Pick.Selected==0?null:w.Events[0],
                Skipped:skipped.Length,Later:skipped.Count(e=>e=="kill"),Claimed:skipped.Count(e=>e=="claimed"),
                w.Selected.Walk,Change:w.Selected.Walk-w.Pick.Options[0].Walk,w.ContactMs,w.MovingMs);
        });
        foreach(var g in samples.GroupBy(x=>(x.Field,x.Reason,x.Direct,Extra:x.Extra>=5)))
            yield return new(g.Key.Field,g.Key.Reason,g.Key.Direct,g.Key.Extra,g.Count(),
                g.Count(x=>x.Delay!=null),g.Count(x=>x.Delay==true),g.Count(x=>x.Selected=="kill"),
                g.Count(x=>x.Selected=="claimed"),g.Sum(x=>x.Skipped),g.Sum(x=>x.Later),g.Sum(x=>x.Claimed),
                g.Sum(x=>x.Skipped-x.Later-x.Claimed),g.Count(x=>x.Original=="kill"),g.Count(x=>x.Original=="claimed"),
                g.Average(x=>x.Walk),g.Average(x=>x.Extra),g.Average(x=>x.Change),
                g.Average(x=>(double?)x.ContactMs/1000),g.Average(x=>x.MovingMs/1000d));
    }
}
