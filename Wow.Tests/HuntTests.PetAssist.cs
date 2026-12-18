using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task FreeDefenseApproachesOutsideWalkableGroundAsync()
    {
        foreach (var distance in new[] { 8, 52 })
        {
            var pet = Guid.NewGuid();
            var attacker = FreeMonster("正在攻击本方的怪", 15, distance) with { Target = distance == 8 ? pet : Scope.Player };
            var game = FreeGame(attacker);
            game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
            var clock = new Clock();
            var nav = new FakeHuntNavigation
            {
                Direct = (_, _) => false, Local = (_, _, _) => null, OutsideWalkableGround = true
            };
            var bot = FreeBot(game, clock, nav);

            if (distance > 45)
            {
                game.FollowMovement = async (request, keepMoving, token) =>
                {
                    Check(request.Route.Points.SequenceEqual([attacker.Position!.Value]) &&
                        await keepMoving(game.World, token), "锁怪距离外沿单个目标方向直行。");
                    clock.Advance(750);
                    game.World = game.World with { Position = Position(new(8, 0, 0)) };
                    Check(!await keepMoving(game.World, token), "进入锁怪距离后停步。");
                    return HuntMove.Interrupted;
                };
                await bot.TickAsync(default);
                Check(game.Moves.Count == 1 && game.Inputs.Count == 0, "先接近，进入锁怪距离前不发 Tab。");
            }

            await bot.TickAsync(default);
            Check(game.FacedPoints.SequenceEqual([attacker.Position!.Value]) &&
                game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.Spells.Count == 0,
                "转向并发 Tab，等待同一防守目标锁定。");
            ConfirmTarget(game, attacker);
            if (distance > 45)
            {
                game.FollowMovement = async (request, keepMoving, token) =>
                {
                    Check(request.Route.Points.SequenceEqual([attacker.Position!.Value]) &&
                        await keepMoving(game.World, token), "锁怪后沿单个目标方向继续接近。");
                    game.World = game.World with { Position = Position(new(distance - 30, 0, 0)) };
                    Check(!await keepMoving(game.World, token), "进入 30 码后停步。");
                    return HuntMove.Interrupted;
                };
                await bot.TickAsync(default);
                Check(game.Moves.Count == 2 && game.Spells.Count == 0, "角色到达射程前没有施法。");
            }
            await bot.TickAsync(default);
            Check(game.Spells.SequenceEqual([Opening.SpellId]), "锁到同一只怪才出手。");
        }
    }

    internal static async Task FreeDefenseOutsideWalkableGroundKeepsSelectionGuardsAsync()
    {
        foreach (var blocked in new[] { "wall", "attacker_changed" })
        {
            var attacker = FreeMonster("防守目标", 15, 8) with { Target = Scope.Player };
            var game = FreeGame(attacker);
            var nav = new FakeHuntNavigation
            {
                Direct = (_, _) => false, Local = (_, _, _) => null, OutsideWalkableGround = true
            };
            if (blocked == "wall") game.DirectMovementClear = false;
            else game.OnFace = () => game.Monsters = new(Scope, [attacker with { Target = Guid.NewGuid() }]);
            var bot = FreeBot(game, new Clock(), nav);

            await bot.TickAsync(default);
            Check(game.Faces == (blocked == "wall" ? 0 : 1) && game.Inputs.Count == 0 &&
                game.Moves.Count == 0 && game.Spells.Count == 0,
                $"保留手画障碍和转向后威胁身份复核。场景 {blocked}");
        }
    }

    internal static async Task FreeDefenseSelectionLogsBlockedStageAsync()
    {
        foreach (var (stage, reason) in new[]
        {
            ("plan", "route_unavailable"), ("candidate", "position_unavailable"),
            ("face", "facing_not_arrived"), ("face", "session_changed"),
            ("recheck", "session_changed"), ("recheck", "outside_acquire_range"),
            ("recheck", "direct_path_unavailable")
        })
        {
            const string eventName = "hunt.free.defense_selection_blocked";
            var pet = Guid.NewGuid();
            var target = FreeMonster("幽爪前锋", 15, 8) with { Target = pet };
            if (stage == "candidate") target = target with { Position = null };
            var game = FreeGame(target);
            game.World = game.World with { LocalPets = [new(pet, target.Id)] };
            var log = new InMemoryAppLogger();
            var clock = new Clock();
            var nav = new FakeHuntNavigation();
            if (stage == "plan")
            {
                nav.Direct = (_, _) => false;
                nav.Local = (_, _, _) => null;
            }
            if (reason == "facing_not_arrived") game.FaceOutcome = HuntMove.Blocked;
            if (reason == "session_changed")
                game.OnFace = () =>
                {
                    if (stage == "face") clock.Advance(750);
                    game.CurrentMonsterRead = _ => Task.FromResult<HuntMonsters?>(new HuntMonsters(Scope with { World = Scope.World + 1 }, []));
                };
            if (reason == "outside_acquire_range")
                game.OnFace = () => game.World = game.World with { Position = Position(new(-50, 0, 0)) };
            if (reason == "direct_path_unavailable")
                game.OnFace = () =>
                {
                    game.World = game.World with { Position = Position(new(1, 0, 0)) };
                    nav.Direct = (_, _) => false;
                };
            var settings = Settings with { Mode = HuntMode.Free, TargetAcquireDistance = 45 };
            var bot = new HuntController(settings, game, log, [], [], clock, nav);

            await bot.TickAsync(default);
            Check(bot.State == HuntState.Acquire && game.Inputs.Count == 0 && game.Spells.Count == 0,
                $"{stage}/{reason} 仍在防守选怪阶段。");
            var blocked = log.Entries.SingleOrDefault(entry => entry.EventName == eventName);
            Check(blocked is not null && Equals(blocked.Fields["targetId"], target.Id) &&
                Equals(blocked.Fields["stage"], stage) && Equals(blocked.Fields["reason"], reason) &&
                Equals(blocked.Fields["petAttacking"], true), $"缺少 {stage}/{reason} 的防守选怪日志。");
            if (stage == "face")
                Check(Equals(blocked!.Fields["result"], reason == "session_changed" ? "Interrupted" : "Blocked"),
                    "保留转向结果。");
            if (stage != "plan") continue;

            await bot.TickAsync(default);
            Check(log.Entries.Count(entry => entry.EventName == eventName) == 1, "重复规划失败限频。");
            clock.Advance(5000);
            await bot.TickAsync(default);
            Check(log.Entries.Count(entry => entry.EventName == eventName) == 2, "五秒后可再次记录持续卡住。");
        }
    }

    internal static async Task HelpsPetAsSoonAsMonsterTargetsItAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        {
            var pet = Guid.NewGuid();
            var attacker = FreeMonster("刚锁定宝宝", 15, 5) with { Target = pet, Tapped = true };
            var game = FreeGame(attacker);
            game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
            var bot = FreeBot(game, new Clock(), new FakeHuntNavigation(), Settings with { Mode = mode });

            await bot.TickAsync(default);
            Check(game.Inputs.SequenceEqual([HuntInput.SelectEnemy]) && game.FacedPoints.Single() == attacker.Position,
                $"{mode} 仅凭怪物锁定待机宝宝就开始选怪，宝宝尚无目标或交战标志。");
            ConfirmTarget(game, attacker);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.SequenceEqual([Opening.SpellId]),
                $"{mode} 确认同一只怪后，没有受伤证据也参与战斗。");
        }
    }

    internal static async Task PetCombatWaitsForLockedTargetDeathAsync()
    {
        foreach (var mode in Enum.GetValues<HuntMode>())
        foreach (var petAttacksFirst in new[] { true, false })
        {
            var pet = Guid.NewGuid();
            var original = FreeMonster("角色当前普通目标", 15, 2);
            var petTarget = FreeMonster("新出现的宝宝目标", 15, 6) with
                { Tapped = true, Target = petAttacksFirst ? Guid.Empty : pet };
            var game = FreeGame(original);
            game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
            var clock = new Clock();
            var bot = FreeBot(game, clock, new FakeHuntNavigation(), Settings with { Mode = mode });
            await bot.TickAsync(default);
            ConfirmTarget(game, original);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.Count == 1, "先确认角色正在攻击原目标。");

            game.Monsters = new(Scope, [original, petTarget]);
            if (petAttacksFirst)
                game.World = game.World with { LocalPets = [new(pet, petTarget.Id)] };
            clock.Advance(750);
            await bot.TickAsync(default);
            Check(game.FacedPoints.Last() == original.Position && game.Inputs.Count == 1 && game.LootActions.Count == 0,
                $"{mode} 宝宝开始新战斗时继续打已经锁定的活怪。");

            var castCount = game.Spells.Count;
            game.World = game.World with { Target = game.World.Target with { Health = 0 } };
            game.Monsters = new(Scope, [petTarget]);
            await bot.TickAsync(default);
            Check(game.FacedPoints.Last() == petTarget.Position && game.Inputs.Count == 2,
                $"{mode} 原怪死亡后才选宝宝的目标。");
            ConfirmTarget(game, petTarget);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.Count == castCount + 1,
                "确认宝宝的目标后发出角色技能。");
        }
    }

    internal static async Task PetCombatPausesMerchantTravelAndTradeAsync()
    {
        foreach (var duringTrade in new[] { false, true })
        {
            var pet = Guid.NewGuid();
            var threat = FreeMonster("宝宝主动打，怪没反击", 15, duringTrade ? 76 : 5) with { Tapped = true };
            var clock = new Clock();
            var game = FreeGame();
            game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
            var service = new MaintenanceFake(game) { Supplies = Supplies(free: 0, arrows: 2000) };
            var bot = new HuntController(Settings with
            {
                Mode = HuntMode.Free, EnableLoot = false, Maintenance = new() { CleanupNpc = Merchant(3488, 75) }
            }, game, NoOpAppLogger.Instance, [], [], clock, new FakeHuntNavigation(), service);

            if (duringTrade)
            {
                await TickUntilAsync(bot, clock, () => service.WindowOpen);
                service.DuringService = async (keepTrading, token) =>
                {
                    BeginPetCombat();
                    Check(!await keepTrading(token), "两笔交易间发现宝宝主动开打时拦截下一笔。");
                    throw new MerchantTradingPausedException();
                };
            }
            else game.OnMove = BeginPetCombat;

            await bot.TickAsync(default);
            if (!duringTrade)
                Check(game.World.Position.Point == Start && game.Moves.Count == 1 && service.Events.Count == 0,
                    "去商人的路上停步，让开宝宝的战斗。");
            game.OnMove = null;
            service.DuringService = null;
            await bot.TickAsync(default);
            Check(!service.WindowOpen && game.FacedPoints.Last() == threat.Position &&
                service.Events.SequenceEqual(duringTrade ? new[] { "open:3488", "service:3488", "close:3488" } : []),
                "原来在交易时先关窗，然后选择宝宝正在打的怪。");
            ConfirmTarget(game, threat);
            await bot.TickAsync(default);
            Check(bot.State == HuntState.Fight && game.Spells.SequenceEqual([Opening.SpellId]),
                "确认目标后由角色实际施法。");

            game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
            ClearTarget(game);
            service.OnService = (_, _, _) =>
            {
                service.Supplies = Supplies(free: 2, arrows: 2000);
                return Task.FromResult(new MerchantSaleResult(0, [], [], null));
            };
            await TickUntilAsync(bot, clock, () => bot.State == HuntState.Acquire && game.World.Position.Point == Start);
            Check(service.Events.Count(action => action == "close:3488") == (duringTrade ? 2 : 1),
                "战斗结束后继续同一次整备返程。");

            void BeginPetCombat()
            {
                game.World = game.World with { LocalPets = [new(pet, threat.Id)] };
                game.Monsters = new(Scope, [threat]);
            }
        }
    }

    internal static async Task PetCombatKeepsApproachingLockedTargetAsync()
    {
        var pet = Guid.NewGuid();
        var original = FreeMonster("正在接近的普通怪", 15, 24);
        var threat = FreeMonster("接近途中出现的宝宝目标", 15, 6) with { Tapped = true };
        var game = FreeGame(original);
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation());
        await bot.TickAsync(default);
        ConfirmTarget(game, original);
        game.Combat = game.Combat with { Keys = game.Combat.Keys.Clear(), ApproachRange = 10 };
        game.FollowMovement = async (_, keepMoving, token) =>
        {
            Check(await keepMoving(game.World, token), "宝宝仍待机时继续接近原先锁定的目标。");
            game.World = game.World with { LocalPets = [new(pet, threat.Id)] };
            game.Monsters = new(Scope, [original, threat]);
            clock.Advance(750);
            Check(await keepMoving(game.World, token), "锁怪接近途中宝宝开打时继续朝原目标移动。");
            game.World = game.World with { Position = Position(new(14, 0, 0)) };
            game.Combat = Frame(original.Id);
            Check(!await keepMoving(game.World, token), "原目标进入射程后停止前进。");
            return HuntMove.Interrupted;
        };
        await bot.TickAsync(default);
        game.FollowMovement = null;
        await bot.TickAsync(default);
        Check(game.Moves.Count == 1 && game.FacedPoints.Last() == original.Position && game.Inputs.Count == 1 &&
            bot.State == HuntState.Fight && game.Spells.SequenceEqual([Opening.SpellId]),
            "进入射程后对原目标施法，保留已确认的锁定。");
    }

    internal static async Task PetCombatPausesSkinningAsync()
    {
        var pet = Guid.NewGuid();
        var corpse = FreeMonster("待剥皮", 15, 1);
        var threat = FreeMonster("宝宝主动打的新怪", 15, 6) with { Tapped = true };
        var game = FreeGame(corpse);
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
        var clock = new Clock();
        var bot = FreeBot(game, clock, new FakeHuntNavigation());
        await bot.TickAsync(default);
        ConfirmTarget(game, corpse);
        await bot.TickAsync(default);
        game.World = game.World with { Target = new(corpse.Id, 0, false, true, corpse.Position) };
        game.Corpses[corpse.Id] = new(corpse.Position!.Value, true, false);
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot]), "先确认普通拾取已发出。");
        ClearTarget(game);
        var skinnable = LootFrame(corpse.Id, Start, new(corpse.Position.Value, false, true)) with { SoftInteract = corpse.Id };
        game.Loot = skinnable;
        await bot.TickAsync(default);
        clock.Advance(650);
        await bot.TickAsync(default);
        Check(game.LootActions.SequenceEqual([HuntLootAction.Loot, HuntLootAction.Skin]), "先进入真实的已提交剥皮状态。");
        game.Loot = skinnable with { Skinning = true, Busy = true };
        await bot.TickAsync(default);

        game.World = game.World with { LocalPets = [new(pet, threat.Id)] };
        game.Monsters = new(Scope, [threat]);
        await bot.TickAsync(default);
        Check(game.FacedPoints.Last() == threat.Position && game.Inputs.Count == 2, "剥皮中途让位给宝宝主动开打的目标。");
        ConfirmTarget(game, threat);
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Fight && game.Spells.Count == 2, "角色参加宝宝的战斗。");

        ClearTarget(game);
        game.World = game.World with { LocalPets = [new(pet, Guid.Empty, InCombat: false)] };
        game.Loot = skinnable with { WindowOpen = true, OwnWindow = true };
        await bot.TickAsync(default);
        Check(bot.State == HuntState.Loot && game.LootTargets.SequenceEqual([corpse.Id, corpse.Id]),
            "战斗结束后恢复同一尸体的剥皮确认，避免重发剥皮。");
    }
}
