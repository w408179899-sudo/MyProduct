using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task InputPredicateReceivesPublishedWorldAsync()
    {
        var target = new HuntTarget(Guid.NewGuid(), 100, true, false, Point2, 15) { Name = "已确认目标" };
        var frame = FrameWorld() with { Target = target };
        var reader = new FakeReader { World = frame };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var published = await provider.ReadWorldAsync(default);
        reader.World = frame with { Target = target with { Name = null } };
        reader.WorldComplete = false;
        var sent = false;

        var result = await provider.TryHuntInputAsync(published, (current, _) =>
        {
            sent = current.Target.Name == target.Name;
            return Task.FromResult(sent);
        }, default, current => current.Target.Name == target.Name);

        Check(result && sent, "发键判断和发键回调都应收到同一份已合并的正式快照。");
    }

    internal static async Task RadarReusesPublishedPoseWithoutWaitingForCombatAsync()
    {
        var world = FrameWorld();
        var reader = new FakeReader { World = world with { Position = world.Position with { CapturedAt = DateTimeOffset.UtcNow } } };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        await provider.ReadWorldAsync(token);
        Check(await provider.TryReadRadarPositionAsync(token) == reader.World.Position && reader.PositionReads == 0,
            "仍新鲜的挂机坐标直接供雷达使用，无额外 DMA 读取。");

        reader.World = world with { Position = world.Position with { CapturedAt = DateTimeOffset.UtcNow.AddSeconds(-2) } };
        await provider.ReadWorldAsync(token);
        using var unblock = new ManualResetEventSlim();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.WorldRead = () =>
        {
            reading.TrySetResult();
            unblock.Wait(token);
            return new(reader.World, true);
        };
        var combatRead = Task.Run(() => provider.ReadWorldAsync(token), token);
        try
        {
            await reading.Task.WaitAsync(token);
            Check(await provider.TryReadRadarPositionAsync(token) is null && reader.PositionReads == 0,
                "已有读取占用提供层时，过期坐标不再显示，雷达也不排队抢 DMA。");
        }
        finally
        {
            unblock.Set();
            await combatRead;
        }

        reader.World = world with { Position = world.Position with { Point = Point2, CapturedAt = DateTimeOffset.UtcNow } };
        Check(await provider.TryReadRadarPositionAsync(token) == reader.World.Position && reader.PositionReads == 1,
            "空闲且没有新坐标时，仅补读一次已验证的位置。");
    }

    internal static async Task CountsPlayerDeathsFromPublishedSnapshotsAsync()
    {
        var deaths = new HuntDeathCounter();
        var reader = new FakeReader();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, observePlayerLife: deaths.Observe);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        await World(HuntLife.Dead);
        await World(HuntLife.Ghost);
        Check(deaths.Count == 0, "后台启动时已经死亡不计入本轮。");

        await World(HuntLife.Alive);
        await World(HuntLife.Dead);
        await World(HuntLife.Dead);
        reader.Fail = true;
        await World(HuntLife.Alive);
        reader.Fail = false;
        reader.Scope = reader.Scope with { World = reader.Scope.World + 1, Map = reader.Scope.Map + 1 };
        await World(HuntLife.Ghost);
        Check(deaths.Count == 1, "尸体、短读和切图后的鬼魂属于同一次死亡。");

        await World(HuntLife.Alive);
        await World(HuntLife.Ghost);
        Check(deaths.Count == 2, "上次确认存活后直接观察到鬼魂也计一次。");

        reader.Scope = reader.Scope with { Player = Guid.NewGuid() };
        await World(HuntLife.Ghost);
        Check(deaths.Count == 2, "另一角色的初始死亡状态不算作一次新死亡。");
        await Combat(HuntLife.Alive);
        await Combat(null);
        await Combat(HuntLife.Dead);
        await Combat(HuntLife.Ghost);
        Check(deaths.Count == 3, "只运行技能释放时，无锁怪目标也可以统计已确认的死亡。");

        async Task World(HuntLife life)
        {
            reader.World = reader.World with
            {
                Session = reader.Scope, Life = life, Position = reader.World.Position with { MapId = reader.Scope.Map }
            };
            await provider.ReadWorldAsync(token);
        }

        async Task Combat(HuntLife? life)
        {
            var combat = new SkillCombatFrame(reader.Scope, Guid.Empty, false, 0, 0, 0, 0, 0, 0, 0, false, [],
                System.Collections.Immutable.ImmutableDictionary<uint, string?>.Empty)
            {
                PlayerLife = life
            };
            reader.CombatRead = () => new(combat, true);
            await provider.ReadAsync(token);
        }
    }

    internal static async Task StableSnapshotScopeAndAtomicChannelsAsync()
    {
        var world = FrameWorld() with { Life = HuntLife.Dead };
        var next = Scope with { World = Scope.World + 1, Map = Scope.Map + 1, Player = Guid.NewGuid() };
        var nextWorld = world with { Session = next, Position = world.Position with { MapId = next.Map }, Life = HuntLife.Alive };
        var reader = new FakeReader { World = world };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        Check(await provider.ReadWorldAsync(token) == world, "同会话初次发布角色状态。");
        reader.World = nextWorld;
        Check(await provider.ReadWorldAsync(token) == world, "拒绝不属于当前会话的角色快照。");
        reader.World = world with { Position = nextWorld.Position };
        using (var cold = new CancellationTokenSource(TimeSpan.FromMilliseconds(120)))
            await Cancelled(() => provider.ReadPositionAsync(cold.Token));
        reader.World = world;
        Check(await provider.ReadPositionAsync(token) == world.Position, "拒绝不属于当前地图的坐标。");

        var button = new RecoveryButton(1, new(0, 0, 20, 20));
        var ui = reader.RecoveryUi with { ReleaseSpirit = button };
        reader.RecoveryUi = ui;
        Check(await provider.ReadRecoveryUiAsync(token) == ui, "完整复活窗口才首次发布。");
        reader.RecoveryUi = ui with { ReleaseSpirit = null };
        reader.RecoveryUiComplete = false;
        Check(await provider.ReadRecoveryUiAsync(token) == ui, "部分 UI 观察不覆盖已发布窗口。");
        Check(!await provider.TryRecoveryClickAsync(world, HuntInput.ReleaseSpirit, button,
            (_, _) => throw new InvalidOperationException("UI 短读时不应发出点击"), token), "短读保留显示并阻止实质输入。");
        reader.RecoveryUiComplete = true;
        Check((await provider.ReadRecoveryUiAsync(token)).ReleaseSpirit is null, "完整读取确认按钮消失后发布空值。");

        reader.WorldRead = () =>
        {
            reader.Scope = next;
            reader.World = nextWorld;
            reader.WorldRead = null;
            throw new IOException("切换角色期间短读");
        };
        Check(await provider.ReadWorldAsync(token) == nextWorld, "读失败后先让旧会话失效并等新角色的正式数据。");
    }

    internal static async Task StableCommandKeysAsync()
    {
        var first = FrameWorld();
        var next = first with { Position = Position(Point2), SelectKey = null, InteractKey = null };
        var reader = new FakeReader { World = first };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        Check(await provider.ReadWorldAsync(token) == first, "确认初始选怪键。");

        reader.WorldRead = () => new(next, true) { SelectKeyObserved = false };
        var updated = await provider.ReadWorldAsync(token);
        Check(updated.Position.Point == Point2 && updated.SelectKey == first.SelectKey,
            "键位读取失败时保留旧键位并立即发布已核实的新坐标。");
        Check(!await provider.TryHuntInputAsync(updated,
            (_, _) => throw new InvalidOperationException("未核实的键位不能发出输入"), token, action: HuntInput.SelectEnemy),
            "发键前重新核实本轮绑定。");

        reader.WorldRead = () => new(next, true);
        Check((await provider.ReadWorldAsync(token)).SelectKey is null, "确认没有绑定时清除旧键。");
        reader.WorldRead = () => new(next with { SelectKey = "F7" }, true);
        Check((await provider.ReadWorldAsync(token)).SelectKey == "F7", "重新绑定后立刻发布新键。");
    }
}
