using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Wow.Application.Hunting;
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

    internal static async Task StatusBindingDiagnosticNamesActionAsync()
    {
        const ulong module = 0x10000;
        var layout = new WowSkillLayout(null!, Book: 0, ActionSlots: 0x1000, MainPage: 0, PetSlots: 0, ActivePets: 0,
            BonusPage: 4, PageFlags: 8, KeyByCommand: 0x100, CommandByKey: 0x200, SpellNames: 0, SelectedTarget: 0,
            History: 0x300, GameClock: 0, CastSpellOffset: 0, ChannelSpellOffset: 0, ActionRequirements: 0x2000,
            ActionResources: 0x2200, SpellMisc: 0, SpellRange: 0, MiscCache: 0, CacheDifficulty: 0, WorldDifficulty: 0,
            KeyCommandCount: 0x400, KeyCommandRows: 0, OverrideKeyCount: 0x404, OverrideKeyRows: 0, AlternateKeys: 0,
            AlternateKeyFlag1: 0x408, AlternateKeyFlag2: 0x409, AlternateKeyFlag3: 0x40A);
        var memory = new WowSkillMemory(module, layout, (address, size) =>
        {
            if (address == module + layout.ActionRequirements || address == module + layout.ActionResources ||
                address == module + layout.History)
                throw new InvalidOperationException("无有效键位时无需读取技能可用性和冷却。");
            if (address == module + layout.KeyByCommand)
                throw new WowDmaShortReadException("模拟正向键表短读", address, size, 4, 0);
            var bytes = new byte[size];
            if (address == module + layout.ActionSlots)
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(5 * 8), Hawk.SpellId);
            return bytes;
        });
        var emptyBar = new WowSkillMemory(module, layout, (_, size) => new byte[size]);
        var emptyReader = new WowSkillReader(null!);
        Check(ReadStatusActions(emptyReader, new([Hawk]), false, [], 0, emptyBar, default)
            is { Bindings.Count: 0, Cooldowns.Length: 0, Names.Count: 0 },
            "空快捷栏没有可供匹配的等级，不应依赖名称表。");
        var statusReader = new WowSkillReader(null!);
        var noKeys = new WowSkillMemory(module, layout, (_, _) => throw new InvalidOperationException("时机不符无需读取动作栏。"));
        Check(ReadStatusActions(statusReader, new([Hawk with { Timing = CareTiming.InCombat }]), false, [], 0, noKeys, default) is null,
            "没有时机匹配的状态技能。");
        Check(ReadStatusActions(statusReader, new([Hawk with { AuraId = 13165 }]), false, [13165], 0, noKeys, default) is null,
            "配置的增益已存在，无需读取动作栏。");
        var source = new FakeReader
        {
            StatusRead = () => new(StatusFrame(), true)
            {
                StatusActions = ReadStatusActions(statusReader, new([Hawk]), false, [], 0, memory, default)
            }
        };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, logger);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        Check(await provider.ReadStatusAsync(stop.Token) is { } frame && frame.ReadyAction(Hawk) is null,
            "短读的状态技能不具备施放条件，角色状态仍可发布。");
        var entry = logger.Entries.Single(item => item.EventName == "skill.snapshot.read" && Equals(item.Fields["channel"], "skill.status"));
        Check(Equals(entry.Fields.GetValueOrDefault("spellId"), Hawk.SpellId) &&
              Equals(entry.Fields.GetValueOrDefault("slot"), 6) && Equals(entry.Fields.GetValueOrDefault("actionPage"), 1) &&
              Equals(entry.Fields.GetValueOrDefault("statusBindingLookup"), "configured_spell") &&
              Equals(entry.Fields.GetValueOrDefault("readOperation"), "forward_key_table") &&
              Equals(entry.Fields.GetValueOrDefault("readAddress"), "0x10100") &&
              Equals(entry.Fields.GetValueOrDefault("freshBytes"), 4),
            "Provider 记录读数不完整的技能、槽位、动作页、读取分支及短读证据。");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ReadStatusActions")]
    private static extern StatusActionReadings? ReadStatusActions(WowSkillReader reader, StatusReadPlan plan,
        bool inCombat, ImmutableHashSet<uint> auras, uint now, WowSkillMemory memory, CancellationToken token);

    internal static void VerifyStatusReadDependencies(WowSkillMemory memory)
    {
        var facts = ReadStatusActions(new WowSkillReader(null!), new([Hawk]), false, [], 0, memory, default);
        Check(facts is { Cooldowns.Length: 0 } && facts.Bindings[Hawk.SpellId] is { Key: "D1", Requirements: 0, Resources: null },
            "状态技能条件不满足时只核验绑定和条件。");
    }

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

    internal static async Task StatusUnknownRankDoesNotBlockHuntAsync()
    {
        var another = new StatusSkill(145, "另一个状态技能", CareTiming.Always);
        var olderHawk = Hawk with { SpellId = 14318 };
        var baseFrame = StatusFrame() with { Bindings = ImmutableDictionary<uint, StatusSkillAction>.Empty };
        var names = ImmutableDictionary<uint, string>.Empty.Add(Hawk.SpellId, Hawk.Name).Add(another.SpellId, another.Name);
        var source = new FakeReader
        {
            StatusRead = () => new(baseFrame, true)
            {
                StatusActions = new(0, [], false, [olderHawk, another], names,
                    ImmutableDictionary<uint, StatusBindingReadings>.Empty
                        .Add(Hawk.SpellId, new("D8", 1, 0)).Add(another.SpellId, new("D9", 1, 0))
                        .Add(99999, new("D0", 1, 0)))
            }
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);
        var status = await provider.ReadStatusAsync(deadline.Token);
        Check(status?.ReadyAction(another) is { Key: "D9" } && status.ReadyAction(olderHawk) is null,
            "无法排除同名等级冲突时只搁置该技能，其余已核实技能仍应发布。");
        Check(await provider.TryStatusSkillAsync(status!, another, status!.ReadyAction(another)!, deadline.Token) &&
            input.Keys.SequenceEqual(["D9"]), "使用当前会话的已核实键位维护其它状态技能。");

        using var unavailable = new WowSkillSnapshotProvider(new FakeReader
            { StatusRead = () => throw new IOException("状态技能持续不可读") }, NoOpAppLogger.Instance);
        var maintenanceInput = new DmaHuntSession(unavailable, input, input);
        var game = new Fake { Status = new() { Read = maintenanceInput.ReadStatusAsync } };
        var log = new InMemoryAppLogger();
        var hunt = new HuntController(Settings with { Skills = new() { Enabled = true, Status = [Hawk] } },
            game, log, [], [], new Clock());
        await hunt.TickAsync(deadline.Token);
        Check(log.Entries.Any(entry => entry.EventName == "hunt.startup.ready"),
            "可选状态技能没有首份快照时，挂机应完成搜怪决策。");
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
        var fullReads = game.FullReads;
        clock.Advance(999);
        game.Unavailable = true;
        Check(!await status.TickAsync(game, default), "读不到可信新快照时不补放。");
        game.Unavailable = false;
        clock.Advance(250);
        Check(!await status.TickAsync(game, default), "等待发键后的 Buff 结果期间不重复按键。");
        game.Frame = game.Frame with { Auras = [Hawk.SpellId] };
        clock.Advance(250);
        Check(!await status.TickAsync(game, default) && game.Inputs.SequenceEqual([HawkAction]), "见到自身 Buff 后完成确认。");
        Check(game.FullReads == fullReads, "发键后等待自身增益不应重扫技能栏和冷却。");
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
        var memory = new PetMemory(new(0x820D988, 0x1D88, 0x1DB8, 0x1E58, 0x80000)) { RejectPetList = true };
        reader.StatusFeedbackRead = memory.ObserveStatusFeedback;
        var observed = await provider.ReadStatusFeedbackAsync(default);
        Check(observed is { Life: HuntLife.Alive } && observed.Auras.SetEquals([13165u]) &&
            memory.SelectorReads == 0 && memory.BindingTableReads == 0, "确认只读自身增益，不碰宠物、目标和键位。");
        reader.StatusFeedbackRead = () => new(observed!, false);
        Check(await provider.ReadStatusFeedbackAsync(default) is null, "确认短读不得复用上一份增益。");
        reader.StatusFeedbackRead = () => new(observed! with { Session = Scope with { Player = Guid.NewGuid() } }, true);
        Check(await provider.ReadStatusFeedbackAsync(default) is null, "其他角色的增益不能确认本次发键。");
        reader.StatusFeedbackRead = () => throw new IOException("模拟确认缺页");
        Check(await provider.ReadStatusFeedbackAsync(default) is null, "回执缺页不等待、不沿用旧增益。");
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
        internal Func<CancellationToken, Task<StatusSkillFrame?>>? Read;
        internal readonly List<StatusSkillAction> Inputs = [];

        public Task<StatusAuraFeedback?> ReadStatusFeedbackAsync(CancellationToken token) =>
            Task.FromResult<StatusAuraFeedback?>(Unavailable ? null : new(Frame.Session, Frame.Life, Frame.Auras));

        internal int FullReads;
        public Task<StatusSkillFrame?> ReadStatusAsync(CancellationToken token)
        {
            FullReads++;
            return Read?.Invoke(token) ?? Task.FromResult(Unavailable ? null : Frame);
        }
        public Task<bool> TryStatusSkillAsync(StatusSkillFrame expected, StatusSkill skill, StatusSkillAction action, CancellationToken token)
        {
            Inputs.Add(action);
            return Task.FromResult(true);
        }
    }

    private sealed partial class FakeReader : IWowStatusObservationSource, IWowCityBuffSource
    {
        internal Func<SkillObservation<CityBuffState>>? CityBuffRead;
        public SkillObservation<CityBuffState> ObserveCityBuffs(SkillGameSession session, CancellationToken token) => CityBuffRead!();
        internal Func<SkillObservation<StatusAuraFeedback>>? StatusFeedbackRead;
        public SkillObservation<StatusAuraFeedback> ObserveStatusFeedback(SkillGameSession session, CancellationToken token) =>
            StatusFeedbackRead!();
        internal Func<SkillObservation<StatusSkillFrame>>? StatusRead;
        public SkillObservation<StatusSkillFrame> ObserveStatus(SkillGameSession session, CancellationToken token) => StatusRead!();
    }

    private sealed partial class Fake : IStatusSkillSession, ICityBuffSession
    {
        public Task<CityBuffState?> ReadCityBuffsAsync(CancellationToken token) =>
            Task.FromResult<CityBuffState?>(Status is { Unavailable: false, Frame: { } frame }
                ? new(frame.Session, frame.Life, frame.InCombat, frame.Auras) : null);

        internal StatusGame? Status;
        public Task<StatusAuraFeedback?> ReadStatusFeedbackAsync(CancellationToken token) =>
            Status?.ReadStatusFeedbackAsync(token) ?? Task.FromResult<StatusAuraFeedback?>(null);
        public Task<StatusSkillFrame?> ReadStatusAsync(CancellationToken token) => Status?.ReadStatusAsync(token) ?? Task.FromResult<StatusSkillFrame?>(null);
        public Task<bool> TryStatusSkillAsync(StatusSkillFrame expected, StatusSkill skill, StatusSkillAction action, CancellationToken token) =>
            Status?.TryStatusSkillAsync(expected, skill, action, token) ?? Task.FromResult(false);
    }
}
