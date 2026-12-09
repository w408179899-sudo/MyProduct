using System.Collections.Immutable;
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
        Check(gameWithBuff.CareActions.SequenceEqual([potion]), "使用药水后等待结果，未确认时也遵守间隔。");
        gameWithBuff.Care = gameWithBuff.Care with { Player = gameWithBuff.Care.Player with { Health = new(90, 100), Auras = [] } };
        await controller.TickAsync(default);
        Check(gameWithBuff.CareActions.SequenceEqual([potion, state]), "药水恢复后，缺少的状态交由配置技能补齐。");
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
        Check(game.CarePosture.SequenceEqual([true]) && bot.State == HuntState.Care, "脱战且低血蓝时只坐一次。");
        SetPlayer(90, 84);
        await bot.TickAsync(default);
        Check(game.CarePosture.SequenceEqual([true]), "血量到目标但蓝量没到时继续坐地。");
        SetPlayer(90, 85);
        await bot.TickAsync(default);
        Check(game.CarePosture.SequenceEqual([true, false]), "血蓝达到各自目标时起身。");

        clock.Advance(8000);
        SetPlayer(30, 20);
        await bot.TickAsync(default);
        game.Care = game.Care with { InCombat = true };
        await bot.TickAsync(default);
        await bot.TickAsync(default);
        Check(game.CarePosture.SequenceEqual([true, false, true, false]), "坐地遭遇战斗立即结束恢复，战斗中不再坐。");

        clock.Advance(8000);
        game.Care = game.Care with { InCombat = false };
        await bot.TickAsync(default);
        clock.Advance(7100);
        await bot.TickAsync(default);
        Check(game.CarePosture.SequenceEqual([true, false, true, false, true, false]),
            "坐下后持续没有恢复也会起身返回挂机。");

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
            Check(game.CarePosture.SequenceEqual([true]) && bot.State == HuntState.Care,
                "即使角色满血，脱战时宝宝血量低于触发值也要坐地等待。");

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
            Check(game.CarePosture.SequenceEqual([true]), "角色达标后继续等宝宝，宝宝血量进展续算恢复等待。");

            game.Care = game.Care with { Pet = initial.Pet! with { Health = new(82, 100) } };
            await bot.TickAsync(default);
            Check(game.CarePosture.SequenceEqual([true, false]), "宝宝达到自己的恢复线时才起身。");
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
        Check(game.CarePosture.Count == 0, "没有活宝宝或血量正好等于触发线时，不为宝宝坐地。");

        game.Care = initial;
        await bot.TickAsync(default);
        Check(game.CarePosture.SequenceEqual([true]), "低血量的当前宝宝触发坐地恢复。");
        game.Care = initial with { Pet = pet with { Id = Guid.NewGuid() } };
        await bot.TickAsync(default);
        Check(game.CarePosture.SequenceEqual([true, false]), "更换宝宝后结束为原宝宝启动的坐地恢复。");

        var hunter = new Fake { Care = initial, World = FrameWorld() with { PlayerLevel = 15, HasActivePet = true } };
        var hunting = NewBot(hunter, new Clock(), Settings with { HunterEnabled = true, Care = new() { Rest = rest } });
        await hunting.TickAsync(default);
        hunter.World = hunter.World with { HasActivePet = false };
        hunter.Care = initial with { Pet = null };
        await hunting.TickAsync(default);
        Check(hunter.CarePosture.SequenceEqual([true, false]) && hunter.PetSummonKeys.Count == 0,
            "猎人的宝宝消失时先结束坐地，再进行召唤或复活。");
        await hunting.TickAsync(default);
        Check(hunter.PetSummonKeys.Count == 1, "起身后继续缺宠流程。");
    }

    internal static async Task CareRestRechecksPetBeforeSittingAsync()
    {
        var rest = ReadPetRest() with { BelowHealth = 0 };
        var initial = CareFrame(inCombat: false);
        var pet = initial.Pet!;
        var current = initial;
        var reader = new FakeReader
        {
            CareRead = () => new(current, true) { RequiredCareActionCount = current.ReadyKeys.Count }
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var expected = await provider.ReadCareAsync(default);
        current = initial with { Pet = pet with { Health = new(80, 100) } };
        Check(!await provider.TryCarePostureAsync(expected, rest, sit: true, default),
            "发坐下键前，宝宝已恢复到触发线上方时取消动作。");
        current = initial with { Pet = pet with { Id = Guid.NewGuid() } };
        Check(!await provider.TryCarePostureAsync(expected, rest, sit: true, default),
            "发坐下键前发现宝宝换了身份时重新判断。");
        current = initial;
        Check(await provider.TryCarePostureAsync(expected, rest, sit: true, default) && input.Keys.SequenceEqual(["X"]),
            "同一只活宝宝仍低血量时使用现有坐下键。");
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
            "坐地关闭或宝宝触发线为零时，无维护规则就无需采集宝宝数据。");
        var reader = new FakeReader { CareRead = () => new(memory.ReadCareVitals(rest), true) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var snapshot = await provider.ReadCareAsync(default);
        Check(snapshot.Player.Health == new CareResource(100, 100) && snapshot.Pet?.Id == memory.Pet &&
            snapshot.LivePetHealth == new CareResource(53, 100), "只配置坐地也要发布本人活宝宝的血量。");

        Check(await provider.TryCarePostureAsync(snapshot, rest, sit: true, default) && input.Keys.SequenceEqual(["X"]),
            "角色满血、宝宝低于触发线时，通过正式快照复核并发出坐下键。");
        memory.SetPetHealth(55);
        Check(!await provider.TryCarePostureAsync(snapshot, rest, sit: true, default), "到达触发线时不再下发坐下键。");
        memory.SetPetHealth(53);
        memory.SetOwner(Guid.NewGuid());
        Check((await provider.ReadCareAsync(default)).Pet is null &&
            !await provider.TryCarePostureAsync(snapshot, rest, sit: true, default), "不使用其他角色的宝宝血量。");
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
        Check(game.CareActions.SequenceEqual([heal, food]) && controller.State == HuntState.Care, "脱战后吃食品并等待恢复。");
        game.Care = game.Care with { Player = game.Care.Player with { Mana = new(85, 100) } };
        await controller.TickAsync(default);
        Check(game.CarePosture.SequenceEqual([false]), "食物恢复达标后起身继续挂机。");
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
        Check(game.PetSummonKeys.Count == 1 && game.CarePosture.SequenceEqual([true]),
            "召唤超时后设置了坐地回蓝，先恢复再按复活键。");

        game.World = game.World with { PlayerMana = new(430, 500) };
        game.Care = game.Care with { Player = game.Care.Player with { Mana = new(86, 100) } };
        await controller.TickAsync(default);
        Check(game.CarePosture.SequenceEqual([true, false]) && game.PetSummonKeys.Count == 1, "蓝量恢复达标后先起身。");
        await controller.TickAsync(default);
        Check(game.PetSummonKeys.Last() == "D0", "起身后按 0 复活宝宝。");
    }

    internal static async Task CareRestUsesOneKeyForBothDirectionsAsync()
    {
        var current = CareFrame(inCombat: false);
        var reader = new FakeReader
        {
            CareRead = () => new(current, true) { RequiredCareActionCount = current.ReadyKeys.Count }
        };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var rest = new CareRestSettings { Enabled = true };
        var expected = await provider.ReadCareAsync(default);
        Check(await provider.TryCarePostureAsync(expected, rest, sit: true, default), "默认按 X 坐下。");
        current = current with { InCombat = true };
        Check(!await provider.TryCarePostureAsync(expected, rest, sit: true, default), "进战前复核，避免误按坐下。");
        Check(await provider.TryCarePostureAsync(expected, rest, sit: false, default) && input.Keys.SequenceEqual(["X", "X"]),
            "起身走同一个默认 X 键。");

        rest = rest with { ToggleKey = "Ctrl+D6" };
        current = current with { InCombat = false };
        expected = await provider.ReadCareAsync(default);
        Check(await provider.TryCarePostureAsync(expected, rest, sit: true, default) &&
            await provider.TryCarePostureAsync(expected, rest, sit: false, default) &&
            input.Keys.SequenceEqual(["X", "X", "Ctrl+D6", "Ctrl+D6"]), "自定义键同样用于坐下和起身。");
    }

    internal static void CareReadsActualHealthAndManaSlots()
    {
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000));
        var rest = new CareRestSettings { Enabled = true };
        var rule = new CareRule(CareSubject.PetMana, CareTiming.Always, CareSkill);
        memory.SetMana(2, 0, 475);
        memory.SetPetHealth(53);
        memory.SetPetPower(0, 87, 190);
        var snapshot = memory.ReadCareVitals(rest, rule);
        Check(snapshot.InCombat && snapshot.Player.Health == new CareResource(100, 100) &&
            snapshot.Player.Mana == new CareResource(0, 475) &&
            snapshot.Pet is { } pet && pet.Id == memory.Pet && pet.Health == new CareResource(53, 100) &&
            pet.Mana == new CareResource(87, 190), "使用玩家法力索引与本人宝宝资源槽，百分比保留最大值。");
        memory.SetPetPower(2, 87, 190);
        Check(memory.ReadCareVitals(rest, rule).Pet!.Mana == default(CareResource),
            "集中值是合法资源类型，但不参与蓝量维护。");
        memory.SetPetCombat(false);
        memory.SetMonsterTarget(memory.Pet);
        Check(memory.World().Target.Defending && memory.ReadCareVitals(rest, rule).InCombat,
            "锁定的怪物正在瞄准本人宝宝时，按战斗中执行维护。");
        memory.SetOwner(Guid.NewGuid());
        Check(memory.ReadCareVitals(rest, rule).Pet is null, "其他主人或已消失宝宝的血蓝不进入本账号维护。");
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
            await provider.TryCarePostureAsync(snapshot, new() { Enabled = true }, sit: true, deadline.Token) &&
            input.Keys.SequenceEqual(["D4", "X"]), "其他技能与坐下都能使用当前已核实的数据。");

        bindings = bindings.SetItem(pending, [new(1, 0, "D8", true)]);
        snapshot = await provider.ReadCareAsync(deadline.Token);
        Check(await provider.TryCareActionAsync(snapshot, pendingRule, deadline.Token) &&
            input.Keys.SequenceEqual(["D4", "X", "D8"]), "自动使用随后核实的实际键位。");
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
        Check(WowCareAuras.Read(unit, 40, Read).SetEquals([10u, 30u]), "读取两个光环槽组，跳过过期与未分配槽位记录。");
        Check(WowCareAuras.Read(unit, uint.MaxValue - 3, Read).Contains(20u), "客户端毫秒时钟回绕时仍识别有效光环。");
        WriteUInt32LittleEndian(header.AsSpan(8), 0);
        Check(WowCareAuras.Read(unit, 40, Read).Count == 0, "确认的空光环列表合法。");

        byte[] Read(ulong address, int count) => address switch
        {
            unit + 0x5F0 => header,
            unit + 0x1888 => normalSlots,
            unit + 0x1910 => alternateSlots,
            slotsAddress => indirect,
            _ => rows.AsSpan(0, count).ToArray()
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
