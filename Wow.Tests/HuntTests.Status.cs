using System.Collections.Immutable;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    private static readonly StatusSkill Hawk = new(13165, "雄鹰守护", CareTiming.Always);
    private static readonly StatusSkillAction HawkAction = new(13165, 13165, "D8", true);

    internal static void StatusSkillBinding()
    {
        var old = Hawk with { SpellId = 14318 };
        var names = new Dictionary<uint, string> { [13165] = Hawk.Name, [14318] = Hawk.Name, [14319] = Hawk.Name };
        Check(old.MatchBound([13165, 14318], names) == 14318, "配置 ID 有有效键位时优先使用该等级。");
        Check(old.MatchBound([13165], names) == 13165 && old.AuraFor(13165) == 13165,
            "同名唯一绑定等级使用实际施法 ID 对应的默认光环。");
        Check(old.MatchBound([13165, 14319], names) is null && old.MatchBound([], names) is null,
            "同名候选不唯一或没有绑定时跳过。");
        Check((old with { AuraId = 70001 }).AuraFor(14318) == 70001, "识别与施法 ID 不同的实际 Buff。");
    }

    internal static async Task StatusSkillRotationAsync()
    {
        foreach (var timing in Enum.GetValues<CareTiming>())
        foreach (var combat in new[] { false, true })
        {
            var session = new StatusGame { Frame = StatusFrame() with { InCombat = combat } };
            var rotation = NewStatus(new Clock(), Hawk with { Timing = timing });
            var expected = timing == CareTiming.Always || combat == (timing == CareTiming.InCombat);
            Check(await rotation.TickAsync(session, default) == expected && session.Inputs.Count == (expected ? 1 : 0),
                $"{timing} 在战斗状态 {combat} 时应用相应时机。");
        }

        var clock = new Clock();
        var game = new StatusGame { Frame = StatusFrame() with { Auras = [Hawk.SpellId] } };
        var status = NewStatus(clock, Hawk);
        Check(!await status.TickAsync(game, default), "启动时已有 Buff 不重复触发切换键。");
        game.Frame = StatusFrame(HawkAction with { Ready = false });
        clock.Advance(250);
        Check(!await status.TickAsync(game, default), "Buff 缺失但技能冷却时继续其他任务。");
        game.Frame = StatusFrame();
        clock.Advance(250);
        Check(await status.TickAsync(game, default), "冷却结束且 Buff 仍缺失时补一次。");
        clock.Advance(999);
        game.Unavailable = true;
        Check(!await status.TickAsync(game, default), "读不到可信新快照时不补放。");
        game.Unavailable = false;
        clock.Advance(250);
        Check(!await status.TickAsync(game, default), "等待发键后的 Buff 结果期间不重复按键。");
        game.Frame = game.Frame with { Auras = [Hawk.SpellId] };
        clock.Advance(250);
        Check(!await status.TickAsync(game, default) && game.Inputs.SequenceEqual([HawkAction]), "见到自身 Buff 后完成确认。");
        game.Frame = StatusFrame(HawkAction with { Key = "F8" });
        clock.Advance(250);
        Check(await status.TickAsync(game, default) && game.Inputs[^1].Key == "F8", "移除 Buff 后按当前实际绑定补放。");
        clock.Advance(4500);
        Check(!await status.TickAsync(game, default), "确认超时后仍遵守重试间隔。");
        clock.Advance(1600);
        Check(await status.TickAsync(game, default), "间隔结束并确认仍缺少 Buff 后可重试。");

        game = new StatusGame { Frame = StatusFrame(HawkAction with { AuraId = 70001 }) with { Auras = [70001] } };
        Check(!await NewStatus(clock, Hawk with { AuraId = 70001 }).TickAsync(game, default), "独立 Buff ID 已存在时不按键。");
        game.Frame = StatusFrame();
        Check(!await new StatusSkillRotation(new() { Status = [Hawk] }, NoOpAppLogger.Instance, clock).TickAsync(game, default),
            "技能总开关关闭时跳过状态技能。");
    }

    internal static async Task StatusSkillDispatchAsync()
    {
        var frame = StatusFrame() with { InCombat = true };
        var reader = new FakeReader { Scope = frame.Session, StatusRead = () => new(frame, true) };
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var phaseRule = Hawk with { Timing = CareTiming.InCombat };
        var expected = (await provider.ReadStatusAsync(default))!;

        frame = frame with { InCombat = false };
        Check(!await provider.TryStatusSkillAsync(expected, phaseRule, HawkAction, default), "发键之前已经脱战时取消战斗中技能。");
        frame = expected with { Auras = [13165] };
        Check(!await provider.TryStatusSkillAsync(expected, phaseRule, HawkAction, default), "已补上 Buff 时取消发键。");
        frame = StatusFrame(HawkAction with { Key = "F8" }) with { InCombat = true };
        Check(!await provider.TryStatusSkillAsync(expected, phaseRule, HawkAction, default), "旧键位变化时取消发键。");
        reader.StatusRead = () => new(expected, false);
        Check(!await provider.TryStatusSkillAsync(expected, phaseRule, HawkAction, default), "部分读取不能沿用上次缺失结果来发键。");
        frame = expected with { Session = expected.Session with { World = expected.Session.World + 1 } };
        reader.Scope = frame.Session;
        reader.StatusRead = () => new(frame, true);
        Check(!await provider.TryStatusSkillAsync(expected, phaseRule, HawkAction, default), "不能对切换后的会话使用旧快照发键。");
        frame = expected;
        reader.Scope = frame.Session;
        Check(await provider.TryStatusSkillAsync(expected, phaseRule, HawkAction, default), "同一会话及条件复核通过才发键。");
        Check(input.Keys.SequenceEqual(["D8"]), "只发出最后一次经过核实的按键。");
    }

    internal static async Task StatusSkillEntryPointsAsync()
    {
        var skills = new AccountSkillSettings { Enabled = true, Status = [Hawk], Priority = [new(13165, Hawk.Name), First] };
        var hunt = new Fake { Status = new() { Frame = StatusFrame() } };
        var clock = new Clock();
        var controller = NewBot(hunt, clock, Settings with { Skills = skills });
        await controller.TickAsync(default);
        Check(hunt.Status.Inputs.SequenceEqual([HawkAction]), "挂机未选怪时也能维护状态技能。");

        var combat = new Fake { Status = new() { Frame = StatusFrame() }, Combat = Frame(Guid.NewGuid()) };
        combat.Combat = combat.Combat with { Keys = combat.Combat.Keys.Add(13165, "D8") };
        var rotation = new SkillRotation(skills, combat, NoOpAppLogger.Instance, clock);
        await rotation.TickAsync(default);
        Check(combat.Status.Inputs.SequenceEqual([HawkAction]) && combat.Spells.Count == 0, "独立技能模式先处理可用的状态技能。");
        clock.Advance(250);
        combat.Status.Frame = StatusFrame() with { Auras = [13165] };
        await rotation.TickAsync(default);
        Check(combat.Status.Inputs.Count == 1 && combat.Spells.SequenceEqual([First.SpellId]),
            "状态技能在攻击列表中重复配置时也不会再按其切换键，正常攻击仍继续。");
    }

    private static StatusSkillRotation NewStatus(Clock clock, StatusSkill skill) =>
        new(new() { Enabled = true, Status = [skill] }, NoOpAppLogger.Instance, clock);

    private static StatusSkillFrame StatusFrame(StatusSkillAction? action = null) => new(Scope, HuntLife.Alive, false, false, [],
        ImmutableDictionary<uint, StatusSkillAction>.Empty.Add(Hawk.SpellId, action ?? HawkAction));

    private sealed class StatusGame : IStatusSkillSession
    {
        internal StatusSkillFrame Frame = null!;
        internal bool Unavailable;
        internal readonly List<StatusSkillAction> Inputs = [];

        public Task<StatusSkillFrame?> ReadStatusAsync(CancellationToken token) => Task.FromResult(Unavailable ? null : Frame);
        public Task<bool> TryStatusSkillAsync(StatusSkillFrame expected, StatusSkill skill, StatusSkillAction action, CancellationToken token)
        {
            Inputs.Add(action);
            return Task.FromResult(true);
        }
    }

    private sealed partial class FakeReader : IWowStatusObservationSource
    {
        internal Func<SkillObservation<StatusSkillFrame>>? StatusRead;
        public SkillObservation<StatusSkillFrame> ObserveStatus(SkillGameSession session, CancellationToken token) => StatusRead!();
    }

    private sealed partial class Fake : IStatusSkillSession
    {
        internal StatusGame? Status;
        public Task<StatusSkillFrame?> ReadStatusAsync(CancellationToken token) => Status?.ReadStatusAsync(token) ?? Task.FromResult<StatusSkillFrame?>(null);
        public Task<bool> TryStatusSkillAsync(StatusSkillFrame expected, StatusSkill skill, StatusSkillAction action, CancellationToken token) =>
            Status?.TryStatusSkillAsync(expected, skill, action, token) ?? Task.FromResult(false);
    }
}
