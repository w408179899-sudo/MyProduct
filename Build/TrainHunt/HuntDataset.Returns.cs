using Microsoft.Data.Sqlite;
using Wow.Core.Hunting;

namespace Wow.Training;

internal static partial class HuntDataset
{
    private sealed record ReturnCase(string Source,HuntTrainingFrame Start,string Status,long Ms,long Fighting,long Recovery,int Crossings,long? HoldMs)
    {
        // Operational delay budget, not an estimate of the character's speed.
        internal bool? Late=>Status=="complete" ? Ms>15000+Start.ReturnPath!.Original!.Value*200 : null;
    }

    private static IEnumerable<ReturnCase> ReturnCases(string dataset)
    {
        using var db=Open(dataset,SqliteOpenMode.ReadOnly);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT Source,Frame FROM Samples JOIN Runs USING(Run) ORDER BY Samples.Run,Seq";
        using var rows=cmd.ExecuteReader();
        HuntTrainingFrame? start=null,previous=null;
        var owner="";
        long fight=0,care=0;
        int plans=0,waits=0,crossings=0,detours=0;
        var seen=new HashSet<Guid>();
        ReturnCase End(string status,long ms=0,long? holdMs=null)
        {
            var c=new ReturnCase(owner,start!,status,ms,fight,care,crossings,holdMs);
            start=null;
            return c;
        }
        while(rows.Read())
        {
            var f=HuntTrainingFrame.Parse((byte[])rows[1]);
            var source=rows.GetString(0);
            if (previous?.Run!=f.Run)
            {
                if (start!=null) yield return End("incomplete");
                seen.Clear();
            }
            if (start!=null)
            {
                var prev=previous!;
                long dt=f.At-prev.At;
                if (source!=owner || f.Run!=prev.Run || f.Seq!=prev.Seq+1 || f.Publication<=prev.Publication ||
                    dt is <0 or >6000 || f.ConfirmedKills<prev.ConfirmedKills || FieldIdentity(source,f)!=FieldIdentity(owner,start))
                    yield return End("gap");
                else
                {
                    if (prev.Combat==true || prev.Phase=="Fight") fight+=dt;
                    else if (prev.Phase is "Care" or "Resting") care+=dt;
                }
            }
            previous=f;
            if (f.ReturnPath is { } p)
            {
                if (start!=null && (start.ReturnPath!.Trip!=p.Trip || p.Step!=plans+1)) yield return End("missingPlan");
                if (p.Forecast!=null)
                {
                    if (!seen.Add(p.Trip)) throw new InvalidDataException("Repeated return start");
                    owner=source;
                    start=f;
                    plans=waits=crossings=detours=0;
                    fight=care=0;
                    if (f.At-p.Forecast.PlannedAt>6000) yield return End("stale");
                }
                if (start!=null)
                {
                    plans++;
                    if (p.Reason=="wait") waits++;
                    if (p.Reason=="unavoidable") crossings++;
                    if (p.Reason is "detour" or "forecast") detours++;
                }
            }
            if (start==null) continue;
            if (f.Life!="Alive") { yield return End("life"); continue; }
            if (f.ReturnResult is not { } done) continue;
            var first=start.ReturnPath!;
            var initial=first.Forecast!;
            var ms=done.ElapsedMs-initial.BeforeMs;
            if (done.Trip!=first.Trip || done.Plans!=plans || done.Waits!=waits ||
                done.Held!=(first.Reason=="hold") || done.Detours!=detours || done.Crossings!=crossings) yield return End("missingPlan");
            else if (done.Taxi) yield return End("taxi");
            else if (done.Held && (done.HoldMs is <2000 || done.HoldMs>ms || plans<2))
                yield return End("interruptedHold");
            else if (ms<=0 || ms>f.At-initial.PlannedAt+250 || f.At-initial.PlannedAt-ms>6000)
                yield return End("clock");
            else yield return End("complete",ms,done.HoldMs);
        }
        if (start!=null) yield return End("incomplete");
    }

