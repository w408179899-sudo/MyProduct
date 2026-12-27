namespace Wow.Core.Hunting;

// A bounded rolling window over published combat states. Times are seconds and rates
// are percentage points of maximum health per second (including missed swings).
internal sealed class CombatRace
{
    private readonly Queue<(DateTimeOffset At,double Hp,double Enemy)> _history=new();
    private FightRateTraining _local=new();
    private Task<Dictionary<string,FightPace>?>? _historyRates;

    internal void BeginSession(Task<Dictionary<string,FightPace>?>? previous)
    {
        Reset();
        _local=new();
        _historyRates=previous;
    }

    internal void Learn(HuntTrainingFrame frame) => _local.Observe(frame);
    private long _maximum,_enemyMaximum;
    private int _attackers;
    private DateTimeOffset? _losingSince;
    internal Guid Target {get;private set;}
    internal FightEstimate? Last {get;private set;}

    internal void Reset()
    {
        _history.Clear();
        _losingSince=null;
        Last=null;
        Target=Guid.Empty;
    }

    private FightPace? Pace(HuntWorld frame, uint entry,int level,int count,byte role,HuntLossModel? model)
    {
        var key=FightPace.Key(role,entry,frame.PlayerLevel??0,level,count,frame.HasActivePet);
        var saved=_historyRates is {IsCompletedSuccessfully:true} ready ? ready.Result?.GetValueOrDefault(key) : null;
        return _local.Lookup(key) ?? saved ?? model?.FightRates?.GetValueOrDefault(key);
    }

    internal bool AvoidPull(HuntWorld frame,Accounts.NearbyMonster mob,byte role,HuntLossModel? model)
    {
        if(frame.PlayerHealth is not {Maximum:>0} hp || frame.PlayerInCombat!=false ||
            Pace(frame,mob.EntryId,mob.Level??0,1,role,model) is not {Valid:true} pace) return false;
        var enemy=mob.MaxHealth>0 && mob.Health>0 ? (double)mob.Health.Value/mob.MaxHealth.Value : 1;
        return pace.Incoming*enemy > 1.2*pace.Outgoing*hp.Current/hp.Maximum;
    }

    internal FightEstimate? Evaluate(HuntWorld frame, HuntMonsters? survey, DateTimeOffset now,
        byte role,HuntLossModel? model,bool useSafeTime=false)
    {
        var target=frame.Target;
        if(frame.PlayerHealth is not {Current:>0,Maximum:>0} hp || frame.PlayerInCombat!=true && !target.Defending)
        {
            Reset();
            return null;
        }
        var ids=survey==null ? new HashSet<Guid>() : RetreatPlanner.Pursuers(frame,survey);
        if(target.Defending && target.Health>0 && target.Id!=Guid.Empty) ids.Add(target.Id);
        if(ids.Count==0) { Reset(); return null; }
        var mob=survey?.Units.FirstOrDefault(u=>u.Id==target.Id);
        var count=ids.Count;
        var player=100d*hp.Current/hp.Maximum;
        var elite=survey?.Units.Any(u=>ids.Contains(u.Id) && u.IsElite)==true;
        if(!ids.Contains(target.Id) || target.Health<=0 || (target.MaximumHealth ?? mob?.MaxHealth) is not >0)
        {
            Reset();
            if(count>=4 || player<45 && (count>1 || elite || player<25))
                Last=new("leave",null,null,7,0,count);
            return Last;
        }
        var maximum=(target.MaximumHealth ?? mob?.MaxHealth).GetValueOrDefault();
        var enemy=100d*target.Health/maximum;
        if(Target!=target.Id || _maximum!=hp.Maximum || _enemyMaximum!=maximum || _attackers!=count ||
            _history.Count!=0 && (now<_history.Last().At || now-_history.Last().At>TimeSpan.FromSeconds(9)))
            Reset();
        Target=target.Id;
        _maximum=hp.Maximum;
        _enemyMaximum=maximum;
        _attackers=count;
        var duel=count==1 && !elite;
        // Keep several swings across an energy refill. A separate short window catches bursts.
        while(_history.TryPeek(out var old) && (now-old.At).TotalSeconds>(duel?10:5)) _history.Dequeue();
        if(_history.Count==0) _losingSince=null;
        var hits=0;
        var recentLoss=0d;
        var recentRate=0d;
        if(duel)
        {
            var previous=0d;
            foreach(var sample in _history)
            {
                if(sample.Hp<previous) hits++;
                previous=sample.Hp;
                var seconds=(now-sample.At).TotalSeconds;
                if(seconds>2.5 || sample.Hp-player<=recentLoss) continue;
                recentLoss=sample.Hp-player;
                recentRate=recentLoss/Math.Max(1,seconds);
            }
            if(player<previous) hits++;
        }
        var learned=Pace(frame,mob?.EntryId??0,target.Level??mob?.Level??0,count,role,model);
        // Bound the influence of the opening seconds of old fights, which can include stuns.
        double incoming=learned==null ? 4*count*(elite?1.8:1) : Math.Max(2*count,learned.Incoming);
        double outgoing=learned?.Outgoing ?? 7;
        var elapsed=0d;
        if(_history.TryPeek(out var anchor) && (elapsed=(now-anchor.At).TotalSeconds)>=1.25)
        {
            var weight=duel && player>35 ? Math.Min(learned==null ? .75 : .6,elapsed/6) : Math.Min(.92,elapsed/4);
            incoming+=(Math.Max(0,anchor.Hp-player)/elapsed-incoming)*weight;
            outgoing+=(Math.Max(0,anchor.Enemy-enemy)/elapsed-outgoing)*weight;
        }
        if(_history.Count==0 || now-_history.Last().At>=TimeSpan.FromMilliseconds(150))
            _history.Enqueue((now,player,enemy));
        var burst=recentLoss>=25;
        if(burst) incoming=Math.Max(incoming,recentRate);
        var live=Math.Min(600,player/Math.Max(.1,incoming));
        var kill=Math.Min(600,enemy/Math.Max(.1,outgoing));
        var learnedTime=useSafeTime ? model?.SafeTime(role,player,count)?.Seconds : null;
        var escape=Math.Clamp((learnedTime ?? 6)+1,2,46);
        var close=target.Eligible && !target.BlockedByClaim && target.Position is { } at &&
            RetreatPlanner.Distance(frame.Position.Point,at)<=5 && Math.Abs(frame.Position.Point.Z-at.Z)<=4;
        var finish=count==1 && close && kill<=3 && kill+.65<live &&
            (!burst || player>recentLoss);
        var losing=live<kill && (live<=escape+2 || kill>live*1.2 || count>1);
        // Require elapsed time, not a number of evaluations. The controller can
        // evaluate a prediction twice at the same instant during a survey.
        var knownDanger=learned!=null && learned.Incoming*enemy>1.2*learned.Outgoing*player;
        if(!duel || !losing || elapsed<4 || hits<2 || anchor.Hp<=player) _losingSince=null;
        else _losingSince??=now;
        var confirmed=_losingSince is { } since && (now-since).TotalSeconds>=1.25;
        var leave=count>=4 || count>=2 && player<45 || elite && player<45 ||
            player<=25 && !close && enemy>10 && elapsed<1.25 ||
            player<=8 || burst && (kill+.65>=live || player<=recentLoss) ||
            losing && (!duel || player<=35 || live<=escape+2 || knownDanger || confirmed) ||
            player<=35 && enemy>=85 && (learned==null || live<kill+escape);
        return Last=new(finish?"finish":leave?"leave":"fight",live,kill,escape,learned?.Battles??0,count);
    }
}
