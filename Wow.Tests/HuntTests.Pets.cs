using System.Collections.Immutable;
using System.Reflection;
using Wow.Application.Hunting;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task HunterUsesReadySkillAtCloseRangeAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var (game, bot) = await LockHunterTargetAsync(mode, distance: 6);
            game.Combat = Frame(game.World.Target.Id);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.SequenceEqual([Opening.SpellId]) &&
                game.Moves.Count == 0 && game.World.Position.Point == Start,
                $"{mode} 近距离确认技能可用后原地施放。");
        }
    }

    internal static async Task HunterApproachesToActualSkillRangeAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var (game, bot) = await LockHunterTargetAsync(mode, distance: 10);
            var ready = Frame(game.World.Target.Id);
            game.Combat = ready with { Keys = ImmutableDictionary<uint, string?>.Empty, ApproachRange = 5 };
            var inRange = new HuntRoutePoint(6, 0, 0);
            game.OnMove = () =>
            {
                game.World = game.World with { Position = Position(inRange) };
                game.Combat = ready;
            };
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.World.Position.Point == inRange && game.Spells.Count == 0,
                $"{mode} 按实际短射程接近，技能可用时停止走路。");
            await bot.TickAsync(default);
            Check(game.Moves.Count == 1 && game.Spells.SequenceEqual([Opening.SpellId]),
                $"{mode} 停在技能范围后施放。");
        }
    }

    private static async Task<(Fake Game, HuntController Bot)> LockHunterTargetAsync(HuntMode mode, decimal distance)
    {
        var enemy = FreeMonster("测试猎人技能距离", 15, distance);
        var game = FreeGame(enemy);
        game.World = game.World with { HasActivePet = true };
        var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with { Mode = mode, HunterEnabled = true });
        await bot.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]), "测试先锁定怪物。");
        game.World = game.World with { Target = new(enemy.Id, 100, true, false, enemy.Position, enemy.Level) };
        return (game, bot);
    }

    internal static async Task HunterFightsWithActivePetAsync()
    {
        Check(typeof(IHuntSession).GetMethod("TryPetAttackAsync") is null, "不再提供宠物攻击发键入口。");
        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var (game, bot) = await LockHunterTargetAsync(mode, 13);
            game.Combat = Frame(game.World.Target.Id);
            await bot.TickAsync(default);
            await bot.TickAsync(default);
            Check(game.Spells.Count > 0, $"{mode} 已有宠物时角色正常输出。");
        }

        var enemy = FreeMonster("普通打怪", 15, 8);
        var disabled = FreeGame(enemy);
        disabled.World = disabled.World with { HasActivePet = true };
        var disabledBot = NewBot(disabled, new Clock(), Settings);
        await disabledBot.TickAsync(default);
        disabled.World = disabled.World with { Target = new(enemy.Id, 100, true, false, enemy.Position, enemy.Level) };
        disabled.Combat = Frame(enemy.Id);
        await disabledBot.TickAsync(default);
        Check(disabled.Spells.Count == 1, "关闭猎人时正常输出。");
    }

    internal static async Task HunterPetRecoveryUnlocksAtLevelTenAsync()
    {
        var enemy = FreeMonster("附近怪物", 9, 8);
        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var clock = new Clock();
            var game = FreeGame(enemy);
            game.World = game.World with { PlayerLevel = 9 };
            var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = mode, HunterEnabled = true });

            await bot.TickAsync(default);
            clock.Advance(2100);
            await bot.TickAsync(default);
            Check(game.PetSummonKeys.Count == 0 && game.Inputs.Contains(HuntInput.SelectEnemy),
                $"{mode} 的 9 级猎人缺宠时继续选怪，不召唤或复活宠物。");

            game.World = game.World with { PlayerLevel = 10 };
            await bot.TickAsync(default);
            Check(bot.State == HuntState.SummonPet && game.PetSummonKeys.SequenceEqual(["OemPlus"]),
                $"{mode} 升到 10 级后，同一挂机流程可立即召唤宠物。");

            game.World = game.World with { PlayerLevel = 9 };
            await bot.TickAsync(default);
            Check(bot.State != HuntState.SummonPet && game.PetSummonKeys.Count == 1,
                $"{mode} 复核到 9 级时，立即结束已开始的等宠状态。");
        }
    }

    internal static async Task HunterPetRecoveryDispatchRechecksLevelAsync()
    {
        var expected = FrameWorld() with { PlayerLevel = 10 };
        var reader = new FakeReader { World = expected };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        await provider.ReadStartupCatalogAsync(default);
        var game = new DmaHuntSession(provider, input, input);
        foreach (int? level in new int?[] { 9, null })
        {
            reader.World = expected;
            reader.WorldComplete = true;
            Check((await game.ReadWorldAsync(default)).PlayerLevel == 10, "先发布已确认的 10 级快照。");
            reader.World = expected with { PlayerLevel = level };
            reader.WorldComplete = level is not null;
            Check(!await game.TrySummonPetAsync(expected, "OemPlus", default) &&
                !await game.TryRevivePetAsync(expected, "D0", default) && input.Keys.Count == 0,
                $"本轮等级为 {level?.ToString() ?? "未知"} 时不使用之前的 10 级快照发宠物键。");
        }

        reader.World = expected;
        reader.WorldComplete = true;
        Check(await game.TrySummonPetAsync(expected, "OemPlus", default) &&
            await game.TryRevivePetAsync(expected, "D0", default) && input.Keys.SequenceEqual(["OemPlus", "D0"]),
            "当前等级确认达到 10 级后，召唤和复活入口都能发键。");
    }

    internal static async Task HunterSummonsPetInEveryModeAsync()
    {
        var enemy = FreeMonster("可选怪", 15, 8);
        var disabled = FreeGame(enemy);
        await NewBot(disabled, new Clock(), Settings).TickAsync(default);
        Check(disabled.PetSummonKeys.Count == 0 && disabled.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            "未勾猎人时直接走原选怪流程。");

        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var clock = new Clock();
            var game = FreeGame(enemy);
            game.World = game.World with { PetKeys = new("Ctrl+D6", "D0") };
            var bot = new HuntController(Settings with { Mode = mode, HunterEnabled = true },
                game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation());

            await bot.TickAsync(default);
            clock.Advance(1000);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.SummonPet && game.PetSummonKeys.SequenceEqual(["Ctrl+D6"]) &&
                game.Inputs.Count == 0 && game.Moves.Count == 0, $"{mode} 缺宠时按启动映射发一次键并等宠物出现。");

            game.World = game.World with { HasActivePet = true };
            await bot.TickAsync(default);
            Check(game.PetSummonKeys.Count == 1 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                $"{mode} 在场宠物得到确认后继续选怪。");
        }
    }

    internal static async Task HunterSummonWaitAndRecoveryAsync()
    {
        var clock = new Clock();
        var game = new Fake { World = FrameWorld() with { PlayerLevel = 15, PlayerCastingOrChanneling = true } };
        var bot = NewBot(game, clock, Settings with { HunterEnabled = true, ReturnHomeWhenIdle = true });
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.Count == 0, "角色读条中不抢发召唤。");

        game.World = game.World with { PlayerCastingOrChanneling = false };
        await bot.TickAsync(default);
        clock.Advance(2100);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus", "D0"]) && bot.State == HuntState.SummonPet,
            "召唤未出现宠物时，只发一次缓存的复活键。");
        clock.Advance(11_999);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.Count == 2 && bot.State == HuntState.SummonPet, "复活等待期保留当前请求。");
        clock.Advance(1);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.Count == 2 && bot.State == HuntState.Acquire, "复活未确认且空闲时结束等待。");
        clock.Advance(4999);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.Count == 2, "复活未成功时按既有间隔重试。");
        clock.Advance(1);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus", "D0", "OemPlus"]), "重试从召唤重新开始。");

        game.World = game.World with { Life = HuntLife.Dead };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReleaseSpirit && game.PetSummonKeys.Count == 3 && game.Releases == 1,
            "角色死亡打断召唤等待，释放输入并进入恢复。");
        game.World = game.World with { Life = HuntLife.Ghost };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReachCorpse && game.PetSummonKeys.Count == 3, "鬼魂跑尸时不召唤。");
        game.World = game.World with { Life = HuntLife.Alive };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.SummonPet && game.PetSummonKeys.SequenceEqual(["OemPlus", "D0", "OemPlus", "OemPlus"]),
            "确认角色复活并仍缺宠时重新召唤。");
        clock.Advance(2000);
        await bot.TickAsync(default);
        game.World = FrameWorld() with { Session = Scope with { Player = Guid.NewGuid() }, PlayerLevel = 15 };
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.TakeLast(2).SequenceEqual(["D0", "OemPlus"]),
            "复活等待期间换角色，由新角色重新召唤。");
    }

    internal static async Task HunterWaitsForLongPetReviveAsync()
    {
        var enemy = FreeMonster("战斗目标", 15, 6);
        var game = FreeGame(enemy);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, HunterEnabled = true });
        game.World = game.World with { HasActivePet = true };
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(enemy.Id, 100, true, false, enemy.Position, enemy.Level) };
        game.Combat = Frame(enemy.Id);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && game.Spells.Count == 1, "先确认角色正在攻击同一目标。");

        game.World = game.World with { HasActivePet = false };
        await bot.TickAsync(default);
        game.World = game.World with { PlayerCastingOrChanneling = true };
        clock.Advance(2100);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus"]), "召唤等待已过但仍有读条时，继续等原读条结束。");

        game.World = game.World with { PlayerCastingOrChanneling = false };
        await bot.TickAsync(default);
        game.World = game.World with { PlayerCastingOrChanneling = true };
        clock.Advance(10_000);
        await bot.TickAsync(default);
        clock.Advance(2500);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus", "D0"]) && game.Spells.Count == 1 && game.Moves.Count == 0 &&
            bot.State == HuntState.SummonPet, "复活读条期间停步且不重复按键，读条超过预计时长也继续等。");

        game.World = game.World with { HasActivePet = true, PlayerCastingOrChanneling = false };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && game.PetSummonKeys.Count == 2 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
            "快照确认宠物出现后继续原来的战斗。");
    }

    internal static async Task HunterWaitsForReviveManaAsync()
    {
        var clock = new Clock();
        var game = FreeGame(FreeMonster("附近怪物", 15, 8));
        game.World = game.World with { PlayerMana = null };
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, HunterEnabled = true });
        await bot.TickAsync(default);
        clock.Advance(2000);
        foreach (var mana in new CareResource?[] { null, new(0, 600), new(479, 600), new(479, 600) })
        {
            game.World = game.World with { PlayerMana = mana };
            await bot.TickAsync(default);
            clock.Advance(1000);
        }
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus"]) && game.Inputs.Contains(HuntInput.SelectEnemy),
            "蓝量未知或不足时只执行过初次召唤，期间允许选怪。");

        game.World = game.World with { PlayerMana = new(480, 600) };
        game.OnRevive = () => game.World = game.World with { PlayerMana = new(479, 600) };
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus"]), "发键复核时蓝量掉下去，延后复活。");

        game.OnRevive = null;
        game.World = game.World with { PlayerMana = new(480, 600) };
        clock.Advance(500);
        await bot.TickAsync(default);
        game.World = game.World with { PlayerMana = new(0, 600), PlayerCastingOrChanneling = true };
        clock.Advance(10_000);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus", "D0"]), "恰好达到 80% 放行一次，耗蓝开始读条后继续等。");
        game.World = game.World with { HasActivePet = true, PlayerCastingOrChanneling = false };
        await bot.TickAsync(default);
        Check(game.Inputs.Contains(HuntInput.SelectEnemy), "确认宠物出现后继续挂机，即使蓝量已经耗尽。");
    }

    internal static async Task PetStartupBindingsAsync()
    {
        var reader = new FakeReader { World = FrameWorld() with { PlayerLevel = 15 } };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);
        await provider.ReadStartupCatalogAsync(default);
        var frame = await game.ReadWorldAsync(default);
        Check(!await game.TrySummonPetAsync(frame, "D8", default) && input.Keys.Count == 0,
            "旧配置不得覆盖启动快照中的召唤键。");
        reader.Startup = new(new(1, [], [
            new(1, false, SkillBarActionKind.Spell, 883, []),
            new(2, false, SkillBarActionKind.Spell, 883, ["Ctrl+D6"]),
            new(3, false, SkillBarActionKind.Spell, 982, ["Ctrl+D9"])]), true);
        for (var i = 0; i < 3; i++)
        {
            Check(await game.TrySummonPetAsync(frame, "OemPlus", default) &&
                await game.TryRevivePetAsync(frame, "D0", default), "连续召唤和复活使用启动缓存。");
        }
        Check(reader.StartupReads == 1 && input.Keys.Count == 6, "发键和重试不回读快捷栏。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = frame with { Session = reader.Scope };
        var next = await game.ReadWorldAsync(default);
        Check(next.PetKeys == default && !await game.TrySummonPetAsync(frame, "OemPlus", default),
            "切换会话后不沿用旧键位。");
        await provider.ReadStartupCatalogAsync(default);
        next = await game.ReadWorldAsync(default);
        Check(next.PetKeys == new PetRecoveryKeys("Ctrl+D6", "Ctrl+D9") &&
            await game.TrySummonPetAsync(next, "Ctrl+D6", default) && await game.TryRevivePetAsync(next, "Ctrl+D9", default) &&
            input.Keys.TakeLast(2).SequenceEqual(["Ctrl+D6", "Ctrl+D9"]) && reader.StartupReads == 2,
            "新会话按玩家技能 ID 选择首个有绑定的槽位。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = frame with { Session = reader.Scope };
        reader.Startup = new(new(1, [], [
            new(1, true, SkillBarActionKind.Spell, 883, ["D1"]),
            new(2, false, SkillBarActionKind.Item, 982, ["D2"]),
            new(3, false, SkillBarActionKind.Spell, 982, [])]), true);
        await provider.ReadStartupCatalogAsync(default);
        next = await game.ReadWorldAsync(default);
        Check(next.PetKeys == default && reader.StartupReads == 3 && input.Keys.Count == 8,
            "宠物栏、同 ID 物品和未绑定技能都不能用作宠物恢复键。");
    }

    internal static async Task PetStartupRetryAsync()
    {
        var reader = new FakeReader { UsesPetBindings = true, World = FrameWorld() with { PlayerLevel = 15 } };
        var partial = new SkillObservation<SkillCatalog>(new(1, [], [
            new(1, false, SkillBarActionKind.Spell, 883, ["D7"]),
            new(2, false, SkillBarActionKind.Spell, 982, [])]), false) { UnobservedSkillKeys = [(2, false)] };
        reader.FirstStartup = partial;
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await provider.ReadStartupCatalogAsync(deadline.Token);
        var frame = await provider.ReadWorldAsync(deadline.Token);
        Check(reader.StartupReads == 2 && frame.PetKeys == new PetRecoveryKeys("D7", "D0"),
            "仅补齐未核实的复活键，保留已确认的召唤键。");

        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = reader.World with { Session = reader.Scope };
        reader.Startup = partial;
        for (var i = 0; i < 5; i++)
            frame = await provider.ReadWorldAsync(deadline.Token);
        Check(reader.StartupReads == 4 && frame.PetKeys == new PetRecoveryKeys("D7", null),
            "换会话后仅初始化和补读一次，持续短读不循环回查或沿用旧复活键。");

        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = reader.World with { Session = reader.Scope };
        reader.UsesPetBindings = false;
        frame = await provider.ReadWorldAsync(deadline.Token);
        Check(reader.StartupReads == 4 && frame.PetKeys == default, "非猎人的普通挂机读取不初始化宠物键位。");
    }

    internal static async Task PetMissingBindingsAsync()
    {
        var game = FreeGame(FreeMonster("附近怪物", 15, 8));
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, HunterEnabled = true });
        game.World = game.World with { PetKeys = new("D7", null) };
        await bot.TickAsync(default);
        clock.Advance(2100);
        await bot.TickAsync(default);
        Check(bot.State != HuntState.SummonPet && game.PetSummonKeys.SequenceEqual(["D7"]),
            "缺复活键时退出召唤等待，不能盲按。");
        game.World = game.World with { PetKeys = new(null, "D9") };
        clock.Advance(6000);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.Count == 1 && game.Inputs.Contains(HuntInput.SelectEnemy),
            "未绑定召唤键时继续选怪，不直接发复活键。");
    }

    internal static async Task HunterUsesCachedPetReviveKeyAsync()
    {
        var clock = new Clock();
        var game = FreeGame(FreeMonster("附近怪物", 15, 8));
        game.World = game.World with { PlayerMana = new(479, 600), PetKeys = new("OemPlus", "Ctrl+D9") };
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
        {
            Mode = HuntMode.Free, AutoHuntEnabled = true, HunterEnabled = true
        });
        await bot.TickAsync(default);
        clock.Advance(2000);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus"]), "识别复活键后仍先召唤，达到复活蓝量前不发复活键。");

        game.World = game.World with { PlayerMana = new(480, 600) };
        clock.Advance(500);
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus", "Ctrl+D9"]), "进入复活时使用缓存的快捷键，并且只发一次。");
    }

    internal static async Task HunterReviveDispatchRechecksManaAsync()
    {
        const string reviveKey = "D0";
        var expected = FrameWorld() with { PlayerMana = new(480, 600), PlayerLevel = 15 };
        var reader = new FakeReader { World = expected };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        await provider.ReadStartupCatalogAsync(default);
        var game = new DmaHuntSession(provider, input, input);
        Check((await game.ReadWorldAsync(default)).PlayerMana == new CareResource(480, 600), "同时发布当前和最大蓝量。");
        reader.World = expected with { PlayerMana = null };
        Check((await game.ReadWorldAsync(default)).PlayerMana == expected.PlayerMana &&
            !await game.TryRevivePetAsync(expected, reviveKey, default) && input.Keys.Count == 0,
            "蓝量短读维持正式快照，发复活键必须本轮读到蓝量。");

        reader.World = expected;
        reader.PoseRead = () => new(new(Scope, new(Position(Start), new(input.CameraButtons.Count == 0 ? 90 : 0, 10, Now), false)), true);
        input.OnRightUp = () => reader.World = expected with { PlayerMana = new(479, 600) };
        Check(await game.FaceAsync(expected, new(20, 0, 0), (_, _) => Task.FromResult(true), default) == HuntMove.Arrived,
            "转向完成时松开视角右键。");
        Check(!await game.TryRevivePetAsync(expected, reviveKey, default) && input.Keys.Count == 0 &&
            (await game.ReadWorldAsync(default)).PlayerMana == new CareResource(479, 600),
            "松开视角右键后复核到 479/600，立即发布新蓝量并拦截。");
        input.OnRightUp = null;

        reader.World = expected;
        Check(await game.TryRevivePetAsync(expected, reviveKey, default) && input.Keys.SequenceEqual([reviveKey]),
            "蓝量恢复到 80% 后按缓存的复活键。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = expected with { Session = reader.Scope, PlayerMana = null };
        Check((await game.ReadWorldAsync(default)).PlayerMana is null && !await game.TryRevivePetAsync(expected, reviveKey, default) &&
            input.Keys.Count == 1, "换角色后不沿用旧角色的蓝量。");
    }

    internal static async Task HunterReviveUsesManaPercentageAsync()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.SetPetCount(0);
        memory.SetPlayerLevel(10);
        memory.SetMana(2, 480, 600);
        var reader = new FakeReader { WorldRead = () => memory.ObserveWorld(checkPetSummon: true) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        await provider.ReadStartupCatalogAsync(default);
        var game = new DmaHuntSession(provider, input, input);
        var expected = await game.ReadWorldAsync(default);
        Check(expected.CanRevivePet, "480/600 恰好达到 80%。");

        memory.SetMana(2, 480, 601);
        Check(!await game.TryRevivePetAsync(expected, "D0", default) && input.Keys.Count == 0,
            "发键前当前蓝量相同，但最大蓝量升到 601，480/601 不足 80%。");

        memory.SetMana(2, 319, 400);
        Check(!(await game.ReadWorldAsync(default)).CanRevivePet, "319/400 低于 80%。");
        memory.SetMana(2, 320, 400);
        var recovered = await game.ReadWorldAsync(default);
        Check(await game.TryRevivePetAsync(recovered, "D0", default) && input.Keys.SequenceEqual(["D0"]),
            "320/400 恰好达到 80%，允许按复活键。");
    }

    internal static async Task HunterSummonDispatchAsync()
    {
        var expected = FrameWorld() with { PlayerLevel = 15 };
        var input = new RecordingInput();
        var reader = new FakeReader { World = expected };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        await provider.ReadStartupCatalogAsync(default);
        var game = new DmaHuntSession(provider, input, input);

        Check(await game.TrySummonPetAsync(expected, "OemPlus", default) && input.Keys.SequenceEqual(["OemPlus"]),
            "真实输入入口使用启动映射的等号键。");
        reader.World = expected with { HasActivePet = true };
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default), "发键前宠物已在场时拦截。");
        reader.World = expected with { PlayerCastingOrChanneling = true };
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default), "发键前角色开始读条时拦截。");
        reader.World = expected with { Life = HuntLife.Ghost };
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default), "发键前角色死亡时拦截。");
        reader.World = expected;
        reader.PoseRead = () => new(new(Scope, new(Position(Start), new(input.CameraButtons.Count == 0 ? 90 : 0, 10, Now), false)), true);
        input.OnRightUp = () => reader.World = expected with { HasActivePet = true };
        Check(await game.FaceAsync(expected, new(20, 0, 0), (_, _) => Task.FromResult(true), default) == HuntMove.Arrived,
            "转向完成时松开视角右键。");
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default) && input.CameraButtons.SequenceEqual(["down", "up"]),
            "松开视角右键期间宠物出现时不再按召唤键。");
        input.OnRightUp = null;
        reader.World = expected;
        await game.ReadWorldAsync(default);
        reader.Fail = true;
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default), "DMA 短读时不能用旧的缺宠状态发键。");
        reader.Fail = false;
        input.FailKeyPress = true;
        Check(await game.TryRevivePetAsync(expected, "D0", default) && input.Keys.SequenceEqual(["OemPlus", "D0"]),
            "同一缺宠复核允许缓存的复活键，设备未确认时也按已提交等待快照。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = expected with { Session = reader.Scope };
        Check(!await game.TryRevivePetAsync(expected, "D0", default) && input.Keys.Count == 2,
            "切换角色后不执行上个角色的召唤请求。");
    }

    internal static async Task AssistsLocalPetInEveryModeAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var pet = Guid.NewGuid();
            var enemy = FreeMonster("宝宝正在打", 15, 12) with { Tapped = true, Target = pet };
            var danger = FreeMonster("攻击宝宝", 15, 8, aggressive: true) with { Tapped = true, Target = pet };
            var other = FreeMonster("他人宝宝正在打", 15, 2) with { Tapped = true, Target = Guid.NewGuid() };
            var normal = FreeMonster("普通主动怪", 15, 3, aggressive: true);
            var game = FreeGame(other, normal, danger, enemy);
            game.World = game.World with { LocalPets = [new(pet, enemy.Id)] };
            var clock = new Clock();
            var bot = new HuntController(Settings with { Mode = mode, PathRadius = 45, PreferAggressiveMonster = true },
                game, NoOpAppLogger.Instance, [], [normal.Name], clock, new FakeHuntNavigation());
            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Single() == enemy.Position,
                $"{mode} 抢怪关闭时仍优先协助自己宝宝正在打的目标。");

            game.World = game.World with { Target = new(other.Id, 100, true, false, other.Position, other.Level) };
            game.Combat = Frame(other.Id);
            await bot.TickAsync(default);
            Check(game.Spells.Count == 0, $"{mode} Tab 选错 GUID 时不施法。");

            game.World = game.World with { Target = new(enemy.Id, 100, true, false, enemy.Position, enemy.Level) };
            game.Combat = Frame(enemy.Id);
            await bot.TickAsync(default);
            Check(game.Spells.SequenceEqual([Opening.SpellId]), $"{mode} 确认宝宝协战目标后进入角色技能流程。");
        }
    }

    internal static async Task PetDefenseRevalidatesCombatAndFiltersAsync()
    {
        foreach (var mode in new[] { HuntMode.Stationary, HuntMode.Free })
        {
            var pet = Guid.NewGuid();
            var first = FreeMonster("打宝宝", 15, 10) with { Tapped = true, Target = pet };
            var next = FreeMonster("宝宝换打", 15, 14) with { Tapped = true };
            var other = FreeMonster("被别人归属", 15, 2) with { Tapped = true, Target = Guid.NewGuid() };
            var game = FreeGame(first, other, next);
            game.World = game.World with { LocalPets = [new(pet, Guid.Empty)] };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with { Mode = mode });
            game.OnFace = () => game.World = game.World with { LocalPets = [] };
            await bot.TickAsync(default);
            Check(game.FacedPoints.Single() == first.Position && game.Inputs.Count == 0,
                "识别正在攻击家养宝宝的怪，宝宝离战后收回协战资格。");

            game.OnFace = null;
            game.Monsters = new(Scope, [other, next]);
            game.World = game.World with
            {
                LocalPets = [new(pet, next.Id)],
                Target = new(next.Id, 100, true, false, next.Position, next.Level)
            };
            game.Combat = Frame(next.Id);
            await bot.TickAsync(default);
            await bot.TickAsync(default);
            Check(game.Inputs.Count == 0 && game.FacedPoints[1] == next.Position && game.Spells.SequenceEqual([Opening.SpellId]),
                "已有正确选中时接手宝宝的新目标，避免 Tab 切走。");

            game.World = game.World with { LocalPets = [], Target = game.World.Target with { Eligible = false } };
            await bot.TickAsync(default);
            Check(game.Spells.Count == 1 && game.Inputs.Count == 0, "宝宝消失后旧归属不能继续施法。");
        }

        var guardedPet = Guid.NewGuid();
        var rejected = FreeMonster("黑名单", 15, 6) with { Tapped = true };
        var tooHigh = FreeMonster("等级高", 18, 7) with { Tapped = true };
        var accepted = FreeMonster("普通怪", 15, 9);
        var filtered = FreeGame(rejected, tooHigh, accepted);
        filtered.World = filtered.World with { LocalPets = [new(guardedPet, rejected.Id), new(Guid.NewGuid(), tooHigh.Id)] };
        var filteredBot = FreeBot(filtered, new Clock(), new FakeHuntNavigation(), excluded: [rejected.Name]);
        await filteredBot.TickAsync(default);
        Check(filtered.FacedPoints.Single() == accepted.Position, "协战仍遵守等级和排除名单。");
    }

    internal static async Task ClearsLocalThreatsBeforeReturningToLootAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var pet = Guid.NewGuid();
            var normal = FreeMonster("先打的怪", 15, 1);
            var selfAttacker = FreeMonster("攻击角色", 23, 4) with { Target = Scope.Player, Tapped = true };
            var petAttacker = FreeMonster("攻击待机宝宝", 12, 7) with { Target = pet, Tapped = true };
            var foreign = FreeMonster("攻击他人宝宝", 15, 2) with { Target = Guid.NewGuid(), Tapped = true };
            var game = FreeGame(normal, foreign);
            game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with
            {
                Mode = mode, StationaryRadius = 2, PathRadius = 2, ReturnHomeAfterCombat = true
            }, excluded: [selfAttacker.Name, petAttacker.Name]);

            await bot.TickAsync(default);
            Select(normal);
            await bot.TickAsync(default);
            game.Monsters = new(Scope, [normal, foreign]);
            await bot.TickAsync(default);
            Check(game.FacedPoints.Last() == normal.Position, "只有第三方战斗时继续已锁定的目标。");

            Kill(normal, [foreign, petAttacker, selfAttacker]);
            await bot.TickAsync(default);
            Check(game.FacedPoints.Last() == selfAttacker.Position && game.LootActions.Count == 0,
                $"{mode} 先选正在打本人的怪，防守跨等级、名称和挂机范围。");
            Select(selfAttacker);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.Count == 2, "实际进入角色技能流程攻击本人威胁。");

            Kill(selfAttacker, [foreign, petAttacker]);
            await bot.TickAsync(default);
            Check(game.FacedPoints.Last() == petAttacker.Position && game.LootActions.Count == 0,
                "两具待拾取尸体都让位给攻击待机宝宝的怪。");
            Select(petAttacker);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.Count == 3, "攻击待机宝宝的怪完成锁定和施法。");

            Kill(petAttacker, [foreign]);
            var inputsBeforeLoot = game.Inputs.Count;
            await bot.TickAsync(default);
            Check(game.Inputs.Count == inputsBeforeLoot && game.LootActions.Count == 0,
                "威胁清完后，另一个死目标仍被选中时不发 Esc 或拾取键。");
            game.World = game.World with { Target = NoTarget };
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Loot && game.LootTargets.SequenceEqual([normal.Id]),
                "恢复拾取时仍核对原来的尸体，第三方宝宝的威胁没有触发协助。");

            void Select(NearbyMonster unit)
            {
                game.World = game.World with { Target = new(unit.Id, 80, true, false, unit.Position, unit.Level) };
                game.Combat = Frame(unit.Id);
            }

            void Kill(NearbyMonster unit, IReadOnlyList<NearbyMonster> remaining)
            {
                game.World = game.World with { Target = new(unit.Id, 0, false, true, unit.Position) };
                game.Corpses[unit.Id] = new(unit.Position!.Value, true, false);
                game.Monsters = new(Scope, remaining);
            }
        }
    }

    internal static async Task LootAfterPetSwitchAsync()
    {
        var first = FreeMonster("第一只", 15, 2);
        var second = FreeMonster("第二只", 15, 1);
        var pet = Guid.NewGuid();
        var game = FreeGame(first);
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation());
        await bot.TickAsync(default);
        Select(first);
        await bot.TickAsync(default);
        Kill(first);
        game.Monsters = new(Scope, [second]);
        game.World = game.World with { LocalPets = [new(pet, second.Id)] };
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == second.Position && game.LootActions.Count == 0, "优先协助宝宝。");
        Select(second);
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, false)] };
        for (var i = 0; i < 5 && bot.State != HuntState.Fight; i++)
            await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && game.LootActions.Count == 0, "宝宝停止攻击后仍能正常接战。");
        clock.Advance(22000);
        Kill(second);
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        game.World = game.World with { Target = NoTarget };
        foreach (var unit in new[] { second, first })
        {
            for (var i = 0; i < 5 && !game.LootTargets.Contains(unit.Id); i++)
            {
                clock.Advance(300);
                await bot.TickAsync(default);
            }
            Check(game.LootTargets.LastOrDefault() == unit.Id, $"未补拾{unit.Name}");
            var point = unit.Position!.Value;
            game.Corpses[unit.Id] = new(point, false, true);
            await bot.TickAsync(default);
            clock.Advance(700);
            await bot.TickAsync(default);
            Check(game.LootActions.Last() == HuntLootAction.Skin, $"未剥皮{unit.Name}");
            game.Loot = LootFrame(unit.Id, Start, new(point, true, false)) with { WindowOpen = true, OwnWindow = true };
            await bot.TickAsync(default);
            game.Loot = null;
            game.Corpses[unit.Id] = new(point, false, false);
            await bot.TickAsync(default);
        }
        Check(game.LootTargets.SequenceEqual([second.Id, second.Id, first.Id, first.Id]) &&
            game.LootActions.SequenceEqual([HuntLootAction.Loot, HuntLootAction.Skin, HuntLootAction.Loot, HuntLootAction.Skin]),
            "先近后远且每具只拾取和剥皮一次。");

        void Select(NearbyMonster unit)
        {
            game.World = game.World with { Target = new(unit.Id, 80, true, false, unit.Position, unit.Level) };
            game.Combat = Frame(unit.Id);
        }

        void Kill(NearbyMonster unit)
        {
            game.World = game.World with { Target = new(unit.Id, 0, false, true, unit.Position) };
            game.Corpses[unit.Id] = new(unit.Position!.Value, true, false);
        }
    }

    internal static async Task DefenseInterruptsTravelAndPendingLootAsync()
    {
        var clock = new Clock();
        var pet = Guid.NewGuid();
        var threat = FreeMonster("打宝宝的怪", 20, 5) with { Target = pet };
        var game = FreeGame();
        var nav = new FakeHuntNavigation();
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, false)] };
        var bot = FreeBot(game, clock, nav, Settings with
        {
            Mode = HuntMode.Free, FreeHunt = new() { Start = new(Scope.Map, new(60, 0, 0)) }
        });
        game.OnMove = () => game.Monsters = new(Scope, [threat]);
        await bot.TickAsync(default);
        Check(game.World.Position.Point == Start && game.Moves.Count == 1, "去雷达起点途中出现打宝宝的怪即停步。");
        game.OnMove = null;
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == threat.Position, "尚未抵达雷达起点也先处理防守。");

        var normal = FreeMonster("已开始拾取的尸体", 15, 1);
        game = FreeGame(normal);
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, false)] };
        nav = new FakeHuntNavigation { Direct = (_, destination) => destination != threat.Position,
            Local = (start, destination, _) => destination == threat.Position ? null : GroundRoute(start, destination) };
        bot = FreeBot(game, clock, nav);
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(normal.Id, 80, true, false, normal.Position, normal.Level) };
        game.Combat = Frame(normal.Id);
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(normal.Id, 0, false, true, normal.Position) };
        game.Corpses[normal.Id] = new(normal.Position!.Value, true, false);
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot]), "拾取请求已提交。");

        game.Monsters = new(Scope, [threat]);
        await bot.TickAsync(default);
        clock.Advance(9000);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Acquire && game.LootActions.Count == 1 && game.Moves.Count == 0,
            "暂不可达的活威胁仍阻止拾取和探索。");
        game.Monsters = new(Scope, []);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Loot && game.LootActions.Count == 1, "威胁离开后恢复原先的拾取确认，不重发请求。");
    }

    internal static async Task PetCombatSnapshotFaultsAsync()
    {
        var pet = Guid.NewGuid();
        var unit = FreeMonster("目标关系", 15, 8) with { Target = pet, Tapped = true };
        var reader = new FakeReader
        {
            World = FrameWorld() with { PlayerLevel = 15, LocalPets = [new(pet, unit.Id)] },
            Monsters = new(new(Scope, [unit]), true)
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        IHuntSession game = new DmaHuntSession(provider, new RecordingInput(), new RecordingInput());
        var world = await provider.ReadWorldAsync(default);
        var monsters = await game.ReadMonstersAsync(default);
        reader.Fail = true;
        var heldWorld = await provider.ReadWorldAsync(default);
        var heldMonsters = await game.ReadMonstersAsync(default);
        Check(ReferenceEquals(heldWorld, world) && ReferenceEquals(heldMonsters, monsters) &&
            heldWorld.IsDefenseTarget(heldMonsters.Units.Single()), "短读时挂机仍可从正式快照识别宝宝正在打的怪物。");
        reader.Fail = false;
        reader.Monsters = new(new(Scope, [unit with { Position = Point2, Target = Guid.Empty }]), false)
        { UnobservedMonsterTargets = ImmutableHashSet.Create(unit.Id) };
        var merged = (await provider.ReadMonstersAsync(default)).Units.Single();
        Check(merged.Target == pet && merged.Position == Point2, "怪物目标短读保留目标，同时发布有效的新坐标。");
        reader.Monsters = new(new(Scope, [unit with { Target = Guid.Empty }]), true);
        reader.World = world with { LocalPets = [] };
        Check((await provider.ReadMonstersAsync(default)).Units.Single().Target == Guid.Empty &&
            (await provider.ReadWorldAsync(default)).LocalPets.Count == 0, "确认离战和空目标立即发布。");

        var next = Scope with { Player = Guid.NewGuid() };
        reader.Scope = next;
        reader.World = reader.World with { Session = next };
        reader.Monsters = new(new(next, [unit with { Target = Guid.Empty }]), false)
        { UnobservedMonsterTargets = ImmutableHashSet.Create(unit.Id) };
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(160));
        await Cancelled(() => provider.ReadMonstersAsync(cancelled.Token));
        Check((await provider.ReadWorldAsync(default)).LocalPets.Count == 0, "换角色后宠物关系和怪物目标都不能沿用。");
    }

    internal static void MonsterPreviewPartialFaction() => MonsterSnapshotTests.WithFactionData((module, readFaction) =>
    {
        var memory = new PetMemory(new(0x82B5988, 0x1D88, 0x1DB8, 0x1E58, 0x80000), monsterEntry: 4661);
        var missing = true;
        memory.ConfigureNpcSummon(module, (address, count) =>
            missing && address == 0x100800 + 3 * 7 ? [] : readFaction(address, count));
        memory.SetMonsterOwner(Guid.Empty);
        memory.SetMonsterFaction(189);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var provider = new MonsterSnapshotProvider(_ => memory.ReadMonsterPreview());
        var first = provider.ReadAsync(deadline.Token).GetAwaiter().GetResult();
        Check(first.Single().EntryId == 4651, "设置页首轮只发布阵营已核实的单位。");
        missing = false;
        var next = provider.ReadAsync(deadline.Token).GetAwaiter().GetResult();
        Check(next.Length == 2 && next.Any(unit => unit.Id == memory.Monster), "阵营恢复后补入可攻击的中立怪。");
        memory.SetMonsterFaction(35);
        Check(provider.ReadAsync(deadline.Token).GetAwaiter().GetResult().Single().EntryId == 4651,
            "已确认友方的单位不能留在设置页候选中。");
    });

    internal static void NpcSummonNearbyPublication() => MonsterSnapshotTests.WithFactionData((module, readFaction) =>
    {
        var memory = new PetMemory(new(0x82B5988, 0x1D88, 0x1DB8, 0x1E58, 0x80000), monsterEntry: 4661);
        memory.ConfigureNpcSummon(module, readFaction);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        var provider = memory.NearbySummonProvider();
        memory.ShortMonsterOwnership = true;
        // A genuinely empty publication followed by an unverified first encounter must stay empty.
        memory.SetMonsterHealth(0);
        memory.SetNpcOwnerHealth(0);
        Check(provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units.Count == 0, "初始化附近空列表。");
        memory.SetMonsterHealth(100);
        Check(provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units.Count == 0, "归属短读时不新增怪物。");
        memory.ShortMonsterOwnership = false;
        memory.SetNpcOwnerHealth(100);
        var units = provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units;
        var found = units.SingleOrDefault(unit => unit.Id == memory.Monster);
        Check(found is { EntryId: 4661, Level: 29, Aggressive: true, Position: not null } && found.Id == memory.Monster,
            "敌方 NPC 的 4661 应发布为主动怪，并保留自己的 GUID、等级和坐标。");
        Check(units.Single(unit => unit.Id != memory.Monster) is { EntryId: 4651, Aggressive: true },
            "唤地者和土元素分别发布为两个单位。");
        var selection = FrameWorld();
        var dispatchCount = 0;
        Check(TrySelect() && dispatchCount == 1, "普通选怪的发键复核确认了召唤物候选。");
        memory.ShortMonsterOwnership = true;
        Check(provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units.Single(unit => unit.Id == memory.Monster) == found,
            "同会话归属短读时保留已发布个体。");
        Check(!TrySelect() && dispatchCount == 1, "归属短读时，保留的旧发布不能放行选怪键。");
        memory.ShortMonsterOwnership = false;
        memory.SetMonsterOwner(Scope.Player);
        Check(provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units.Single().EntryId == 4651,
            "核实为玩家召唤物后移除，只剩唤地者。");
        memory.SetNpcMonsterOwner();
        memory.SetNpcOwnerHealth(0);
        Check(provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units.Single() == found,
            "召唤者对象已不在场时，仍可核实存活且敌对的召唤物。");
        memory.SetMonsterHealth(0);
        Check(provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units.Count == 0, "死亡后清除怪物。");

        bool TrySelect() => provider.TryHuntInputAsync(selection, (_, _) =>
        {
            dispatchCount++;
            return Task.FromResult(true);
        }, token, action: HuntInput.SelectEnemy, selection: memory.Monster).GetAwaiter().GetResult();
    });

    internal static void NpcSummonLockAndCast() => MonsterSnapshotTests.WithFactionData((module, readFaction) =>
    {
        var memory = new PetMemory(new(0x82B5988, 0x1D88, 0x1DB8, 0x1E58, 0x80000), monsterEntry: 4661);
        memory.ConfigureNpcSummon(module, readFaction);
        memory.SetPetTarget(Guid.Empty);
        memory.SetMonsterTarget(Scope.Player);
        Check(memory.AllowsAttacking() && memory.World().Target is { Eligible: true, Defending: true },
            "已锁定的 NPC 召唤物攻击角色时，锁定与施法快照都应放行防守。");
        memory.ResetSelectedLock();
        memory.SetMonsterTarget(memory.Pet);
        Check(memory.AllowsAttacking() && memory.World().Target.Defending, "召唤物攻击宝宝时也应放行防守。");
        memory.ResetSelectedLock();
        memory.SetMonsterTarget(Guid.Empty);
        memory.SetDynamicFlags(0);
        Check(memory.AllowsAttacking() && !memory.World().Target.Defending, "符合资格的空闲召唤物可以普通交战。");

        var input = new RecordingInput();
        var provider = memory.SummonCombatProvider(input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        var ready = provider.ReadAsync(token).GetAwaiter().GetResult();
        Check(ready.ReadyKey(First.SpellId) == "D2", "从实际锁定采集得到可用的技能键。");
        memory.ShortMonsterOwnership = true;
        Check(provider.TryCastAsync(ready, First.SpellId, token).GetAwaiter().GetResult() is null && input.Keys.Count == 0,
            "发键复核归属短读时拦截旧发布。");
        memory.ShortMonsterOwnership = false;
        Check(provider.TryCastAsync(ready, First.SpellId, token).GetAwaiter().GetResult() is not null && input.Keys.SequenceEqual(["D2"]),
            "确认锁定同一只召唤物时仅发出一次攻击键。");
        memory.SetSelectedTarget(Guid.Empty);
        Check(provider.TryCastAsync(ready, First.SpellId, token).GetAwaiter().GetResult() is null && input.Keys.Count == 1,
            "锁定变化时拦截对旧目标发键。");
        memory.SetSelectedTarget(memory.Monster);
        memory.SetMonsterHealth(0);
        Check(provider.TryCastAsync(ready, First.SpellId, token).GetAwaiter().GetResult() is null && input.Keys.Count == 1,
            "目标死亡后拦截对该 GUID 的攻击键。");
        memory.SetMonsterHealth(100);
        memory.SetMonsterOwner(Scope.Player);
        Check(!memory.AllowsAttacking(), "本方召唤物持续排除。");
        memory.SetMonsterOwner(Guid.Parse("00000001-0000-0000-0000-000000000008"));
        Check(!memory.AllowsAttacking(), "其他玩家召唤物持续排除。");
        memory.SetNpcMonsterOwner();
        memory.SetMonsterController(Scope.Player);
        Check(!memory.AllowsAttacking(), "被玩家控制的单位不可打。");
        memory.SetMonsterController(Guid.Empty);
        memory.SetMonsterFlags(8);
        Check(!memory.AllowsAttacking(), "带玩家控制标志的单位不可打。");
        memory.SetMonsterFlags(2);
        Check(!memory.AllowsAttacking(), "本身不可攻击的召唤物持续排除。");
        memory.SetMonsterFlags(0);
        memory.SetMonsterFaction(35);
        Check(!memory.AllowsAttacking(), "友方 NPC 召唤物持续排除。");
    });

    internal static void NpcSummonFreeHunt() => MonsterSnapshotTests.WithFactionData((module, readFaction) =>
    {
        var memory = new PetMemory(new(0x82B5988, 0x1D88, 0x1DB8, 0x1E58, 0x80000), monsterEntry: 4661);
        memory.ConfigureNpcSummon(module, readFaction);
        memory.SetMonsterPosition(10);
        memory.SetDynamicFlags(0);
        memory.SetNpcOwnerHealth(100);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        var provider = memory.NearbySummonProvider();
        var units = provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units;
        var summon = units.Single(unit => unit.EntryId == 4661);
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { LevelsBelow = 9, LevelsAbove = 2 } };
        var solo = FreeGame(summon);
        solo.World = solo.World with { PlayerLevel = 33 };
        var ordinary = FreeBot(solo, new Clock(), new FakeHuntNavigation(), settings);
        ordinary.TickAsync(token).GetAwaiter().GetResult();
        ConfirmTarget(solo, summon);
        ordinary.TickAsync(token).GetAwaiter().GetResult();
        Check(solo.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && solo.Spells.SequenceEqual([Opening.SpellId]),
            "单独且等级合格的召唤物按普通怪锁定和施法。");

        var owner = units.Single(unit => unit.EntryId == 4651);
        var group = FreeGame(summon, owner);
        group.World = group.World with { PlayerLevel = 33, LocalPets = [new(memory.Pet, Guid.Empty, false)] };
        FreeBot(group, new Clock(), new FakeHuntNavigation(), settings with { MonsterAvoidance = new() { GroupDistance = 30 } })
            .TickAsync(token).GetAwaiter().GetResult();
        Check(group.Inputs.Count == 0, "自定义抱团距离 30 码时，两个主动怪相距 20 码触发成组避让。");

        foreach (var attacked in new[] { Scope.Player, memory.Pet })
        {
            memory.SetMonsterTarget(attacked);
            summon = provider.ReadHuntMonstersAsync(token).GetAwaiter().GetResult().Units.Single(unit => unit.EntryId == 4661);
            var fight = FreeGame(summon, owner);
            fight.World = group.World;
            var defense = FreeBot(fight, new Clock(), new FakeHuntNavigation(), settings with { FreeHunt = new() });
            defense.TickAsync(token).GetAwaiter().GetResult();
            Check(fight.FacedPoints.Single() == summon.Position && fight.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                "已确认的攻击者跳过普通等级和成组筛选，优先选择召唤物。");
            ConfirmTarget(fight, summon);
            defense.TickAsync(token).GetAwaiter().GetResult();
            Check(fight.Spells.SequenceEqual([Opening.SpellId]), "已核实同一召唤物锁定后反击。");
        }
    });

    internal static void PetCombatLayoutAndOwnership()
    {
        var bytes = new Dictionary<uint, string>
        {
            [0x2B4CCE4] = "48391DA58C76057611488B05948C76050F10000F11442420",
            [0x2B4CD5A] = "488D8F881D000041B9E55A00004C8D050226AC02BA40000000E8",
            [0x2FACE97] = "4885C074520F1080B81D00000F2903488B430848C1E83A",
            [0x1E0AB00] = "F780581E0000000008007406400FB6C7"
        };
        var layout = WowPetCombatLayout.Resolve((rva, _) => Convert.FromHexString(bytes[rva]));
        Check(layout is { ActivePetsRva: 0x82B5988, OwnerOffset: 0x1D88, TargetOffset: 0x1DB8,
            CombatFlagsOffset: 0x1E58, InCombatMask: 0x80000 }, "用 71542 特征解析宠物列表、归属和目标字段。");

        var memory = new PetMemory(layout);
        Check(memory.World().HasActivePet && memory.World().LocalPets.Single().Target == memory.Monster && memory.AllowsAttacking(),
            "真实读取链确认自家宝宝的正向攻击，放行锁定与技能可用性。");
        memory.SetPetTarget(Guid.Empty);
        memory.SetMonsterTarget(memory.Pet);
        Check(memory.AllowsAttacking(), "怪物指向本方交战宝宝时也可协助。");

        memory.SetMonsterTarget(Guid.NewGuid());
        Check(memory.AllowsAttacking() && memory.World().Target.Defending, "同一防守锁定在怪物转移仇恨后继续打完。");
        memory.ResetSelectedLock();
        memory.SetMonsterTarget(memory.Pet);
        memory.SetOwner(Guid.NewGuid());
        Check(!memory.AllowsAttacking() && memory.World() is { HasActivePet: false, LocalPets.Count: 0, ObservedPets: { Alive:0, Dead:0 } },
            "宠物列表中不属于当前角色的对象不算在场宠物，也不参与协战。");
        memory.SetOwner(Scope.Player);
        memory.SetPetHealth(100);
        memory.SetPetCombat(false);
        var lockedPet = memory.World();
        Check(memory.AllowsAttacking() && lockedPet.Target.Defending && !lockedPet.LocalPets.Single().InCombat,
            "怪物锁定满血待机宝宝时，即使宠物还没有交战标志也放行防守。");
        memory.ResetSelectedLock();
        memory.SetPetCombat(true);
        memory.SetPetHealth(0);
        Check(!memory.AllowsAttacking() && memory.World(checkPetSummon: true) is
            { HasActivePet: false, CanSummonPet: true, LocalPets.Count: 0, ObservedPets: { Alive:0, Dead:1 } },
            "仍在名单里的死亡宠物不算活动宠物，允许进入召唤与复活流程。");
        memory.SetPetHealth(100);
        memory.SetMonsterTarget(Guid.NewGuid());
        Check(!memory.AllowsAttacking() && memory.World().Target.BlockedByClaim &&
            memory.AllowsAttacking(contest: true) && !memory.World(contest: true).Target.BlockedByClaim,
            "关闭抢怪时明确发布归属阻止，开启抢怪时放行。");
        memory.SetPetTarget(memory.Monster);
        memory.SetMonsterFlags(2);
        Check(!memory.AllowsAttacking(), "不能攻击的目标有宝宝参与也仍然拦截。");
        memory.SetMonsterFlags(0);
        memory.SetPetCount(0);
        Check(!memory.AllowsAttacking() && memory.World(checkPetSummon: true).CanSummonPet,
            "宠物收起后立即撤销协战资格，并发布可以召唤的状态。");
        memory.SetPlayerSpell(123, 0);
        Check(!memory.World(checkPetSummon: true).CanSummonPet, "真实读条字段拦截召唤。");
        memory.SetPlayerSpell(0, 456);
        Check(!memory.World(checkPetSummon: true).CanSummonPet, "真实引导字段拦截召唤。");
        memory.SetPlayerSpell(0, 0);
        memory.SetPetCount(1);
        memory.SetActivePetId(Guid.NewGuid());
        Check(memory.World() is { HasActivePet: true, LocalPets.Count: 0, ObservedPets:null }, "活动名单先出现时等待场景加载宠物对象。");
        memory.SetActivePetId(memory.Pet);
        memory.SetPetCount(0);
        memory.SetMonsterTarget(Scope.Player);
        Check(memory.AllowsAttacking(), "没有宠物时，攻击玩家的怪仍属于防守。");
        memory.SetPetCount(1);
        memory.SetMonsterHealth(0);
        memory.SetDynamicFlags(0x14);
        Check(memory.World().Target is { Health: 0, MaximumHealth: 100, Lootable: false } && !memory.AllowsAttacking(),
            "协战资格不能放行他人归属尸体的拾取。");

        bytes[0x1E0AB00] = bytes[0x1E0AB00].Replace("00000800", "00000400", StringComparison.Ordinal);
        try { WowPetCombatLayout.Resolve((rva, _) => Convert.FromHexString(bytes[rva])); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("不匹配的宠物战斗特征必须拒绝。");
    }

    internal static void HunterManaLayoutAndRead()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.SetPetCount(0);
        memory.SetMana(2, 399, 500);
        memory.InvalidManaSignature = true; // Force a cold resolution failure before any signature can be cached.
        memory.SetPlayerLevel(9);
        Check(memory.World(checkPetSummon: true) is { PlayerLevel: 9, CanSummonPet: false, PlayerMana: null },
            "本地角色等级字段为 9 时照常发布挂机快照，角色等级不足不会授权召唤。");
        memory.SetPlayerLevel(10);
        Check(memory.World(checkPetSummon: true) is { PlayerLevel: 10, CanSummonPet: true, PlayerMana: null },
            "蓝量特征码不匹配时照常发布缺宠状态，并禁止复活。");

        memory.InvalidManaSignature = false;
        Check(memory.World(checkPetSummon: true) is { CanRevivePet: false, PlayerMana: { Current: 399, Maximum: 500 } },
            "从 71542 的两处取值和共用索引签名解析职业蓝量槽，读取当前和最大蓝量。");
        memory.SetMana(2, 400, 500);
        Check(memory.World(checkPetSummon: true) is { CanRevivePet: true, PlayerMana: { Current: 400, Maximum: 500 } },
            "同一蓝量槽的新值立即可用。");
        memory.SetMana(2, 0, 500);
        Check(memory.World(checkPetSummon: true) is { PlayerMana: { Current: 0, Maximum: 500 } }, "零蓝是有效值。");
        memory.SetMana(2, 501, 500);
        Check(memory.World(checkPetSummon: true) is { PlayerMana: { Current: 0, Maximum: 500 } },
            "当前蓝量超过最大值时保留上次核实的零蓝。");
        memory.SetMana(-1, 400, 500);
        Check(memory.World(checkPetSummon: true) is { CanRevivePet: false, PlayerMana: { Current: 0, Maximum: 0 } },
            "索引为 -1 时该职业没有蓝量槽，不能复活。");
        memory.SetMana(2, 400, 500);
        memory.ShortMana = true;
        Check(memory.World(checkPetSummon: true) is { PlayerMana: { Current: 0, Maximum: 0 }, CanSummonPet: true },
            "当前蓝量短读时保留上次核实的无蓝量槽状态。");
    }

    internal static async Task PetCombatDispatchRechecksOwnershipAsync()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var reader = new FakeReader
        {
            CombatRead = () => new(Frame(memory.Monster) with { CanFight = memory.AllowsAttacking() }, true)
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var expected = await provider.ReadAsync(default);
        Check(expected.CanFight, "首次快照允许协助宝宝。");

        reader.Fail = true;
        Check(await provider.TryCastAsync(expected, Opening.SpellId, default) is null && input.Keys.Count == 0,
            "发技能前短读时，旧的协战许可不能发键。");
        reader.Fail = false;
        memory.SetPetTarget(Guid.NewGuid());
        Check(await provider.TryCastAsync(expected, Opening.SpellId, default) is null && input.Keys.Count == 0,
            "宝宝换目标后发技能前重新校验，同一硬锁也不能放行旧目标。");
        memory.SetMonsterTarget(memory.Pet);
        Check(await provider.TryCastAsync(expected, Opening.SpellId, default) is not null && input.Keys.SequenceEqual(["D1"]),
            "该怪物仍在攻击本方宝宝时，允许角色实际发出技能键。");
    }

    internal static async Task PetTravelSelectRechecksEnemyAsync()
    {
        var pet = Guid.NewGuid();
        var enemy = Guid.NewGuid();
        var reader = new FakeReader { World = FrameWorld() with { LocalPets = [new(pet, enemy)] } };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var game = new DmaHuntSession(provider, input, input);
        var expected = await game.ReadWorldAsync(default);

        reader.Fail = true;
        Check(!await game.TryInputAsync(expected, HuntInput.SelectEnemy, default, enemy) && input.Keys.Count == 0,
            "发键前短读不得沿用旧的宝宝目标。");
        reader.Fail = false;
        reader.World = expected with { LocalPets = [new(pet, Guid.NewGuid())] };
        Check(!await game.TryInputAsync(expected, HuntInput.SelectEnemy, default, enemy) && input.Keys.Count == 0,
            "宝宝换目标后，拦截原目标的选怪请求。");
        reader.World = expected;
        Check(await game.TryInputAsync(expected, HuntInput.SelectEnemy, default, enemy) && input.Keys.SequenceEqual(["Tab"]),
            "同会话仍确认宝宝攻击原目标时才允许发选怪键。");
    }

    internal static async Task PetTargetNameIsPublishedForTheSameMonsterAsync()
    {
        const string name = "锁定怪物名称";
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.SetMonsterTemplate(42, name);
        var reader = new FakeReader { WorldRead = () => memory.ObserveWorld() };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var known = await provider.ReadWorldAsync(default);
        Check(known.Target.Id == memory.Monster && known.Target.Name == name,
            "同一份正式锁定快照发布通过模板及 GUID 校验的完整怪物名称。");

        memory.SetMonsterTemplate(99, "其他怪物的名称");
        var observation = memory.ObserveWorld();
        var held = await provider.ReadWorldAsync(default);
        Check(!observation.Complete && observation.Value.Target.Name is null && held.Target.Name == name,
            "模板身份不一致时忽略本轮名称，同一怪物保留已确认的名称。");

        var nextSession = Scope with { World = Scope.World + 1 };
        reader.Scope = nextSession;
        reader.WorldRead = () => observation with { Value = observation.Value with { Session = nextSession, PlayerLevel = 15 } };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Check((await provider.ReadWorldAsync(timeout.Token)).Target.Name is null, "切换会话后同 GUID 也不能沿用旧名称。");
    }

    internal static void FriendlyBindingHandlesEmptyBucketsAndDamagedChains()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.SetReverseBindingBucket(-1, 0);
        Check(memory.ObserveFriendlyBinding() == CommandKeyObservation.Unbound, "空按键桶没有命令。");
        memory.SetReverseBindingBucket(-1, 1);
        Check(memory.ObserveFriendlyBinding() == CommandKeyObservation.Unbound, "按键链的终止标志不需要读取链接偏移。");
        memory.SetReverseBindingBucket(-1, 0x28000);
        var damaged = memory.ObserveFriendlyBinding();
        Check(!damaged.Observed && damaged.Key is null, "损坏的按键链不能确认为没有绑定。");
    }

    internal static async Task EnemySelectionUsesTabWithoutReadingBindingsAsync()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000)) { ShortBindingTable = true };
        memory.SetSelectedTarget(Guid.Empty);
        var reader = new FakeReader
        {
            WorldRead = () => memory.ObserveWorld(),
            Monsters = new(new(Scope, [new(memory.Monster, 42, "候选怪物", Point2)]), true)
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        var game = new DmaHuntSession(provider, input, input);
        var before = await game.ReadWorldAsync(token);
        Check(before.Target.Id == Guid.Empty, "候选尚未被锁定。");
        Check(await game.TryInputAsync(before, HuntInput.SelectEnemy, token, candidate: memory.Monster) &&
            input.Keys.SequenceEqual(["Tab"]), "键位表短读时，已核实的候选仍应发一次固定 Tab。");
        Check(memory.BindingTableReads == 0, "读取角色和发键复核都无需查锁怪键位表。");
        using (var stop = new CancellationTokenSource())
        {
            var repeat = game.TryInputAsync(before, HuntInput.SelectEnemy, stop.Token, candidate: memory.Monster);
            Check(!repeat.IsCompleted, "同一候选连续 Tab 应先等待。");
            stop.Cancel();
            try { await repeat; throw new InvalidOperationException("重复选怪没有取消"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        var retry = game.TryInputAsync(before, HuntInput.SelectEnemy, token, candidate: memory.Monster);
        memory.SetSelectedTarget(memory.Monster);
        Check(!await retry && input.Keys.Count == 1, "等待期间已锁定，不再补发 Tab。");
        memory.SetSelectedTarget(Guid.Empty);

        Check(!await game.TryInputAsync(before, HuntInput.SelectEnemy, token, candidate: Guid.NewGuid()),
            "未核实的候选仍不能发键。");
        reader.Fail = true;
        Check(!await game.TryInputAsync(before, HuntInput.SelectEnemy, token) && input.Keys.Count == 1,
            "角色复核短读时不能沿用旧快照发键。");
    }

    internal static void RogueAuraReadCount()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.CheckRogueAuraReads();
    }

    internal static async Task EngagementWithoutLootAsync()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var reader = new FakeReader { EngagementRead = memory.ObserveEngagement, ApproachRead = memory.ObserveApproach, LootRead = memory.ObserveLoot };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var game = new DmaHuntSession(provider, input, input);
        memory.SetSelectedTarget(Guid.Empty);
        memory.SetMonsterHealth(100);
        var alive = await game.ReadEngagementAsync(Scope, memory.Monster, deadline.Token);
        Check(alive is { TargetAlive: true, CorpsePosition: null } && alive.Selected == Guid.Empty, "丢锁后原目标仍存活。");
        var missing = await game.ReadEngagementAsync(Scope, Guid.NewGuid(), deadline.Token);
        Check(missing is { TargetAlive: false, CorpsePosition: null }, "目标不存在不应继承其他目标状态或确认死亡。");
        memory.SetMonsterHealth(0);
        memory.SetSelectedTarget(memory.Monster);
        var beforeDead = memory.MonsterDeathReads;
        var dead = await game.ReadEngagementAsync(Scope, memory.Monster, deadline.Token);
        Check(dead is { TargetAlive: false, CorpsePosition: not null } && dead.Selected == memory.Monster,
            "原目标死亡后重新发布尸体位置和当前选中目标。");
        Check(beforeDead > 0 && memory.MonsterDeathReads == beforeDead, "零血量不再读取额外死亡标志，活目标保留核验。");
        memory.SetDynamicFlags(0x04);
        var approach = await game.ReadCorpseApproachAsync(Scope, memory.Monster, deadline.Token);
        Check(approach is { Corpse.Lootable: true } && approach.Corpse.Position == dead!.CorpsePosition,
            "靠近尸体时核对可拾取状态和坐标。");
        Check(memory.LootUiReads == 0, "核实生死及接近尸体不能读软交互与拾取窗口。");
        await game.ReadLootAsync(memory.Monster, deadline.Token);
        Check(memory.LootUiReads > 0, "实际拾取时仍检查窗口。");
    }

    internal static async Task LootUsesFixedFWithoutReadingBindingsAsync()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000)) { ShortBindingTable = true };
        memory.SetMonsterHealth(0);
        memory.SetDynamicFlags(0x04);
        var reader = new FakeReader { WorldRead = () => memory.ObserveWorld(), LootRead = memory.ObserveLoot };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var game = new DmaHuntSession(provider, input, input);
        var world = await game.ReadWorldAsync(deadline.Token);
        var corpse = await game.ReadLootAsync(memory.Monster, deadline.Token);

        Check(world.Target.Lootable && corpse is { Corpse.Lootable: true, CorpseWithinReach: true },
            "角色和尸体快照确认同一可拾取目标在交互范围内。");
        Check(await game.TryLootAsync(corpse, HuntLootAction.Loot, deadline.Token) && input.Keys.SequenceEqual(["F"]),
            "键位表短读时，对已核实的尸体仍发一次固定 F。");
        Check(memory.BindingTableReads == 0, "角色、尸体和发键复核均不查询交互键位表。");
    }

    internal static void BusyCareReadScope()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.CheckBusyCare();
    }

    internal static async Task FreshCombatReaderRespectsSharedCooldownAsync()
    {
        const uint arcane = 14283;
        const uint aimed = 20900;
        var settings = new AccountSkillSettings { Enabled = true, Priority = [new(arcane, "奥术射击"), new(aimed, "瞄准射击")] };
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        memory.RejectUnusedSlots = true;
        var reader = memory.CombatReader(settings with { OpeningEnabled = false, Opening = [new(12345, "未启用")] });
        Check(reader.ObserveCombat(Scope, default).CombatActions?.Spells.Select(spell => spell.SpellId)
            .SequenceEqual([arcane, aimed]) == true, "关闭起手技能时不应采集其可用性。");
        Check(memory.MiscHeaders == 1 && memory.MiscStorageReads == 1, "同帧多个技能只读取一份技能详情布局。");
        Check(memory.SelectorReads == 3, "战斗帧共用起始锁定目标，保留单位和技能两次结束核验。");
        Check(memory.FullTagReads == 0, "战斗目标只读取类型至动态标志区间。");
        var source = new FakeReader { CombatRead = () => reader.ObserveCombat(Scope, default) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);

        memory.SetCombatTick(999);
        var beforeCooldown = await provider.ReadAsync(default);
        Check(beforeCooldown.ReadyKey(arcane) == "D2", "奥术在类别冷却开始前可以出手。");
        memory.SetCombatTick(2000);
        Check(await provider.TryCastAsync(beforeCooldown, arcane, default) is null && input.Keys.Count == 0,
            "选技后类别冷却开始时，临发复核应拦截奥术发键。");
        var blocked = await provider.ReadAsync(default);
        Check(blocked.CanFight && !blocked.Busy && blocked.ReadyKey(aimed) == "D6", "瞄准射击在此距离可以出手。");
        Check(blocked.ReadyKey(arcane) is null && blocked.RangedStatus(arcane) is
            { Reason: SkillReadiness.Cooldown, BlockingCooldown: { SpellId: 1293241, Category: 1173 } },
            "后台刚启动时，召唤雄鹰的共享冷却也应挡住奥术射击。");
        await new SkillRotation(settings, provider, NoOpAppLogger.Instance).TickAsync(blocked, default);
        Check(input.Keys.SequenceEqual(["D6"]), "奥术冷却时立即出手下一项瞄准射击。");

        memory.SetCombatTick(7000);
        var ready = await provider.ReadAsync(default);
        Check(ready.ReadyKey(arcane) == "D2" && ready.ReadyKey(aimed) == "D6",
            "共享冷却结束时，奥术射击应恢复到可用列表。");
    }

    internal static async Task HunterSharedSkillUsesBothCombatModesAsync()
    {
        var hawk = new ConfiguredSkill(1293241, "召唤雄鹰");
        var aimed = new ConfiguredSkill(20900, "瞄准射击");
        var settings = new AccountSkillSettings { Enabled = true, Priority = [hawk, aimed], Melee = [hawk] };
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var reader = memory.CombatReader(settings);
        reader.ConfigureCombatSkills(new() { AutoHuntEnabled = true, HunterEnabled = true, Skills = settings });
        var source = new FakeReader { CombatRead = () => reader.ObserveCombat(Scope, default) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = stop.Token;

        memory.SetPlayerCombat(true);
        memory.SetCombatTick(999);
        var ranged = await provider.ReadAsync(token);
        Check(ranged.ReadyKey(hawk.SpellId) == "D2" && ranged.RangedStatus(hawk.SpellId) is { Reason: SkillReadiness.Ready },
            "同时配置远程和近战的雄鹰在 15 码有正式的远程许可。");
        await new SkillRotation(settings, provider, NoOpAppLogger.Instance).TickAsync(ranged, token);
        Check(input.Keys.SequenceEqual(["D2"]), "远程按优先级先发雄鹰。");

        source.CombatRead = () =>
        {
            var observed = reader.ObserveCombat(Scope, default);
            var actions = observed.CombatActions!;
            return observed with { CombatActions = actions with
            {
                Spells = actions.Spells.Select(spell => spell.SpellId == hawk.SpellId
                    ? spell with { Range = null, RangeVerified = false } : spell).ToImmutableArray()
            } };
        };
        Check((await provider.ReadAsync(token)).ReadyKey(hawk.SpellId) == "D2" &&
            await provider.TryCastAsync(ranged, hawk.SpellId, token) is null && input.Keys.Count == 1,
            "同目标射程短读可以保留快照，当前动作复核仍须拦住雄鹰发键。");
        source.CombatRead = () => reader.ObserveCombat(Scope, default);

        memory.SetMonsterPosition(3.5f);
        Check(await provider.TryCastAsync(ranged, hawk.SpellId, token) is null && input.Keys.Count == 1,
            "发键前目标已贴脸时，近战许可不能用于刚选出的远程动作。");
        var melee = await provider.ReadAsync(token);
        Check(melee.ReadyKey(hawk.SpellId) == "D2" && melee.MeleeReadiness[hawk.SpellId] == SkillReadiness.Ready,
            "进入 3.5 码后，雄鹰在近战列表同样就绪。");
        await new SkillRotation(settings, provider, NoOpAppLogger.Instance).TickAsync(melee, token, melee: true);
        Check(input.Keys.SequenceEqual(["D2", "D2"]), "近战仍能释放雄鹰。");

        memory.SetMonsterPosition(15);
        Check(await provider.TryCastAsync(melee, hawk.SpellId, token, melee: true) is null && input.Keys.Count == 2,
            "目标在发键前重新拉远时，远程许可不能用于近战动作。");

        memory.SetMonsterPosition(6);
        // The shot button selects the mode. Summon Hawk itself is not a shot.
        var inRange = true;
        source.CombatRead = () =>
        {
            var observed = reader.ObserveCombat(Scope, default);
            var actions = observed.CombatActions!;
            return observed with { CombatActions = actions with
            {
                Spells = actions.Spells.Select(spell => spell.SpellId == aimed.SpellId
                    ? spell with { CheckShot = true, HotkeyInRange = inRange } : spell).ToImmutableArray()
            } };
        };
        var gray = await provider.ReadAsync(token);
        Check(gray.HunterRange == HunterRange.InRange && gray.ReadyKey(hawk.SpellId) == "D2" &&
            !gray.IsMeleeReady(hawk.SpellId), "6 码射击仍在射程内时，雄鹰保留远程许可。");
        await new SkillRotation(settings, provider, NoOpAppLogger.Instance).TickAsync(gray, token);
        Check(input.Keys.SequenceEqual(["D2", "D2", "D2"]), "6 码保持远程轮转时应能召唤雄鹰。");

        inRange = false;
        var red = await provider.ReadAsync(token);
        Check(red.HunterRange == HunterRange.TooClose &&
            red.MeleeUnavailableReason(hawk.SpellId) == SkillReadiness.OutsideMeleeReach,
            "6 码射击变红时转入近战接近，尚未达到 3.5 码。");
        await new SkillRotation(settings, provider, NoOpAppLogger.Instance).TickAsync(red, token, melee: true);
        Check(await provider.TryCastAsync(red, hawk.SpellId, token, melee: true) is null && input.Keys.Count == 3,
            "近战轮转和临发复核不能借用雄鹰的远程许可。");
        source.CombatRead = () => reader.ObserveCombat(Scope, default);
        memory.SetCombatTick(2000);
        foreach (var distance in new[] { 15, 2 })
        {
            memory.SetMonsterPosition(distance);
            Check((await provider.ReadAsync(token)).ReadyKey(hawk.SpellId) is null,
                "同一技能冷却同时限制远程和近战。");
        }
    }

    internal static async Task SummonedHawkCastUsesCombatAndCountAsync(bool inCombat, int livingHawks, bool expectSummon)
    {
        var hawk = new ConfiguredSkill(1293241, "召唤雄鹰");
        var aimed = new ConfiguredSkill(20900, "瞄准射击");
        (string Name, bool Opening, bool Melee, bool Moving)[] modes =
            [("起手", true, false, false), ("移动起手", true, false, true), ("远程", false, false, false), ("近战", false, true, false)];
        var failures = new List<string>();
        foreach (var (name, opening, melee, moving) in modes)
        {
            var settings = new AccountSkillSettings
            {
                Enabled = true, Priority = [hawk, aimed], OpeningEnabled = opening,
                Opening = opening ? [hawk] : [], Melee = melee ? [hawk] : []
            };
            var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
            var input = new RecordingInput();
            using var provider = HawkCombatProvider(memory, settings, input, melee);
            memory.SetPlayerCombat(inCombat);
            memory.SetPetCombat(false);
            memory.SetSummonedHawks(livingHawks);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var token = stop.Token;

            var frame = await provider.ReadAsync(token);
            Check(frame.CanFight, $"{name}样本应有一个已选中且可攻击的目标。");
            var rotation = new SkillRotation(settings, provider, NoOpAppLogger.Instance, huntOpening: opening);
            await rotation.TickAsync(frame, token, melee: melee,
                allowedSpells: moving ? new HashSet<uint> { hawk.SpellId, aimed.SpellId } : null);
            string[] expectedKeys = expectSummon ? ["D2"] : melee ? [] : ["D6"];
            if (!input.Keys.SequenceEqual(expectedKeys))
                failures.Add($"{name}预期按键 [{string.Join(", ", expectedKeys)}]，实际 [{string.Join(", ", input.Keys)}]。");
        }
        Check(failures.Count == 0,
            $"角色{(inCombat ? "战斗中" : "已脱战")}，有 {livingHawks} 只活鹰。{string.Join(" ", failures)}");
    }

    internal static async Task SummonedHawkReplenishesDuringSameFightAsync(bool melee)
    {
        var hawk = new ConfiguredSkill(1293241, "召唤雄鹰");
        var other = new ConfiguredSkill(20900, "测试攻击技能");
        var settings = new AccountSkillSettings
        {
            Enabled = true, Priority = [hawk, other], Melee = melee ? [hawk, other] : []
        };
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var input = new RecordingInput();
        using var provider = HawkCombatProvider(memory, settings, input, melee);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = stop.Token;
        var rotation = new SkillRotation(settings, provider, NoOpAppLogger.Instance);
        memory.SetPlayerCombat(true);
        memory.SetSummonedHawks(1);

        var initial = await provider.ReadAsync(token);
        await rotation.TickAsync(initial, token, melee: melee);
        Check(input.Keys.SequenceEqual(["D2"]), "一只活鹰时应先召唤。");

        memory.SetHawkCooldownStart(9010);
        memory.SetCombatTick(9020);
        memory.SetSummonedHawks(2);
        await rotation.TickAsync(await provider.ReadAsync(token), token, melee: melee);
        Check(input.Keys.SequenceEqual(["D2"]), "确认第一次召唤时不应重复发键。");

        memory.SetCombatTick(15100);
        var capped = await provider.ReadAsync(token);
        Check(capped.ReadyKey(hawk.SpellId) is null && capped.ReadyKey(other.SpellId) == "D6",
            "冷却已结束，但同场两只活鹰时只允许其他攻击技能。");

        memory.SetSummonedHawks(1);
        memory.SetCombatTick(15120);
        var replenishment = await provider.ReadAsync(token);
        Check(replenishment.Target == initial.Target && replenishment.ReadyKey(hawk.SpellId) == "D2" &&
            replenishment.ReadyKey(other.SpellId) == "D6", "同一目标少一只活鹰后，正式快照应重新放行召唤。");
        await rotation.TickAsync(replenishment, token, melee: melee);
        Check(input.Keys.SequenceEqual(["D2", "D2"]),
            $"本轮召唤过也应立即补召，实际按键为 {string.Join(", ", input.Keys)}。");
    }

    internal static async Task SummonedHawkCastRechecksBeforeInputAsync(bool leavesCombat)
    {
        const uint hawk = 1293241;
        var settings = new AccountSkillSettings { Enabled = true, Priority = [new(hawk, "召唤雄鹰"), new(20900, "瞄准射击")] };
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var input = new RecordingInput();
        using var provider = HawkCombatProvider(memory, settings, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = stop.Token;
        memory.SetPlayerCombat(true);
        memory.SetSummonedHawks(1);

        var before = await provider.ReadAsync(token);
        Check(before.ReadyKey(hawk) == "D2", "战斗中只有一只活鹰时，召唤应可用。");
        if (leavesCombat) memory.SetPlayerCombat(false);
        else memory.SetSummonedHawks(2);
        Check(await provider.TryCastAsync(before, hawk, token) is null && input.Keys.Count == 0,
            leavesCombat ? "选技后、发键前脱战时，应撤回召唤许可。" : "选技后、发键前变为两只活鹰时，应撤回召唤许可。");

        memory.SetPlayerCombat(true);
        memory.SetSummonedHawks(1);
        var after = await provider.ReadAsync(token);
        Check(await provider.TryCastAsync(after, hawk, token) is not null && input.Keys.SequenceEqual(["D2"]),
            leavesCombat ? "重新进入战斗时仍只有一只活鹰，召唤应恢复可用。" : "同场战斗中一只鹰消失后，召唤应恢复可用。");
    }

    internal static async Task SummonedHawkShortReadOnlyBlocksHawkInputAsync()
    {
        const uint hawk = 1293241;
        const uint aimed = 20900;
        var settings = new AccountSkillSettings { Enabled = true, Priority = [new(hawk, "召唤雄鹰"), new(aimed, "瞄准射击")] };
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var input = new RecordingInput();
        using var provider = HawkCombatProvider(memory, settings, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = stop.Token;
        memory.SetPlayerCombat(true);
        memory.SetSummonedHawks(1);
        var before = await provider.ReadAsync(token);
        Check(before.ReadyKey(hawk) == "D2", "当前会话已经发布雄鹰可用。");

        memory.ShortHawkOwner = true;
        var retained = await provider.ReadAsync(token);
        Check(retained.ReadyKey(hawk) == "D2" && retained.ReadyKey(aimed) == "D6",
            "归属短读保留已发布的同目标许可，瞄准射击仍可用。");
        Check(await provider.TryCastAsync(retained, hawk, token) is null && input.Keys.Count == 0,
            "雄鹰归属短读时，旧发布不能放行召唤键。");
        memory.HawkOwnerReads = 0;
        Check(await provider.TryCastAsync(retained, aimed, token) is not null && input.Keys.SequenceEqual(["D6"]) &&
            memory.HawkOwnerReads == 0, "发瞄准射击前不读取雄鹰归属。");
    }

    internal static async Task ExpiredHawkStopsCountingBeforeItsObjectDisappearsAsync()
    {
        const uint hawk = 1293241;
        var settings = new AccountSkillSettings { Enabled = true, Priority = [new(hawk, "召唤雄鹰"), new(20900, "瞄准射击")] };
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var input = new RecordingInput();
        using var provider = HawkCombatProvider(memory, settings, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = stop.Token;
        memory.SetPlayerCombat(true);
        memory.SetSummonedHawks(1);
        var initial = await provider.ReadAsync(token);
        Check(initial.ReadyKey(hawk) == "D2", "第一次确认场景中有一只雄鹰。");

        memory.SetCombatTick(15000);
        memory.SetSummonedHawks(2);
        Check((await provider.ReadAsync(token)).RangedUnavailableReason(hawk) == SkillReadiness.SummonLimitReached,
            "第二只鹰出现后应达到数量上限。");

        memory.SetCombatTick(26999);
        var beforeExpiry = await provider.ReadAsync(token);
        Check(beforeExpiry.Target == initial.Target && beforeExpiry.ReadyKey(hawk) is null,
            "第一只鹰差一毫秒到期时，两只仍都计入。");

        // Leave both scene objects present, with unchanged ownership, health and death flags.
        memory.SetCombatTick(27000);
        memory.ShortHawkOwner = true;
        Check((await provider.ReadAsync(token)).ReadyKey(hawk) is null,
            "只经过时间但未重新核实归属时，保留上一份正式许可。");
        memory.ShortHawkOwner = false;
        var afterExpiry = await provider.ReadAsync(token);
        Check(afterExpiry.Target == initial.Target && afterExpiry.ReadyKey(hawk) == "D2",
            "首个 GUID 到期时应排除场景残留对象，仍在有效期的另一只鹰保留。");
        Check(await provider.TryCastAsync(afterExpiry, hawk, token) is not null && input.Keys.SequenceEqual(["D2"]),
            "发键复核也应排除已到期的雄鹰，允许在同一场战斗中补召。");

        memory.SetCombatTick(27001);
        memory.SetSummonedHawks(3);
        var replenished = await provider.ReadAsync(token);
        Check(replenished.RangedUnavailableReason(hawk) == SkillReadiness.SummonLimitReached,
            "一只残留对象和两只有效鹰应达到上限，第二只鹰仍按各自的首次核实时间计算。");
    }

    internal static async Task SummonedHawkCountsOnlyLivingOwnedHawksAsync()
    {
        const uint hawk = 1293241;
        var settings = new AccountSkillSettings { Enabled = true, Priority = [new(hawk, "召唤雄鹰"), new(20900, "瞄准射击")] };
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var input = new RecordingInput();
        using var provider = HawkCombatProvider(memory, settings, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = stop.Token;
        memory.SetPlayerCombat(true);
        memory.SetSummonedHawks(2);
        Check((await provider.ReadAsync(token)).ReadyKey(hawk) is null, "两只本人的活鹰达到上限。");
        memory.SetHawkOwner(1, Guid.NewGuid());
        Check((await provider.ReadAsync(token)).ReadyKey(hawk) == "D2", "别人的鹰不计数。");
        memory.SetHawkOwner(1, Scope.Player);
        memory.SetHawkHealth(1, 0);
        Check((await provider.ReadAsync(token)).ReadyKey(hawk) == "D2", "血量归零的鹰不计数。");
        memory.SetHawkHealth(1, 100);
        memory.SetHawkDeadFlag(1);
        Check((await provider.ReadAsync(token)).ReadyKey(hawk) == "D2", "仍有血量但已标记死亡的鹰不计数。");
    }

    private static WowSkillSnapshotProvider HawkCombatProvider(PetMemory memory, AccountSkillSettings settings,
        RecordingInput input, bool melee = false)
    {
        var reader = memory.CombatReader(settings);
        reader.ConfigureCombatSkills(new() { AutoHuntEnabled = true, HunterEnabled = true, Skills = settings });
        memory.SetCombatTick(9000);
        if (melee) memory.SetMonsterPosition(2);
        return new(new FakeReader
        {
            CombatRead = () => reader.ObserveCombat(Scope, default),
            CombatInputRead = spellId => reader.ObserveCombatInput(Scope, spellId, default)
        }, NoOpAppLogger.Instance, input);
    }

    internal static void SelectedAuctioneerSupportsMaintenanceBinding()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        Check(memory.ReadSelectedServiceNpc(0x200000) is
            { EntryId: 42, Position: not null, CanAuction: true, SellsGoods: false, CanRepair: false },
            "拍卖师标志应单独支持选中 NPC 的绑定快照。");
        Check(memory.ReadSelectedServiceNpc(0x80) is { CanAuction: false, SellsGoods: true },
            "普通商人的绑定快照保持有效，拍卖能力独立确认。");
        Check(memory.ReadSelectedServiceNpc(0x20000) is null, "普通银行 NPC 不属于整备绑定目标。");
    }

    private sealed class PetMemory
    {
        private const ulong Module = 0x10000;
        private const ulong Manager = 0x20000;
        private const ulong PlayerObject = 0x40000;
        private const ulong PetObject = 0x44000;
        private const ulong MonsterObject = 0x48000;
        private const ulong NpcOwnerObject = 0x4C000;
        private const uint ActivePets = 0x80;
        private const ulong ManaIndexTable = 0x29000;
        private const ulong ManaSlot = PlayerObject + 0x1BC0 + 2 * sizeof(int);
        private static readonly Dictionary<uint, byte[]> ManaCode = new()
        {
            [0x2FD79B9] = Convert.FromHexString("E8D2667CFF83F8FF740A4898448B8C86C01B0000"),
            [0x2FD7ABD] = Convert.FromHexString("E8CE657CFF83F8FF74158BC0440FB6C6418B8C81F0200000"),
            [0x279E0A6] = Convert.FromHexString("0FBE811D1E0000FFC8480FBECA4C6BC01E488B059A02B1054C03C1428B0480C3")
        };
        private readonly byte[] _bytes = new byte[0x50000];
        private const ulong FirstHawkObject = 0x50000;
        private const ulong HawkObjectStride = 0x4000;
        private readonly WowSkillLayout _layout;
        private readonly WowSkillUnits _units;
        private readonly WowActionBindings _bindings;
        private readonly FakeReader _source = new();
        private readonly WowSkillSnapshotProvider _published;
        private readonly WowPetCombatLayout _petLayout;
        private static readonly WowHuntLayout Hunt = new(0x26D8, 0x10, 0x1E58, 0x94, 0x10, 4, 0, 0, 0);
        private static readonly WowUnitLevelLayout Levels = new(0x1E38, 0x1E3C);

        internal Guid Pet { get; } = MakeGuid(type: 10, entry: 21);
        internal Guid Monster { get; }
        internal bool ShortMonsterOwnership { get; set; }
        private Func<ulong, int, byte[]>? _factionMemory;
        internal bool InvalidManaSignature { get; set; }
        internal bool ShortMana { get; set; }
        internal bool ShortPlayerCombat { get; set; }
        internal bool ShortChannelTiming { get; set; }
        internal bool ShortBindingTable { get; set; }
        internal int MiscHeaders { get; private set; }
        internal int MiscStorageReads { get; private set; }
        internal int SelectorReads { get; private set; }
        internal int FullTagReads { get; private set; }
        internal int PetHealthReads { get; private set; }
        internal int MonsterDeathReads { get; private set; }
        internal int LootUiReads { get; private set; }
        internal int BindingTableReads { get; private set; }
        internal bool ShortHawkOwner { get; set; }
        internal int HawkOwnerReads { get; set; }

        internal PetMemory(WowPetCombatLayout layout, uint monsterEntry = 42)
        {
            Monster = MakeGuid(type: 8, monsterEntry);
            _published = new(_source, NoOpAppLogger.Instance);
            _petLayout = layout with { ActivePetsRva = ActivePets };
            var skill = new WowSkillLayout(new(0x8, 0x20, 0x1E28, 0x1E30, 0x1E60, 0x2000, 0x1DB0),
                Book: 0, ActionSlots: 0, MainPage: 0, PetSlots: 0, ActivePets: ActivePets, BonusPage: 0, PageFlags: 0,
                KeyByCommand: 0x200, CommandByKey: 0x300, SpellNames: 0, SelectedTarget: 0x50, History: 0, GameClock: 0,
                CastSpellOffset: 0x3EC, ChannelSpellOffset: 0x424, ActionRequirements: 0, ActionResources: 0,
                SpellMisc: 0, SpellRange: 0, MiscCache: 0, CacheDifficulty: 0, WorldDifficulty: 0, KeyCommandCount: 0,
                KeyCommandRows: 0, OverrideKeyCount: 0, OverrideKeyRows: 0, AlternateKeys: 0, AlternateKeyFlag1: 0,
                AlternateKeyFlag2: 0, AlternateKeyFlag3: 0);
            var memory = new WowSkillMemory(Module, skill, Capture);
            _layout = skill;
            _units = new(memory);
            _bindings = new(memory);
            WriteUInt64LittleEndian(At(Module + 8, 8), Manager);
            WriteUInt32LittleEndian(At(Module + 0x20 + 4, 4), 0x20);
            WriteUInt64LittleEndian(At(Module + 0x330, 8), 0x27000);
            WriteUInt32LittleEndian(At(Module + 0x348, 4), 1);
            WriteUInt64LittleEndian(At(Manager + 0x60, 8), 1);
            WriteUInt64LittleEndian(At(Manager + 0x68, 8), 0x21000);
            WriteUInt64LittleEndian(At(Manager + 0x88, 8), 2);
            WriteUInt64LittleEndian(At(Manager + 0x90, 8), 0x21020);
            WriteUnit(Scope.Player, 0x21000, 0x22000, PlayerObject);
            WriteUnit(Pet, 0x21020, 0x22400, PetObject);
            WriteUnit(Monster, 0x21040, 0x22800, MonsterObject);
            Monster.TryWriteBytes(At(Module + 0x50, 16));
            WriteUInt32LittleEndian(At(MonsterObject + 0x90, 4), monsterEntry);
            WriteUInt64LittleEndian(At(Module + ActivePets, 8), 0x23000);
            Pet.TryWriteBytes(At(0x23000, 16));
            SetPetCount(1);
            SetOwner(Scope.Player);
            SetPetTarget(Monster);
            SetPetCombat(true);
            SetDynamicFlags(0x10);
            SetPlayerLevel(15);
            At(PlayerObject + 0x1E1D, 1)[0] = 3;
            // Plant a decoy in slot 0 so the fixture detects any shortcut past the class table.
            WriteInt32LittleEndian(At(PlayerObject + 0x1BC0, 4), 500);
            WriteInt32LittleEndian(At(PlayerObject + 0x20F0, 4), 500);
        }

        internal void ConfigureNpcSummon(ulong factionModule, Func<ulong, int, byte[]> readFaction)
        {
            _factionMemory = (address, count) => readFaction(address >= Module + 0x1000000
                ? factionModule + (address - Module) : address, count);
            WriteUInt32LittleEndian(At(PlayerObject + 0x1E54, 4), 2);
            SetMonsterFaction(14);
            SetMonsterTemplate(4661, "吉尔吉斯土元素");
            WriteInt32LittleEndian(At(MonsterObject + Levels.BaseOffset, 4), 29);
            WriteUnit(NpcOwner, 0x21060, 0x22C00, NpcOwnerObject);
            WriteUInt32LittleEndian(At(NpcOwnerObject + 0x90, 4), 4651);
            WriteUInt32LittleEndian(At(NpcOwnerObject + 0x1E54, 4), 14);
            WriteInt32LittleEndian(At(NpcOwnerObject + Levels.BaseOffset, 4), 34);
            WriteSingleLittleEndian(At(0x22C00 + 0x100 + 0x7C, 4), 30);
            SetTemplate(NpcOwnerObject, 0x34000, 0x35000, 4651, "吉尔吉斯唤地者");
            SetNpcMonsterOwner();
        }

        private static Guid NpcOwner => MakeGuid(type: 8, entry: 4651);
        internal void SetNpcMonsterOwner() => SetMonsterOwner(NpcOwner);
        internal void SetNpcOwnerHealth(long health) => WriteInt64LittleEndian(At(NpcOwnerObject + 0x1E28, 8), health);
        internal void SetMonsterOwner(Guid owner) => owner.TryWriteBytes(At(MonsterObject + _petLayout.OwnerOffset, 16));
        internal void SetMonsterController(Guid owner) => owner.TryWriteBytes(At(MonsterObject + 0x1D68, 16));
        internal void SetMonsterFaction(uint faction) => WriteUInt32LittleEndian(At(MonsterObject + 0x1E54, 4), faction);
        internal void SetMonsterPosition(float x) => WriteSingleLittleEndian(At(0x22800 + 0x100 + 0x7C, 4), x);

        private Func<Guid, ulong, MonsterObservation> NearbyReader(bool hunting)
        {
            var read = typeof(WowMonsterProbe.Capture).GetMethod("ReadMonster", BindingFlags.NonPublic | BindingFlags.Static)!
                .CreateDelegate<MonsterSnapshotTests.ReadMonsterForTest>();
            var memory = new WowMonsterProbe.MonsterMemory((address, count, _) => Capture(address, (int)count));
            var factions = new WowMonsterFactionTable(Module, Capture);
            var actor = new WowMonsterPlayerFaction(2, 0, 0, new byte[256]);
            var world = _layout.World;
            var layout = new WowMonsterLayout(world.ObjectManagerRva, world.TypeTableRva, 0x1E28, 0x1E30, 0x1E60, 0x2000,
                world.NpcFlagsOffset);
            return (id, entity) =>
            {
                var guid = id.ToByteArray();
                var unit = read(memory, Module, entity, guid, id, ReadUInt64LittleEndian(guid.AsSpan(8)), layout, actor,
                    factions, hunting, hunting ? Levels : null, hunting ? _petLayout : null, null, out var target, out var issue);
                return new(id, unit, target, FactionObserved: issue is null);
            };
        }

        internal MonsterCapture ReadMonsterPreview()
        {
            var read = NearbyReader(hunting: false);
            MonsterObservation[] rows = [read(NpcOwner, 0x22C00), read(Monster, 0x22800)];
            var session = new MonsterSession(new(Scope.ProcessId, Module), Scope.World, Manager, Scope.Player, Scope.Map);
            return new(session.Process, session, rows, rows.All(row => row.FactionObserved), TraversalVerified: true);
        }

        internal WowSkillSnapshotProvider NearbySummonProvider()
        {
            var read = NearbyReader(hunting: true);
            var reader = new FakeReader
            {
                MonsterRead = () =>
                {
                    var owner = read(NpcOwner, 0x22C00).Value;
                    try
                    {
                        var units = new[] { owner, read(Monster, 0x22800).Value }.OfType<NearbyMonster>().ToArray();
                        return new(new(Scope, units), true);
                    }
                    catch (WowDmaShortReadException)
                    {
                        return new(new(Scope, owner is null ? [] : [owner]), false);
                    }
                }
            };
            return new(reader, NoOpAppLogger.Instance);
        }

        internal WowSkillSnapshotProvider SummonCombatProvider(RecordingInput input) => new(new FakeReader
        {
            CombatRead = () =>
            {
                var evidence = _units.Read(Scope, default, false, Hunt, _petLayout);
                return new(Frame(evidence.Target.Id), true)
                {
                    TargetReadings = evidence.Target,
                    CombatActions = new(100, [], 10, 0, false, false, 1, false, null, [1], [0],
                        [new(First.SpellId, false, [new(1, false, SkillBarActionKind.Spell, First.SpellId, ["D2"])],
                            new(0, 30, 0), true)])
                };
            }
        }, NoOpAppLogger.Instance, input);

        private bool _rejectCareActions;
        private bool _rejectClock;

        internal void CheckBusyCare()
        {
            var reader = CombatReader(new() { Priority = [new(14283, "奥术射击"), new(20900, "瞄准射击")] });
            Set("_huntSession", Scope);
            Set("_hunt", Hunt);
            Set("_petCombat", _petLayout);
            SetPlayerChannel(42, 100, 200);
            _rejectCareActions = true;
            var busy = reader.ObserveCareInput(Scope, new(CareMethod.Skill, 14283, Key: "D1"), default);
            Check(busy.Value.Casting && busy.CareActions is null && busy.RequiredCareActionCount == 0,
                "引导期间不读取维护动作。");
            _rejectClock = true;
            var feedback = reader.ObserveCareFeedback(Scope, null, new() { Enabled = true, BelowMana = 0 }, default);
            Check(feedback.Value.Player.Health is { Current: 100 }, "普通恢复反馈无需游戏时钟。");
            SetPlayerChannel(0, 0, 0);
            var rest = reader.ObserveCareForRules(Scope, [], new() { Enabled = true, BelowMana = 0 }, default);
            Check(rest.Value.Player.Health is { Current: 100 } && !rest.Value.Casting,
                "仅核实原地恢复条件不读游戏时钟。");
            _rejectClock = false;
            SetCombatTick(1234);
            var aura = reader.ObserveCareFeedback(Scope, new(CareSubject.PlayerAura, CareTiming.Always,
                new(CareMethod.Skill, 14283), AuraId: 14283), null, default);
            Check(aura.Value.GameTick == 1234, "光环反馈保留实际游戏时钟。");
            SetPlayerChannel(CareRule.MendPetSpellId, 1200, 2000);
            var mend = reader.ObserveCareFeedback(Scope, new(CareSubject.PetHealth, CareTiming.Always,
                new(CareMethod.Skill, CareRule.MendPetSpellId)), null, default);
            Check(mend.Value.GameTick == 1234 && mend.Value.ChannelTiming == new CareChannelTiming(1200, 2000),
                "治疗宠物反馈保留游戏时钟与核实后的引导时间。");
            void Set(string name, object value) => typeof(WowSkillReader)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(reader, value);
        }

        internal WowSkillReader CombatReader(AccountSkillSettings settings)
        {
            var arcane = settings.Priority[0].SpellId;
            var aimed = settings.Priority[1].SpellId;
            var layout = _layout with
            {
                History = 0x1000, GameClock = 0x1050, MainPage = 0x1060, BonusPage = 0x1070,
                PageFlags = 0x1080, ActionRequirements = 0x1100, ActionResources = 0x1300,
                SpellMisc = 0x1500, MiscCache = 0x1700, WorldDifficulty = 0x1720, CacheDifficulty = 0x1730
            };
            const ulong cooldown = Module + 0x1800;
            WriteUInt64LittleEndian(At(Module + layout.History + 0x10, 8), cooldown);
            WriteUInt32LittleEndian(At(cooldown + 0x10, 4), 1293241);
            WriteUInt32LittleEndian(At(cooldown + 0x24, 4), 1173);
            SetHawkCooldownStart(1000);
            WriteUInt32LittleEndian(At(cooldown + 0x2C, 4), 6000);
            WriteSingleLittleEndian(At(0x22800 + 0x100 + 0x7C, 4), 15);
            At(Module + layout.ActionRequirements + 1, 1)[0] = 1;
            At(Module + layout.ActionRequirements + 5, 1)[0] = 1;

            const ulong miscCache = Module + 0x1900;
            const ulong miscBucket = Module + 0x1980;
            const ulong first = Module + 0x19A0;
            const ulong second = Module + 0x19C0;
            const ulong expandedMiscRow = Module + 0x1A00;
            WriteUInt64LittleEndian(At(Module + layout.MiscCache, 8), miscCache);
            WriteUInt64LittleEndian(At(miscCache + 0x40, 8), 1);
            WriteUInt64LittleEndian(At(miscCache + 0x48, 8), miscBucket);
            WriteUInt64LittleEndian(At(miscBucket, 8), first);
            WriteUInt64LittleEndian(At(first, 8), second);
            WriteUInt32LittleEndian(At(first + 8, 4), arcane);
            WriteUInt32LittleEndian(At(second + 8, 4), aimed);
            WriteUInt64LittleEndian(At(first + 16, 8), expandedMiscRow);
            WriteUInt64LittleEndian(At(second + 16, 8), expandedMiscRow);
            WriteUInt64LittleEndian(At(Module + layout.SpellMisc + 0x160, 8), Module + 0x1B00);

            var reader = new WowSkillReader(null!);
            var memory = new WowSkillMemory(Module, layout, Capture);
            SetField("_memory", memory);
            SetField("_units", new WowSkillUnits(memory));
            SetField("_ranges", new WowSkillRanges(memory));
            reader.ConfigureCombatSkills(new() { Skills = settings });
            var bindings = StartupBindingSnapshot.Confirm(new(1, [],
                [new(2, false, SkillBarActionKind.Spell, arcane, ["D2"]), new(6, false, SkillBarActionKind.Spell, aimed, ["D6"])]), []);
            reader.AcceptStartupBindings(new(new("combat.startup_bindings", Guid.Empty, Guid.NewGuid(), 1), bindings));
            return reader;

            void SetField(string name, object value) => typeof(WowSkillReader)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(reader, value);
        }

        internal void SetCombatTick(uint tick) => WriteUInt32LittleEndian(At(Module + 0x1050, 4), tick);

        internal void SetHawkCooldownStart(uint tick) => WriteUInt32LittleEndian(At(Module + 0x1800 + 0x28, 4), tick);

        internal HuntWorld World(bool contest = false, bool checkPetSummon = false)
        {
            _source.WorldRead = () =>
            {
                var read = ObserveWorld(contest, checkPetSummon);
                return read with { Value = read.Value with { PlayerLevel = read.Value.PlayerLevel ?? 15 } };
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            return _published.ReadWorldAsync(deadline.Token).GetAwaiter().GetResult();
        }

        internal SkillObservation<HuntWorld> ObserveWorld(bool contest = false, bool checkPetSummon = false, bool readPlayerCombat = false) =>
            _units.ReadHunt(Scope, Hunt, contest, default, checkPetSummon ? Levels : null, _petLayout,
                checkPetSummon, readTargetLevel: false, readPlayerCombat: readPlayerCombat);

        internal SkillObservation<HuntEngagement> ObserveEngagement(Guid id, CancellationToken token) =>
            _units.ReadEngagement(Scope, id, Hunt, token);

        internal SkillObservation<HuntCorpseApproach> ObserveApproach(Guid id, CancellationToken token) =>
            _units.ReadCorpseApproach(Scope, id, Hunt, TestLootLayout.Corpse, token);

        private static readonly WowLootLayout TestLootLayout = new(0x400, 0x500, 0x510, 0x600, 0x610,
            new(0x1E58, 0x1E60, 0x94, 0x04000000, 0x00020000, 0x40));

        internal SkillObservation<HuntLoot> ObserveLoot(Guid id, CancellationToken token) =>
            _units.ReadLoot(Scope, id, Hunt, TestLootLayout, token);

        internal void SetPlayerLevel(int level) => WriteInt32LittleEndian(At(PlayerObject + Levels.BaseOffset, 4), level);

        internal void SetPlayerChannel(uint spellId, uint start, uint end)
        {
            WriteUInt32LittleEndian(At(PlayerObject + _layout.ChannelSpellOffset, 4), spellId);
            WriteUInt32LittleEndian(At(PlayerObject + 0x430, 4), start);
            WriteUInt32LittleEndian(At(PlayerObject + 0x434, 4), end);
        }

        internal HuntCareSnapshot ReadCareVitals(CareRestSettings rest, params CareRule[] rules)
        {
            _source.CareRead = () =>
            {
                var sample = _units.ReadCare(Scope, Hunt, _petLayout, rules, rest, 0, default, out var selected);
                return new(sample, true) { SelectedLivingTarget = selected };
            };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            return _published.ReadCareAsync(deadline.Token).GetAwaiter().GetResult();
        }

        internal void SetPetPower(byte kind, int current, int maximum)
        {
            At(PetObject + 0x1E21, 1)[0] = kind;
            WriteInt32LittleEndian(At(PetObject + 0x1BC0, 4), current);
            WriteInt32LittleEndian(At(PetObject + 0x20F0, 4), maximum);
        }

        internal void SetReverseBindingBucket(int link, ulong head)
        {
            WriteInt32LittleEndian(At(0x27000, 4), link);
            WriteUInt64LittleEndian(At(0x27010, 8), head);
        }

        internal void SetSelectedTarget(Guid id) => id.TryWriteBytes(At(Module + _layout.SelectedTarget, 16));

        internal CommandKeyObservation ObserveFriendlyBinding() => _bindings.ObserveCommandKey("TARGETNEARESTFRIEND", "CTRL-TAB", default);

        internal bool AllowsAttacking(bool contest = false)
        {
            var world = World(contest);
            _source.CombatRead = () =>
            {
                var evidence = _units.Read(Scope, default, contest, Hunt, _petLayout);
                return new(Frame(evidence.Target.Id), true)
                {
                    TargetReadings = evidence.Target,
                    CombatActions = new(0, [], evidence.Distance, evidence.Reach, false, false, 0, false, null, [], [], [])
                };
            };
            var combat = _published.ReadAsync(default).GetAwaiter().GetResult();
            Check(world.Target.Eligible == combat.CanFight && world.Target.BlockedByClaim == combat.BlockedByClaim,
                "锁定快照与发技能入口对同一只怪的宠物归属一致。");
            return combat.CanFight;
        }

        internal void SetOwner(Guid owner) => owner.TryWriteBytes(At(PetObject + _petLayout.OwnerOffset, 16));
        internal void ResetSelectedLock()
        {
            At(Module + 0x50, 16).Clear();
            _ = World();
            Monster.TryWriteBytes(At(Module + 0x50, 16));
        }
        internal void SetPetTarget(Guid id) => id.TryWriteBytes(At(PetObject + _petLayout.TargetOffset, 16));
        internal void SetMonsterTarget(Guid id) => id.TryWriteBytes(At(MonsterObject + _petLayout.TargetOffset, 16));
        internal void SetMonsterTemplate(uint entry, string name) => SetTemplate(MonsterObject, 0x32000, 0x33000, entry, name);

        private void SetTemplate(ulong unit, ulong template, ulong nameAddress, uint entry, string name)
        {
            WriteUInt64LittleEndian(At(unit + 0x120, 8), template);
            WriteUInt32LittleEndian(At(template + 0x2B0, 4), entry);
            WriteUInt64LittleEndian(At(template + 0x170, 8), nameAddress);
            var bytes = At(nameAddress, 128);
            bytes.Clear();
            System.Text.Encoding.UTF8.GetBytes(name, bytes);
        }
        internal void SetPetCombat(bool active) => WriteUInt32LittleEndian(At(PetObject + _petLayout.CombatFlagsOffset, 4),
            active ? _petLayout.InCombatMask : 0);
        internal void SetPlayerCombat(bool active) => WriteUInt32LittleEndian(At(PlayerObject + _petLayout.CombatFlagsOffset, 4),
            active ? _petLayout.InCombatMask : 0);

        internal void SetSummonedHawks(int count)
        {
            const uint sampleHawkEntry = 264850;
            const ulong firstHawkRow = 0x21060;
            WriteUInt64LittleEndian(At(Manager + 0x88, 8), 2UL + (ulong)count);
            At(firstHawkRow, 2 * 0x20).Clear();
            for (uint index = 0; index < count; index++)
            {
                var id = MakeGuid(type: 8, entry: sampleHawkEntry, instance: index + 1);
                var entity = 0x24000UL + index * 0x400UL;
                var obj = FirstHawkObject + index * HawkObjectStride;
                WriteUnit(id, firstHawkRow + index * 0x20UL, entity, obj);
                WriteUInt32LittleEndian(At(obj + 0x90, 4), sampleHawkEntry);
                Scope.Player.TryWriteBytes(At(obj + _petLayout.OwnerOffset, 16));
                SetTemplate(obj, 0x36000UL + index * 0x1000UL, 0x36400UL + index * 0x1000UL, sampleHawkEntry, "雄鹰");
            }
        }

        internal void SetHawkOwner(uint index, Guid owner) =>
            owner.TryWriteBytes(At(FirstHawkObject + index * HawkObjectStride + _petLayout.OwnerOffset, 16));

        internal void SetHawkHealth(uint index, long health) =>
            WriteInt64LittleEndian(At(FirstHawkObject + index * HawkObjectStride + _layout.World.HealthOffset, 8), health);

        internal void SetHawkDeadFlag(uint index) =>
            WriteUInt32LittleEndian(At(FirstHawkObject + index * HawkObjectStride + _layout.World.DeathFlagsOffset, 4), _layout.World.DeadMask);

        internal void SetPetHealth(long health) => WriteInt64LittleEndian(At(PetObject + 0x1E28, 8), health);
        internal void SetMonsterHealth(long health) => WriteInt64LittleEndian(At(MonsterObject + 0x1E28, 8), health);
        internal void SetMonsterFlags(uint flags) => WriteUInt32LittleEndian(At(MonsterObject + 0x1E58, 4), flags);
        internal bool AllowsHuntReload(bool verifyTaxi = true) =>
            _units.ReadReloadSafety(Scope, Hunt, _petLayout,
                verifyTaxi ? new(0x1E58, 0x00100000, 0x1D04, 0x2000) : null, default).Safe;

        internal void SetReloadFlight(bool flying) =>
            WriteUInt32LittleEndian(At(PlayerObject + 0x1E58, 4), flying ? 0x00100000u : 0u);

        internal int TaxiTargetReads { get; private set; }

        internal TaxiInteraction ReadTaxiActor(HuntRoutePoint position, bool shortTarget)
        {
            // The fixture has a different unit selected throughout the conversation.
            const ulong playerPosition = 0x22000 + 0x100 + 0x7C;
            WriteSingleLittleEndian(At(playerPosition, 4), (float)position.X);
            WriteSingleLittleEndian(At(playerPosition + 4, 4), (float)position.Y);
            WriteSingleLittleEndian(At(playerPosition + 8, 4), (float)position.Z);
            var units = new WowSkillUnits(new WowSkillMemory(Module, _layout, (address, count) =>
            {
                if (address == Module + _layout.SelectedTarget)
                {
                    TaxiTargetReads++;
                    if (shortTarget) return [];
                }
                return Capture(address, count);
            }));
            return units.ReadTaxiInteraction(Scope, Hunt, new(0x1E58, 0x00100000, 0x1D04, 0x2000), default);
        }

        internal CleanupNpcBinding? ReadSelectedServiceNpc(ulong flags)
        {
            SetMonsterTemplate(42, "测试 NPC");
            WriteUInt64LittleEndian(At(MonsterObject + _layout.World.NpcFlagsOffset, 8), flags);
            return _units.ReadCleanupNpc(Scope, default).Npc;
        }
        internal void SetPetCount(ulong count) => WriteUInt64LittleEndian(At(Module + ActivePets + 8, 8), count);
        internal void SetActivePetId(Guid id) => id.TryWriteBytes(At(0x23000, 16));
        internal void SetPlayerSpell(uint cast, uint channel)
        {
            WriteUInt32LittleEndian(At(PlayerObject + 0x3EC, 4), cast);
            WriteUInt32LittleEndian(At(PlayerObject + 0x424, 4), channel);
        }
        internal void SetDynamicFlags(byte flags) => At(MonsterObject + 0x94, 1)[0] = flags;

        private int _selfAuraHeaders;
        private int _enemyAuraHeaders;
        private static readonly uint AuraCode = WowClientOffsets.Current.CodeSignatures.Single(s => s.Name == "Aura槽遍历").MatchRva;

        internal SkillObservation<StatusAuraFeedback> ObserveStatusFeedback()
        {
            const ulong rows = 0x38000;
            WriteUInt64LittleEndian(At(PlayerObject + 0x5F0, 8), rows);
            WriteUInt32LittleEndian(At(PlayerObject + 0x5F8, 4), 1);
            WriteUInt32LittleEndian(At(rows + 0xE8, 4), 13165);
            return new(_units.ReadStatusFeedback(Scope, Hunt, default), true);
        }

        internal void CheckRogueAuraReads()
        {
            At(PlayerObject + 0x1E1D, 1)[0] = 4;
            WriteInt32LittleEndian(At(ManaIndexTable + (3 * 30 + 4) * sizeof(int), 4), 1);
            WriteInt32LittleEndian(At(PlayerObject + 0x20F4, 4), 5);
            SetDynamicFlags(0);
            SetMonsterHealth(100);
            var sample = _units.Read(Scope, default, false, Hunt, rogueClock: 40, detailTick: 40, sampleEffects: true);
            Check(sample.Rogue is not null && sample.Effects is { Player.Length: 0, Target.Length: 0 } &&
                _selfAuraHeaders == 2 && _enemyAuraHeaders == 2, "采样帧自身与目标各读一次，表头各核对一次。");
            var skipped = _units.Read(Scope, default, false, Hunt, rogueClock: 41, detailTick: 41, sampleEffects: true);
            Check(skipped.Effects is null && _selfAuraHeaders == 4 && _enemyAuraHeaders == 2, "采样间隔内只读取自身增益。");
            var verify = _units.Read(Scope, default, false, Hunt, rogueClock: 42, detailTick: 42, verifyEffects: true);
            Check(verify.Effects is not null && _selfAuraHeaders == 6 && _enemyAuraHeaders == 4, "临发核实不受采样间隔限制。");
        }

        internal void SetMana(int index, int current, int maximum)
        {
            WriteInt32LittleEndian(At(ManaIndexTable + 2 * 30 * sizeof(int), sizeof(int)), index);
            WriteInt32LittleEndian(At(ManaSlot, sizeof(int)), current);
            WriteInt32LittleEndian(At(PlayerObject + 0x20F0 + 2 * sizeof(int), sizeof(int)), maximum);
        }

        internal void SplitTargets(bool missing)
        {
            WriteUInt64LittleEndian(At(Manager + 0x88, 8), 1024);
            WriteUInt64LittleEndian(At(Manager + 0x90, 8), 0x50240);
            At(0x21020, 32).CopyTo(At(0x50240, 32));
            At(0x21040, 32).CopyTo(At(missing ? 0x53080UL : 0x55080UL, 32));
            _splitTable = true;
            _targetPages = !missing;
        }
        private bool _targetPages;
        internal bool FailPetTarget;
        internal bool RejectPetList;
        internal bool RejectUnusedSlots;
        internal CityBuffState? CityBuffsDuringCombat()
        {
            _source.CityBuffRead = () => new(_units.ReadCityBuffs(Scope, Hunt, _petLayout, default), true);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            return _published.ReadCityBuffsAsync(deadline.Token).GetAwaiter().GetResult();
        }
        internal void DieWithoutSelection()
        {
            WriteInt64LittleEndian(At(PlayerObject + 0x1E28, 8), 0);
            _noSelection = true;
        }
        private bool _noSelection;

        internal void SplitPlayerTable(bool missingPlayer = false, bool duplicate = false)
        {
            WriteUInt64LittleEndian(At(Manager + 0x60, 8), 1024);
            WriteUInt64LittleEndian(At(Manager + 0x68, 8), 0x50240);
            At(0x21000, 32).CopyTo(At(missingPlayer ? 0x53080UL : 0x57080UL, 32));
            if (duplicate) At(0x21000, 32).CopyTo(At(0x55080, 32));
            _splitTable = true;
        }

        private bool _splitTable;
        private byte[] Capture(ulong address, int count)
        {
            if (_rejectCareActions && address - Module is 0x1060 or 0x1070 or 0x1080 or 0x1010)
                throw new InvalidOperationException("读条期间不应查动作页和冷却链。");
            if (_rejectClock && address == Module + 0x1050)
                throw new InvalidOperationException("普通恢复反馈不应读游戏时钟。");
            if (address == Module + 0x1500) MiscHeaders++;
            if (address == Module + 0x1B00) MiscStorageReads++;
            if (address == Module + _layout.SelectedTarget) SelectorReads++;
            if (address == MonsterObject && count == 0x98) FullTagReads++;
            if (_noSelection && address == Module + _layout.SelectedTarget)
                throw new InvalidOperationException("死亡路径不需要当前选怪。");
            if (RejectUnusedSlots && address >= Module + 0x1100 && address < Module + 0x1500 &&
                (count != 1 || (address - Module) is not (0x1101 or 0x1105 or 0x1301 or 0x1305)))
                throw new InvalidOperationException("战斗只需要第 2 和第 6 格的可用性。");
            if (RejectPetList && address == Module + ActivePets)
                throw new InvalidOperationException("角色已经进战，无宠物规则时无需读取宠物列表。");
            if (FailPetTarget && address == PetObject + _petLayout.TargetOffset)
                throw new InvalidOperationException("不应读取宠物目标。");
            if (_targetPages && address >= 0x56000 && address < 0x58240 && count > 32)
                throw new InvalidOperationException("不应访问未用的目标表尾页。");
            if (_splitTable && address < 0x54000 && address + (uint)count > 0x52000)
                throw new WowDmaShortReadException("short", address, count, 0, 0);
            if (ShortChannelTiming && address == PlayerObject + 0x430) return [];
            if (address >= FirstHawkObject && (address - FirstHawkObject) % HawkObjectStride == _petLayout.OwnerOffset)
            {
                HawkOwnerReads++;
                if (ShortHawkOwner) return [];
            }
            if (ShortMonsterOwnership && address >= MonsterObject + 0x1D68 && address < MonsterObject + 0x1D98)
                return [];
            var rva = checked((uint)(address - Module));
            if (rva is 0x400 or 0x500 or 0x510 or 0x600 or 0x610) LootUiReads++;
            if (rva is >= 0x200 and < 0x380)
            {
                BindingTableReads++;
                if (ShortBindingTable) return [];
            }
            if (address == PetObject + _layout.World.HealthOffset) PetHealthReads++;
            if (address == MonsterObject + _layout.World.DeathFlagsOffset) MonsterDeathReads++;
            if (address == PlayerObject + 0x5F0) _selfAuraHeaders++;
            if (address == MonsterObject + 0x5F0) _enemyAuraHeaders++;
            if (rva == AuraCode) return Convert.FromHexString("89542410565741544155415641574883EC28F781D002000000400000");
            if (ManaCode.TryGetValue(rva, out var code))
                return InvalidManaSignature ? new byte[count] : code;
            if (rva == 0x82AE358)
            {
                var pointer = new byte[sizeof(ulong)];
                WriteUInt64LittleEndian(pointer, ManaIndexTable);
                return pointer;
            }
            if (ShortPlayerCombat && address == PlayerObject + _petLayout.CombatFlagsOffset) return [];
            if (ShortMana && address == ManaSlot) return [];
            return _factionMemory is not null && rva >= _bytes.Length
                ? _factionMemory(address, count) : At(address, count).ToArray();
        }

        private Span<byte> At(ulong address, int count) => _bytes.AsSpan(checked((int)(address - Module)), count);

        private void WriteUnit(Guid guid, ulong row, ulong entity, ulong obj)
        {
            const ulong archetype = 0x25000;
            guid.TryWriteBytes(At(row, 16));
            WriteUInt64LittleEndian(At(row + 24, 8), entity);
            WriteUInt64LittleEndian(At(entity + 8, 8), archetype);
            WriteUInt64LittleEndian(At(entity + 0xD8, 8), obj);
            WriteInt32LittleEndian(At(archetype + 0x30, 4), 0x100);
            WriteInt32LittleEndian(At(archetype + 0x34, 4), 0xD8);
            WriteUInt64LittleEndian(At(obj + 8, 8), entity);
            guid.TryWriteBytes(At(obj + 16, 16));
            At(obj + 0x24, 1)[0] = 1;
            WriteInt64LittleEndian(At(obj + 0x1E28, 8), 100);
            WriteInt64LittleEndian(At(obj + 0x1E30, 8), 100);
        }

        private static Guid MakeGuid(ulong type, uint entry, ulong? instance = null)
        {
            Span<byte> bytes = stackalloc byte[16];
            WriteUInt64LittleEndian(bytes, instance ?? entry);
            WriteUInt64LittleEndian(bytes[8..], (type << 58) | ((ulong)entry << 6));
            return new(bytes);
        }
    }
}
