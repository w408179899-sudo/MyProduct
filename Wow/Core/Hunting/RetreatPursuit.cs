using Wow.Core.Accounts;

namespace Wow.Core.Hunting;

// Enemy identities stay local to this flight. Only aggregate counters leave the client.
internal sealed class RetreatPursuit
{
    private readonly HashSet<Guid> _onPet = [], _redirected = [], _cutOff = [];
    private readonly Dictionary<Guid,bool> _lastSide = [];
    private long _publication;
    internal int DamageStops, RiskStops;
    internal PursuitStats Snapshot => new(_onPet.Count,_redirected.Count,_cutOff.Count,DamageStops,RiskStops);

    internal bool Observe(HuntWorld frame,HuntMonsters survey,long world,HashSet<Guid> chasing)
    {
        if (survey.Session!=frame.Session || world<=0 || survey.Publication<=Math.Max(_publication,world) ||
            survey.Incomplete) return false;
        _publication=survey.Publication;
        var redirected=false;
        void ObserveSide(Guid id,Guid target)
        {
            if (!chasing.Contains(id) || !HuntPetCombat.TargetsLocalSide(target,frame.Session.Player,frame.LocalPets)) return;
            bool pet=target!=frame.Session.Player;
            if (pet) _onPet.Add(id);
            else if (_lastSide.GetValueOrDefault(id))
            {
                _redirected.Add(id);
                redirected=true;
            }
            _lastSide[id]=pet;
        }
        foreach (var u in survey.Units) ObserveSide(u.Id,u.Target);
        foreach (var c in survey.Contacts)
            if (c.Target is { } target) ObserveSide(c.Id,target);
        return redirected;
    }

    internal bool CutOff(IEnumerable<(Guid Id,HuntRoutePoint Point)> enemies,HashSet<Guid> accepted,
        HuntRoutePoint start,IReadOnlyList<HuntRoutePoint> points,int first)
    {
        var unexpected=false;
        foreach (var (id,point) in enemies)
            if (!RetreatPlanner.Crosses(start,points,first,point)) accepted.Remove(id);
            else if (!accepted.Contains(id))
            {
                _cutOff.Add(id);
                unexpected=true;
            }
        return unexpected;
    }
}
