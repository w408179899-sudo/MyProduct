using System.Collections.Immutable;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static class RogueSequenceGuardTests
{
    private static readonly SkillGameSession Scope = new(1, 2, 3, Guid.NewGuid(), 1);
    private static readonly Guid Target = Guid.NewGuid();
    private static readonly RogueSettings Rules = new() { Enabled = true };
    private static readonly CombatPreferences Style = new(true);
    private static readonly ConfiguredSkill[] Skills =
        [new(6760,"刺骨"), new(1757,"邪恶攻击"), new(2098,"Eviscerate"), new(1752,"Sinister Strike")];

    private static SkillCombatFrame Frame(int points = 1, long health = 186, uint tick = 100) =>
        new(Scope, Target, true, tick, 0, 0, 0, 0, 0, 0, false, [],
            Skills.ToImmutableDictionary(s => s.SpellId, s => (string?)$"D{Array.IndexOf(Skills,s)+1}"))
        {
            PlayerHealth = new(150,200), Rogue = new(58,105,points,health,300,false), TargetDistance = 2,
            RangedReadiness = Skills.ToImmutableDictionary(s => s.SpellId, _ => new RangedSkillStatus(SkillReadiness.Ready, 2))
        };

    private static CombatPreferences Suggest(SkillCombatFrame frame, uint spell) => Style with
    {
        Advice = new(frame.Session, frame.Target, frame.Rogue!, spell) { Sequence = true, Tick = frame.GameTick }
    };

    internal static async Task BackstabAsync()
    {
        var stab=new ConfiguredSkill(53,"Backstab");
        var auto=new[]{stab,Skills[1]};
        var keyboard=new HuntTests.RecordingInput();
        var reader=new Source(53) {RogueSkills=Settings with {Priority=auto},Aspect=180};
        reader.Frame=reader.Frame with {Rogue=reader.Frame.Rogue! with {Energy=90}};
        using var provider=new WowSkillSnapshotProvider(reader,NoOpAppLogger.Instance,keyboard);
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token=limit.Token;
        await provider.ReadStartupCatalogAsync(token);
        var rear=await provider.ReadAsync(token);
        Check(RoguePlanner.Identify(stab)==RogueAction.Backstab &&
            RoguePlanner.Choose(rear,auto,Rules).SpellId==53,"rear permits Backstab");
        Check(RoguePlanner.SequenceCandidates(rear,auto,Rules,Style).SequenceEqual([53u,1757u]),
            "compare rear attacks only when both available");
        var advise=Suggest(rear,53);
        var alternatives=new[]{Skills[1],stab};
        Check(RoguePlanner.Choose(rear,alternatives,Rules,advise).SpellId==53 &&
            RoguePlanner.Choose(rear with {TargetAspect=0},alternatives,Rules,advise).SpellId==1757,
            "advice must respect current position");
        Check(!RoguePlanner.CanTrial(rear,stab,Rules,Style) &&
            RoguePlanner.Choose(rear with {Rogue=rear.Rogue! with {Points=5}},auto,Rules).SpellId==0,
            "no unknown trial or wasted points");
        foreach(var angle in new float?[]{0,90,99,null,float.NaN,181})
        {
            reader.Aspect=angle;
            var front=await provider.ReadAsync(token);
            Check(front.ReadyKey(53)==null && RoguePlanner.Choose(front,auto,Rules).SpellId==1757 &&
                !RoguePlanner.Available(front,stab,Rules,true),"front, side or unknown must fall through");
            Check(await provider.TryCastAsync(rear,53,token)==null && keyboard.Keys.Count==0,
                "recheck when target turns");
        }
        reader.Aspect=160;
        reader.Distance=4;
        Check(await provider.TryCastAsync(rear,53,token)==null,"respect account distance");
        reader.Distance=2;
        Check(await provider.TryCastAsync(rear,53,token)!=null && keyboard.Keys.SequenceEqual(["D1"]),
            "verified rear cast once");
        var bytes=new byte[0x88-0x10];
        void Put(int offset,float v)=>System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset-16),v);
        var enemy=new System.Numerics.Vector3(1,0,0);
        Put(0x38,1); Put(0x7c,1);
        float? Angle()=>WowSkillUnits.RelativeBearing(bytes,default,enemy);
        Check(Angle()==180,"east-facing target, player west");
        Put(0x48,MathF.PI);
        Check(Angle()<1,"front");
        Put(0x48,MathF.PI/2);
        Check(Math.Abs(Angle()!.Value-90)<.1,"side");
        Put(0x48,0);
        bytes[0]=2;
        Check(Angle()==null,"attached target");
        bytes[0]=0; bytes[8]=1;
        Check(Angle()==null,"partial parent reference");
        bytes[8]=0; bytes[16]=64;
        Check(Angle()==null,"stale transform");
        bytes[16]=0; bytes[17]=1;
        Check(Angle()==null,"rotation dirty");
        bytes[17]=0; Put(0x38,2);
        Check(Angle()==null,"local and world coordinates disagree");
        Put(0x38,1); Put(0x48,float.NaN);
        Check(Angle()==null && WowSkillUnits.RelativeBearing([],default,enemy)==null,"invalid yaw and short read");
    }

    internal static async Task RunAsync()
    {
        foreach (var builder in Skills.Where(x => RoguePlanner.Identify(x) == RogueAction.Build))
        foreach (var finish in Skills.Where(x => RoguePlanner.Identify(x) == RogueAction.Finish))
        for (int points = 1; points <= 4; ++points)
        {
            ConfiguredSkill[] plan = [finish, builder];
            var sample = Frame(points);
            var expected = points < 4 ? builder.SpellId : finish.SpellId;
            var other = points < 4 ? finish.SpellId : builder.SpellId;
            Check(RoguePlanner.SequenceCandidates(sample, plan, Rules, Style).SequenceEqual([expected, other]),
                "candidate ordering must preserve the configured rule for this rank and point count");
            var decision = RoguePlanner.Choose(sample, plan, Rules, Suggest(sample, other));
            Check(decision.SpellId == other && decision.Preference == "learned_sequence" &&
                decision.Action == (points < 4 ? RogueAction.Finish : RogueAction.Build), "validated substitution");
        }
        var current = Frame();
        Check(RoguePlanner.SequenceCandidates(current, Skills, Rules, Style).SequenceEqual([1757u,6760u,2098u,1752u]),
            "retain configured ready ranks and order");
        Check(RoguePlanner.SequenceCandidates(current, [.. Skills, Skills[0], new(99, "刺骨")], Rules, Style)
            .SequenceEqual([1757u,6760u,2098u,1752u]), "deduplicate and refuse unverified IDs");
        ConfiguredSkill[] upgraded = [new(6761,"刺骨"), new(1758,"邪恶攻击"), new(5171,"切割")];
        var rankThree = Frame(2,37) with
        {
            Keys=upgraded.ToImmutableDictionary(s=>s.SpellId,s=>(string?)$"K{s.SpellId}"),
            RangedReadiness=upgraded.ToImmutableDictionary(s=>s.SpellId,_=>new RangedSkillStatus(SkillReadiness.Ready,2))
        };
        Check(RoguePlanner.CanCompare(rankThree,upgraded,Rules) &&
            RoguePlanner.SequenceCandidates(rankThree,upgraded,Rules,Style).SequenceEqual([1758u,6761u]) &&
            RoguePlanner.Choose(rankThree,upgraded,Rules,Suggest(rankThree,6761)).SpellId==6761,
            "current rank and an ineligible buff must not block learning");
        ConfiguredSkill[] withGouge = [upgraded[0],new(1776,"凿击"),upgraded[1],upgraded[2]];
        Check(RoguePlanner.CanCompare(rankThree,withGouge,Rules),
            "inactive gouge between finisher and builder must not disable comparison");
        var controlling = rankThree with { Keys=rankThree.Keys.Add(1776,"D4"), PlayerHealth=new(35,100) };
        Check(!RoguePlanner.CanCompare(controlling,withGouge,Rules) &&
            RoguePlanner.Choose(controlling,withGouge,Rules,Suggest(controlling,6761)).SpellId==1776,
            "a live control choice must not be replaced by a damage trial");
        var reactive = current with { Keys=current.Keys.SetItem(14251,"D5"),
            RangedReadiness=current.RangedReadiness!.SetItem(14251,new(SkillReadiness.Ready,2)) };
        ConfiguredSkill[] reaction = [Skills[0], Skills[1], new(14251,"Riposte")];
        var proposal = Suggest(reactive,14251);
        Check(RoguePlanner.SequenceCandidates(reactive,reaction,Rules,Style).SequenceEqual([1757u,14251u]) &&
            RoguePlanner.Choose(reactive,reaction,Rules,proposal).Action==RogueAction.Riposte,
            "compare ready reactive skill with builder");
        var reactionPlan = new AccountSkillSettings { Enabled=true, Priority=reaction, Rogue=Rules };
        Check(RoguePlanner.RecheckSequence(reactive,reactive,reactionPlan,proposal,14251) &&
            !RoguePlanner.RecheckSequence(reactive,current,reactionPlan,proposal,14251),
            "reactive window must remain open through dispatch");
        var plan2 = Skills[..2];
        var learned = Suggest(current, 6760);
        void Refuse(SkillCombatFrame frame, ConfiguredSkill[]? selected = null, RogueSettings? rules = null,
            CombatPreferences? style = null)
        {
            var list = selected ?? plan2;
            var settings = rules ?? Rules;
            var preference = style ?? Style;
            Check(RoguePlanner.SequenceCandidates(frame, list, settings, preference).Length == 0,
                "unsafe or incomplete comparison must produce no candidates");
            if (frame.Rogue is null) return;
            var proposed = preference with { Advice = Suggest(frame, 6760).Advice };
            Check(RoguePlanner.Choose(frame, list, settings, proposed) ==
                RoguePlanner.Choose(frame, list, settings, preference), "a veto must preserve the original result");
        }
        Refuse(Frame(0));
        Refuse(Frame(5));
        Refuse(Frame(3, 18));
        Refuse(Frame(2, 12) with { Rogue = new(34,105,2,12,300,false) });
        Refuse(current, [Skills[0]]);
        Refuse(current, [Skills[1]]);
        Refuse(current, rules: Rules with { Enabled = false });
        Refuse(current, rules: Rules with { DamagePerPoint = 0 });
        Refuse(current, rules: Rules with { BuilderCost = 60 });
        Refuse(current, style: default(CombatPreferences));
        Refuse(current, style: Style with { Finisher = 0 });
        Refuse(current with { PlayerHealth = null });
        Refuse(current with { PlayerHealth = new(149, 200) });
        Refuse(current with { PlayerLife = HuntLife.Ghost });
        Refuse(current with { BlockedByClaim = true });
        Refuse(current with { GlobalCooldown = true });
        Refuse(current with { GameTick = 0 });
        Refuse(current with { Cooldowns = [new(1757, 90, 400, 0, 0, 0, 0, 0, 0)] });
        Refuse(current with { Rogue = current.Rogue! with { Energy = 110 } });
        Refuse(current with { Rogue = current.Rogue! with { Health = 320 } });
        Refuse(current with { Target = Guid.Empty });
        Refuse(current with { TargetDistance = 3.51f });
        Refuse(current with { TargetDistance = 2.51f, MeleeReach = 2.5f });
        Refuse(current with { TargetDistance = float.NaN });
        Refuse(current with { TargetDistance = null });
        Refuse(current with { Keys = current.Keys.Remove(6760) });
        Refuse(current with { Keys = current.Keys.SetItem(6760, "D2") });
        Refuse(current with { RangedReadiness = current.RangedReadiness.Remove(1757) });
        Refuse(current with { RangedReadiness = current.RangedReadiness.SetItem(6760, new(SkillReadiness.Cooldown, 2)) });
        Refuse(current with { RangedReadiness = current.RangedReadiness.SetItem(6760, new(SkillReadiness.Ready, 5)) });
        Refuse(current with { Keys = current.Keys.Add(14251, "D9") }, [new(14251, "还击"), .. plan2]);
        Refuse(current with { Keys = current.Keys.Add(5171, "D9") }, [new(5171, "切割"), .. plan2]);
        Refuse(current with { Keys = current.Keys.Add(200123, "D9") }, [new(200123, "刺击"), .. plan2]);
        foreach (var changed in new[]
        {
            current with { Session = Scope with { Player = Guid.NewGuid() } },
            current with { Target = Guid.NewGuid() }, current with { GameTick = 601 }, current with { GameTick = 99 },
            current with { Rogue = current.Rogue! with { Points = 2 } },
            current with { Rogue = current.Rogue! with { Health = 180 } },
            current with { Rogue = current.Rogue! with { Energy = 60 } }
        })
            Check(RoguePlanner.Choose(changed, plan2, Rules, learned) == RoguePlanner.Choose(changed, plan2, Rules, Style),
                "invalidated, expired or backwards proposal");
        var legacy = Frame(2, 30);
        foreach (var (energy, increased, allowed) in new[]{(45,46,true),(72,74,true),(46,49,false),
            (78,80,false),(58,57,false),(58,60,false),(79,80,false)})
        {
            var previous = current with { Rogue=current.Rogue! with {Energy=energy} };
            var to = previous with {GameTick=221, Rogue=previous.Rogue! with {Energy=increased}};
            Check((RoguePlanner.Choose(to, plan2, Rules, Suggest(previous,6760)).SpellId==6760)==allowed,
                "natural regeneration must preserve the exact estimator bucket and readiness");
        }
        Check(RoguePlanner.Choose(legacy with {GameTick=200,Rogue=legacy.Rogue! with { Energy=59 }},
            plan2,Rules,Suggest(legacy,6760)).SpellId==1757,"continuous-energy legacy veto must remain unchanged");
        var expired = Suggest(legacy, 6760);
        Check(RoguePlanner.Choose(legacy with { GameTick = 601 }, plan2, Rules, expired).SpellId == 1757,
            "expired sequence must not fall through to the legacy predictor");
        var prior = Frame(tick: uint.MaxValue - 10);
        Check(RoguePlanner.Choose(prior with { GameTick = 12 }, plan2, Rules, Suggest(prior, 6760)).SpellId == 6760,
            "short game-tick rollover");
        await ProviderAsync();
    }

    private static async Task ProviderAsync()
    {
        var keyboard = new HuntTests.RecordingInput();
        var reader = new Source();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, keyboard);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await provider.ReadStartupCatalogAsync(token);
        var frame = await provider.ReadAsync(token);
        var advice = Suggest(frame, 6760);
        Check(frame.TargetDistance == 2 && RoguePlanner.SequenceCandidates(frame, Skills[..2], Rules, Style)
            .SequenceEqual([1757u,6760u]), "ordinary provider publication must offer both learned and bound ranks");

        async Task Block(string label, bool opening = false)
        {
            Check(await provider.TryCastAsync(frame, 6760, token, opening: opening, style: advice) is null &&
                keyboard.Keys.Count == 0, label);
        }
        reader.Frame = frame with { GameTick = 101, PlayerHealth = new(80, 200) };
        await Block("unsafe player health");
        reader.Frame = frame with { GameTick = 101, Rogue = frame.Rogue! with { Health = 4 } };
        await Block("a newly lethal baseline cannot authorize a stale experiment");
        reader.Frame = frame with { GameTick = 101, Rogue = frame.Rogue! with { Energy = 60 } };
        await Block("resource change");
        reader.Frame = frame with { GameTick = 601 };
        await Block("expired");
        reader.Frame = frame with { GameTick = 101 };
        reader.Distance = 4;
        await Block("moved outside safe reach");
        reader.Distance = 2;
        reader.BuilderReady = false;
        await Block("lost comparison skill");
        reader.BuilderReady = true;
        await Block("cannot bypass via opening", opening: true);
        reader.RogueSkills = null;
        await Block("missing active configuration");
        reader.RogueSkills = Settings with { Enabled = false };
        await Block("disabled active configuration");
        reader.RogueSkills = Settings;
        reader.BuilderKey = "D9";
        await Block("comparison skill rebound between observations");
        reader.BuilderKey = "D2";
        Check(await provider.TryCastAsync(frame, 1757, token, style: advice) is null && keyboard.Keys.Count == 0,
            "sequence cannot dispatch a different skill than proposed");
        reader.Frame = frame with { GameTick = 216, Rogue = frame.Rogue! with { Energy = 59 } };
        Check(await provider.TryCastAsync(frame, 6760, token, style: advice) is not null &&
            keyboard.Keys.SequenceEqual(["D1"]), "verified selected rank must dispatch once");

        var starter = new Source(2098, 1752) { RogueSkills = Settings with { Priority = Skills[2..] }, Frame = Frame(4) };
        using var low = new WowSkillSnapshotProvider(starter, NoOpAppLogger.Instance, keyboard);
        await low.ReadStartupCatalogAsync(token);
        var four = await low.ReadAsync(token);
        Check(RoguePlanner.SequenceCandidates(four, Skills, Rules, Style).SequenceEqual([2098u,1752u]),
            "the startup catalog limits a beginner to actual learned ranks");
        Check(await low.TryCastAsync(four, 1757, token, style: Suggest(four, 1757)) is null,
            "a higher rank from another loadout must not borrow the binding");
        starter.Frame = four with { GameTick = 140 };
        Check(await low.TryCastAsync(four, 1752, token, style: Suggest(four, 1752)) is not null &&
            keyboard.Keys.SequenceEqual(["D1", "D2"]), "a fourth-point starter may build once");
        starter.Frame = four with { GameTick = 170, Rogue = four.Rogue! with { Points = 5 } };
        var capped = await low.ReadAsync(token);
        Check(RoguePlanner.SequenceCandidates(capped, Skills[2..], Rules, Style).Length == 0 &&
            RoguePlanner.Choose(capped, Skills[2..], Rules, Suggest(capped, 1752)).SpellId == 2098,
            "the fifth point must restore the configured finisher");
    }

    private static readonly AccountSkillSettings Settings = new() { Enabled = true, Priority = Skills[..2], Rogue = Rules };

    private sealed class Source(uint finishId = 6760, uint buildId = 1757) : IWowSkillObservationSource
    {
        private readonly SkillBarEntry _finish = new(1, false, SkillBarActionKind.Spell, finishId, ["D1"]);
        private readonly SkillBarEntry _build = new(2, false, SkillBarActionKind.Spell, buildId, ["D2"]);
        public AccountSkillSettings? RogueSkills { get; set; } = Settings;
        internal SkillCombatFrame Frame = RogueSequenceGuardTests.Frame();
        internal float? Aspect;
        internal float Distance = 2;
        internal bool BuilderReady = true;
        internal string BuilderKey = "D2";
        public SkillGameSession? GetSession() => Scope;
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession scope, CancellationToken token) =>
            new(new(1, [new(_finish.Id, "刺骨", false), new(_build.Id, "邪恶攻击", false)], [_finish, _build]), true);
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession scope, CancellationToken token) =>
            new(Frame, true)
            {
                TargetReadings = new(Target, true, false, false, Guid.Empty, []) { TargetAspect = Aspect },
                CombatActions = new(Frame.GameTick, [], Distance, 0, false, true, 1, false, 1,
                    [1, BuilderReady ? (byte)1 : (byte)0], [0, 0],
                    [new(_finish.Id, false, [_finish], new(0, 5, 0), true),
                     new(_build.Id, false, [_build with { Keys = [BuilderKey] }], new(0, 5, 0), true)])
            };
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
