using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    // The observation is about this token, not every monster with the same entry.
    internal sealed record PatrolPass(FieldKey Field,Guid Run,int Seq,long At,int Token,uint Entry,
        int Pass,bool Elite,bool HighLevel,bool InCombat,string Phase,double Distance,double Radius,
        double EntrySeconds,int ExistingThreats,double? HealthPercent)
    {
        internal HuntTrainingFrame Start {get;init;}=null!;
        public string Result {get;internal set;}="incomplete";
        public long ObservedMs {get;internal set;}
        public long MovingMs {get;internal set;}
        public bool EscapeSeen {get;internal set;}
        public double? LowestHealth {get;internal set;}
        public bool? Joined=>Result switch {"player" or "pet" or "threat"=>true,"quiet"=>false,_=>null};
    }

    private sealed class PatrolTrack(uint entry)
    {
        internal uint Entry=>entry;
        internal int Count;
        internal bool Armed=true;
        internal PatrolPass? Active;
        internal long Started;
        internal bool Reviewed;
    }

    internal sealed class PatrolCoverage
    {
        public int Frames {get;internal set;}
        public int MissingOrTruncated {get;internal set;}
        public int RepeatedSurvey {get;internal set;}
        public int Surveys {get;internal set;}
        public int WithHeading {get;internal set;}
        public int Passes {get;internal set;}
        public int Returns {get;internal set;}
        public int Joined {get;internal set;}
        public int Quiet {get;internal set;}
        public int Unknown=>Passes-Joined-Quiet;
    }

    internal static IEnumerable<PatrolPass> Patrols(string dataset,PatrolCoverage? counts=null,
        Action<PatrolPass,HuntTrainingFrame,HuntUnit>? decision=null,
        Action<HuntTrainingFrame,HuntTrainingFrame,bool>? advance=null,
        Action<FieldKey,HuntTrainingFrame>? capture=null,Action<PatrolPass>? opened=null)
    {
        counts??=new();
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=cmd.ExecuteReader();
        var tracks=new Dictionary<int,PatrolTrack>();
        HuntTrainingFrame? previous=null;
        FieldKey? field=null;
        long survey=0,time=0;
        PatrolPass Close(PatrolTrack track,string reason)
        {
            var pass=track.Active!;
            track.Active=null;
            pass.Result=reason;
            counts.Passes++;
            if (pass.Pass>1) counts.Returns++;
            if (pass.Joined==true) counts.Joined++;
            if (pass.Joined==false) counts.Quiet++;
            return pass;
        }

        while(rows.Read())
        {
            counts.Frames++;
            var owner=rows.GetString(0);
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            var prior=previous;
            previous=f;
            var boundary=prior==null || f.Run!=prior.Run || AreaGap(prior,f,owner,field!);
            if (prior!=null) advance?.Invoke(prior,f,boundary);
            field=FieldIdentity(owner,f);
            if (capture!=null)
            {
                if (f.Choice?.Clearance!=null) capture(field,f);
                continue;
            }
            var valid=PatrolInput.Complete(f);
            var at=f.At-f.SurveyAgeMs.GetValueOrDefault();
            bool duplicate=!boundary && valid && survey==f.SurveyVersion;
            bool stale=!boundary && survey!=0 && !duplicate &&
                (f.SurveyVersion<survey || at-time is <=0 or >5000);
            if (boundary || !valid || stale)
            {
                var reason=prior?.Run!=f.Run?"incomplete":boundary?"gap":f.Life is "Dead" or "Ghost"?"death":stale?"stale":"partial";
                foreach(var track in tracks.Values)
                    if (track.Active!=null) yield return Close(track,reason);
                tracks.Clear();
                survey=time=0;
                if (!valid || stale) {counts.MissingOrTruncated++;continue;}
            }
            if (duplicate) counts.RepeatedSurvey++;
            else
            {
                counts.Surveys++;
                survey=f.SurveyVersion!.Value;
                time=at;
                if (f.Units!.Any(u=>u.VelocityX!=null)) counts.WithHeading++;
            }

            var units=f.Units!.ToDictionary(u=>u.Token);
            foreach(var (token,track) in tracks.ToArray())
            {
                if (!units.TryGetValue(token,out var u) || u.Entry!=track.Entry)
                {
                    if (track.Active!=null) yield return Close(track,"lost");
                    tracks.Remove(token);
                    continue;
                }
                if (track.Active is not {} pass) continue;
                if (decision!=null && !track.Reviewed && f.Choice is {Approach:{} trace} pick &&
                    pick.Started>pass.At && pick.Started-track.Started<=10000 &&
                    f.At-pick.Started is >=0 and <=6000 && pick.Kills==f.ConfirmedKills &&
                    (trace.Tokens.Contains(token) || trace.Filtered?.Any(x=>x.Token==token)==true))
                {
                    decision(pass,f,u);
                    track.Reviewed=true;
                }
                var directed=PatrolInput.DirectedAt(f,u);
                if (prior!.Moving) pass.MovingMs+=Math.Max(0,Math.Min(f.At,pass.At+10000)-prior.At);
                if (duplicate && !directed) continue;
                var elapsed=time-track.Started;
                var late=elapsed>10000;
                if (!late)
                {
                    pass.ObservedMs=elapsed;
                    pass.EscapeSeen|=f.Escaping;
                    if (f.Hp is {} hp) pass.LowestHealth=Math.Min(pass.LowestHealth??hp,hp);
                }
                // A first contact straddling the deadline cannot be dated to the window.
                string? result=late && (directed || u.Threat || u.Tapped)?"deadline":
                    directed && u.Threat?"ambiguous":directed?"directed":
                    u.Threat?u.ThreatSide??"threat":u.Tapped?"claimed":elapsed>=10000?"quiet":null;
                if (result==null) continue;
                if (result=="quiet") pass.ObservedMs=10000;
                yield return Close(track,result);
            }
            if (duplicate) continue;
            foreach(var u in units.Values)
            {
                var input=PatrolInput.Incoming(f,u,out var leaving);
                tracks.TryGetValue(u.Token,out var track);
                if (track!=null && leaving) track.Armed=true;
                if (input==null || track is {Armed:false} or {Active:not null}) continue;
                if (track==null) tracks.Add(u.Token,track=new(u.Entry));
                track.Reviewed=false;
                track.Started=time;
                track.Armed=false;
                track.Active=new(field,f.Run,f.Seq,f.At,u.Token,u.Entry,++track.Count,input.Elite,input.HighLevel,f.Combat!.Value,
                    f.Phase,input.Distance,input.Radius,input.EntrySeconds,f.Threats!.Value,f.Hp)
                    {EscapeSeen=f.Escaping,LowestHealth=f.Hp,Start=f with {PatrolSample=input}};
                opened?.Invoke(track.Active);
            }
        }
        foreach(var track in tracks.Values)
            if (track.Active!=null) yield return Close(track,"incomplete");
    }
}
