namespace Wow.Core.Hunting;

internal sealed record PatrolInput(int Token,bool Elite,bool HighLevel,double Radius,double Distance,double EntrySeconds)
{
    internal const string Family="hunt-patrol-v1";
    internal string Key(HuntTrainingFrame f)=>FormattableString.Invariant(
        $"{f.ClassId}/{f.Combat}/{f.Moving}/{Math.Min(2,f.Threats!.Value)}/{Elite}/{HighLevel}/{EntrySeconds switch {<=2=>0,<=4=>1,_=>2}}/{Radius switch {<=10=>0,<=20=>1,_=>2}}");

    internal static bool DirectedAt(HuntTrainingFrame f,HuntUnit unit)=>
        f.Intended==unit.Token || f.Nominated==unit.Token || f.Choice?.Token==unit.Token ||
        f.Engaged==unit.Token || unit.PetAttacking ||
        f.Skills?.Any(s=>s.Token==unit.Token)==true;

    internal static bool Complete(HuntTrainingFrame f)=>f.Life=="Alive" && f.Rules!=null &&
        f.SurveyVersion!=null && f.SurveyComplete==true && f.Units!=null && f.Visible==f.Units.Length &&
        f.Threats==f.Units.Count(u=>u.Threat) && f.Units.Select(u=>u.Token).Distinct().Count()==f.Units.Length;

    // Predict against the current player position only. Actual contact requires later evidence.
    internal static PatrolInput? Incoming(HuntTrainingFrame f,HuntUnit u,out bool leaving)
    {
        leaving=false;
        if (u.Entry==0 || u.Threat || u.Tapped || DirectedAt(f,u) ||
            u.X is not float x || u.Y is not float y || u.Z is not float z ||
            u.VelocityX is not float vx || u.VelocityY is not float vy ||
            u.Level is not >0 || f.Level is not >0 || u.Rank is not (>=0 and <=6) || f.Combat==null) return null;
        var elite=u.Rank is 1 or 2 or 3;
        if (!elite && !u.Aggressive) return null;
        bool high=u.Level-f.Level>=f.Rules!.DangerLevelDifference;
        double r=(double)(elite || high?f.Rules.DangerRadius:f.Rules.LowAggressorRadius);
        double dx=(double)x-f.X,dy=(double)y-f.Y,dz=(double)z-f.Z;
        double d2=dx*dx+dy*dy+dz*dz,speed2=vx*vx+vy*vy,dot=dx*vx+dy*vy;
        if (r<=0 || d2<=r*r || speed2<.01) return null;
        if (dot>=0)
        {
            leaving=dot>0 && Math.Sqrt(d2)>=r+3;
            return null;
        }
        double delta=dot*dot-speed2*(d2-r*r);
        if (delta<0) return null;
        double seconds=(-dot-Math.Sqrt(delta))/speed2;
        return seconds is >0 and <=5 ? new(u.Token,elite,high,r,Math.Sqrt(d2),seconds):null;
    }
}

internal sealed record PatrolForecast(int Token,int Support,double? Risk)
{
    internal static PatrolForecast[]? Score(HuntTrainingFrame frame,HuntLossModel model)
    {
        if (!PatrolInput.Complete(frame)) return null;
        List<PatrolForecast>? result=null;
        foreach (var unit in frame.Units!)
        {
            if (PatrolInput.Incoming(frame,unit,out _) is not {} input) continue;
            var bucket=model.Buckets.GetValueOrDefault(input.Key(frame));
            (result??=[]).Add(new(unit.Token,bucket?.Samples??0,
                HuntLossModel.Supported(PatrolInput.Family,bucket)?bucket!.Probability:null));
        }
        return result?.ToArray();
    }
}
