using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static readonly HuntRoutePoint RevivalButtonRange = new(31.11m, 0, 0);
    private static readonly HuntRoutePoint RevivalOuterLanding = new(-39.06m, 0, 0);

    internal static async Task SafeRevivalBypassesEliteCampAsync()
    {
        using var scene = new SafeRevivalScene(RevivalButtonRange, buttonVisible: true);
        // Distance and relative placement from the sampled encounter, on one test plane.
        scene.ObserveMonsters([
            EliteAt(new(2.79m, 2m, 0), MonsterRank.RareElite),
            EliteAt(new(2.4m, -2.7m, 0), MonsterRank.RareElite),
            EliteAt(new(1.2m, -5.8m, 0), MonsterRank.RareElite),
            EliteAt(new(1.9m, 6.4m, 0), MonsterRank.RareElite)
        ]);
        scene.Navigation.Near = (start, goal, reach) => goal == Start && reach <= 5
            ? GroundRoute(start, Start)
            : GroundRoute(start, RevivalOuterLanding);
        scene.Navigation.Local = (start, goal, _) => goal.X < -30 ? GroundRoute(start, RevivalOuterLanding) : null;
        scene.WalkingSamples.Enqueue((Start, true));
        scene.WalkingSamples.Enqueue((RevivalOuterLanding, true));

        await scene.TickAsync();
        await scene.TickAsync(100);
        await scene.TickAsync(100);

        Check(scene.Clicks.SequenceEqual([RevivalOuterLanding]),
            $"31.11 码处见按钮但有精英时，应只在 39.06 码的安全候选点点击。实际点击坐标 {string.Join(", ", scene.Clicks)}");
    }

    internal static async Task SafeRevivalStopsWhenButtonAppearsAsync()
    {
        using var scene = new SafeRevivalScene(new(45, 0, 0), buttonVisible: false);
        scene.Navigation.Near = (start, _, _) => GroundRoute(start, Start);
        scene.WalkingSamples.Enqueue((RevivalButtonRange, true));
        scene.WalkingSamples.Enqueue((Start, true));
        var movementReleasedBeforeClick = false;
        scene.Input.OnLeftDown += () => movementReleasedBeforeClick =
            scene.Input.ForwardUps == 1 && scene.Input.CameraButtons.SequenceEqual(["down", "up"]);

        await scene.TickAsync();

        Check(scene.Clicks.SequenceEqual([RevivalButtonRange]) && scene.WalkingSamples.Count == 1,
            "安全位置首次出现按钮时，同一轮应停在 31.11 码处点击，原路径的下一步没有执行。");
        Check(movementReleasedBeforeClick, "鼠标左键按下前应已松开 W 和视角右键。");
    }

    internal static async Task SafeRevivalTriesAnotherLandingAfterBlockedRouteAsync()
    {
        using var scene = new SafeRevivalScene(RevivalButtonRange, buttonVisible: true);
        var alternate = new HuntRoutePoint(-37.3m, 0, 0);
        scene.ObserveMonsters([EliteAt(new(4, 0, 0))]);
        scene.Navigation.Local = (start, goal, _) => goal.X <= -38 ? GroundRoute(start, RevivalOuterLanding) :
            goal.X <= -36 ? GroundRoute(start, alternate) : null;
        var attempts = 0;
        scene.Input.OnForwardDown += () =>
        {
            if (++attempts == 1) throw new RouteWalkBlockedException("测试落点路线受阻。");
        };
        scene.WalkingSamples.Enqueue((alternate, true));

        await scene.TickAsync();
        await scene.TickAsync(4100);

        Check(scene.Navigation.LocalCalls.Last().Destinations.All(point => point.X > -38) &&
            scene.Clicks.SequenceEqual([alternate]), "外围路线走不通时应改走另一个安全候选点。");
    }

    internal static async Task SafeRevivalRechecksVisibleButtonAsync()
    {
        using var scene = new SafeRevivalScene(Start, buttonVisible: false);
        await scene.TickAsync();
        var reads = 0;
        var ready = RecoveryUiWithAccept();
        scene.Reader.RecoveryUiRead = () => ++reads < 3 ? ready : ready with { ReclaimCorpse = null };

        await scene.TickAsync(650);

        Check(reads >= 3 && scene.Clicks.Count == 0, "定位过程中按钮消失，发左键前应取消本次点击。");
    }

    internal static async Task SafeRevivalRechecksApproachingEliteAsync()
    {
        using var scene = new SafeRevivalScene(Start, buttonVisible: false);
        var elite = EliteAt(new(41, 0, 0));
        scene.ObserveMonsters([elite]);
        await scene.TickAsync();
        var reads = 0;
        var ready = RecoveryUiWithAccept();
        scene.Reader.RecoveryUiRead = () =>
        {
            if (++reads == 2) scene.ObserveMonsters([elite with { Position = new(39, 0, 0) }]);
            return ready;
        };

        await scene.TickAsync(650);

        Check(reads >= 2 && scene.Clicks.Count == 0,
            "按钮仍然有效但精英从 41 码走进 39 码时，发左键前应取消本次点击。");
    }

    internal static async Task SafeRevivalWaitsWithoutSafeLandingAsync(bool missingMonsterData)
    {
        using var scene = new SafeRevivalScene(Start, buttonVisible: true);
        if (missingMonsterData)
            scene.ObserveMonsters([], complete: false);
        else
            scene.ObserveMonsters([EliteAt(new(2, 0, 0))]);

        await scene.TickAsync();
        await scene.TickAsync(650);
        await scene.TickAsync(4250);

        Check(scene.Clicks.Count == 0 && scene.Reader.World.Life == HuntLife.Ghost,
            missingMonsterData
                ? "怪物只读到不完整的空表时，不能据此复活。"
                : "按钮可用但无安全落点时，应继续保持鬼魂。");
    }

    internal static async Task SafeRevivalWaitsForAliveWithoutClickingAgainAsync()
    {
        using var scene = new SafeRevivalScene(Start, buttonVisible: true);
        await scene.TickAsync();
        await scene.TickAsync(650);
        Check(scene.Clicks.SequenceEqual([Start]), "安全位置应发出一次复活点击。");

        await scene.TickAsync(4250);
        var clicksWhileGhost = scene.Clicks.Count;
        var confirmedWhileGhost = scene.RevivalConfirmations;
        scene.Reader.World = scene.Reader.World with { Life = HuntLife.Alive, Corpse = null };
        scene.SetButtonVisible(false);
        await scene.TickAsync(100);

        Check(clicksWhileGhost == 1 && confirmedWhileGhost == 0 &&
            scene.Clicks.Count == 1 && scene.RevivalConfirmations == 1 && scene.Bot.State == HuntState.Acquire,
            $"同一按钮保持可见、角色仍是鬼魂时只应点击一次，确认存活后再恢复挂机。等待期间实际点击 {clicksWhileGhost} 次。");
    }

    internal static async Task SafeRevivalProtectsAgainstOrdinaryAggroAsync()
    {
        using var scene = new SafeRevivalScene(Start, buttonVisible: true);
        var hostile = new NearbyMonster(Guid.NewGuid(), 3239, "电角蜥蜴", new(13, 0, -4), Aggressive: true)
            { Rank = MonsterRank.Normal };
        scene.ObserveMonsters([hostile]);
        await scene.TickAsync();
        await scene.TickAsync(650);
        Check(scene.Clicks.Count == 0, "附近主动怪即使有数码高差，仍然可以挡住复活。");

        scene.ObserveMonsters([hostile with { Position = new(26, 0, -4) }]);
        await scene.TickAsync(100);
        Check(scene.Clicks.SequenceEqual([Start]), "主动怪离开安全距离后，可在仍显示按钮的当前位置直接复活。");
    }

    internal static async Task SafeRevivalUsesCustomDistancesAsync()
    {
        using var disabled = new SafeRevivalScene(Start, buttonVisible: true,
            ReadAvoidance(Settings, """{"reviveAvoidance":false}"""));
        disabled.ObserveMonsters([EliteAt(new(1, 0, 0))]);
        await disabled.TickAsync();
        Check(disabled.Clicks.SequenceEqual([Start]), "关闭落点避让时允许在精英附近点击复活。");

        var settings = ReadAvoidance(Settings, """{"reviveEliteRadius":20,"reviveAggressiveRadius":32}""");
        using var scene = new SafeRevivalScene(Start, buttonVisible: false, settings);
        var elite = EliteAt(new(30, 0, 0));
        var hostile = GroupMonster("复活落点旁的主动怪", new(33, 0, 0)) with { Rank = MonsterRank.Normal };
        scene.ObserveMonsters([elite, hostile]);
        await scene.TickAsync();
        var reads = 0;
        scene.Reader.RecoveryUiRead = () =>
        {
            if (++reads == 2) scene.ObserveMonsters([elite, hostile with { Position = new(31, 0, 0) }]);
            return RecoveryUiWithAccept();
        };
        await scene.TickAsync(650);
        Check(reads >= 2 && scene.Clicks.Count == 0, "复活发键前主动怪进入自定义安全距离时拦截。");

        scene.ObserveMonsters([elite, hostile]);
        await scene.TickAsync(650);
        Check(scene.Clicks.SequenceEqual([Start]), "按自定义距离判定两只怪都在安全范围之外时可以复活。");
    }

    internal static async Task SafeRevivalUsesVerifiedThreatCoverageAsync(bool previouslyObservedThreat)
    {
        using var scene = new SafeRevivalScene(Start, buttonVisible: true);
        if (previouslyObservedThreat)
        {
            scene.ObserveMonsters([EliteAt(new(2, 0, 0))]);
            await scene.TickAsync();
            Check(scene.Clicks.Count == 0, "上一份快照确认有精英时拦截复活。");
        }
        scene.Reader.Monsters = new(new HuntMonsters(Scope, []), false) { RevivalCoverageVerified = true };

        await scene.TickAsync();
        await scene.TickAsync(650);

        Check(scene.Clicks.SequenceEqual([Start]),
            "本次已复核威胁覆盖时，旧快照留存的怪物不会挡住当前安全落点。");
    }

    private sealed class SafeRevivalScene : IDisposable
    {
        private readonly Clock _clock = new();
        private readonly InMemoryAppLogger _logger = new();
        private readonly WowSkillSnapshotProvider _provider;
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(6));
        private int _forwardPresses;

        internal FakeReader Reader { get; } = new();
        internal RecordingInput Input { get; } = new();
        internal FakeHuntNavigation Navigation { get; } = new()
        {
            Near = (_, _, _) => null,
            Local = (_, _, _) => null
        };
        internal HuntController Bot { get; }
        internal List<HuntRoutePoint> Clicks { get; } = [];
        internal Queue<(HuntRoutePoint Point, bool ButtonVisible)> WalkingSamples { get; } = new();
        internal int RevivalConfirmations => _logger.Entries.Count(entry => entry.EventName == "hunt.revive.confirmed");

        internal SafeRevivalScene(HuntRoutePoint point, bool buttonVisible, AccountAutomationSettings? settings = null)
        {
            Reader.World = GhostAtCorpse() with { Corpse = Position(Start) };
            SetPosition(point);
            SetButtonVisible(buttonVisible);
            Input.OnForwardDown = () => _forwardPresses++;
            Input.OnLeftDown = () => Clicks.Add(Reader.World.Position.Point);
            Reader.WorldRead = () =>
            {
                if (_forwardPresses > Input.ForwardUps && WalkingSamples.TryDequeue(out var sample))
                {
                    SetPosition(sample.Point);
                    SetButtonVisible(sample.ButtonVisible);
                }
                return new(Reader.World, true);
            };
            _provider = new(Reader, _logger, Input);
            var automation = settings ?? Settings;
            var game = new DmaHuntSession(_provider, Input, Input, monsterAvoidance: automation.EffectiveMonsterAvoidance);
            Bot = new(automation, game, _logger, [], [], _clock, Navigation);
        }

        private void SetPosition(HuntRoutePoint point)
        {
            var position = Position(point);
            Reader.World = Reader.World with { Position = position };
            Reader.Pose = new(new(Scope, new(position, new(180, 10, Now), true)), true);
        }

        internal void SetButtonVisible(bool visible)
        {
            var ready = RecoveryUiWithAccept();
            Reader.RecoveryUi = visible ? ready : ready with { ReclaimCorpse = null };
        }

        internal void ObserveMonsters(IReadOnlyList<NearbyMonster> units, bool complete = true) =>
            Reader.Monsters = new(new(Scope, units), complete);

        internal Task TickAsync(int advanceMs = 0)
        {
            _clock.Advance(advanceMs);
            return Bot.TickAsync(_deadline.Token);
        }

        public void Dispose()
        {
            _provider.Dispose();
            _deadline.Dispose();
        }
    }
}
