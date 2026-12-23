using System.Collections.Immutable;
using Wow.Core.Skills;
using Wow.Application.Skills;
using Wow.Core.Accounts;

namespace Wow.Tests;

internal static class RogueTests
{
    internal static void Decisions()
    {
        var account = new AccountAutomationSettings { HunterEnabled=true, AutoHuntEnabled=true, Skills=new(){Enabled=true} };
        var catalog = new SkillCatalog(1,[new(1752,"邪恶攻击",false),new(2098,"刺骨",false),new(5171,"切割",false)],
            [new(2,false,SkillBarActionKind.Spell,1752,["D2"]),new(3,false,SkillBarActionKind.Spell,2098,["D3"])]);
        var detected = StartupSkillConfiguration.ForClass(account,4,catalog);
        if (!account.CanResolveSkills || detected.HunterEnabled || !detected.Skills.Rogue.Enabled ||
            !detected.Skills.Priority.Select(x => x.SpellId).SequenceEqual([2098u,1752u]) ||
            account.Skills.Priority.Count != 0 || !account.HunterEnabled)
            throw new Exception("Rogue detection must be runtime only");
        var hunter = account with { Skills=account.Skills with { Priority=[new(3044,"奥术射击")] } };
        if (StartupSkillConfiguration.ForClass(hunter,3,catalog) != hunter ||
            StartupSkillConfiguration.ForClass(hunter,4,catalog).Skills.Priority.Count != 2 ||
            StartupSkillConfiguration.ForClass(detected,3,catalog).Skills.Rogue.Enabled)
            throw new Exception("Class switch");
        var disabledHunter = account with { HunterEnabled=false };
        var enabledHunter = StartupSkillConfiguration.ForClass(disabledHunter,3,null);
        if (!enabledHunter.HunterEnabled || enabledHunter.Skills.Rogue.Enabled ||
            enabledHunter.Skills != disabledHunter.Skills || disabledHunter.HunterEnabled ||
            StartupSkillConfiguration.ForClass(account,1,null).HunterEnabled ||
            StartupSkillConfiguration.ForClass(enabledHunter,4,catalog).HunterEnabled ||
            !StartupSkillConfiguration.ForClass(detected,3,null).HunterEnabled)
            throw new Exception("Hunter auto detection must override legacy flags without changing the saved plan");
        var meleePlan = disabledHunter with { Skills = new() { Enabled=true, Melee=[new(2973,"猛禽一击")] } };
        var meleeHunter = StartupSkillConfiguration.ForClass(meleePlan,3,null);
        if (!meleeHunter.UsesHunterMelee || !meleeHunter.HasSkillWork ||
            StartupSkillConfiguration.ForClass(meleePlan,1,null).UsesHunterMelee)
            throw new Exception("Hunter-only melee plan must activate after class detection");
        var settings = new RogueSettings { Enabled = true };
        var keys = new uint[] { 1752, 2098, 14251, 99999, 5171 }.ToImmutableDictionary(id => id, id => (string?)"D2");
        var frame = new SkillCombatFrame(new(1,2,3,Guid.NewGuid()),Guid.NewGuid(),true,1,0,0,0,0,0,0,false,[],keys);
        ConfiguredSkill[] skills = [new(2098,"刺骨"),new(1752,"邪恶攻击")];
        void Check(int energy, int points, long hp, uint expected, SkillCombatFrame? sample = null,
            ConfiguredSkill[]? order = null, RogueSettings? rules = null, bool active = false)
        {
            var input = (sample ?? frame) with { Rogue = new(energy,105,points,hp,100,active) };
            var decision = RoguePlanner.Choose(input, order ?? skills, rules ?? settings);
            if (decision.SpellId != expected) throw new Exception($"{energy}/{points}/{hp} expected {expected}, got {decision}");
        }
        for (var i=0;i<=5;i++) Check(100,i,80,i>=4?2098u:1752u);
        Check(45,3,80,1752);
        Check(45,3,15,2098);
        Check(35,3,15,2098);
        Check(34,3,15,0);
        Check(100,3,15,1752,rules:settings with { DamagePerPoint=0 });
        Check(100,2,90,1752,order:[new(5171,"切割"),..skills],rules:settings with { SliceHealth=80 },active:true);
        Check(55,2,90,1752,frame with { Keys=keys.Remove(14251) },[new(14251,"还击"),..skills]);
        Check(100,2,80,0,frame with { BlockedByClaim=true });
        Check(100,2,80,0,frame with { Target=Guid.Empty });
        Check(100,3,15,1752,frame with { Keys=keys.Remove(2098) });
        Check(100,2,90,0,frame with { CanFight=false });
        Check(100,0,80,0,frame with { RangedReadiness = frame.RangedReadiness.Add(1752,new(SkillReadiness.Cooldown,2)) });
        Check(100,2,90,5171,order:[new(5171,"切割"),..skills],rules:settings with { SliceHealth=80 });
        Check(55,2,90,1752,order:[new(1752,"邪恶攻击"),new(14251,"还击")]);
        Check(55,2,90,1752,order:[new(99999,"刺击"),..skills],rules:settings with { Refund=60 });
        Check(20,3,80,99999,order:[new(99999,"刺击"),..skills]);
        Check(20,3,80,0);
        Check(100,3,0,0);
        Check(100,5,70,0,frame with { Keys=keys.Remove(2098) });
        Check(100,0,80,0,frame with { GlobalCooldown=true });
        Check(100,0,80,0,frame with { Keys=keys.Remove(1752) });
        Check(100,3,80,2098,rules:settings with { FinishAt=3 });
        Check(55,1,90,99999,order:[new(99999,"刺击"),..skills]);
        Check(100,1,90,1752,order:[new(99999,"刺击"),..skills]);
        Check(100,1,90,14251,order:[new(14251,"还击"),..skills]);
        Check(100,3,10,2098,order:[new(14251,"还击"),..skills]);
    }
}
