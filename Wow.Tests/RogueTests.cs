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
        var basic = account with { Skills = new() { Enabled=true, Priority=[new(1752,"邪恶攻击")] } };
        var enhanced = StartupSkillConfiguration.ForClass(basic,4,catalog).Skills;
        if (!enhanced.Priority.Select(s => s.SpellId).SequenceEqual([1752u,2098u]) ||
            !enhanced.Discovered.SetEquals([2098u]) || basic.Skills.Priority.Count != 1)
            throw new Exception("assist preserves configured priority and adds only bound skills");
        var expanded = new SkillCatalog(1,
            [new(1776,"凿击",false), new(1766,"脚踢",false), new(1259812,"新技能",false), new(2764,"投掷",false),
             new(1752,"邪恶攻击",false), new(5171,"切割",false), new(6603,"攻击",false)],
            []) { StartupRanks=new([1776u,1766u,1259812u,2764u,1752u,6603u],[]) };
        var barPlan = StartupSkillConfiguration.ForClass(account with { Skills = new() { Enabled=true,
            Priority=[new(1776,"凿击"),new(1752,"邪恶攻击")],Disabled=[new(1766,"脚踢")] } },4,expanded).Skills;
        if (!barPlan.Priority.Select(s => s.SpellId).ToHashSet().SetEquals([1776u,1752u,1259812u,6603u]) ||
            barPlan.Opening.Single().SpellId != 2764 || barPlan.Priority[0].SpellId != 1776)
            throw new Exception("Bound rogue actions must survive startup, preserving configured order and exclusions");
        uint[] liveIds = [6761,1758,5171,2764,1766,1776,2983,5277,6603,8647,20589,1259812];
        var liveBar = new SkillCatalog(1,liveIds.Select(id => new LearnedSkill(id,id switch
        {
            6761 => "刺骨", 1758 => "邪恶攻击", 1776 => "凿击", _ => $"技能 #{id}"
        },false)).ToImmutableArray(),[]) { StartupRanks=new(liveIds.ToImmutableHashSet(),[]) };
        foreach (var mode in new[] { SkillSelectionMode.Enhanced, SkillSelectionMode.Automatic })
        {
            var runtime = StartupSkillConfiguration.ForClass(account with { Skills = new() { Enabled=true,
                SelectionMode=mode, Priority=[new(6761,"刺骨"),new(1776,"凿击"),new(1758,"邪恶攻击")] } },4,liveBar).Skills;
            if (!runtime.OpeningEnabled || runtime.Opening.Single().SpellId != 2764 || runtime.Priority.Count != 11 ||
                !runtime.Priority.Concat(runtime.Opening).Select(x=>x.SpellId).ToHashSet().SetEquals(liveIds))
                throw new Exception("Rogue bar coverage for the twelve observed bindings");
        }
        var activePage = catalog with { StartupRanks=new([1752u],[]) };
        if (StartupSkillConfiguration.ForClass(basic,4,activePage).Skills.Priority.Single().SpellId != 1752 ||
            StartupSkillConfiguration.ForClass(account,4,catalog with { StartupRanks=new([],[]) }).HasSkillWork)
            throw new Exception("published startup bindings override other action pages");
        var manual = basic with { Skills = basic.Skills with { SelectionMode=SkillSelectionMode.Manual } };
        if (StartupSkillConfiguration.ForClass(manual,4,catalog).Skills.Priority.Single().SpellId != 1752)
            throw new Exception("manual should not add a finisher");
        var automatic = account with { Skills = new() { Enabled=true, SelectionMode=SkillSelectionMode.Automatic,
            Disabled=[new(6760,"刺骨")] } };
        var auto = StartupSkillConfiguration.ForClass(automatic,4,catalog).Skills;
        if (auto.Priority.Single().SpellId != 1752 || !auto.Discovered.SetEquals([1752u]))
            throw new Exception("automatic excludes other ranks of disabled spells");
        var hunterBook = new SkillCatalog(1,[new(3044,"奥术射击",false),new(2973,"猛禽一击",false),new(999,"未知",false)],
            [new(1,false,SkillBarActionKind.Spell,3044,["D1"]),new(2,false,SkillBarActionKind.Spell,2973,["D2"]),
             new(3,false,SkillBarActionKind.Spell,999,["D3"])]);
        var autoHunter = StartupSkillConfiguration.ForClass(automatic,3,hunterBook);
        if (!autoHunter.UsesHunterMelee || autoHunter.Skills.Priority.Single().SpellId != 3044 ||
            autoHunter.Skills.Melee.Single().SpellId != 2973 || !autoHunter.Skills.Discovered.SetEquals([3044u,2973u]))
            throw new Exception("automatic hunter separates close and ranged attacks");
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
        var control = frame with { Keys=keys.Add(1776,"D4"), PlayerHealth=new(40,100), TargetDistance=2 };
        ConfiguredSkill[] withControl = [new(1776,"凿击"),..skills];
        Check(60,1,90,1776,control,withControl);
        Check(60,1,90,1752,control with { PlayerHealth=new(100,100) },withControl);
        Check(60,3,10,2098,control,withControl);
        Check(44,1,90,0,control,withControl);
        Check(60,1,90,1752,control with { RangedReadiness=control.RangedReadiness.Add(1776,new(SkillReadiness.Cooldown,2)) },withControl);
        ConfiguredSkill[] attack = [new(6603,"攻击")];
        Check(10,1,90,6603,frame with { Attack=new(0,2,"D8") },attack);
        Check(10,1,90,0,frame with { Attack=new(1,2,"D8") },attack);
        Check(10,1,90,0,frame,attack);
        ConfiguredSkill[] fallback = [new(1259812,"新技能")];
        var other = frame with { Keys=keys.Add(1259812,"D7") };
        Check(100,1,90,0,other,fallback);
        Check(100,1,90,1259812,other with { RangedReadiness=other.RangedReadiness.Add(1259812,
            new(SkillReadiness.Ready,2) { TargetedRange=true }) },fallback);
        Check(100,1,90,2983,frame with { Keys=keys.Add(2983,"D9"), TargetDistance=20 },[new(2983,"疾跑")]);
        Check(100,1,90,0,frame with { Keys=keys.Add(2983,"D9"), TargetDistance=2 },[new(2983,"疾跑")]);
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
