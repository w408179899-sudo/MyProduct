using Wow.Core.Hunting;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    private bool CanApplyLeg => applyLeg && collectTargets && escapeEnabled && _trailMemory!=null &&
        legModel is {Model:LegDecision.Family,Revision:not null} && learning?.AllowsTrail==true;

    // A segment owns only observations after its movement guard passed.
    private sealed class LegWatch(LegDecision decision,HashSet<Guid> initial,Guid generation,
        long publication,DateTimeOffset start)
    {
        internal LegTrace Trace=new(decision);
        internal bool Arrived;
        private long _last=publication;
        private double _drop;
        private bool _quiet;

        internal void Stop(string result,Guid current,DateTimeOffset now)
        {
            if (Trace.Result!="moving") return;
            var ms=(now-start).TotalMilliseconds;
            if (ms is <0 or >7000 || current!=generation || result=="safe" && !_quiet)
                result="unknown";
            Trace=new(decision,result,(int)Math.Clamp(ms,0,7000),result=="safe"?0:null,null,result=="safe"?_drop:null);
        }

        internal void Observe(HuntWorld frame,HuntMonsters survey,HashSet<Guid> chasing,
            Guid current,long world,DateTimeOffset now,bool settle)
        {
            if (Trace.Result!="moving") return;
            var ms=(now-start).TotalMilliseconds;
            if (ms is <0 or >7000 || current!=generation || world<=_last || survey.Publication<=world ||
                survey.Incomplete || survey.Contacts.Count!=0 || frame.PlayerHealth is not { Maximum:>0,Current:>0 } hp ||
                !chasing.All(id=>survey.Units.Any(u=>u.Id==id && u.Position!=null)))
            {
                Stop("unknown",current,now);
                return;
            }
            _last=survey.Publication;
            _drop=Math.Max(_drop,decision.Health-100d*hp.Current/hp.Maximum);
            if (!chasing.IsSubsetOf(initial) || _drop>=10)
            {
                Trace=new(decision,!chasing.IsSubsetOf(initial)?"added":"damaged",(int)ms,chasing.Count,null,_drop);
                return;
            }
            if (!settle) return;
            if (chasing.Count==0 && frame.PeaceConfirmed)
            {
                _quiet=true;
                return;
            }
            if (!Arrived || chasing.Count==0 || _quiet)
            {
                Stop("unknown",current,now);
                return;
            }
            double gain=Nearest(frame,survey,chasing)-decision.Nearest;
            if (Math.Abs(gain)>100) Stop("unknown",current,now);
            else Trace=new(decision,chasing.Count<initial.Count || gain>=2?"separated":"held",
                (int)ms,chasing.Count,gain,_drop);
        }
    }

    private static double Nearest(HuntWorld frame,HuntMonsters survey,HashSet<Guid> pursuing) =>
        survey.Units.Where(u=>pursuing.Contains(u.Id) && u.Position.HasValue)
            .Min(u=>RetreatPlanner.Distance(frame.Position.Point,u.Position!.Value));
}
