using System.Collections.Immutable;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static readonly CareAction CareSkill = new(CareMethod.Skill, Key: "D4");
    private static readonly CareAction CarePotion = new(CareMethod.Potion, 118, "D5");
    private static readonly CareAction MendPet = new(CareMethod.Skill, 3661, "D4");

    [System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method,
        Name = "ShouldPauseMovementForCareAsync")]
    private static extern Task<bool> PauseForCare(HuntController bot, HuntWorld frame, CancellationToken token,
        bool resourcesOnly, bool onlyMendPet);

    internal static async Task SkipIneligibleCareAsync()
    {
        var game = new Fake { Care = CareFrame(false) };
        var aura = new CareRule(CareSubject.PlayerAura, CareTiming.AfterCombat, CareSkill, AuraId: 13163);
        var bot = NewBot(game, new Clock(), Settings with { Care = new() { Rules = [aura] } });
        foreach (var resourcesOnly in new[] { true, false })
            Check(!await PauseForCare(bot, FrameWorld(), default, resourcesOnly, false) && game.CareReads == 0,
                "战后增益不参与资源检查和战斗移动检查。");
        var active = NewBot(game, new Clock(), Settings with { Care = new() { Rules = [aura with { Timing = CareTiming.Always }] } });
        await PauseForCare(active, FrameWorld(), default, false, false);
        Check(game.CareReads == 1, "移动中仍需读取适用规则。");

        var spell = new CareAction(CareMethod.Skill, 2061);
        var heal = new CareRule(CareSubject.PlayerHealth, CareTiming.Always, spell, BelowPercent: 50);
        var buff = aura with { Action = new(CareMethod.Skill, Key: "D6") };
        var sample = CareFrame(false) with { ReadyKeys = ImmutableDictionary<CareAction, string?>.Empty };
        var reader = new FakeReader { World = FrameWorld(), CareRules = [buff, heal], CareRead = () => new(sample, true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var input = new RecordingInput();
        var dma = new DmaHuntSession(provider, input, input);
        var moving = new HuntController(Settings with { Care = new() { Rules = [buff, heal] } },
            dma, NoOpAppLogger.Instance, [], [], new Clock(), new FakeHuntNavigation());
        using var deadline = new CancellationTokenSource(3000);
        Check(await PauseForCare(moving, FrameWorld(), deadline.Token, true, false) &&
            reader.RequestedCare.SequenceEqual([spell]) && reader.RequestedVitals?.SequenceEqual([heal]) == true,
            "整备赶路只查回血动作，跳过战后增益光环、键位和冷却");
        sample = sample with { InCombat = true };
        var scoped = await provider.ReadCareForRulesAsync(Scope, [heal], null, deadline.Token);
        var paired = provider.CareFor(await provider.ReadHuntWorldPublicationAsync(deadline.Token));
        Check(paired.Snapshot == scoped && scoped?.HealthSkillReadiness.GetValueOrDefault(spell) == SkillReadiness.Ready,
            "战斗承压判断可用同会话已核实的回血技能");
        await provider.ReadCareForRulesAsync(Scope, [], new() { Enabled = true, BelowHealth = 30 }, deadline.Token);
        Check(provider.CareFor(await provider.ReadHuntWorldPublicationAsync(deadline.Token)).Snapshot is null &&
            reader.RequestedCare.Count == 2, "只查血量不更新技能证据、不查询键位");
    }

    internal static async Task PetLevelLimitAsync()
    {
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, MendPet, BelowPercent: 75);
        var limited = Settings with { PetLevelLimitEnabled = true, PetLevelLimit = 12 };
        var before = CareFrame(true, MendPet);
        var expected = FrameWorld() with { PlayerLevel = 13 };
        var reader = new FakeReader
        {
            World = expected,
            CareInputRead = _ => new(before, true) { RequiredCareActionCount = before.ReadyKeys.Count }
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input, petLevelLimit: 12);
        var session = new DmaHuntSession(provider, input, input);
        await provider.ReadStartupCatalogAsync(default);
        await session.ReadWorldAsync(default);
        foreach (int? level in new int?[] { 12, null })
        {
            reader.World = expected with { PlayerLevel = level };
            Check(!await session.TrySummonPetAsync(expected, "OemPlus", default) &&
                !await session.TryRevivePetAsync(expected, "D0", default) &&
                !await provider.TryCareActionAsync(before, heal, default) && input.Keys.Count == 0,
                "临发时角色等级受限或未核验，不沿用旧等级。");
        }
        reader.World = expected;
        Check(await provider.TryCareActionAsync(before, heal, default), "临发核实 13 级后允许治疗。");
        foreach (var level in new int?[] { null, 11, 12, 13 })
        {
            var game = new Fake { World = FrameWorld() with { PlayerLevel = level }, Care = CareFrame(true, MendPet) };
            var bot = NewBot(game, new Clock(), limited with { Care = new() { Rules = [heal] } });
            await bot.TickAsync(default);
            Check(game.CareActions.Count == (level == 13 ? 1 : 0), $"治疗按角色等级判断 {level}");

            var clock = new Clock();
            game = new Fake { World = FrameWorld() with { PlayerLevel = level } };
            bot = NewBot(game, clock, limited with { HunterEnabled = true });
            await bot.TickAsync(default);
            clock.Advance(2100);
            await bot.TickAsync(default);
            Check(level == 13 ? game.PetSummonKeys.SequenceEqual(["OemPlus", "D0"]) :
                game.PetSummonKeys.Count == 0 && bot.State != HuntState.SummonPet, $"召唤和复活按角色等级判断 {level}");
        }
    }

    internal static async Task MendPetTakesPriorityOverOtherCareAsync()
    {
        var potion = new CareRule(CareSubject.PlayerHealth, CareTiming.Always, CarePotion);
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, MendPet, BelowPercent: 75);
        var game = new Fake { Care = CareFrame(inCombat: true, MendPet) };
        var controller = NewBot(game, new Clock(), Settings with { Care = new() { Rules = [potion, heal] } });

        await controller.TickAsync(default);

        Check(game.CareActions.SequenceEqual([heal]), "低血量的治疗宠物先于列表中的普通维护动作发键。");
    }

    internal static async Task MendPetRetriesMissingChannelAsync()
    {
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, MendPet, BelowPercent: 75, RepeatSeconds: 10);
        var clock = new Clock();
        var game = new Fake { Care = CareFrame(inCombat: true, MendPet) };
        var controller = NewBot(game, clock, Settings with { Care = new() { Rules = [heal] } });

        await controller.TickAsync(default);
        clock.Advance(2500);
        game.Care = game.Care with { GameTick = 2500, Pet = game.Care.Pet! with { Health = new(40, 100) } };
        await controller.TickAsync(default);

        Check(game.CareActions.SequenceEqual([heal, heal]), "未看到治疗引导时，允许在维护规则的重复间隔前进行一次复核后的补按。");
        clock.Advance(2500);
        game.Care = game.Care with { GameTick = 5000 };
        await controller.TickAsync(default);
        Check(game.CareActions.Count == 2, "两次发键都未起引导时应让出施法，避免连续发键。");
    }

    internal static async Task MendPetWaitsForCastingAndChannelEndAsync()
    {
        foreach (var finishes in new[] { true, false })
        {
            var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, MendPet, BelowPercent: 75, RepeatSeconds: 10);
            var log = new InMemoryAppLogger();
            var clock = new Clock();
            var game = FreeGame();
            SetMeleeTestTarget(game, Guid.NewGuid(), new(20, 0, 0));
            var ready = CareFrame(inCombat: true, MendPet);
            game.Care = ready with { Casting = true, CastingSpell = 20900, GameTick = 100 };
            var controller = new HuntController(Settings with { Care = new() { Rules = [heal] } }, game, log, [], [], clock, new FakeHuntNavigation());

            await controller.TickAsync(default);
            Check(controller.State == HuntState.Care && game.Spells.Count == 0 && game.CareActions.Count == 0,
                "低血量时等待已有的瞄准射击，禁止发新攻击。");
            game.Care = ready with
            {
                GameTick = 400, ReadyKeys = ready.ReadyKeys.SetItem(MendPet, null),
                MendPetReadiness = ready.MendPetReadiness.Add(MendPet, SkillReadiness.GlobalCooldown)
            };
            clock.Advance(300);
            await controller.TickAsync(default);
            Check(controller.State == HuntState.Care && game.Spells.Count == 0 && game.CareActions.Count == 0,
                "公共冷却中继续把下一次发键机会留给治疗。");

            clock.Advance(600);
            game.Care = ready with { GameTick = 1000 };
            await controller.TickAsync(default);
            Check(game.CareActions.SequenceEqual([heal]) && game.Spells.Count == 0, "公共冷却结束后先发治疗一次。");
            clock.Advance(500);
            game.Care = ready with
            {
                GameTick = 1500, Casting = true, ChannelSpell = MendPet.ActionId, ChannelTiming = new(1100, 5100),
                Pet = ready.Pet! with { Health = new(80, 100) }
            };
            await controller.TickAsync(default);
            clock.Advance(1000);
            game.Care = game.Care with { GameTick = 2500 };
            await controller.TickAsync(default);
            Check(controller.State == HuntState.Care && game.Spells.Count == 0 && game.Moves.Count == 0 && game.CareActions.Count == 1,
                "宝宝已回血到触发线以上，仍保护完整引导并且不发第二次。");

            clock.Advance(finishes ? 2600 : 300);
            game.Care = ready with { GameTick = finishes ? 5100u : 2800u };
            await controller.TickAsync(default);
            Check(game.Spells.Count > 0 && game.CareActions.Count == 1,
                "结束或中断后交还战斗，已确认启动的治疗仍遵守重复间隔。");
            var waits = log.Entries.Where(entry => entry.EventName == "hunt.care.mend_pet_wait").ToArray();
            Check(waits.Select(entry => entry.Fields["reason"]).SequenceEqual(["Casting", "GlobalCooldown"]) &&
                log.Entries.Any(entry => entry.EventName == "hunt.care.channel_started" && Equals(entry.Fields["channelEndTick"], 5100u)) &&
                log.Entries.Count(entry => entry.EventName == "hunt.care.confirmed" &&
                    Equals(entry.Fields["reason"], "pet_health_increased")) == 1 &&
                log.Entries.Any(entry => entry.EventName == (finishes ? "hunt.care.channel_completed" : "hunt.care.channel_interrupted")),
                "日志区分读条、公共冷却、启动、正常结束及中断。");
        }
    }

    internal static async Task MendPetPreflightOnlyRequiresItsOwnFieldsAsync()
    {
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, MendPet, BelowPercent: 75);
        var before = CareFrame(inCombat: true, MendPet);
        var sample = before with
        {
            Player = before.Player with { Mana = null, Auras = null },
            Pet = before.Pet! with { Health = null, Mana = null, Auras = null },
            ReadyKeys = before.ReadyKeys.Remove(CarePotion).Remove(CareSkill)
        };
        var input = new RecordingInput();
        var log = new InMemoryAppLogger();
        var reader = new FakeReader
        {
            CareRead = () => new(before, true) { RequiredCareActionCount = before.ReadyKeys.Count },
            CareInputRead = action =>
            {
                Check(action == MendPet, "只临发核验选中的治疗动作。");
                return new(sample, false) { RequiredCareActionCount = before.ReadyKeys.Count };
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader, log, input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var expected = await provider.ReadCareAsync(deadline.Token);

        Check(!await provider.TryCareActionAsync(expected, heal, deadline.Token) && input.Keys.Count == 0,
            "本次宝宝血量短读时不能拿旧血量授权发键。");
        Check(log.Entries.Any(entry => entry.EventName == "hunt.care.mend_pet_input_blocked" &&
            Equals(entry.Fields["reason"], "required_fields_unverified")), "临发核验说明阻挡原因。");
        sample = sample with { Pet = sample.Pet! with { Health = before.Pet!.Health } };
        Check(await provider.TryCareActionAsync(expected, heal, deadline.Token) && input.Keys.SequenceEqual(["D4"]),
            "角色蓝量、光环和其他维护键位读不到也不影响治疗发键。");
        sample = sample with { Pet = sample.Pet! with { Id = Guid.NewGuid() } };
        Check(!await provider.TryCareActionAsync(expected, heal, deadline.Token) && input.Keys.Count == 1,
            "临发更换宝宝时拒绝之前的治疗请求。");
    }

    internal static async Task MendPetStopsPatrolBeforeCooldownEndsAsync()
    {
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, MendPet, BelowPercent: 75);
        var clock = new Clock();
        var ready = CareFrame(inCombat: false, MendPet);
        var game = new Fake { Care = ready with { Pet = ready.Pet! with { Health = new(95, 100) } } };
        var controller = new HuntController(Settings with
        {
            Mode = HuntMode.Path, HuntAreas = [new(new(Scope.Map, Point2), 10), new(new(Scope.Map, Point3), 10)],
            Care = new() { Rules = [heal] }
        }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation());
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            Check(await keepMoving(game.World, token), "宝宝血量正常时继续巡逻。");
            clock.Advance(750);
            game.Care = ready with
            {
                ReadyKeys = ready.ReadyKeys.SetItem(MendPet, null),
                MendPetReadiness = ready.MendPetReadiness.Add(MendPet, SkillReadiness.GlobalCooldown)
            };
            Check(!await keepMoving(game.World, token), "巡逻时发现低血就退出走路，在原地等公共冷却。");
            return HuntMove.Interrupted;
        };

        await controller.TickAsync(default);
        await controller.TickAsync(default);
        Check(game.Moves.Count == 1 && game.CareActions.Count == 0 && controller.State == HuntState.Care,
            "停步后公共冷却仍在，本轮不移动也不发技能键。");
        game.Care = ready;
        await controller.TickAsync(default);
        Check(game.Moves.Count == 1 && game.CareActions.SequenceEqual([heal]), "冷却结束后先治疗，再恢复巡逻。");
    }

    internal static void MendPetReadsVerifiedChannelTiming()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.Always, MendPet);
        memory.SetPlayerChannel(MendPet.ActionId, uint.MaxValue - 999, 3000);
        var channeling = memory.ReadCareVitals(new(), heal);
        Check(channeling.Casting && channeling.ChannelSpell == MendPet.ActionId &&
            channeling.ChannelTiming == new CareChannelTiming(uint.MaxValue - 999, 3000),
            "读取本角色治疗引导的开始和结束时间，支持客户端计时回绕。");
        memory.ShortChannelTiming = true;
        var partial = memory.ReadCareVitals(new(), heal);
        Check(partial.Casting && partial.ChannelSpell == MendPet.ActionId && partial.ChannelTiming is null,
            "引导时间短读不伪造成引导已经清零。");
        memory.SetPlayerChannel(0, 0, 0);
        var finished = memory.ReadCareVitals(new(), heal);
        Check(!finished.Casting && finished.ChannelSpell == 0 && finished.ChannelTiming is null,
            "客户端确认引导 ID 清零后才发布空闲。");
    }

    internal static async Task CareRulesUseResourcesAurasAndCombatPhaseAsync()
    {
        foreach (var subject in Enum.GetValues<CareSubject>())
        foreach (var timing in Enum.GetValues<CareTiming>())
        foreach (var combat in new[] { false, true })
        {
            var rule = new CareRule(subject, timing, CareSkill, AuraId: 13163);
            var game = new Fake { Care = CareFrame(combat) };
            var bot = NewBot(game, new Clock(), Settings with { Care = new() { Rules = [rule] } });
            await bot.TickAsync(default);
            var shouldAct = timing == CareTiming.Always || (combat ? timing == CareTiming.InCombat : timing == CareTiming.AfterCombat);
            Check(game.CareActions.Count == (shouldAct ? 1 : 0),
                $"{subject}/{timing}/{combat} 按相应对象的数据及阶段触发维护。");
        }

        var clock = new Clock();
        var potion = new CareRule(CareSubject.PlayerHealth, CareTiming.InCombat, CarePotion);
        var state = new CareRule(CareSubject.PlayerAura, CareTiming.Always, CareSkill, AuraId: 13163);
        var gameWithBuff = new Fake { Care = CareFrame(inCombat: true) };
        gameWithBuff.Care = gameWithBuff.Care with
        {
            Player = gameWithBuff.Care.Player with { Health = new(50, 100), Auras = [state.AuraId] },
            Pet = null
        };
        var controller = NewBot(gameWithBuff, clock, Settings with
        {
            Care = new() { Rules = [potion, state, new(CareSubject.PetHealth, CareTiming.Always, CareSkill)] }
        });
        await controller.TickAsync(default);
        Check(gameWithBuff.CareActions.Count == 0, "等于触发线、已有状态或没有宝宝时不发键。");
        gameWithBuff.Care = gameWithBuff.Care with { Player = gameWithBuff.Care.Player with { Health = new(49, 100) } };
        await controller.TickAsync(default);
        clock.Advance(5000);
        await controller.TickAsync(default);
        Check(controller.TrainingContext().Supplies is {Potions:1,PotionFeedback:0},"unconfirmed potion counted only as request");
        Check(gameWithBuff.CareActions.SequenceEqual([potion]), "使用药水后等待结果，未确认时也遵守间隔。");
        gameWithBuff.Care = gameWithBuff.Care with { Player = gameWithBuff.Care.Player with { Health = new(90, 100), Auras = [] } };
        await controller.TickAsync(default);
        Check(gameWithBuff.CareActions.SequenceEqual([potion, state]), "药水恢复后，缺少的状态交由配置技能补齐。");
    }

    internal static async Task HealthBeforePullRetryAsync()
    {
        var enemy = new NearbyMonster(Guid.NewGuid(), 111, "普通怪", new(6, 0, 0));
        var initial = CareFrame(false);
        var game = new Fake { World = FrameWorld() with { PlayerLevel = 15 }, Care = initial, Monsters = new(Scope, [enemy with { Level = 15 }]) };
        var bot = NewBot(game, new Clock(), Settings with
        {
            Care = new() { Rest = new() { Enabled = true, BelowHealth = 80, BelowPetHealth = 80, BelowMana = 0 } }
        });
        await bot.TickAsync(default);
        Check(bot.IsRecovering && game.Inputs.Count == 0, "低血量时不能直接选怪");
        game.Care = initial with { Player = initial.Player with { Health = null } };
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 0, "血量缺失不能清除等待");
        game.Care = initial with { Player = initial.Player with { Health = new(90, 100) } };
        await bot.TickAsync(default);
        Check(game.Inputs.Count == 0, "角色恢复后仍须等待宝宝");
        game.Care = game.Care with { Pet = initial.Pet! with { Id = Guid.NewGuid(), Health = new(80, 100) } };
        await bot.TickAsync(default);
        Check(!bot.IsRecovering && game.Inputs.Count == 0, "换宠结束等待后，下一轮再判断选怪。");
        await bot.TickAsync(default);
        Check(game.Inputs.Contains(HuntInput.SelectEnemy), "新宝宝正好在触发线，不继承旧宝宝的恢复要求");
    }

    internal static async Task HealthBeforeRevivePullAsync()
    {
        var game = new Fake { World = FrameWorld() with { Life = HuntLife.Dead }, Care = CareFrame(true) };
        var bot = NewBot(game, new Clock(), Settings with
        {
            ReviveRoute = new() { MapId = Scope.Map, Points = [Point1, Point2] },
            Care = new() { Rest = new() { Enabled = true } }
        });
        await bot.TickAsync(default);
        game.World = FrameWorld() with { PlayerLevel = 15 };
        game.Monsters = new(Scope, [FreeMonster("回程怪", 15, 6)]);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Care && !game.Inputs.Contains(HuntInput.SelectEnemy), "复活回程不能绕过低血等待");
        game.Care = game.Care with { Player = game.Care.Player with { Health = new(90, 100) } };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.Inputs.Contains(HuntInput.SelectEnemy), "恢复后允许区域选怪");
    }

    internal static async Task HealthBeforePullAsync()
    {
        var rest = new CareRestSettings { Enabled = true, BelowHealth = 80, BelowPetHealth = 80, BelowMana = 0 };
        var enemy = new NearbyMonster(Guid.NewGuid(), 111, "下一只", new(6, 0, 0));
        foreach (var mode in new[] { HuntMode.Free, HuntMode.Path, Settings.Mode })
        foreach (var pet in new[] { false, true })
        {
            var clock = new Clock();
            var initial = CareFrame(inCombat: true);
            HuntCareSnapshot At(int hp) => initial with
            {
                Player = initial.Player with { Health = new(pet ? 100 : hp, 100) },
                Pet = initial.Pet! with { Health = new(pet ? hp : 100, 100) }
            };
            var game = FreeGame(FreeMonster("雷首翼鹿", 50, 6));
            game.World = game.World with { PlayerLevel = 50, HasActivePet = true };
            game.Care = At(79);
            var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
            {
                HunterEnabled = true, Mode = mode, Care = new() { Rest = rest },
                HuntRoute = new() { MapId = Scope.Map, Points = [Point1, Point2] }
            });
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 0 && !bot.IsRecovering, "残留战斗标志时不能开始恢复，也不能主动选怪");
            game.Care = At(89) with { InCombat = false };
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 0, "越过触发线但未达到恢复线时仍不拉怪");
            game.Care = At(90) with { InCombat = false };
            await bot.TickAsync(default);
            Check(game.Inputs.Contains(HuntInput.SelectEnemy), "达到恢复线后恢复主动选怪");
        }

        var timer = new Clock();
        var low = new Fake { Care = CareFrame(false), Monsters = new(Scope, [enemy]) };
        var controller = NewBot(low, timer, Settings with { Care = new() { Rest = rest } });
        await controller.TickAsync(default);
        timer.Advance(7100);
        await controller.TickAsync(default);
        await controller.TickAsync(default);
        Check(controller.IsRecovering && low.Inputs.Count == 0, "回血停滞时继续等待，不主动拉怪");
        low.World = low.World with { Target = new(enemy.Id, 100, true, false, enemy.Position, Defending: true) };
        low.Combat = Frame(enemy.Id);
        await controller.TickAsync(default);
        Check(low.Spells.Count > 0, "低血等待中仍能反击");
    }

    internal static async Task CareWhileWaitingAsync()
    {
        var food = new CareRule(CareSubject.PlayerHealth, CareTiming.AfterCombat,
            new(CareMethod.Food, Key: "Alt+OemMinus"), BelowPercent: 80, RepeatSeconds: 18);
        var game = new Fake { Care = CareFrame(false) };
        var clock = new Clock();
        var bot = NewBot(game, clock, Settings with
        {
            Care = new() { Rest = new() { Enabled = true, BelowHealth = 80 }, Rules = [food] }
        });
        await bot.TickAsync(default);
        Check(bot.IsRecovering && game.CareActions.Count == 0 && game.Inputs.Count == 0, "无可用按键时原地等待。");
        game.Care = game.Care with { ReadyKeys = game.Care.ReadyKeys.Add(food.Action, food.Action.Key) };
        clock.Advance(1000);
        await bot.TickAsync(default);
        Check(game.CareActions.SequenceEqual([food]), "等待期间食品可用时按脱战规则使用。");
        clock.Advance(1000);
        await bot.TickAsync(default);
        Check(game.CareActions.Count == 1 && game.Inputs.Count == 0, "不重复使用食品，不额外发姿势键。");

        var potion = food with { Action = CarePotion };
        game = new Fake { Care = CareFrame(false) };
        bot = NewBot(game, clock, Settings with
        {
            Care = new() { Rest = new() { Enabled = true, BelowHealth = 80 }, Rules = [potion] }
        });
        await bot.TickAsync(default);
        game.Care = game.Care with { Player = game.Care.Player with { Health = new(50, 100) } };
        clock.Advance(1000);
        await bot.TickAsync(default);
        clock.Advance(16999);
        await bot.TickAsync(default);
        Check(bot.IsRecovering && game.CareActions.SequenceEqual([potion]), "原地等待期间未到间隔不重复用药。");
        clock.Advance(1);
        await bot.TickAsync(default);
        Check(game.CareActions.SequenceEqual([potion, potion]), "间隔满 18 秒仍低于阈值时按规则再次用药。");
    }

    internal static async Task CareRestWaitsForHealthAndManaAndYieldsAsync()
    {
        var rest = new CareRestSettings
        {
            Enabled = true, BelowHealth = 60, BelowMana = 40,
            ResumeHealth = 90, ResumeMana = 85
        };
        var clock = new Clock();
        var game = new Fake { Care = CareFrame(inCombat: false) };
        var bot = NewBot(game, clock, Settings with { Care = new() { Rest = rest } });
        await bot.TickAsync(default);
        Check(bot.IsRecovering && game.Inputs.Count == 0 && game.CareActions.Count == 0 && bot.State == HuntState.Care, "脱战低血蓝时原地等待，不发按键。");
        SetPlayer(90, 84);
        await bot.TickAsync(default);
        Check(bot.IsRecovering, "血量到目标但蓝量没到时继续等待。");
        SetPlayer(90, 85);
        await bot.TickAsync(default);
        Check(!bot.IsRecovering, "血蓝达到各自目标时结束等待。");

        clock.Advance(8000);
        SetPlayer(30, 20);
        await bot.TickAsync(default);
        game.Care = game.Care with { InCombat = true };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(!bot.IsRecovering, "进战立即结束恢复。");

        clock.Advance(8000);
        game.Care = game.Care with { InCombat = false };
        await bot.TickAsync(default);
        clock.Advance(7100);
        await bot.TickAsync(default);
        Check(bot.IsRecovering && game.Inputs.Count == 0, "恢复停滞时仍不能主动拉怪。");
        clock.Advance(45000);
        SetPlayer(80, 85);
        await bot.TickAsync(default);
        Check(bot.IsRecovering && game.Moves.Count == 0, "超过 45 秒仍要原地等到血量恢复线。");
        SetPlayer(90, 85);
        await bot.TickAsync(default);
        Check(!bot.IsRecovering, "达到血量恢复线后结束等待。");

        void SetPlayer(long health, long mana) => game.Care = game.Care with
        {
            Player = game.Care.Player with { Health = new(health, 100), Mana = new(mana, 100) }
        };
    }

    internal static async Task CareRestWaitsForPetHealthAsync()
    {
        foreach (var petOnly in new[] { false, true })
        {
            var rest = ReadPetRest();
            var clock = new Clock();
            var initial = CareFrame(inCombat: false);
            var game = new Fake { Care = initial with { Player = initial.Player with { Health = new(petOnly ? 100 : 40, 100) } } };
            var bot = NewBot(game, clock, Settings with { Care = new() { Rest = rest } });
            await bot.TickAsync(default);
            Check(bot.IsRecovering && bot.State == HuntState.Care,
                "即使角色满血，脱战时宝宝血量低于触发值也要原地等待。");

            clock.Advance(5000);
            game.Care = game.Care with { Pet = initial.Pet! with { Health = new(65, 100) } };
            await bot.TickAsync(default);
            clock.Advance(3000);
            game.Care = game.Care with
            {
                Player = initial.Player with { Health = new(95, 100) },
                Pet = initial.Pet! with { Health = new(81, 100) }
            };
            await bot.TickAsync(default);
            Check(bot.IsRecovering, "角色达标后继续等宝宝，宝宝血量进展续算恢复等待。");

            game.Care = game.Care with { Pet = initial.Pet! with { Health = new(82, 100) } };
            await bot.TickAsync(default);
            Check(!bot.IsRecovering, "宝宝达到自己的恢复线时才结束等待。");
        }
    }

    internal static async Task CareRestSkipsMissingDeadOrReplacedPetsAsync()
    {
        var rest = ReadPetRest() with { BelowHealth = 0 };
        var initial = CareFrame(inCombat: false);
        var pet = initial.Pet!;
        var game = new Fake { Care = initial with { Pet = null } };
        var bot = NewBot(game, new Clock(), Settings with { Care = new() { Rest = rest } });
        await bot.TickAsync(default);
        game.Care = initial with { Pet = pet with { Health = new(0, 100) } };
        await bot.TickAsync(default);
        game.Care = initial with { Pet = pet with { Health = new(55, 100) } };
        await bot.TickAsync(default);
        Check(!bot.IsRecovering, "没有活宝宝或血量正好等于触发线时，不为宝宝等待。");

        game.Care = initial;
        await bot.TickAsync(default);
        Check(bot.IsRecovering, "低血量的当前宝宝触发原地恢复。");
        game.Care = initial with { Pet = pet with { Id = Guid.NewGuid() } };
        await bot.TickAsync(default);
        Check(!bot.IsRecovering, "更换宝宝后结束为原宝宝启动的原地恢复。");

        var hunter = new Fake { Care = initial, World = FrameWorld() with { PlayerLevel = 15, HasActivePet = true } };
        var hunting = NewBot(hunter, new Clock(), Settings with { HunterEnabled = true, Care = new() { Rest = rest } });
        await hunting.TickAsync(default);
        hunter.World = hunter.World with { HasActivePet = false };
        hunter.Care = initial with { Pet = null };
        await hunting.TickAsync(default);
        Check(!hunting.IsRecovering && hunter.PetSummonKeys.Count == 0,
            "猎人的宝宝消失时先结束等待，再进行召唤或复活。");
        await hunting.TickAsync(default);
        Check(hunter.PetSummonKeys.Count == 1, "恢复后继续缺宠流程。");
    }

    private static CareRestSettings ReadPetRest() =>
        System.Text.Json.JsonSerializer.Deserialize<CareRestSettings>(
            """{"Enabled":true,"BelowHealth":60,"ResumeHealth":90,"BelowMana":0,"BelowPetHealth":55,"ResumePetHealth":82}""")!;

    internal static async Task CareRestReadsPetHealthWithoutActionRulesAsync()
    {
        var rest = ReadPetRest() with { BelowHealth = 0 };
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.SetPetCombat(false);
        memory.SetPetHealth(53);
        Check(memory.ReadCareVitals(rest with { Enabled = false }).Pet is null &&
            memory.ReadCareVitals(rest with { BelowPetHealth = 0 }).Pet is null,
            "原地恢复关闭或宝宝触发线为零时，无维护规则就无需采集宝宝数据。");
        var reader = new FakeReader { CareRead = () => new(memory.ReadCareVitals(rest), true) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var snapshot = await provider.ReadCareAsync(default);
        Check(snapshot.Player.Health == new CareResource(100, 100) && snapshot.Pet?.Id == memory.Pet &&
            snapshot.LivePetHealth == new CareResource(53, 100), "只配置原地恢复也要发布本人活宝宝的血量。");

        Check(snapshot.ShouldRest(rest) && input.Keys.Count == 0, "宝宝低血量触发原地等待。");
        memory.SetPetHealth(55);
        Check(!(await provider.ReadCareAsync(default)).ShouldRest(rest), "达到触发线时无需等待。");
        memory.SetPetHealth(53);
        memory.SetOwner(Guid.NewGuid());
        Check((await provider.ReadCareAsync(default)).Pet is null &&
            input.Keys.Count == 0, "不使用其他角色的宝宝血量。");
    }

    internal static async Task CareFoodAndCombatSkillsUseTheRightPhaseAsync()
    {
        var food = new CareRule(CareSubject.PlayerMana, CareTiming.Always, new(CareMethod.Food, Key: "D6"));
        var heal = new CareRule(CareSubject.PetHealth, CareTiming.InCombat, CareSkill);
        var game = new Fake { Care = CareFrame(inCombat: true, food.Action) };
        var controller = NewBot(game, new Clock(), Settings with { Care = new() { Rules = [food, heal] } });
        await controller.TickAsync(default);
        Check(game.CareActions.SequenceEqual([heal]), "全时菜单下的食品在战斗中也不能使用，宝宝维护技能照常发键。");
        game.Care = game.Care with { InCombat = false, Pet = game.Care.Pet! with { Health = new(80, 100) } };
        await controller.TickAsync(default);
        Check(controller.TrainingContext().Supplies is {Food:1,FoodFeedback:0,Potions:0},"food action recorded separately");
        Check(game.CareActions.SequenceEqual([heal, food]) && controller.State == HuntState.Care, "脱战后吃食品并等待恢复。");
        game.Care = game.Care with { Player = game.Care.Player with { Mana = new(85, 100) } };
        await controller.TickAsync(default);
        Check(!controller.IsRecovering, "食物恢复达标后结束等待继续挂机。");
    }

    internal static async Task CareRecoversManaBeforePetReviveAsync()
    {
        var game = new Fake { World = FrameWorld() with { PlayerLevel = 15, PlayerMana = new(150, 500) }, Care = CareFrame(inCombat: false) };
        var clock = new Clock();
        var controller = NewBot(game, clock, Settings with
        {
            HunterEnabled = true,
            Care = new() { Rest = new() { Enabled = true, BelowHealth = 0 } }
        });
        await controller.TickAsync(default);
        clock.Advance(2100);
        await controller.TickAsync(default);
        Check(game.PetSummonKeys.Count == 1 && controller.IsRecovering,
            "召唤超时后设置了原地回蓝，先恢复再按复活键。");

        game.World = game.World with { PlayerMana = new(430, 500) };
        game.Care = game.Care with { Player = game.Care.Player with { Mana = new(86, 100) } };
        await controller.TickAsync(default);
        Check(!controller.IsRecovering && game.PetSummonKeys.Count == 1, "蓝量恢复达标后先结束等待。");
        await controller.TickAsync(default);
        Check(game.PetSummonKeys.Last() == "D0", "恢复后按缓存键复活宝宝。");
    }

    internal static void CareReadsActualHealthAndManaSlots()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var rest = new CareRestSettings { Enabled = true };
        var rule = new CareRule(CareSubject.PetMana, CareTiming.Always, CareSkill);
        memory.SetPetCombat(false);
        var quiet = memory.ReadCareVitals(rest with { Enabled = false });
        Check(!quiet.InCombat && quiet.Pet is null && memory.PetHealthReads == 0,
            "仅判断战斗状态时不读取脱战宠物的血量。");
        memory.SetPetCombat(true);
        memory.SetMana(2, 0, 475);
        memory.SetPetHealth(53);
        memory.SetPetPower(0, 87, 190);
        var snapshot = memory.ReadCareVitals(rest, rule);
        Check(memory.PetHealthReads == 1, "维护只读一次已核实的宝宝血量。");
        Check(snapshot.InCombat && snapshot.Player.Health == new CareResource(100, 100) &&
            snapshot.Player.Mana == new CareResource(0, 475) &&
            snapshot.Pet is { } pet && pet.Id == memory.Pet && pet.Health == new CareResource(53, 100) &&
            pet.Mana == new CareResource(87, 190), "使用玩家法力索引与本人宝宝资源槽，百分比保留最大值。");
        memory.SetPetPower(2, 87, 190);
        Check(memory.ReadCareVitals(rest, rule).Pet!.Mana == default(CareResource),
            "集中值是合法资源类型，但不参与蓝量维护。");
        memory.SetPetHealth(0);
        Check(!memory.ReadCareVitals(rest with { Enabled = false }).InCombat,
            "标记仍在战斗的死亡宠物不能阻止维护。");
        memory.SetPetHealth(53);
        memory.SetPetCombat(false);
        memory.SetMonsterTarget(memory.Pet);
        Check(memory.World().Target.Defending && memory.ReadCareVitals(rest, rule).InCombat,
            "锁定的怪物正在瞄准本人宝宝时，按战斗中执行维护。");
        memory.SetOwner(Guid.NewGuid());
        Check(memory.ReadCareVitals(rest, rule).Pet is null, "其他主人或已消失宝宝的血蓝不进入本账号维护。");
    }

    private sealed partial class FakeReader : IWowCareActionSource
    {
        public IReadOnlyList<CareRule> CareRules { get; init; } = [];
        internal readonly List<CareAction> RequestedCare = [];
        internal CareRule[]? RequestedVitals;
        public SkillObservation<HuntCareSnapshot> ObserveCareForRules(SkillGameSession session, CareRule[] rules,
            CareRestSettings? rest, CancellationToken token)
        {
            RequestedVitals = rules;
            return ObserveCare(session, token);
        }
        public CareActionReadings ReadCareActions(uint now, CareAction[] requestedActions, bool inputOnly, CancellationToken token)
        {
            RequestedCare.AddRange(requestedActions);
            var bindings = ImmutableDictionary<CareAction, ImmutableArray<CareBindingReadings>>.Empty
                .Add(CareSkill, [new(1, 0, "D4", true)])
                .Add(new(CareMethod.Skill, 2061), [new(1, 0, "D4", true)]);
            return new(now, [], false, requestedActions, bindings);
        }
    }

    internal static async Task CareReadsOnlyTriggeredActionsAsync()
    {
        var heal = new CareRule(CareSubject.PlayerHealth, CareTiming.Always, CareSkill, BelowPercent: 50);
        var potion = new CareRule(CareSubject.PlayerHealth, CareTiming.Always, CarePotion, BelowPercent: 20);
        var low = CareFrame(false) with { ReadyKeys = ImmutableDictionary<CareAction, string?>.Empty };
        var sample = low with { Player = low.Player with { Health = new(95, 100) } };
        var reader = new FakeReader { CareRules = [heal, potion], CareRead = () => new(sample, true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(3000);
        await provider.ReadCareAsync(deadline.Token);
        Check(reader.RequestedCare.Count == 0, "满血不查维护键位或冷却");
        sample = low;
        var ready = await provider.ReadCareAsync(deadline.Token);
        Check(reader.RequestedCare.SequenceEqual([CareSkill]) && ready.ReadyKey(heal) == "D4" && !ready.CanActivate(potion),
            "只核实达到阈值的动作");
        sample = low with { Casting = true };
        await provider.ReadCareAsync(deadline.Token);
        Check(reader.RequestedCare.Count == 1, "施法中不查无关维护动作");
    }

    internal static async Task CareWithPendingSkillKeyAsync()
    {
        var pending = new CareAction(CareMethod.Skill, 136);
        var pendingRule = new CareRule(CareSubject.PlayerHealth, CareTiming.Always, pending);
        var readyRule = pendingRule with { Action = CareSkill };
        var vitals = CareFrame(inCombat: false);
        var bindings = ImmutableDictionary<CareAction, ImmutableArray<CareBindingReadings>>.Empty
            .Add(CareSkill, [new(1, 0, "D4", true)])
            .Add(pending, [new(1, 0, null, false)]);
        var reader = new FakeReader
        {
            CareRead = () => new(vitals, true)
            {
                RequiredCareActionCount = 2,
                CareActions = new(10, [], false, [pending, CareSkill], bindings)
            }
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var snapshot = await provider.ReadCareAsync(deadline.Token);
        Check(!snapshot.CanActivate(pendingRule) && !await provider.TryCareActionAsync(snapshot, pendingRule, deadline.Token),
            "未核实的技能键位不能发键。");
        Check(await provider.TryCareActionAsync(snapshot, readyRule, deadline.Token) &&
            input.Keys.SequenceEqual(["D4"]), "其他技能能使用当前已核实的数据。");

        bindings = bindings.SetItem(pending, [new(1, 0, "D8", true)]);
        snapshot = await provider.ReadCareAsync(deadline.Token);
        Check(await provider.TryCareActionAsync(snapshot, pendingRule, deadline.Token) &&
            input.Keys.SequenceEqual(["D4", "D8"]), "自动使用随后核实的实际键位。");
    }

    internal static async Task CareSnapshotFaultsAndDispatchAsync()
    {
        var rule = new CareRule(CareSubject.PetMana, CareTiming.InCombat, CareSkill);
        var original = CareFrame(inCombat: true);
        var current = original with { Player = original.Player with { Mana = null } };
        var reads = 0;
        var reader = new FakeReader
        {
            CareRead = () =>
            {
                reads++;
                return new(reads == 1 ? current : reads == 2 ? original : current,
                    reads == 2 || WowSkillSnapshotProvider.HasCareVitals(current) && current.ReadyKeys.Count == 2)
                    { RequiredCareActionCount = 2 };
            }
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Check(await provider.ReadCareAsync(deadline.Token) == original && reads == 2, "冷启动等待首个完整维护快照。");
        current = original with
        {
            Player = original.Player with { Health = new(21, 100), Mana = null },
            Pet = original.Pet! with { Mana = new(0, 100), Auras = null },
            ReadyKeys = original.ReadyKeys.Remove(CareSkill)
        };
        var published = await provider.ReadCareAsync(deadline.Token);
        Check(published.Player.Health == new CareResource(21, 100) && published.Player.Mana == original.Player.Mana &&
            published.Pet!.Mana == new CareResource(0, 100) && published.Pet.Auras == original.Pet!.Auras &&
            published.ReadyKeys[CareSkill] == "D4", "短读更新有效字段，保留同会话与同宠物的旧值，合法零值仍更新。");
        Check(!await provider.TryCareActionAsync(published, rule, deadline.Token) && input.Keys.Count == 0,
            "发键时缺少本轮键位确认不得用旧键发出。");

        current = original with { Pet = original.Pet with { Id = Guid.NewGuid(), Mana = new(1, 100) } };
        Check(!await provider.TryCareActionAsync(published, rule, deadline.Token), "临发切换宝宝隔离原请求。");
        current = original with { Pet = original.Pet with { Mana = default(CareResource) } };
        Check(!await provider.TryCareActionAsync(published, rule, deadline.Token), "无蓝量资源的宝宝不会误触发蓝量维护。");
        current = original;
        Check(await provider.TryCareActionAsync(published, rule, deadline.Token) && input.Keys.SequenceEqual(["D4"]),
            "同一宝宝、资源低于阈值且当前已确认的按键可以执行。");

        reader.Fail = true;
        Check(await provider.ReadCareAsync(deadline.Token) == original, "整份短读保留同会话已发布快照。");
        reader.Fail = false;
        var next = Scope with { Player = Guid.NewGuid() };
        reader.Scope = next;
        current = original with { Session = next, Player = original.Player with { Id = next.Player }, Pet = null };
        Check((await provider.ReadCareAsync(deadline.Token)).Pet is null &&
            !await provider.TryCareActionAsync(published, rule, deadline.Token), "换角色并确认无宠物时不继承旧数据或输入。");
    }

    internal static void CareAuraRowsReadActiveAndExpired()
    {
        const ulong unit = 0x10000, rowsAddress = 0x20000, slotsAddress = 0x30100;
        var header = new byte[12];
        var rows = new byte[0x128 * 4];
        var normalSlots = new byte[132];
        var alternateSlots = new byte[132];
        var indirect = new byte[4 * 8];
        Array.Fill(normalSlots, (byte)0xFF, 0, 128);
        Array.Fill(indirect, (byte)0xFF);
        WriteUInt64LittleEndian(header, rowsAddress);
        WriteUInt32LittleEndian(header.AsSpan(8), 4);
        WriteUInt32LittleEndian(normalSlots, 0);
        WriteUInt32LittleEndian(normalSlots.AsSpan(8), 1);
        WriteUInt64LittleEndian(alternateSlots.AsSpan(8), slotsAddress);
        WriteUInt32LittleEndian(alternateSlots.AsSpan(128), uint.MaxValue);
        WriteUInt32LittleEndian(indirect, 2);
        SetAura(0, 10, 0, 0);
        SetAura(1, 20, 100, 25);
        SetAura(2, 30, 100, 80);
        SetAura(3, 40, 100, 80);
        WriteUInt16LittleEndian(rows.AsSpan(2*0x128+0x100),0x10);
        var effects=new List<CombatAura>();
        var rowReads = 0;
        byte[] CountedRead(ulong address, int size)
        {
            if (address >= rowsAddress && address < rowsAddress + (ulong)rows.Length) rowReads++;
            return Read(address, size);
        }
        var helpful = WowCareAuras.Read(unit,40,CountedRead,true,effects);
        Check(rowReads == 1 && helpful.SetEquals([10u]) && effects.Contains(new(30,true,40)),
            "盗贼同帧增益和学习共读一份光环，保留减益详情。");
        effects.Clear();
        WowCareAuras.Read(unit,40,Read,false,effects);
        Check(effects.Count==2 && effects.Contains(new(10,false,null)) && effects.Contains(new(30,true,40)),
            "training aura duration and harmful flag");
        Check(WowCareAuras.Read(unit,40,Read,true).SetEquals([10u]),"helpful only");
        Check(WowCareAuras.Read(unit, 40, Read).SetEquals([10u, 30u]), "读取两个光环槽组，跳过过期与未分配槽位记录。");
        Check(WowCareAuras.Read(unit, uint.MaxValue - 3, Read).Contains(20u), "客户端毫秒时钟回绕时仍识别有效光环。");
        Array.Resize(ref rows, 129 * 0x128);
        Array.Resize(ref indirect, 129 * 8);
        Array.Fill(indirect, (byte)0xFF, 4 * 8, 125 * 8);
        WriteUInt32LittleEndian(header.AsSpan(8), 129);
        effects.Clear();
        var large = WowCareAuras.Read(unit, 40, Read, true, effects, out var available);
        Check(large.SetEquals([10u]) && !available && effects.Count == 0,
            "大表仍核实必要增益，学习详情保持未知。");
        Array.Fill(normalSlots, (byte)0xFF, 0, 128);
        WriteUInt32LittleEndian(indirect, 128);
        SetAura(128, 50, 0, 0);
        var last = rowsAddress + 128 * 0x128 + 0xE8;
        byte[] SparseRead(ulong address, int size)
        {
            if (address >= rowsAddress && address < slotsAddress)
                Check(address == last && size == 20, "只读取已分配光环的技能和时间字段。");
            return Read(address, size);
        }
        Check(WowCareAuras.Read(unit, 40, SparseRead).SetEquals([50u]), "间接槽引用末行。");
        WriteUInt32LittleEndian(indirect, uint.MaxValue);
        rowReads = 0;
        Check(WowCareAuras.Read(unit, 40, CountedRead).IsEmpty && rowReads == 0, "没有分配槽时跳过整个记录池。");
        WriteUInt32LittleEndian(indirect, 128);
        var rejected = false;
        try
        {
            WowCareAuras.Read(unit, 40, (address, size) =>
            {
                if (address == last) WriteUInt32LittleEndian(indirect, 0);
                return Read(address, size);
            });
        }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected, "采集期间间接槽变化必须拒绝本帧。");
        WriteUInt32LittleEndian(header.AsSpan(8), 0);
        Check(WowCareAuras.Read(unit, 40, Read).Count == 0, "确认的空光环列表合法。");

        byte[] Read(ulong address, int count) => address switch
        {
            unit + 0x5F0 => header,
            unit + 0x1888 => normalSlots,
            unit + 0x1910 => alternateSlots,
            slotsAddress => indirect,
            _ => rows.AsSpan(checked((int)(address - rowsAddress)), count).ToArray()
        };
        void SetAura(int index, uint id, uint duration, uint expires)
        {
            var row = rows.AsSpan(index * 0x128);
            WriteUInt32LittleEndian(row[0xE8..], id);
            WriteUInt32LittleEndian(row[0xF4..], duration);
            WriteUInt32LittleEndian(row[0xF8..], expires);
        }
    }

    private static HuntCareSnapshot CareFrame(bool inCombat, CareAction? extra = null)
    {
        var keys = ImmutableDictionary<CareAction, string?>.Empty.Add(CareSkill, "D4").Add(CarePotion, "D5");
        if (extra is not null) keys = keys.Add(extra, extra.Key);
        return new(Scope, HuntLife.Alive, inCombat, false, new(Scope.Player, new(39, 100), new(35, 100), []),
            new(Guid.NewGuid(), new(30, 100), new(20, 100), []), keys);
    }
}
