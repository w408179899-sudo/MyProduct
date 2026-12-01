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
            var bot = new HuntController(Settings with { Mode = mode, HunterEnabled = true, PetSummonKey = "Ctrl+D6" },
                game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation());

            await bot.TickAsync(default);
            clock.Advance(1000);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.SummonPet && game.PetSummonKeys.SequenceEqual(["Ctrl+D6"]) &&
                game.Inputs.Count == 0 && game.Moves.Count == 0, $"{mode} 缺宠时按配置发一次键并等宠物出现。");

            game.World = game.World with { HasActivePet = true };
            await bot.TickAsync(default);
            Check(game.PetSummonKeys.Count == 1 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]),
                $"{mode} 在场宠物得到确认后继续选怪。");
        }
    }

    internal static async Task HunterSummonWaitAndRecoveryAsync()
    {
        var clock = new Clock();
        var game = new Fake { World = FrameWorld() with { PlayerCastingOrChanneling = true } };
        var bot = NewBot(game, clock, Settings with { HunterEnabled = true, ReturnHomeWhenIdle = true });
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.Count == 0, "角色读条中不抢发召唤。");

        game.World = game.World with { PlayerCastingOrChanneling = false };
        await bot.TickAsync(default);
        clock.Advance(2100);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus"]) && bot.State == HuntState.Acquire,
            "宠物未出现时结束短暂等待，继续主循环。");
        clock.Advance(2900);
        await bot.TickAsync(default);
        Check(game.PetSummonKeys.SequenceEqual(["OemPlus", "OemPlus"]), "缺宠只在重试间隔届满后再按一次。");

        game.World = game.World with { Life = HuntLife.Dead };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReleaseSpirit && game.PetSummonKeys.Count == 2 && game.Releases == 1,
            "角色死亡打断召唤等待，释放输入并进入恢复。");
        game.World = game.World with { Life = HuntLife.Ghost };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.ReachCorpse && game.PetSummonKeys.Count == 2, "鬼魂跑尸时不召唤。");
        game.World = game.World with { Life = HuntLife.Alive };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.SummonPet && game.PetSummonKeys.Count == 3, "确认复活并仍缺宠时重新召唤。");
    }

    internal static async Task HunterSummonDispatchAsync()
    {
        var expected = FrameWorld();
        var input = new RecordingInput();
        var reader = new FakeReader { World = expected };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);

        Check(await game.TrySummonPetAsync(expected, "OemPlus", default) && input.Keys.SequenceEqual(["OemPlus"]),
            "真实输入入口发配置的等号键。");
        reader.World = expected with { HasActivePet = true };
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default), "发键前宠物已在场时拦截。");
        reader.World = expected with { PlayerCastingOrChanneling = true };
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default), "发键前角色开始读条时拦截。");
        reader.World = expected with { Life = HuntLife.Ghost };
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default), "发键前角色死亡时拦截。");
        reader.World = expected;
        reader.Pose = new(new(Scope, new(Position(Start), new(0, 10, Now), false)), true);
        Check(await game.FaceAsync(expected, new(20, 0, 0), (_, _) => Task.FromResult(true), default) == HuntMove.Arrived,
            "模拟角色仍按住视角右键。");
        input.OnRightUp = () => reader.World = expected with { HasActivePet = true };
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default) && input.CameraButtons.SequenceEqual(["down", "up"]),
            "松开视角右键期间宠物出现时不再按召唤键。");
        input.OnRightUp = null;
        reader.World = expected;
        await game.ReadWorldAsync(default);
        reader.Fail = true;
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default), "DMA 短读时不能用旧的缺宠状态发键。");
        reader.Fail = false;
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = expected with { Session = reader.Scope };
        Check(!await game.TrySummonPetAsync(expected, "OemPlus", default) && input.Keys.Count == 1,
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
            game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)], InteractKey = "F" };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with
            {
                Mode = mode, StationaryRadius = 2, PathRadius = 2, TargetNames = [normal.Name], ReturnHomeAfterCombat = true
            }, excluded: [selfAttacker.Name, petAttacker.Name]);

            await bot.TickAsync(default);
            Select(normal);
            await bot.TickAsync(default);
            game.Monsters = new(Scope, [normal, foreign, petAttacker, selfAttacker]);
            await bot.TickAsync(default);
            Check(game.FacedPoints.Last() == normal.Position, "已有战斗先打完当前目标。");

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
            await bot.TickAsync(default);
            Check(game.Inputs.Last() == HuntInput.ClearDeadTarget && game.LootActions.Count == 0,
                "威胁全部清完后才清掉当前尸体的硬选择，以便安全恢复拾取。");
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
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, false)], InteractKey = "F" };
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
        var world = await provider.ReadWorldAsync(default);
        var monsters = await provider.ReadMonstersAsync(default);
        reader.Fail = true;
        Check(ReferenceEquals(await provider.ReadWorldAsync(default), world) &&
            ReferenceEquals(await provider.ReadMonstersAsync(default), monsters), "短读维持同会话已发布的宠物交战快照。");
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

    internal static void PetCombatLayoutAndOwnership()
    {
        var bytes = new Dictionary<uint, string>
        {
            [0x2B547C4] = "48391DC5916B057611488B05B4916B050F10000F11442420",
            [0x2B5483A] = "488D8F881D000041B9E55A00004C8D053231AC02BA40000000E8",
            [0x2FB5927] = "4885C074520F1080B81D00000F2903488B430848C1E83A",
            [0x1E0F1A0] = "F780581E0000000008007406400FB6C7"
        };
        var layout = WowPetCombatLayout.Resolve((rva, _) => Convert.FromHexString(bytes[rva]));
        Check(layout is { ActivePetsRva: 0x820D988, OwnerOffset: 0x1D88, TargetOffset: 0x1DB8,
            CombatFlagsOffset: 0x1E58, InCombatMask: 0x80000 }, "用 71139 特征解析宠物列表、归属和目标字段。");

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
        Check(!memory.AllowsAttacking() && memory.World() is { HasActivePet: false, LocalPets.Count: 0 },
            "宠物列表中不属于当前角色的对象不算在场宠物，也不参与协战。");
        memory.SetOwner(Scope.Player);
        memory.SetPetCombat(false);
        Check(memory.AllowsAttacking() && !memory.World().LocalPets.Single().InCombat, "怪物指向待机宝宝也属于防守。");
        memory.ResetSelectedLock();
        memory.SetPetCombat(true);
        memory.SetPetHealth(0);
        Check(!memory.AllowsAttacking() && memory.World() is { HasActivePet: true, CanSummonPet: false, LocalPets.Count: 0 },
            "死亡但仍在场的宠物不参与协战，也不按召唤键。");
        memory.SetPetHealth(100);
        memory.SetMonsterTarget(Guid.NewGuid());
        Check(!memory.AllowsAttacking() && memory.AllowsAttacking(contest: true), "只放行同一怪物，普通抢怪设置仍有效。");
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
        Check(memory.World() is { HasActivePet: true, LocalPets.Count: 0 }, "活动名单先出现时等待场景加载宠物对象。");
        memory.SetActivePetId(memory.Pet);
        memory.SetPetCount(0);
        memory.SetMonsterTarget(Scope.Player);
        Check(memory.AllowsAttacking(), "没有宠物时，攻击玩家的怪仍属于防守。");
        memory.SetPetCount(1);
        memory.SetMonsterHealth(0);
        memory.SetDynamicFlags(0x14);
        Check(memory.World().Target is { Health: 0, Lootable: false } && !memory.AllowsAttacking(),
            "协战资格不能放行他人归属尸体的拾取。");

        bytes[0x1E0F1A0] = bytes[0x1E0F1A0].Replace("00000800", "00000400", StringComparison.Ordinal);
        try { WowPetCombatLayout.Resolve((rva, _) => Convert.FromHexString(bytes[rva])); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("不匹配的宠物战斗特征必须拒绝。");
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

    private sealed class PetMemory
    {
        private const ulong Module = 0x10000;
        private const ulong Manager = 0x20000;
        private const ulong PlayerObject = 0x40000;
        private const ulong PetObject = 0x44000;
        private const ulong MonsterObject = 0x48000;
        private const uint ActivePets = 0x80;
        private readonly byte[] _bytes = new byte[0x50000];
        private readonly WowSkillUnits _units;
        private readonly WowActionBindings _bindings;
        private readonly WowPetCombatLayout _petLayout;
        private static readonly WowHuntLayout Hunt = new(0x26D8, 0x10, 0x1E58, 0x94, 0x10, 4, 0, 0, 0);

        internal Guid Pet { get; } = MakeGuid(type: 10, entry: 21);
        internal Guid Monster { get; } = MakeGuid(type: 8, entry: 42);

        internal PetMemory(WowPetCombatLayout layout)
        {
            _petLayout = layout with { ActivePetsRva = ActivePets };
            var skill = new WowSkillLayout(new(0x8, 0x20, 0x1E28, 0x1E30, 0x1E60, 0x2000, 0x1DB0),
                Book: 0, ActionSlots: 0, MainPage: 0, PetSlots: 0, ActivePets: ActivePets, BonusPage: 0, PageFlags: 0,
                KeyByCommand: 0x200, CommandByKey: 0x300, SpellNames: 0, SelectedTarget: 0x50, History: 0, GameClock: 0,
                CastSpellOffset: 0x3EC, ChannelSpellOffset: 0x424, ActionRequirements: 0, ActionResources: 0,
                SpellMisc: 0, SpellRange: 0, MiscCache: 0, CacheDifficulty: 0, WorldDifficulty: 0, KeyCommandCount: 0,
                KeyCommandRows: 0, OverrideKeyCount: 0, OverrideKeyRows: 0, AlternateKeys: 0, AlternateKeyFlag1: 0,
                AlternateKeyFlag2: 0, AlternateKeyFlag3: 0);
            var memory = new WowSkillMemory(Module, skill, (address, count) => At(address, count).ToArray());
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
            WriteUInt32LittleEndian(At(MonsterObject + 0x90, 4), 42);
            WriteUInt64LittleEndian(At(Module + ActivePets, 8), 0x23000);
            Pet.TryWriteBytes(At(0x23000, 16));
            SetPetCount(1);
            SetOwner(Scope.Player);
            SetPetTarget(Monster);
            SetPetCombat(true);
            SetDynamicFlags(0x10);
        }

        internal HuntWorld World(bool contest = false, bool checkPetSummon = false) =>
            _units.ReadHunt(Scope, Hunt, _bindings, contest, default, petCombat: _petLayout, checkPetSummon: checkPetSummon);

        internal bool AllowsAttacking(bool contest = false)
        {
            var world = World(contest);
            var combat = _units.Read(Scope, default, contest, Hunt, _petLayout);
            Check(world.Target.Eligible == combat.CanFight, "锁定快照与发技能入口对同一只怪的宠物归属一致。");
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
        internal void SetPetCombat(bool active) => WriteUInt32LittleEndian(At(PetObject + _petLayout.CombatFlagsOffset, 4),
            active ? _petLayout.InCombatMask : 0);
        internal void SetPetHealth(long health) => WriteInt64LittleEndian(At(PetObject + 0x1E28, 8), health);
        internal void SetMonsterHealth(long health) => WriteInt64LittleEndian(At(MonsterObject + 0x1E28, 8), health);
        internal void SetMonsterFlags(uint flags) => WriteUInt32LittleEndian(At(MonsterObject + 0x1E58, 4), flags);
        internal void SetPetCount(ulong count) => WriteUInt64LittleEndian(At(Module + ActivePets + 8, 8), count);
        internal void SetActivePetId(Guid id) => id.TryWriteBytes(At(0x23000, 16));
        internal void SetPlayerSpell(uint cast, uint channel)
        {
            WriteUInt32LittleEndian(At(PlayerObject + 0x3EC, 4), cast);
            WriteUInt32LittleEndian(At(PlayerObject + 0x424, 4), channel);
        }
        internal void SetDynamicFlags(byte flags) => At(MonsterObject + 0x94, 1)[0] = flags;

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

        private static Guid MakeGuid(ulong type, uint entry)
        {
            Span<byte> bytes = stackalloc byte[16];
            WriteUInt64LittleEndian(bytes, entry);
            WriteUInt64LittleEndian(bytes[8..], (type << 58) | ((ulong)entry << 6));
            return new(bytes);
        }
    }
}