    // A good overall Brier score cannot authorize a switch that loses on the same route.
    internal static void VerifyReturnChoices(string dataset,HuntLossModel model,string validation,string finalTest)
    {
        if (!model.Buckets.Keys.Any(k=>k.StartsWith("pair/",StringComparison.Ordinal))) return;
        var switches=new HashSet<string>();
        var evidence=new Dictionary<(string Key,string Source,bool Alternative),(int Count,int Late,long Ms,long Fighting,long Crossings)>();
        foreach (var c in ReturnCases(dataset))
        {
            if (c.Start.ReturnPath is not {Choice:{Trial:true} pair,Forecast:{} forecast} p) continue;
            var scored=pair.Score(c.Start.Map,forecast,p.Original!.Value,model);
            if (!scored.Suggested) continue;
            var scene=pair.Key(c.Start.Map,forecast,p.Original.Value,pair.Standard);
            switches.Add(scene);
            if (c.Start.Origin==null || c.Late==null)
                throw new InvalidDataException("Incomplete or anonymous return trial for proposed switch");
            if (c.Source!=validation && c.Source!=finalTest) continue;
            var key=(scene,c.Source,pair.Applied);
            var r=evidence.GetValueOrDefault(key);
            evidence[key]=(r.Count+1,r.Late+(c.Late==true?1:0),r.Ms+c.Ms,r.Fighting+c.Fighting,r.Crossings+c.Crossings);
        }
        foreach (var scene in switches)
        foreach (var source in new[]{validation,finalTest})
        {
            var a=evidence.GetValueOrDefault((scene,source,false));
            var b=evidence.GetValueOrDefault((scene,source,true));
            if (a.Count<20 || b.Count<20 || (double)b.Late/b.Count>=(double)a.Late/a.Count ||
                (double)b.Ms/b.Count>=(double)a.Ms/a.Count || (double)b.Fighting/b.Count>(double)a.Fighting/a.Count ||
                (double)b.Crossings/b.Count>(double)a.Crossings/a.Count)
                throw new InvalidDataException("Return switch lacks independent evidence of lower delay and time without extra combat or exposure");
        }
    }

    internal sealed record ReturnArm(int Assigned,int Completed,int DeathOrGhost,int Delayed,
        int Suggested,double? MeanSeconds,double? CombatSeconds,double? RecoverySeconds,int Crossings,double? HoldSeconds);
    internal sealed record ChoiceReport(FieldKey Field,string Route,int DistanceBand,string Scene,bool Trial,
        ReturnArm Standard,ReturnArm Alternative,double? ObservedSecondsSaved);

    internal static IEnumerable<ChoiceReport> ReturnChoices(string dataset)
    {
        var entries=ReturnCases(dataset).Where(c=>c.Start.ReturnPath!.Choice!=null).Select(c=>
        {
            var p=c.Start.ReturnPath!;
            var pair=p.Choice!;
            return (Field:FieldIdentity(c.Source,c.Start),p.Forecast!.Route,Band:(int)(p.Original!.Value/10),
                pair.Scene,pair.Trial,pair.Applied,pair.Suggested,c.Status,c.Late,c.Ms,c.Fighting,c.Recovery,c.Crossings,c.HoldMs);
        });
        foreach(var group in entries.GroupBy(c=>(c.Field,c.Route,c.Band,c.Scene,c.Trial)))
        {
            ReturnArm Arm(bool applied)
            {
                var rows=group.Where(r=>r.Applied==applied).ToArray();
                var done=rows.Where(r=>r.Status=="complete").ToArray();
                return new(rows.Length,done.Length,rows.Count(r=>r.Status=="life"),done.Count(r=>r.Late==true),
                    rows.Count(r=>r.Suggested),done.Average(r=>(double?)r.Ms/1000),
                    done.Average(r=>(double?)r.Fighting/1000),done.Average(r=>(double?)r.Recovery/1000),done.Sum(r=>r.Crossings),done.Average(r=>(double?)r.HoldMs/1000));
            }
            var standard=Arm(false);
            var alternative=Arm(true);
            var key=group.Key;
            yield return new(key.Field,key.Route,key.Band,key.Scene,key.Trial,standard,alternative,
                key.Field.Origin!=null && key.Trial && standard.Assigned==standard.Completed &&
                alternative.Assigned==alternative.Completed ? standard.MeanSeconds-alternative.MeanSeconds : null);
        }
    }

    internal sealed record ReturnRow(FieldKey Field,string Route,int DistanceBand,int Active,string Reason,string Status,
        int Trips,int Delayed,double? Seconds,double? CombatSeconds,double? RecoverySeconds,double? ExtraVsClearSeconds);

    internal static IEnumerable<ReturnRow> Returns(string dataset)
    {
        var cases=ReturnCases(dataset).Select(c=>
        {
            var p=c.Start.ReturnPath!;
            return (Field:FieldIdentity(c.Source,c.Start),p.Forecast!.Route,Band:(int)(p.Original!.Value/10),
                p.Active,p.Reason,c.Status,c.Late,c.Ms,c.Fighting,c.Recovery);
        });
        foreach(var route in cases.GroupBy(c=>(c.Field,c.Route,c.Band)))
        {
            var clear=route.Key.Field.Origin==null ? null : route.Where(c=>c.Status=="complete" && c.Reason=="clear")
                .Average(c=>(double?)c.Ms/1000);
            foreach(var group in route.GroupBy(c=>(c.Active,c.Reason,c.Status)))
            {
                var complete=group.Key.Status=="complete";
                double? seconds=complete?group.Average(c=>c.Ms)/1000:null;
                yield return new(route.Key.Field,route.Key.Route,route.Key.Band,group.Key.Active,group.Key.Reason,
                    group.Key.Status,group.Count(),group.Count(c=>c.Late==true),seconds,
                    complete?group.Average(c=>c.Fighting)/1000:null,complete?group.Average(c=>c.Recovery)/1000:null,
                    group.Key.Reason=="clear"?null:seconds-clear);
            }
        }
    }
}
