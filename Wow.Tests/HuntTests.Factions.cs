using System.Collections.Immutable;
using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FactionContactsPublishAndResolveAsync()
    {
        var pending = new HuntContact(Guid.NewGuid(), Point1, Scope.Player);
        var reader = new FakeReader
        {
            Monsters = new(new(Scope, []) { Contacts = [pending] }, false)
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        using var source = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var initial = await source.ReadMonstersAsync(token);
        Check(initial.Units.Count == 0 && initial.Contacts.SequenceEqual([pending]),
            "只有阵营待确认的单位时，首份快照仍能发布已证实的位置和目标。");

        var other = FreeMonster("已核实", 15, 7);
        reader.Monsters = new(new(Scope, [other]) { Contacts = [pending with { Position = Point2, Target = null }] }, false);
        var partial = await source.ReadMonstersAsync(token);
        Check(partial.Units.SequenceEqual([other]) &&
            partial.Contacts.SequenceEqual([pending with { Position = Point2 }]),
            "可用怪物直接发布，待认证单位的真实目标沿用同一对象已核实值。");

        var resolved = other with { Id = pending.Id, Position = Point2, Target = Scope.Player };
        reader.Monsters = new(new(Scope, [resolved with { Target = Guid.Empty }]), false)
        {
            UnobservedMonsterTargets = ImmutableHashSet.Create(pending.Id)
        };
        var verified = await source.ReadMonstersAsync(token);
        Check(verified.Contacts.Count == 0 && verified.Units.ToHashSet().SetEquals([other, resolved]),
            "缺页恢复后同一单位立即参与选择，保留同会话其余单位。");

        reader.Monsters = new(new(Scope, []) { Contacts = [pending with { Target = null }] }, false);
        var renewed = await source.ReadMonstersAsync(token);
        Check(renewed.Contacts.SequenceEqual([pending]) && renewed.Units.SequenceEqual([other]),
            "对象出现新的明确阵营待查状态时暂停参与选怪。");
        reader.Monsters = new(new(Scope, []), false) { Removed = ImmutableArray.Create(pending.Id) };
        Check((await source.ReadMonstersAsync(token)).Contacts.Count == 0, "证实消失后才移除待认证单位。");

        var unknownTarget = pending with { Target = null };
        reader.Monsters = new(new(Scope, []) { Contacts = [unknownTarget] }, false);
        _ = await source.ReadMonstersAsync(token);
        reader.Monsters = new(new(Scope, [resolved with { Target = Guid.Empty }]), false)
        {
            UnobservedMonsterTargets = ImmutableHashSet.Create(pending.Id)
        };
        var incomplete = await source.ReadMonstersAsync(token);
        Check(incomplete.Contacts.SequenceEqual([unknownTarget]) && incomplete.Units.SequenceEqual([other]),
            "阵营恢复但目标字段还未通过校验时，仍保留已证实的单位存在。");

        reader.Monsters = new(new(Scope, []) { Contacts = [pending] }, false);
        _ = await source.ReadMonstersAsync(token);
        reader.Scope = Scope with { ProcessId = 592 };
        reader.Monsters = new(new(reader.Scope, []), true);
        var changed = await source.ReadMonstersAsync(token);
        Check(changed.Session == reader.Scope && changed.Contacts.Count == 0 && changed.Units.Count == 0,
            "游戏重启后不沿用旧进程的怪物或待认证单位。");
    }

    internal static async Task FactionContactsDoNotMeanClearAreaAsync()
    {
        var nearby = new HuntContact(Guid.NewGuid(), new(6, 0, 0), Guid.Empty);
        var start = new HuntRoutePoint(60, 0, 0);
        var settings = Settings with { Mode = HuntMode.Free, FreeHunt = new() { Start = new(1, start) } };
        var game = FreeGame();
        var nav = new FakeHuntNavigation();
        var bot = FreeBot(game, new Clock(), nav, settings);
        game.Monsters = new(Scope, []) { Contacts = [nearby] };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.WaitForNearbyFaction && nav.StartCalls == 0 && game.Moves.Count == 0,
            "待确认单位在锁怪距离内时不按空场启动寻路。");

        game.Monsters = new(Scope, []) { Contacts = [nearby with { Position = new(300, 0, 0) }] };
        await bot.TickAsync(default);
        Check(nav.StartCalls == 1 && game.World.Position.Point == start,
            "只阻止受未知阵营影响的附近判断，远处单位不阻断出发。");

        var enemy = FreeMonster("已核实", 15, 7);
        game = FreeGame(enemy);
        nav = new FakeHuntNavigation();
        bot = FreeBot(game, new Clock(), nav, settings);
        game.Monsters = game.Monsters with { Contacts = [nearby] };
        await bot.TickAsync(default);
        Check(game.Inputs.Contains(HuntInput.SelectEnemy) && nav.StartCalls == 0,
            "附近有已核实的可用目标时仍能正常选择。");

        game = FreeGame(enemy);
        nav = new FakeHuntNavigation();
        bot = FreeBot(game, new Clock(), nav, settings);
        game.Monsters = game.Monsters with { Contacts = [nearby with { Target = Scope.Player }] };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.WaitForNearbyFaction && game.Inputs.Count == 0 && game.Moves.Count == 0,
            "有明确对本角色的威胁时暂停选其它怪和移动。");

        game = FreeGame();
        nav = new FakeHuntNavigation();
        var clock = new Clock();
        bot = FreeBot(game, clock, nav, settings);
        var initial = game.World.Position.Point;
        game.OnMove = () => game.Monsters = new(Scope, []) { Contacts = [nearby] };
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.World.Position.Point == initial,
            "前往挂机点时发现近处待确认单位会中止当前移动。");
        game.OnMove = null;
        game.Monsters = new(Scope, []);
        clock.Advance(5000);
        await bot.TickAsync(default);
        Check(game.Moves.Count == 2 && game.World.Position.Point == start,
            "近处恢复空场确认后继续寻路。");
    }
}
