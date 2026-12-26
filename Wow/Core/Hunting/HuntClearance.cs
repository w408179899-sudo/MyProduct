namespace Wow.Core.Hunting;

// Relative positions and velocity are frozen at ranking time. No later combat sample
// is used to infer which candidate was approaching.
internal sealed record CandidateMotion(uint Entry,double X,double Y,double Z,double Vx,double Vy)
{
    internal bool Valid(TargetOption option)=>Entry!=0 && option is {Elite:false,Aggressive:true,LevelGap:not null} &&
        Vx*Vx+Vy*Vy<=144.001 && Math.Abs(Math.Sqrt(X*X+Y*Y+Z*Z)-option.Distance)<.01;

    internal double? Enters(double radius)
    {
        double speed=Vx*Vx+Vy*Vy,dot=X*Vx+Y*Vy,outside=X*X+Y*Y+Z*Z-radius*radius;
        if (speed<.01 || dot>=0 || outside<=0) return null;
        var delta=dot*dot-speed*outside;
        if (delta<0) return null;
        var seconds=(-dot-Math.Sqrt(delta))/speed;
        return seconds is >0 and <=5 ? seconds:null;
    }
}

internal sealed record ClearanceDraw(Guid Id,bool Trial,bool Applied);

internal sealed record ClearanceChoice(uint Map,long Survey,long Observed,double Radius,
    CandidateMotion[] Motions,int Incoming,ApproachScore[]? Scores)
{
    internal const string Family="hunt-clearance-v1";
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ClearanceDraw? Draw {get;init;}

    // Only compare the original target with a single approaching candidate. Other
    // recommendations, missing support or more exposure all keep the original choice.
    internal bool Recommend(TargetChoice pick,ApproachScore[]? approach,ApproachScore[]? cycle)
    {
        if (Incoming<=0 || Incoming>=pick.Options.Length || pick.Health<.75*pick.Maximum ||
            pick.Cycle!=null || pick.Approach?.Suggested!=null || Scores==null ||
            CycleForecast.Recommend(pick,Scores,approach)!=Incoming) return false;
        var original=pick.Options[0];
        var next=pick.Options[Incoming];
        return next.Nearby==0 && next.Walk<=original.Walk && next.LevelGap<=0 &&
            (cycle==null || cycle.Length==Scores.Length && cycle[0].Risk is double a &&
                cycle[Incoming].Risk is double b && b<=a);
    }

    internal bool ValidDraw(HuntTrainingFrame f)
    {
        if (Draw is not {} draw) return true;
        var pick=f.Choice!;
        return draw.Id!=Guid.Empty && f.Policy?.ClearanceModel!=null && draw.Trial==f.Policy.ClearanceTrial &&
            draw.Applied==(draw.Trial && CycleDecision.Switch(draw.Id)) &&
            pick.Selected==(draw.Applied?Incoming:0) && Recommend(pick,pick.Approach?.Scores,f.CycleScores);
    }

    internal bool Valid(HuntTrainingFrame f)
    {
        var pick=f.Choice!;
        return f.Policy is {HuntMode:"Free"} && Map==f.Map && Survey>0 && Survey<f.Publication &&
            Observed>0 && pick.Started-Observed is >=0 and <=500 && f.At-pick.Started is >=0 and <=6000 &&
            f.Rules is {} rules && Radius==(double)rules.LowAggressorRadius && Radius is >0 and <=500 &&
            pick.Approach!=null && Motions is {Length:>=2 and <=3} && Motions.Length==pick.Options.Length &&
            Incoming>=0 && Incoming<Motions.Length && Motions.Select((m,i)=>m!=null && m.Valid(pick.Options[i]) &&
                pick.Options[i].LevelGap<rules.DangerLevelDifference && m.Enters(Radius).HasValue==(i==Incoming)).All(ok=>ok) &&
            (f.Policy.ClearanceModel==null?Scores==null:Scores!=null && Scores.Length==Motions.Length &&
                Scores.All(s=>s!=null && s.Support>=0 && (s.Support<20?s.Risk==null:s.Risk is >=0 and <=1)));
    }

    internal string Key(byte role,TargetChoice pick,int index)
    {
        var option=pick.Options[index];
        var patrol=pick.Options[Incoming];
        var eta=Motions[Incoming].Enters(Radius);
        return FormattableString.Invariant($"{role}/{Map}/{pick.Health<.6*pick.Maximum}/{eta switch {<=2=>0,<=4=>1,_=>2}}/{patrol.LevelGap>0}/{index==Incoming}/{option.LevelGap>0}/{option.Direct}/{option.Walk switch {<10=>0,<20=>1,_=>2}}/{option.Nearby>0}/{option.Dangerous>0 || option.Along>0}");
    }

    internal ApproachScore[] Score(byte role,TargetChoice pick,HuntLossModel model)
    {
        if (model.Model!=Family) throw new InvalidDataException("Expected patrol clearance model");
        return Enumerable.Range(0,Motions.Length).Select(i=>
        {
            var b=model.Buckets.GetValueOrDefault(Key(role,pick,i));
            return new ApproachScore(b?.Samples??0,HuntLossModel.Supported(Family,b)?b!.Probability:null);
        }).ToArray();
    }
}
