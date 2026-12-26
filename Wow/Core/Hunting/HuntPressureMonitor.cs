using Wow.Core.Skills;
using Wow.Core.Accounts;

namespace Wow.Core.Hunting;

// Takes paired publications only. No reads, timers or input dispatch.
internal sealed class HuntPressureMonitor(byte classId, int highLevelGap, HuntLossModel? model, TimeProvider clock,
    HuntCareSettings? configuration = null)
{
    private readonly CareAction[] _healthSkills = configuration?.Rules.Where(rule => rule.IsConfigured &&
        rule.Subject == CareSubject.PlayerHealth && rule.Allows(true) && rule.Action.Method == CareMethod.Skill)
        .Select(rule => rule.Action).Distinct().ToArray() ?? [];
    private SkillGameSession? _session;
    private Guid _generation;
    private long _version, _at;
    private HuntWorld? _anchor;
    private HuntMonsters? _survey;

    internal CombatPressure? Observe(HuntWorld world, Guid generation, long version, HuntMonsters? survey, int ageMs,
        HuntCareSnapshot? care = null, int careAgeMs = -1)
    {
        if (world.Session != _session || generation != _generation)
        {
            _session = world.Session;
            _generation = generation;
            _anchor = null;
            _survey = null;
            _version = 0;
        }
        if (generation == Guid.Empty || version <= _version) return null;
        _version = version;
        if (world.Life != HuntLife.Alive || world.PlayerHealth is not { Maximum: > 0, Current: > 0 } hp ||
            hp.Current > hp.Maximum || world.PlayerLevel is not > 0 ||
            survey == null || survey.Session != world.Session || survey.Incomplete || survey.Contacts.Count != 0 ||
            ageMs is < 0 or > 1500 || world.HasActivePet != (world.LocalPets.Count != 0))
        {
            _anchor = null;
            return null;
        }
        var now = clock.GetTimestamp();
        var span = clock.GetElapsedTime(_at,now).TotalMilliseconds;
        if (ReferenceEquals(_survey,survey) || _anchor != null && span is >= 0 and < 1000) return null;
        _survey = survey;
        if (Count(world,survey,highLevelGap) is not { } counts)
        {
            _anchor = null;
            return null;
        }
        int? interval = null;
        double? loss = null, output = null;
        if (_anchor is { PlayerHealth: { } before } previous && span is >= 1000 and <= 3500 &&
            before.Maximum == hp.Maximum && previous.HasActivePet == world.HasActivePet)
        {
            interval = (int)span;
            loss = Rate(before.Current,hp.Current,hp.Maximum);
            if (world.Target.Id != Guid.Empty && previous.Target.Id == world.Target.Id &&
                previous.Target.Health > 0 && world.Target.Health > 0)
                output = Rate(previous.Target.Health,world.Target.Health,previous.Target.Health);
        }
        _anchor = world;
        _at = now;
        var point = new CombatPressure(counts.Player,counts.Pet,counts.Elites,counts.High,ageMs,interval,loss,output)
            { Resources=Resources(world,care,careAgeMs) };
        if (model is not { Model:HuntLossModel.PressureModel or HuntLossModel.SupportModel, Revision:not null }) return point;
        var key = HuntLossModel.PressureKey(point,classId,world.HasActivePet,hp.Current,hp.Maximum,model.Model);
        var evidence = model.Buckets.GetValueOrDefault(key);
        return point with { Model=model.Revision, Risk=evidence?.Probability, Support=evidence?.Samples ?? 0 };

        double Rate(long start,long end,long denominator) =>
            Math.Clamp(100d*(start-end)/denominator*1000/span,0,100);
    }

    private CombatSupport Resources(HuntWorld world,HuntCareSnapshot? care,int ageMs)
    {
        if (_healthSkills.Length == 0 || ageMs is < 0 or > 1000 ||
            care is not { Life:HuntLife.Alive, InCombat:true } || care.Session != world.Session ||
            care.Player.Id != world.Session.Player)
            return new(world.ObservedPets,_healthSkills.Length,null,0,0,0,0);
        int ready=0, cooling=0, global=0, unavailable=0;
        foreach (var action in _healthSkills)
        {
            if (!care.HealthSkillReadiness.TryGetValue(action,out var status)) continue;
            switch (status)
            {
                case SkillReadiness.Ready: ready++; break;
                case SkillReadiness.Cooldown: cooling++; break;
                case SkillReadiness.GlobalCooldown: global++; break;
                case SkillReadiness.SpecialActionBar or SkillReadiness.NotReady: unavailable++; break;
            }
        }
        return new(world.ObservedPets,_healthSkills.Length,ageMs,ready,cooling,global,unavailable);
    }

    internal static (int Player,int Pet,int Elites,int High)? Count(HuntWorld world,HuntMonsters survey,int highLevelGap)
    {
        if (survey.Session != world.Session || survey.Incomplete || survey.Contacts.Count != 0 ||
            world.PlayerLevel is not > 0 || world.HasActivePet != (world.LocalPets.Count != 0)) return null;
        int player = 0, pet = 0, elites = 0, high = 0;
        var targetVerified = !world.Target.Defending;
        foreach (var u in survey.Units)
        {
            if (!world.IsDefenseTarget(u)) continue;
            if (u.Id == Guid.Empty || u.Rank == null || u.Level is not > 0) return null;
            if (world.Target.Id == u.Id) targetVerified = true;
            if (u.Target == world.Session.Player) player++;
            else pet++;
            if (u.IsElite) elites++;
            if (u.Level-world.PlayerLevel >= highLevelGap) high++;
        }
        return targetVerified && player+pet > 0 ? (player,pet,elites,high) : null;
    }
}
