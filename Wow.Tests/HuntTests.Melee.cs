using System.Collections.Immutable;
using System.Text.Json;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static (Fake Game, Clock Clock, HuntController Bot) ThrowAtStopDistance()
    {
        var game = FreeGame();
        var clock = new Clock();
        SetMeleeTestTarget(game, Guid.NewGuid(), new(25, 0, 0));
        var settings = Settings with { Mode = HuntMode.Free, HunterEnabled = false, EnableLoot = false,
            AttackDistance = 25, AttackBuffer = 5,
            Skills = new() { Enabled = true, Rogue = new() { Enabled = true }, OpeningEnabled = true,
                Opening = [new(2764, "投掷")], Priority = [new(1752, "邪恶攻击")] } };
        game.Combat = Frame(game.World.Target.Id) with
        {
            Keys = ImmutableDictionary<uint,string?>.Empty.Add(2764, "D4"),
            OpeningSkills = ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready)),
            Rogue = new(105, 105, 0, 100, 100, false), TargetDistance = 25
        };
        return (game, clock, new HuntController(settings, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation()));
    }

    internal static async Task ThrowCrossedLimitAsync()
    {
        foreach (var phase in new[] { "retry", "first", "decision" })
        {
            var (game, clock, bot) = ThrowAtStopDistance();
            if (phase != "first")
            {
                await bot.TickAsync(default);
                Check(game.Spells.Count == 1, "首发一次");
                game.Combat = game.Combat with { GameTick = 3200 };
                clock.Advance(3100);
            }
            var count = game.Spells.Count;
            var ready = game.Combat;
            var outside = ready with { GameTick = ready.GameTick + 50, TargetDistance = 31,
                OpeningSkills = ready.OpeningSkills!.SetItem(2764, new(null, SkillReadiness.OutsideSkillRange, 30)) };
            if (phase == "decision") game.Combat = outside;
            else game.OnFace = () => game.Combat = outside;
            game.FollowMovement = (_, _, _) => Task.FromResult(HuntMove.Interrupted);
            await bot.TickAsync(default);
            Check(game.Spells.Count == count, "转向后发键复核已越界");
            game.OnFace = null;
            game.World = game.World with { Target = game.World.Target with { Position = new(28, 0, 0) } };
            game.Combat = ready with { GameTick = ready.GameTick + 200, TargetDistance = 28 };
            clock.Advance(200);
            var moves = game.Moves.Count;
            await bot.TickAsync(default);
            Check(game.Spells.Count == count && game.Moves.Count == moves + 1, $"越界退回28码应继续追，阶段={phase}");
            game.World = game.World with { Position = Position(new(3, 0, 0)) };
            game.Combat = ready with { GameTick = ready.GameTick + 400, TargetDistance = 25 };
            clock.Advance(200);
            await bot.TickAsync(default);
            Check(game.Spells.Count == count + 1, "重新进入25码恢复本次起手");
        }
    }

    internal static async Task ThrowFeedbackDuringTurnAsync()
    {
        foreach (var casting in new[] { false, true })
        {
            var (game, clock, bot) = ThrowAtStopDistance();
            await bot.TickAsync(default);
            var world = game.World;
            game.OnFace = () => game.World = casting ? world with { PlayerCastingOrChanneling = true }
                : world with { Target = world.Target with { Health = 85 } };
            clock.Advance(3100);
            game.Combat = game.Combat with { GameTick = 3200 };
            await bot.TickAsync(default);
            game.OnFace = null;
            game.World = world;
            clock.Advance(300);
            game.Combat = game.Combat with { GameTick = 3500 };
            await bot.TickAsync(default);
            Check(game.Spells.SequenceEqual([2764u]), $"保留转向期间的世界反馈，读条={casting}");
        }
    }

    internal static async Task MovingThrowRetryAsync(bool feedbackDuringChase = false)
    {
        var (game, clock, bot) = ThrowAtStopDistance();
        game.World = game.World with { Target = game.World.Target with { Position = new(31, 0, 0) } };
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(3, 0, 0)), ForwardYaw = 0 };
            Check(await keepMoving(game.World, token) && game.Spells.Count == 0, "首次28码继续追");
            game.World = game.World with { Position = Position(new(6, 0, 0)) };
            Check(!await keepMoving(game.World, token) && game.Spells.Count == 0, "25码先停步，移动回调内不得投掷");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Spells.Count == 0, "追击退出前不发投掷");
        game.World = game.World with { ForwardYaw = null };
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([2764u]), "停车后复核起手投掷");
        game.World = game.World with { Target = game.World.Target with { Position = new(37, 0, 0) } };
        game.Combat = game.Combat with { GameTick = 3200, TargetDistance = 31 };
        clock.Advance(3100);
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(9, 0, 0)) };
            if (feedbackDuringChase)
                game.Combat = game.Combat with { GameTick = 3220, Cooldowns = [new(2764, 3200, 500, 0, 0, 0, 0, 0, 0)] };
            Check(await keepMoving(game.World, token), "超过30码后回到28码仍要追");
            game.World = game.World with { Position = Position(new(12, 0, 0)) };
            game.Combat = game.Combat with { GameTick = 3250, TargetDistance = 25, Cooldowns = [],
                Keys = game.Combat.Keys.Clear(), ApproachRange = 4.5f };
            Check(!await keepMoving(game.World, token), "重新追到25码停步");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Spells.Count == 1 && game.Moves.Count == 2, "超过30码不补放，保留在途起手");
        game.World = game.World with { Target = game.World.Target with { Position = new(42, 0, 0) } };
        game.Combat = game.Combat with { GameTick = 3300, TargetDistance = 30 };
        clock.Advance(100);
        await bot.TickAsync(default);
        if (feedbackDuringChase)
        {
            Check(game.Spells.Count == 1, "追击回调已观察到首发冷却，不能再投");
            return;
        }
        Check(game.Spells.SequenceEqual([2764u, 2764u]) && game.Moves.Count == 2, "30码内复核后原地补一次");
        game.Combat = game.Combat with { GameTick = 3500, GlobalCooldown = true,
            Cooldowns = [new(2764,0,0,0,0,0,133,3400,1500)] };
        await bot.TickAsync(default);
        Check(game.Spells.Count == 2, "补放确认后不得再投");
    }

    internal static async Task RogueApproachesAfterThrowAsync()
    {
        foreach (var moving in new[] { false, true })
        foreach (var mode in new[] { HuntMode.Free, HuntMode.Stationary })
        {
        var game = FreeGame();
        var aim = new HuntRoutePoint(20,0,0);
        SetMeleeTestTarget(game,Guid.NewGuid(),aim);
        var id=game.World.Target.Id;
        var settings=Settings with { Mode=mode,HunterEnabled=false,EnableLoot=false,
            Skills=new(){Enabled=true,Rogue=new(){Enabled=true},OpeningEnabled=true,
                Opening=[new(2764,"投掷")],Priority=[new(2098,"刺骨"),new(1752,"邪恶攻击")]} };
        game.Combat=Frame(id) with
        {
            Keys=ImmutableDictionary<uint,string?>.Empty.Add(2764,"D4"),
            OpeningSkills=ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764,new("D4",SkillReadiness.Ready)),
            Rogue=new(105,105,0,100,100,false),ApproachRange=4.5f
        };
        var bot=new HuntController(settings,game,NoOpAppLogger.Instance,[],[],new Clock(),new FakeHuntNavigation());
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([2764u]),"先释放投掷");
        game.Combat=game.Combat with {GameTick=150,CastingSpell=2764,CastStart=100,CastEnd=190};
        await bot.TickAsync(default);
        Check(game.Moves.Count==0,"投掷读条期间不移动");
        game.Combat=game.Combat with {GameTick=200,CastingSpell=0,GlobalCooldown=true,
            Cooldowns=[new(2764,0,0,0,0,0,133,100,1500)]};
        await bot.TickAsync(default);
        game.Combat=game.Combat with {GameTick=2000,GlobalCooldown=false};
        var approached=false;
        game.FollowMovement=async (_,keepMoving,ct)=>
        {
            Check(await keepMoving(game.World,ct),"远程怪在20码时继续接近，投掷就绪不能提前停步");
            game.World=game.World with { Position=Position(new(15,0,0)) };
            Check(await keepMoving(game.World,ct),"目标仍在5码时继续接近");
            game.World=game.World with {Target=game.World.Target with {Position=new(24,0,0)}};
            Check(await keepMoving(game.World,ct),"远程怪后退时继续追击最新位置");
            game.World=game.World with {Position=Position(new(20.5m,0,0)),ForwardYaw=0};
            if (moving)
                game.Combat=game.Combat with {GameTick=2050,TargetDistance=3.5f,Keys=game.Combat.Keys.Add(1752,"D2")};
            Check(!await keepMoving(game.World,ct),"到近战距离停止");
            if (moving) Check(game.Spells.SequenceEqual([2764u,1752u]),"移动回调结束之前按下邪恶攻击");
            approached=true;
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(approached && game.Spells.Count(id => id == 2764) == 1,"投掷后主动接近远程怪且不重复投掷");
        game.Combat=game.Combat with {GameTick=2100,Keys=game.Combat.Keys.Add(1752,"D2")};
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([2764u,1752u]),"接近后进入邪恶攻击决策");
        }
    }

    internal static async Task WalkingStrikeFeedbackAsync()
    {
        foreach (var scenario in new[] { "repeat", "gcd", "energy", "points", "range", "stale", "veto", "timeout" })
        {
            var game = FreeGame();
            var clock = new Clock();
            var rotation = new Wow.Application.Skills.SkillRotation(new()
            {
                Enabled = true, Rogue = new() { Enabled = true }, OpeningEnabled = true,
                Opening = [new(2764,"投掷")], Priority = [new(1752,"邪恶攻击")]
            }, game, NoOpAppLogger.Instance, clock, huntOpening: true) { RetryInterval = () => TimeSpan.FromMilliseconds(150) };
            var first = Frame(Guid.NewGuid()) with
            {
                Keys = ImmutableDictionary<uint,string?>.Empty.Add(1752,"D2"), TargetDistance = 3.5f,
                OpeningSkills = ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764,new(null,SkillReadiness.OutsideSkillRange)),
                Rogue = new(105,105,0,100,100,false)
            };
            game.Combat = first;
            await rotation.WalkingStrikeAsync(first, _ => Task.FromResult(true), default);
            Check(game.Spells.SequenceEqual([1752u]), "跳过过近的投掷并立即按邪恶攻击");
            for (var i = 1; i <= 5; i++)
            {
                clock.Advance(scenario == "timeout" ? 700 : 150);
                game.Combat = first with
                {
                    GameTick = scenario == "stale" ? first.GameTick : first.GameTick + (uint)i * 150,
                    GlobalCooldown = scenario == "gcd", TargetDistance = scenario == "range" ? 4 : 3.5f,
                    Rogue = first.Rogue with { Energy = scenario == "energy" ? 60 : 105, Points = scenario == "points" ? 1 : 0 }
                };
                await rotation.TickAsync(game.Combat, default, beforeInput: _ => Task.FromResult(scenario != "veto"));
                if (scenario == "points") break;
            }
            Check(game.Spells.Count == (scenario == "repeat" ? 3 : 1), "移动邪恶攻击补按保护 " + scenario);
        }
    }

    internal static async Task MeleeStartAsync()
    {
        var game = FreeGame();
        var settings = HunterMeleeSettings(HuntMode.Free);
        var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], new Clock(), new FakeHuntNavigation());
        SetMeleeTestTarget(game, Guid.NewGuid(), new(2, 0, 0), openingInRange: false);
        game.Combat = game.Combat with { Attack = new(0, 2, "D7"), HunterRange = HunterRange.Pending };
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([6603u]), "普攻不等远程射程");
        game.Combat = game.Combat with { HunterRange = HunterRange.TooClose };
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([6603u, RaptorStrike]), "不重复开关，下一轮继续猛禽一击");
    }

    private const uint RaptorStrike = 2973;

    internal static async Task SkipMeleeAmmoAsync()
    {
        foreach (var meleeOnly in new[] { false, true })
        {
            var game = FreeGame();
            var service = new MaintenanceFake(game) { RejectAmmo = true };
            var settings = HunterMeleeSettings(HuntMode.Free);
            if (meleeOnly) settings = settings with
            {
                Skills = settings.Skills with { OpeningEnabled = false, Opening = [], Priority = [] }
            };
            SetMeleeTestTarget(game, Guid.NewGuid(), new(2, 0, 0), openingInRange: meleeOnly);
            var bot = new HuntController(settings, game, NoOpAppLogger.Instance, [], [], new Clock(), new FakeHuntNavigation(), service);
            await bot.TickAsync(default);
            Check(game.Spells.SequenceEqual([RaptorStrike]), "贴身近战无需查询箭量。");
        }
    }

    internal static async Task HunterAmmoControlsCombatAsync(long quiver, long backpack, bool direct, decimal targetDistance)
    {
        var game = FreeGame();
        var aim = new HuntRoutePoint(targetDistance, 0, 0);
        var corner = new HuntRoutePoint(1, 2, 0);
        var service = new MaintenanceFake(game) { Supplies = Supplies(4, quiver), BackpackArrows = backpack };
        var nav = new FakeHuntNavigation
        {
            Direct = (_, _) => direct,
            Near = (start, goal, reach) =>
            {
                Check(goal == aim && reach == 3.5, "Empty ammo must use the existing melee approach.");
                return GroundRoute(start, goal) with { Waypoints = [corner, goal] };
            }
        };
        var bot = new HuntController(HunterMeleeSettings(HuntMode.Free), game, NoOpAppLogger.Instance, [], [],
            new Clock(), nav, service);
        SetMeleeTestTarget(game, Guid.NewGuid(), aim);

        if (quiver > 0 || backpack > 0)
        {
            await bot.TickAsync(default);
            Check(game.Moves.Count == 0 && game.Spells.SequenceEqual([Opening.SpellId]),
                "Arrows in either carried container allow the ordinary ranged opening.");
            return;
        }

        game.FollowMovement = async (walk, keepMoving, token) =>
        {
            HuntRoutePoint[] expected = direct ? [aim] : [corner, aim];
            Check(walk.Route.Points.SequenceEqual(expected), "Empty ammo must choose direct movement or the planned detour.");
            game.World = game.World with { Position = Position(new(1, 0, 0)) };
            Check(await keepMoving(game.World, token), "Empty ammo must continue toward the target beyond 11 yards.");
            game.World = game.World with { Position = Position(new(targetDistance - 3.5m, 0, 0)) };
            Check(!await keepMoving(game.World, token), "Stop at melee reach.");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.Count == 0, "Empty ammo must approach before sending any attack skill.");
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([RaptorStrike]), "Empty ammo must cast the configured melee skill.");
    }

    internal static async Task GunOpensWithoutArrowsAsync()
    {
        var game = FreeGame();
        var service = new MaintenanceFake(game) { Supplies = Supplies(4, 0), GunEquipped = true };
        var logger = new InMemoryAppLogger();
        var bot = new HuntController(HunterMeleeSettings(HuntMode.Free), game, logger, [], [],
            new Clock(), new FakeHuntNavigation(), service);
        SetMeleeTestTarget(game, Guid.NewGuid(), new(20, 0, 0));
        await bot.TickAsync(default);
        Check(game.Moves.Count == 0 && game.Spells.SequenceEqual([Opening.SpellId]),
            "装备枪时零箭仍应在 20 码使用远程起手。");
        var fields = logger.Entries.Single(e => e.EventName == "hunt.hunter.ammo").Fields;
        Check(fields["isGun"] is true && fields["outOfArrows"] is false && fields["quiver"] is null,
            "枪不需要箭量，日志区分未读取与零库存。");
        service.GunEquipped = false;
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && logger.Entries.Last(e => e.EventName == "hunt.hunter.ammo").Fields["outOfArrows"] is true,
            "换回弓时零箭恢复近战追击。");
    }

    internal static async Task GunUsesAutoShotWithMissingOpenersAsync()
    {
        var game = FreeGame();
        var service = new MaintenanceFake(game) { Supplies = Supplies(4, 0), GunEquipped = true };
        var settings = HunterMeleeSettings(HuntMode.Free);
        var skills = settings.Skills with
        {
            ReleaseAllOpening = true,
            Opening = [new(14323, "猎人印记"), new(13551, "毒蛇钉刺"), new(1293241, "召唤雄鹰")],
            Priority = [new(1293241, "召唤雄鹰"), new(75, "自动射击")]
        };
        var bot = new HuntController(settings with { Skills = skills }, game, NoOpAppLogger.Instance, [], [],
            new Clock(), new FakeHuntNavigation(), service);
        SetMeleeTestTarget(game, Guid.NewGuid(), new(20, 0, 0));
        game.Combat = game.Combat with
        {
            Keys = ImmutableDictionary<uint, string?>.Empty.Add(75, "D2").Add(RaptorStrike, "D4"),
            OpeningSkills = skills.Opening.ToImmutableDictionary(s => s.SpellId,
                _ => new OpeningSkillStatus(null, SkillReadiness.ActionMissing))
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 0 && game.Spells.SequenceEqual([75u]),
            "持枪零箭且高等级起手都未绑定时，使用已就绪的自动射击。");
    }

    internal static async Task HunterAmmoStopsRetryingOpeningAsync()
    {
        var clock = new Clock();
        var game = FreeGame();
        var target = Guid.NewGuid();
        var service = new MaintenanceFake(game) { Supplies = Supplies(4, 1) };
        var bot = new HuntController(HunterMeleeSettings(HuntMode.Free), game, NoOpAppLogger.Instance, [], [],
            clock, new FakeHuntNavigation(), service);
        SetMeleeTestTarget(game, target, new(20, 0, 0));

        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]), "Start the opening while the last arrow is still available.");
        service.Supplies = Supplies(4, 0);
        clock.Advance(200);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && bot.State == HuntState.Approach && game.Spells.SequenceEqual([Opening.SpellId]),
            "Once the last arrow is gone, pursue in melee without reissuing the pending opening.");
    }

    internal static async Task HunterMeleeLogsFirstSkillDecisionAsync()
    {
        const uint trap = 13795;
        var game = FreeGame();
        var clock = new Clock();
        var logger = new InMemoryAppLogger();
        var settings = HunterMeleeSettings(HuntMode.Free);
        var bot = new HuntController(settings with
        {
            Skills = settings.Skills with { Melee = [.. settings.Skills.Melee, new(trap, "献祭陷阱")] }
        }, game, logger, [], [], clock, new FakeHuntNavigation());
        var target = Guid.NewGuid();
        SetMeleeTestTarget(game, target, new(2, 0, 0), openingInRange: false);
        var keys = game.Combat.Keys.Add(trap, "D5");
        game.Combat = game.Combat with
        {
            Keys = keys.SetItem(RaptorStrike, null), MeleeDistance = 2,
            MeleeReadiness = ImmutableDictionary<uint, SkillReadiness>.Empty.Add(RaptorStrike, SkillReadiness.Cooldown)
        };
        await bot.TickAsync(default);
        game.Combat = game.Combat with { Keys = keys.SetItem(trap, null) };
        for (var i = 0; i < 3; i++) await bot.TickAsync(default);

        var decisions = logger.Entries.Where(entry => entry.EventName == "skill.melee.decision").ToArray();
        Check(game.Spells.SequenceEqual([trap]) && decisions.Length == 2 &&
            decisions.All(entry => Equals(entry.Fields["spellId"], RaptorStrike) && Equals(entry.Fields["targetId"], target)) &&
            Equals(decisions[0].Fields["reason"], "Cooldown") && Equals(decisions[0].Fields["distance"], 2f) &&
            Equals(decisions[1].Fields["reason"], "WaitingForConfirmation") && Equals(decisions[1].Fields["pendingSpellId"], trap),
            "记录近战首技能未就绪及随后等待陷阱确认的原因，相同等待不逐拍打印，仍按原顺序施放。");

        game.Combat = Frame(target, 180, trap) with { Keys = game.Combat.Keys };
        await bot.TickAsync(default);
        Check(logger.Entries.Any(entry => entry.EventName == "skill.cast.confirmed" && Equals(entry.Fields["targetId"], target) &&
            Equals(entry.Fields["spellId"], trap) && Equals(entry.Fields["pressCount"], 1)), "近战确认记录目标和按键次数。");
    }

    internal static async Task HunterMeleeLogsShortApproachArrivalAsync()
    {
        var game = FreeGame();
        var logger = new InMemoryAppLogger();
        var target = Guid.NewGuid();
        var aim = new HuntRoutePoint(5.35m, 0, 2.05m);
        var nav = new FakeHuntNavigation
        {
            Direct = (_, _) => false,
            Near = (start, _, _) => GroundRoute(start, new(3.2m, 0, 1.4m))
        };
        var bot = new HuntController(HunterMeleeSettings(HuntMode.Free), game, logger, [], [], new Clock(), nav);
        SetMeleeTestTarget(game, target, aim, openingInRange: false);
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(2.4m, 0, 0)) };
            Check(await keepMoving(game.World, token), "处于水平到点和三维近战边界之间。");
            return HuntMove.Arrived;
        };
        await bot.TickAsync(default);
        await bot.TickAsync(default);

        var arrival = logger.Entries.SingleOrDefault(entry => entry.EventName == "hunt.melee.approach");
        Check(arrival is not null && Equals(arrival.Fields["targetId"], target) &&
            Equals(arrival.Fields["reason"], "arrival_outside_melee_range") && Equals(arrival.Fields["result"], "Arrived") &&
            arrival.Fields["distance"] is double distance && distance > 3.5 &&
            arrival.Fields["horizontalDistance"] is double flat && flat == 2.95 &&
            game.Moves.Count == 2 && game.Spells.Count == 0,
            "按目标记录到点实测的水平和三维距离，重复到点限频，移动和出手规则不变。");
    }

    internal static async Task FreeHuntMeleeUsesStraightApproachAsync()
    {
        var game = FreeGame();
        var aim = new HuntRoutePoint(6, 0, 0);
        var nav = new FakeHuntNavigation
        {
            Near = (start, goal, _) => GroundRoute(start, goal) with { Waypoints = [new(1, 2, 0), goal] }
        };
        var bot = FreeBot(game, new Clock(), nav, HunterMeleeSettings(HuntMode.Free));
        SetMeleeTestTarget(game, Guid.NewGuid(), aim, openingInRange: false);
        var stoppedAtReach = false;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(3.5m, 0, 0)) };
            stoppedAtReach = !await keepMoving(game.World, token);
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(stoppedAtReach && nav.DirectCalls.Count == 1 && nav.StartCalls == 0 &&
            game.Moves.Single().Route.Points.SequenceEqual([aim]) && game.Spells.Count == 0,
            "近战需要贴近且地面直达时，直走到近战停步距离后交回攻击流程。");
    }

    internal static async Task HunterMeleeClosesAndFacesBeforeCastingAsync()
    {
        foreach (var reachSetting in new[]{2.5,3.5,4.2})
        foreach (var mode in Enum.GetValues<HuntMode>())
        foreach (var pathBlocked in new[] { false, true })
        {
            var clock = new Clock();
            var game = FreeGame();
            var corner = new HuntRoutePoint(1, 2, 0);
            var target = new HuntRoutePoint(6, 0, 0);
            var nav = new FakeHuntNavigation
            {
                Direct = (_, _) => false,
                Near = (start, goal, reach) =>
                {
                    Check(goal == target && reach == reachSetting, "近战按账号设定的距离接近锁定目标。");
                    return pathBlocked ? null : GroundRoute(start, goal) with { Waypoints = [corner, goal] };
                }
            };
            var bot = FreeBot(game, clock, nav, HunterMeleeSettings(mode) with { MeleeReach=reachSetting });
            SetMeleeTestTarget(game, Guid.NewGuid(), target, openingInRange: false);
            game.FollowMovement = async (walk, keepMoving, token) =>
            {
                HuntRoutePoint[] expected = pathBlocked ? [target] : [corner, target];
                Check(walk.PreciseNavigation && walk.Route.Points.SequenceEqual(expected),
                    $"{mode} 有 A* 路线时沿航点贴近，无路时直线贴近同一目标。");
                game.World = game.World with { Position = Position(new(5.9m-(decimal)reachSetting, 0, 0)) };
                Check(await keepMoving(game.World, token), "离设定距离还差 0.1 码时继续接近。");
                game.World = game.World with { Position = Position(new(6m-(decimal)reachSetting, 0, 0)) };
                Check(!await keepMoving(game.World, token), "达到设定距离时停止接近。");
                return HuntMove.Interrupted;
            };
            await bot.TickAsync(default);
            Check(nav.StartCalls == 1 && game.Moves.Single().CombatApproach && game.Faces == 0 && game.Spells.Count == 0,
                $"{mode} 六米时先贴近，移动期间不放技能。");

            game.FollowMovement = null;
            game.FaceOutcome = HuntMove.Blocked;
            await bot.TickAsync(default);
            Check(game.FacedPoints.SequenceEqual([target]) && game.Spells.Count == 0, "转向失败时不发送近战技能。");

            game.FaceOutcome = HuntMove.Arrived;
            game.OnFace = () => game.World = game.World with { Target = game.World.Target with { Position = new(6.3m, 0, 0) } };
            await bot.TickAsync(default);
            Check(game.Faces == 2 && game.Spells.Count == 0, "转向期间怪走出近战距离时不发键。");
            game.World = game.World with { Target = game.World.Target with { Position = new(6.2m-(decimal)reachSetting, 0, 0) } };
            game.OnFace = () => game.World = game.World with { Target = game.World.Target with { Position = new(5.8m-(decimal)reachSetting, 0, 0) } };
            await bot.TickAsync(default);
            Check(game.Faces == 3 && game.Spells.Count == 0, "贴脸目标绕到背后，即使位移不到半米也要重新转向。");
            game.World = game.World with { Target = game.World.Target with { Position = target } };
            game.OnFace = null;
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Faces == 4 && game.Spells.SequenceEqual([RaptorStrike]),
                "远程起手射程不足，进入近战距离后复核朝向并释放近战技能。");

            clock.Advance(100);
            game.FaceOutcome = HuntMove.Blocked;
            await bot.TickAsync(default);
            Check(game.Faces == 4 && game.Spells.Count == 1, "补发间隔未到时不重复转向。");
            // The fake has zero key-hold duration. Cross even the longest sampled retry interval.
            clock.Advance(150);
            await bot.TickAsync(default);
            Check(game.Faces == 5 && game.Spells.Count == 1, "未确认技能需要重试时也先重新确认朝向。");
            clock.Advance(100);
            game.FaceOutcome = HuntMove.Arrived;
            await bot.TickAsync(default);
            Check(game.Faces == 6 && game.Spells.SequenceEqual([RaptorStrike, RaptorStrike]),
                "再次面向成功后才允许补发。");
        }
    }

    internal static async Task HunterMeleeSwitchesWithDistanceAndTargetAsync()
    {
        var game = FreeGame();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, new Clock(), nav, HunterMeleeSettings(HuntMode.Free));
        var target = Guid.NewGuid();
        await FightAtAsync(6, range: HunterRange.Pending);
        Check(game.Spells.Count == 0 && game.Moves.Count == 0, "射程未确定时等待，不按近距离激活。");
        target = Guid.NewGuid();
        await FightAtAsync(35, range: HunterRange.TooClose);
        Check(game.Moves.Count == 1 && game.Spells.Count == 0, "初次锁怪在旧切换线外，红色直接接近，不发远程起手。");
        await FightAtAsync(24, range: HunterRange.TooClose);
        Check(game.Moves.Count == 2 && game.Spells.Count == 0, "24 码仍红，保持近战接近。");
        await FightAtAsync(9, range: HunterRange.InRange);
        Check(game.Spells.SequenceEqual([Opening.SpellId]), "同目标转灰后即使不足 11 码也能射击。");
        await FightAtAsync(9, Opening.SpellId, HunterRange.InRange);
        await FightAtAsync(9, range: HunterRange.InRange);
        Check(game.Moves.Count == 2 && game.Spells.Last() == RaptorStrike, "保持远程轮转。");
        await FightAtAsync(9, RaptorStrike, HunterRange.TooClose);
        await FightAtAsync(9, range: HunterRange.TooClose);
        Check(game.Moves.Count > 2, "同一距离转红停止射击并接近。");
        target = Guid.NewGuid();
        await FightAtAsync(6, range: HunterRange.InRange);
        Check(game.Spells.Last() == Opening.SpellId, "换目标后按新目标射程起手。");

        async Task FightAtAsync(decimal distance, uint confirmed = 0, HunterRange? range = null)
        {
            game.MoveOutcome = HuntMove.Interrupted;
            SetMeleeTestTarget(game, target, new(distance, 0, 0));
            if (confirmed != 0) game.Combat = Frame(target, 200, confirmed) with { Keys = game.Combat.Keys };
            game.Combat = game.Combat with { HunterRange = range };
            await bot.TickAsync(default);
        }
    }

    internal static async Task HunterOpeningFollowsLockedTargetAsync(string scenario)
    {
        var game = FreeGame();
        var settings = HunterMeleeSettings(HuntMode.Free);
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), settings with
        {
            Skills = settings.Skills with { Opening = [Opening, First, Second] }
        });
        var target = Guid.NewGuid();
        var distance = scenario switch { "moves_in" or "move_during_confirmation" => 20m, "inside_trigger" => 10m, _ => 2m };
        var unavailable = scenario switch
        {
            "first_out" => new[] { Opening.SpellId },
            "middle_out" => new[] { First.SpellId },
            "all_out" => new[] { Opening.SpellId, First.SpellId, Second.SpellId },
            _ => Array.Empty<uint>()
        };
        var expected = new List<uint>();
        uint confirmed = 0;
        uint tick = 100;

        foreach (var spell in new[] { Opening, First, Second })
        {
            if (unavailable.Contains(spell.SpellId)) continue;
            await FightAsync();
            expected.Add(spell.SpellId);
            Check(game.Spells.SequenceEqual(expected) && game.Moves.Count == 0,
                $"{scenario} 应先按当前可用的起手 #{spell.SpellId}，实际按键 [{string.Join(',', game.Spells)}]。");
            if (spell == Opening && scenario == "move_during_confirmation") distance = 2;
            confirmed = spell.SpellId;
            await FightAsync();
            confirmed = 0;
            if (spell == Opening && scenario == "moves_in")
            {
                distance = 2;
                unavailable = [First.SpellId];
            }
        }

        distance = 2;
        await FightAsync();
        expected.Add(RaptorStrike);
        Check(game.Spells.SequenceEqual(expected), $"{scenario} 起手顺序结束后才施放近战技能。");

        target = Guid.NewGuid();
        unavailable = [];
        confirmed = 0;
        await FightAsync();
        expected.Add(Opening.SpellId);
        Check(game.Spells.SequenceEqual(expected), $"{scenario} 新锁定目标从第一个起手重新开始。");

        async Task FightAsync()
        {
            SetMeleeTestTarget(game, target, new(distance, 0, 0));
            var keys = game.Combat.Keys;
            var opening = new[] { Opening, First, Second }.ToImmutableDictionary(skill => skill.SpellId, skill =>
                unavailable.Contains(skill.SpellId) ? new OpeningSkillStatus(null, SkillReadiness.OutsideSkillRange) :
                    new OpeningSkillStatus(keys[skill.SpellId], SkillReadiness.Ready));
            game.Combat = Frame(target, tick += 10, confirmed) with
            {
                Keys = keys.RemoveRange(unavailable),
                OpeningSkills = opening
            };
            await bot.TickAsync(default);
        }
    }

    internal static async Task HunterRangedApproachIgnoresMeleeReadinessAsync()
    {
        var game = FreeGame();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, new Clock(), nav, HunterMeleeSettings(HuntMode.Free));
        SetMeleeTestTarget(game, Guid.NewGuid(), new(36, 0, 0), openingInRange: false);
        game.Combat = game.Combat with
        {
            Keys = ImmutableDictionary<uint, string?>.Empty.Add(RaptorStrike, "D4"),
            MeleeReadiness = ImmutableDictionary<uint, SkillReadiness>.Empty.Add(RaptorStrike, SkillReadiness.Ready),
            HunterRange = HunterRange.TooFar,
            ApproachRange = 25
        };
        var movingBeforeCrossing = false;
        var movingInsideMeleeDistance = true;
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            movingBeforeCrossing = await keepMoving(game.World, token);
            game.World = game.World with { Position = Position(new(25.1m, 0, 0)) };
            game.Combat = game.Combat with { HunterRange = HunterRange.TooClose };
            movingInsideMeleeDistance = await keepMoving(game.World, token);
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(movingBeforeCrossing && !movingInsideMeleeDistance, "远程接近到距离目标 10.9 时停步，下一轮切近战。");
        Check(game.Moves.Count == 1 && game.Spells.Count == 0 && nav.DirectCalls.Count == 1 && nav.LocalCalls.Count == 0,
            "远程组需要接近时，其他技能的就绪状态不会挡住移动。");
    }

    internal static async Task HunterOpeningWaitsForOwnRangeAndCooldownAsync()
    {
        var game = FreeGame();
        var nav = new FakeHuntNavigation();
        var settings = HunterMeleeSettings(HuntMode.Free);
        var bot = FreeBot(game, new Clock(), nav, settings with
        {
            Skills = settings.Skills with { Opening = [Opening, First] }
        });
        var target = Guid.NewGuid();
        SetMeleeTestTarget(game, target, new(10, 0, 0));
        var opening = game.Combat.OpeningSkills!.Add(First.SpellId, new("D2", SkillReadiness.Ready));
        game.Combat = game.Combat with
        {
            OpeningSkills = opening.SetItem(Opening.SpellId, new(null, SkillReadiness.OutsideSkillRange, ApproachRange: 7))
        };
        nav.Near = (start, goal, reach) =>
        {
            Check(reach == 7, "先接近到第一招起手的实际射程。");
            return GroundRoute(start, goal);
        };
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            game.World = game.World with { Position = Position(new(3, 0, 0)) };
            game.Combat = game.Combat with { OpeningSkills = opening };
            Check(!await keepMoving(game.World, token), "进入起手射程后停止接近。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.Count == 0, "后续起手可用时也应先接近到第一招的射程。");

        game.Combat = game.Combat with { OpeningSkills = opening.SetItem(Opening.SpellId, new(null, SkillReadiness.Cooldown)) };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.Spells.Count == 0, "第一招在射程内冷却时保留起手顺序。");

        game.Combat = game.Combat with { OpeningSkills = opening };
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]), "第一招冷却结束，射程可用时先施放。");
    }

    private static AccountAutomationSettings HunterMeleeSettings(HuntMode mode) => Settings with
    {
        Mode = mode,
        HunterEnabled = true,
        EnableLoot = false,
        Skills = JsonSerializer.Deserialize<AccountSkillSettings>("""
            {
              "Enabled": true, "OpeningEnabled": true,
              "Opening": [{"SpellId": 11, "Name": "起手"}],
              "Priority": [{"SpellId": 2973, "Name": "猛禽一击"}, {"SpellId": 12, "Name": "远程"}],
              "Melee": [{"SpellId": 2973, "Name": "猛禽一击"}]
            }
            """)!
    };

    private static void SetMeleeTestTarget(Fake game, Guid id, HuntRoutePoint target, bool openingInRange = true)
    {
        game.World = game.World with
        {
            HasActivePet = true,
            Target = new(id, 100, true, false, target, 15, Defending: true)
        };
        var ranged = Frame(id);
        var keys = ranged.Keys.Add(RaptorStrike, "D4");
        game.Combat = ranged with
        {
            HunterRange = openingInRange ? HunterRange.InRange : HunterRange.TooClose,
            Keys = openingInRange ? keys : keys.Remove(Opening.SpellId),
            OpeningSkills = ImmutableDictionary<uint, OpeningSkillStatus>.Empty.Add(Opening.SpellId,
                openingInRange ? new("D1", SkillReadiness.Ready) : new(null, SkillReadiness.OutsideSkillRange))
        };
    }
}
