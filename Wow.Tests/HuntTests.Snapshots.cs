using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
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
