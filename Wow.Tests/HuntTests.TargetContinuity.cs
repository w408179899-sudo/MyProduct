using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task TargetContinuityWaitsForCandidateEvidenceAsync()
    {
        var original = FreeMonster("原目标", 15, 8);
        var other = FreeMonster("备选怪", 15, 12);
        var reader = new FakeReader { Monsters = new(new(Scope, [original, other]), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var game = FreeGame(original, other);
        game.MonsterRead = provider.ReadMonstersAsync;
        game.CurrentMonsterRead = token => provider.ReadMonstersInSessionAsync(Scope, token);
        game.AuthorizeCandidate = (candidate, token) => provider.TryHuntInputAsync(reader.World,
            (_, _) => Task.FromResult(true), token, selection: candidate);
        var updated = other with { Position = Point2 };
        game.OnFace = () => reader.Monsters = new(new(Scope, [updated]), false);
        var controller = FreeBot(game, new Clock(), new FakeHuntNavigation());

        await controller.TickAsync(default);
        await controller.TickAsync(default);
        Check(game.Inputs.Count == 0 && game.FacedPoints.All(point => point == original.Position),
            "候选临时漏读时保留原怪，等待复核期间不发送选怪键，也不面向备选怪。");
        var partial = await provider.ReadMonstersAsync(default);
        Check(partial.Units.ToHashSet().SetEquals([original, updated]),
            "局部读取保留漏读的原怪，并发布另一只怪的位置更新。");

        game.OnFace = null;
        reader.Monsters = new(new(Scope, [original, other]), true);
        await controller.TickAsync(default);
        Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Last() == original.Position,
            "原 GUID 恢复后继续选同一只怪。");
    }

    internal static async Task TargetContinuityKeepsFightAfterUnverifiedLookupAsync()
    {
        foreach (var lockAnother in new[] { false, true })
        {
            var original = FreeMonster("同名怪", 15, 8);
            var other = FreeMonster("同名怪", 15, 12);
            var game = FreeGame(original);
            var controller = FreeBot(game, new Clock(), new FakeHuntNavigation());
            await controller.TickAsync(default);
            ConfirmTarget(game, original);
            await controller.TickAsync(default);
            Check(game.Spells.Count == 1, "样本必须已进入原怪战斗。");

            if (lockAnother) ConfirmTarget(game, other);
            else game.World = game.World with { Target = NoTarget };
            game.Monsters = new(Scope, [original, other]);
            game.AuthorizeCandidate = (_, _) => Task.FromResult(false);
            game.Loot = LootFrame(original.Id, Start, null) with { Selected = game.World.Target.Id };
            await controller.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Spells.Count == 1 && game.LootActions.Count == 0,
                "原 GUID 暂未核实期间，保留战斗并暂停攻击和拾取。");

            ConfirmTarget(game, original);
            game.Monsters = new(Scope, [original, other]);
            await controller.TickAsync(default);
            Check(game.Inputs.Count == 1 && controller.State == HuntState.Fight,
                "恢复原 GUID 后直接继续原战斗。");
        }
    }

    internal static async Task TargetContinuityReleasesOnVerifiedOutcomeAsync()
    {
        foreach (var dead in new[] { false, true })
        {
            var original = FreeMonster("原目标", 15, 2);
            var other = FreeMonster("备选怪", 15, 12);
            var game = FreeGame(original);
            var controller = FreeBot(game, new Clock(), new FakeHuntNavigation(),
                Settings with { Mode = HuntMode.Free, EnableLoot = true });
            await controller.TickAsync(default);
            ConfirmTarget(game, original);
            await controller.TickAsync(default);

            game.World = game.World with { Target = NoTarget };
            game.Monsters = new(Scope, [other]);
            game.Loot = LootFrame(original.Id, Start, dead ? new(original.Position!.Value, true, false) : null) with
            {
                Selected = Guid.Empty, SoftInteract = dead ? original.Id : Guid.Empty
            };
            await controller.TickAsync(default);
            if (dead)
                Check(game.LootTargets.SequenceEqual([original.Id]) && game.Inputs.Count == 1,
                    "确认死亡后只拾取原 GUID 对应的尸体。");
            else
                Check(game.LootTargets.Count == 0 && game.Inputs.Count == 2 && game.FacedPoints.Last() == other.Position,
                    "双重确认目标消失后直接选备选怪。");
        }
    }

    internal static async Task TargetContinuityReleasesAfterRecoveryWindowAsync()
    {
        foreach (var lookupTimesOut in new[] { false, true })
        {
            var original = FreeMonster("原目标", 15, 8);
            var other = FreeMonster("备选怪", 15, 12);
            var game = FreeGame(original);
            var clock = new Clock();
            var controller = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = HuntMode.Free, EnableLoot = true });
            await controller.TickAsync(default);
            ConfirmTarget(game, original);
            await controller.TickAsync(default);

            game.World = game.World with { Target = NoTarget };
            // Keep the session survey available for danger checks. An unresolved contact
            // confirms neither a selectable enemy nor the disappearance of the original.
            game.Monsters = new(Scope, [other])
            {
                Contacts = [new(original.Id, original.Position!.Value, null)]
            };
            game.Loot = LootFrame(original.Id, Start, null) with { Selected = Guid.Empty };
            if (lookupTimesOut)
                game.LootRead = (id, _) => Task.FromException<HuntLoot>(new HuntSnapshotTimeoutException("hunt.loot", id));
            clock.Advance(12_000);
            await controller.TickAsync(default);
            Check(game.Inputs.Count == 1 && game.Spells.Count == 1, "第一次恢复检查失败时仍保留原战斗。");

            clock.Advance(12_000);
            await controller.TickAsync(default);
            Check(game.Spells.Count == 1 && game.LootActions.Count == 0 && game.FacedPoints.Last() == other.Position,
                "无法复核直到恢复时限结束时，释放原战斗并开始核对备选怪。");
        }
    }

    internal static async Task TargetContinuityReacquiresAfterFirstRetryMissesAsync()
    {
        var original = FreeMonster("同名怪", 15, 8);
        var other = FreeMonster("同名怪", 15, 12);
        var game = FreeGame(original);
        var clock = new Clock();
        var controller = FreeBot(game, clock, new FakeHuntNavigation());
        await controller.TickAsync(default);
        ConfirmTarget(game, original);
        await controller.TickAsync(default);

        ConfirmTarget(game, other);
        game.Monsters = new(Scope, [other]);
        game.Loot = LootFrame(original.Id, Start, null) with { Selected = other.Id };
        clock.Advance(12_000);
        await controller.TickAsync(default);
        Check(game.Inputs.Count == 1 && game.Spells.Count == 1, "未核实原怪时，首次恢复检查不按 Tab。");

        game.Monsters = new(Scope, [original, other]);
        game.Loot = game.Loot with { TargetAlive = true };
        clock.Advance(750);
        await controller.TickAsync(default);
        Check(game.FacedPoints.Last() == original.Position && game.Inputs.Count == 2 && game.Spells.Count == 1,
            "恢复期内重新看到原 GUID 时，面向原怪并重锁。误锁另一只同名怪时不输出。");
    }

    internal static async Task TargetContinuityUsesPublishedCandidatesDuringTravelAsync()
    {
        foreach (var hasCenter in new[] { false, true })
        {
            var original = FreeMonster("只有旧位置的怪", 15, 8);
            var game = FreeGame();
            var clock = new Clock();
            var controller = FreeBot(game, clock, new FakeHuntNavigation(), Settings with
            {
                Mode = HuntMode.Free, FreeHunt = new() { Start = hasCenter ? new(Scope.Map, new(60, 0, 0)) : null }
            });
            game.OnMove = () =>
            {
                clock.Advance(750);
                game.Monsters = new(Scope, [original]);
            };
            await controller.TickAsync(default);
            Check(game.Moves.Count == 1 && game.World.Position.Point == Start && game.Inputs.Count == 0,
                "回中心或探索途中发现已发布的候选时先停步，尚未进行选怪发键。");
        }
    }
}
