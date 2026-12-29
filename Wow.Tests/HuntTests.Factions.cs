using System.Collections.Immutable;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FactionContactsPublishAndResolveAsync()
    {
        var unit = FreeMonster("阵营待核实", 15, 7) with { Position = Point1, Target = Scope.Player, Aggressive = true };
        var pending = new HuntContact(unit.Id, Point1, Scope.Player);
        var reader = new FakeReader
        {
            Monsters = FactionPending(unit)
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        using var source = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var initial = await source.ReadMonstersAsync(token);
        Check(initial.Publication>0 && initial.Units.Count == 0 && initial.Contacts.SequenceEqual([pending]),
            "只有阵营待确认的单位时，首份快照仍能发布已证实的位置和目标。");

        var other = FreeMonster("已核实", 15, 7);
        reader.Monsters = new(new(Scope, [other, unit with { Position = Point2, Target = Guid.Empty }]), false)
        {
            UnobservedMonsterFactions = ImmutableHashSet.Create(unit.Id),
            UnobservedMonsterTargets = ImmutableHashSet.Create(unit.Id)
        };
        var partial = await source.ReadMonstersAsync(token);
        Check(partial.Units.SequenceEqual([other]) &&
            partial.Contacts.SequenceEqual([pending with { Position = Point2 }]),
            "可用怪物直接发布，待认证单位的真实目标沿用同一对象已核实值。");

        var resolved = unit with { Position = Point2 };
        reader.Monsters = new(new(Scope, [resolved with { Target = Guid.Empty }]), false)
        {
            UnobservedMonsterTargets = ImmutableHashSet.Create(pending.Id)
        };
        var verified = await source.ReadMonstersAsync(token);
        Check(verified.InheritedTargets.SetEquals([unit.Id]) && verified.InheritedFactions.IsEmpty, "target only");
        Check(verified.CarriedUnits.SetEquals([other.Id]), "only units absent from this scan are carried");
        Check(verified.Publication>initial.Publication && verified.Contacts.Count == 0 && verified.Units.ToHashSet().SetEquals([other, resolved]),
            "缺页恢复后同一单位立即参与选择，保留同会话其余单位。");

        var pet = Guid.NewGuid();
        var changedUnit = resolved with { Position = Point1, Target = pet, Level = 16, Tapped = true, Aggressive = false };
        reader.Monsters = FactionPending(changedUnit);
        var renewed = await source.ReadMonstersAsync(token);
        Check(renewed.InheritedFactions.SetEquals([unit.Id]) && renewed.InheritedTargets.IsEmpty, "faction only");
        var retained = changedUnit with { Aggressive = true };
        Check(renewed.Contacts.Count == 0 && renewed.Units.SequenceEqual([retained]) && renewed.CarriedUnits.IsEmpty,
            "同一单位阵营读失败时保留原有可打资格和主动敌对，立即更新有效的位置、等级、归属和目标。");
        reader.Monsters = FactionPending(changedUnit with { Position = Point2, Target = Guid.Empty, Level = null }) with
        {
            UnobservedMonsterTargets = ImmutableHashSet.Create(unit.Id)
        };
        var both = await source.ReadMonstersAsync(token);
        Check(both.InheritedFactions.SetEquals([unit.Id]) && both.InheritedTargets.SetEquals([unit.Id]), "both inherited");
        Check(both.Units.Single(row => row.Id == unit.Id) == (retained with { Position = Point2 }),
            "阵营和目标同时缺失时，同一单位保留各字段最后的可信值。");
        reader.Monsters = FactionPending(changedUnit with { Target = Guid.Empty });
        Check((await source.ReadMonstersAsync(token)).Units.Single(row => row.Id == unit.Id).Target == Guid.Empty,
            "有效的空目标立即清除旧交战关系，即使阵营仍待核实。");
        reader.Monsters = new(new(Scope, [changedUnit]), false);
        Check((await source.ReadMonstersAsync(token)).Units.Single(row => row.Id == unit.Id) == changedUnit,
            "阵营恢复后立即使用已验证的主动敌对和目标值。");

        var replacement = changedUnit with { Id = Guid.NewGuid() };
        reader.Monsters = FactionPending(replacement) with { Removed = ImmutableArray.Create(unit.Id) };
        var replaced = await source.ReadMonstersAsync(token);
        var unknownTarget = new HuntContact(replacement.Id, Point1, pet);
        Check(replaced.Units.Count == 0 && replaced.Contacts.SequenceEqual([unknownTarget]),
            "确认移除旧单位，同模板的新 GUID 必须重新核实阵营。");
        reader.Monsters = new(new(Scope, [replacement with { Target = Guid.Empty }]), false)
        {
            UnobservedMonsterTargets = ImmutableHashSet.Create(replacement.Id)
        };
        Check((await source.ReadMonstersAsync(token)).Units.Single(row => row.Id == replacement.Id).Target == pet,
            "新单位阵营独立核实后沿用它自己已验证的目标。");

        reader.Scope = Scope with { ProcessId = 592 };
        reader.Monsters = FactionPending(replacement, reader.Scope);
        var changed = await source.ReadMonstersAsync(token);
        Check(changed.Session == reader.Scope && changed.Units.Count == 0 && changed.Contacts.SequenceEqual([unknownTarget]),
            "游戏重启后同一个怪物 GUID 也不能沿用旧会话的阵营资格。");
    }

    internal static async Task KnownPetThreatStopsExplorationDuringFactionFailureAsync()
    {
        var pet = Guid.NewGuid();
        var enemy = FreeMonster("乱齿土狼", 15, 7, aggressive: true);
        var reader = new FakeReader { Monsters = new(new(Scope, [enemy]), true) };
        using var source = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        var snapshots = new DmaHuntSession(source, new RecordingInput(), new RecordingInput());
        var game = FreeGame();
        game.MonsterRead = snapshots.ReadMonstersAsync;
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation(), excluded: [enemy.Name]);
        var position = game.World.Position;
        var advanced = false;
        var movedEnemy = enemy with { Position = new(8, 0, 0), Aggressive = false, Target = pet, Tapped = true };
        game.FollowMovement = async (_, keepMoving, cancellation) =>
        {
            reader.Monsters = FactionPending(movedEnemy);
            game.World = game.World with { LocalPets = [new(pet, enemy.Id)] };
            clock.Advance(700);
            advanced = await keepMoving(game.World, cancellation);
            return advanced ? HuntMove.Arrived : HuntMove.Interrupted;
        };

        await bot.TickAsync(token);
        Check(game.Moves.Count == 1 && !advanced && game.World.Position == position,
            "探索中确认旧怪正在攻击宝宝时，即使本轮阵营失败也中断 A* 移动。");
        await bot.TickAsync(token);
        Check(game.Moves.Count == 1 && game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Single() == movedEnemy.Position,
            "按旧怪更新后的位置转身选怪，普通名字过滤不会挡住已确认的本方防御目标。");
        game.World = game.World with { Target = new(enemy.Id, 100, true, false, movedEnemy.Position, enemy.Level) };
        game.Combat = Frame(enemy.Id);
        await bot.TickAsync(token);
        Check(game.Spells.SequenceEqual([Opening.SpellId]), "复核当前选中的确是宝宝正在打的怪才施法。");
    }

    private static SkillObservation<HuntMonsters> FactionPending(NearbyMonster unit, SkillGameSession? session = null) =>
        new(new(session ?? Scope, [unit]), false) { TraversalVerified = true, UnobservedMonsterFactions = ImmutableHashSet.Create(unit.Id) };

    internal static async Task FactionContactsDoNotStopHuntAsync()
    {
        var nearby = new HuntContact(Guid.NewGuid(), new(6, 0, 0), Guid.Empty);
        var start = new HuntRoutePoint(60, 0, 0);
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(1, start) } };
        var game = FreeGame();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, new Clock(), nav, settings);
        game.Monsters = new(Scope, []) { Contacts = [nearby] };
        await bot.TickAsync(default);
        Check(nav.StartCalls == 1 && game.World.Position.Point == start && game.Inputs.Count == 0,
            "近处待确认单位不产生选怪候选，前往挂机点的 A* 继续。");

        var enemy = FreeMonster("已核实", 15, 7);
        game = FreeGame(enemy);
        nav = new FakeHuntNavigation();
        bot = FreeBot(game, new Clock(), nav, settings);
        game.Monsters = game.Monsters with { Contacts = [nearby] };
        await bot.TickAsync(default);
        Check(game.Inputs.Contains(HuntInput.SelectEnemy) && nav.StartCalls == 0,
            "附近有已核实的可用目标时仍能正常选择。");

        game = FreeGame();
        nav = new FakeHuntNavigation();
        bot = FreeBot(game, new Clock(), nav, settings);
        game.Monsters = game.Monsters with { Contacts = [nearby with { Target = Scope.Player }] };
        game.World = game.World with { Target = new(nearby.Id, 100, true, false, nearby.Position, Defending: true) };
        game.Combat = Frame(nearby.Id);
        await bot.TickAsync(default);
        Check(game.Spells.SequenceEqual([Opening.SpellId]) && game.Moves.Count == 0,
            "角色目标快照独立确认可攻击的威胁时照常自卫。");

        game = FreeGame();
        nav = new FakeHuntNavigation();
        bot = FreeBot(game, new Clock(), nav, settings);
        game.OnMove = () => game.Monsters = new(Scope, []) { Contacts = [nearby] };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.World.Position.Point == start && game.Inputs.Count == 0,
            "行进期间出现待确认单位时继续执行已规划路线。");
    }

    internal static async Task HuntUsesPublishedMonsterSnapshotAsync()
    {
        var unit = FreeMonster("已核实", 15, 7);
        var reader = new FakeReader { Monsters = new(new(Scope, [unit]), true) };
        var canPublish = 0;
        reader.MonsterRead = () => Volatile.Read(ref canPublish) == 1 ? reader.Monsters : throw new IOException("short read");
        using var source = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        IHuntSession game = new DmaHuntSession(source, new RecordingInput(), new RecordingInput());

        var first = game.ReadMonstersAsync(token);
        Check(!first.IsCompleted, "第一次短读时在提供层等正式快照。");
        Volatile.Write(ref canPublish, 1);
        var published = await first;
        Check(published.Session == Scope && published.Units.SequenceEqual([unit]), "首份有效目标立即发布。");
        reader.MonsterRead = null;
        reader.Fail = true;
        Check(ReferenceEquals(await game.ReadMonstersAsync(token), published) &&
            ReferenceEquals(await source.ReadMonstersAsync(token), published), "挂机和通用入口在整份短读时使用同一份已发布快照。");
        reader.Fail = false;
        var other = FreeMonster("新核实", 16, 7);
        reader.Monsters = new(new(Scope, [other]), false);
        Check((await game.ReadMonstersAsync(token)).Units.ToHashSet().SetEquals([unit, other]),
            "部分读取合并新证实的目标并保留本轮没读到的旧目标。");
        reader.Monsters = new(new(Scope, []), false) { Removed = [unit.Id] };
        Check((await game.ReadMonstersAsync(token)).Units.SequenceEqual([other]), "明确移除的目标从正式快照删除。");
        reader.Monsters = new(new(Scope, []), true);
        Check((await game.ReadMonstersAsync(token)).Units.Count == 0, "经过完整校验的空列表立即替换上一份。");
    }

    internal static async Task HuntInvalidatesMonstersWhenSessionChangesDuringFailureAsync()
    {
        var unit = FreeMonster("旧地图怪物", 15, 7);
        var reader = new FakeReader { Monsters = new(new(Scope, [unit]), true) };
        using var source = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        IHuntSession game = new DmaHuntSession(source, new RecordingInput(), new RecordingInput());
        Check((await game.ReadMonstersAsync(deadline.Token)).Units.SequenceEqual([unit]), "旧地图已发布怪物。");

        var newScope = Scope with { Map = 2 };
        var canPublish = 0;
        reader.MonsterRead = () =>
        {
            reader.Scope = newScope;
            return Volatile.Read(ref canPublish) == 1 ? new(new(newScope, []), true) : throw new IOException("map changed");
        };
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var cancelled = game.ReadMonstersAsync(stopped.Token);
        Check(!cancelled.IsCompleted, "切图发生在短读期间，也不能拿到上一张地图的候选。");
        stopped.Cancel();
        try { await cancelled; }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        Check(cancelled.IsCanceled, "等待本地图首份数据可取消。");

        Volatile.Write(ref canPublish, 1);
        var arrived = await game.ReadMonstersAsync(deadline.Token);
        Check(arrived.Session == newScope && arrived.Units.Count == 0, "恢复时只发布当前地图的真实空快照。");
    }
}
