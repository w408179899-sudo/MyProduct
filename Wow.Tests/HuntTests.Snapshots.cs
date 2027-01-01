using System.Collections.Immutable;
using Wow.Core.Diagnostics;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Diagnostics;
using Wow.Infrastructure.Vmm;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static async Task SelectionTrackingPublicationAsync()
    {
        var candidate=Guid.NewGuid();
        var camera=new CameraProjection(System.Numerics.Vector3.Zero,System.Numerics.Vector3.UnitX,
            System.Numerics.Vector3.UnitY,System.Numerics.Vector3.UnitZ,1.2217305f);
        var reader=new FakeReader
        {
            Monsters=new(new(Scope,[new(candidate,1,"目标",new(10,0,0))]),true),
            Pose=new(new(Scope,new(Position(Start),new RouteCamera(0,0,Now){Projection=camera},false)),true)
        };
        var input=new RecordingInput();
        using var provider=new WowSkillSnapshotProvider(reader,NoOpAppLogger.Instance,input);
        reader.Fail=true;
        using(var cold=new CancellationTokenSource(80))
        {
            try{await provider.ReadSelectionTrackingAsync(Scope,candidate,cold.Token);throw new Exception("cold start");}
            catch(OperationCanceledException)when(cold.IsCancellationRequested){}
        }
        reader.Fail=false;
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token=stop.Token;
        var first=await provider.ReadSelectionTrackingAsync(Scope,candidate,token);
        Check(first is {Alive:true,Position:not null},"首份有效目标正式发布");
        reader.Fail=true;
        Check(ReferenceEquals(first,await provider.ReadSelectionTrackingAsync(Scope,candidate,token)),"短读保留正式值");
        Check(await provider.TrySelectionTrackingClickAsync(Scope,candidate,_=>true,token) is null && input.LeftButtons.Count==0,
            "保留旧快照不能绕过点击前字段核验");
        reader.Fail=false;
        input.FailLeftDown=true;
        WowSnapshotStamp? submitted=null;
        Check(await provider.TrySelectionTrackingClickAsync(Scope,candidate,frame=>frame.Alive,token,
            stamp=>submitted=stamp) == false && submitted is {Channel:"hunt.world"} &&
            input.LeftButtons.SequenceEqual(["down","up"]),"回执丢失保留已提交边界，不误标确认或重发");
        input.FailLeftDown=false;
        input.LeftButtons.Clear();
        input.FailLeftUp=true;
        var releases=input.Releases;
        Check(await provider.TrySelectionTrackingClickAsync(Scope,candidate,frame=>frame.Alive,token) == true &&
            input.Releases==releases+1,"松键未确认时调用输入复位");
        input.FailLeftUp=false;
        input.LeftButtons.Clear();
        reader.RecoveryUi=reader.RecoveryUi with {PopupOpen=true};
        Check(await provider.TrySelectionTrackingClickAsync(Scope,candidate,_=>true,token) is null &&
            input.LeftButtons.Count==0,"点击前弹窗出现不能使用旧界面点击");
        reader.RecoveryUi=reader.RecoveryUi with {PopupOpen=false};
        reader.Monsters=new(new(Scope,[]),true);
        Check((await provider.ReadSelectionTrackingAsync(Scope,candidate,token)) is {Alive:false,Position:null},
            "目标正式消失不能保留旧位置");
        Check(await provider.TrySelectionTrackingClickAsync(Scope,candidate,frame=>frame.Alive,token) is null,"消失目标不能点击");
        reader.Scope=Scope with {Player=Guid.NewGuid()};
        Check(await provider.ReadSelectionTrackingAsync(Scope,candidate,token) is null,"换会话丢弃旧吸附状态");
    }

    internal static async Task OpeningRangeUsesPublishedActionFactsAsync()
    {
        var reader = new FakeReader();
        var target = Guid.NewGuid();
        var input = new RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = stop.Token;
        var first = new CombatSpellReadings(Opening.SpellId, false,
            [new(1, false, SkillBarActionKind.Spell, Opening.SpellId, ["D1"])], new(8, 30, 0), true, Opening: true);
        var second = new CombatSpellReadings(First.SpellId, false,
            [new(2, false, SkillBarActionKind.Spell, First.SpellId, ["D2"])], new(0, 30, 0), true, Opening: true);
        reader.CombatRead = () => Combat(10, first, second);
        var ready = await provider.ReadAsync(token);
        Check(ready.OpeningKey(first.SpellId) == "D1" && ready.ReadyKey(first.SpellId) == "D1",
            "普通和起手技能不再受固定 11 码限制。");

        reader.CombatRead = () => Combat(2, first, second);
        Check(await provider.TryCastAsync(ready, first.SpellId, token, opening: true) is null && input.Keys.Count == 0,
            "怪在发键前贴脸时，应按重新发布的实际射程拦下第一项。");
        var close = await provider.ReadAsync(token);
        Check(close.OpeningSkills?[first.SpellId] == new OpeningSkillStatus(null, SkillReadiness.OutsideSkillRange) &&
            close.OpeningKey(second.SpellId) == "D2", "同样的贴脸距离只拦射程不符的一项。");

        reader.CombatRead = () => Combat(10, first, second);
        ready = await provider.ReadAsync(token);
        reader.CombatRead = () => Combat(10, first with { Range = null, RangeVerified = false }, second);
        Check((await provider.ReadAsync(token)).OpeningKey(first.SpellId) == "D1",
            "同目标局部读数失败时保留之前发布的起手状态。");
        Check(await provider.TryCastAsync(ready, first.SpellId, token, opening: true) is null && input.Keys.Count == 0,
            "保留的旧起手键位不能通过当前动作复核。");
        Check(await provider.TryCastAsync(ready, second.SpellId, token, opening: true) is not null && input.Keys.SequenceEqual(["D2"]),
            "第一项射程未核实时，第二项自身字段通过复核即可发键。");

        var code = Convert.FromHexString("488B7D40F68777010000027409C74538FFFFFFFFEB1E8B87480100008945380FB6877401000088453B");
        Check(WowRecoveryUi.ResolveFontColorOffset(code) == 0x148, "从 GetTextColor 指令解析颜色偏移。");
        code[22] ^= 1;
        try
        {
            WowRecoveryUi.ResolveFontColorOffset(code);
            throw new InvalidOperationException("不能接受颜色指令变化。");
        }
        catch (InvalidDataException) { }
        var gray = first with { HotkeyInRange = true };
        var red = first with { HotkeyInRange = false };
        reader.CombatRead = () => Combat(9, gray, second);
        var inside = await provider.ReadAsync(token);
        Check(inside.HunterRange == HunterRange.InRange && inside.ReadyKey(first.SpellId) == "D1",
            "快捷键射程内允许在旧切换线内射击。");
        reader.CombatRead = () => Combat(15, first, second);
        Check(await provider.TryCastAsync(inside, first.SpellId, token) is null && input.Keys.Count == 1,
            "已按颜色选定的技能不能在发键前丢失颜色后改用距离放行。");
        reader.CombatRead = () => Combat(9, red, second);
        Check(await provider.TryCastAsync(inside, first.SpellId, token) is null &&
            await provider.TryCastAsync(inside, first.SpellId, token, opening: true) is null && input.Keys.Count == 1,
            "发键前变红必须同时拦住普通和起手技能。");
        Check((await provider.ReadAsync(token)).HunterRange == HunterRange.TooClose, "近端红色切换近战。");
        reader.CombatRead = () => Combat(6, first with { CheckShot = true }, second);
        var waiting = await provider.ReadAsync(token);
        Check(waiting.HunterRange == HunterRange.Pending && waiting.OpeningKey(first.SpellId) is null &&
            waiting.ReadyKey(first.SpellId) is null, "射程颜色缺失不能按距离猜测。");
        reader.CombatRead = () => Combat(6, red, second with { CheckShot = true });
        Check((await provider.ReadAsync(token)).HunterRange == HunterRange.Pending, "部分远程射程缺失时不能判定全部过近。");
        reader.CombatRead = () => Combat(6, gray, second, [new(first.SpellId, 50, 500, 0, 0, 0, 0, 0, 0)]);
        var cooling = await provider.ReadAsync(token);
        Check(cooling.HunterRange == HunterRange.InRange && cooling.ReadyKey(first.SpellId) is null &&
            cooling.RangedStatus(first.SpellId)?.Reason == SkillReadiness.Cooldown, "技能冷却不触发近战。");
        reader.CombatRead = () => Combat(6, gray, second) with
        {
            CombatActions = Combat(6, gray, second).CombatActions! with { Resources = [1, 0] }
        };
        var noMana = await provider.ReadAsync(token);
        Check(noMana.HunterRange == HunterRange.InRange && noMana.ReadyKey(first.SpellId) is null &&
            noMana.RangedStatus(first.SpellId)?.Reason == SkillReadiness.InsufficientResources, "缺蓝不触发近战。");
        reader.CombatRead = () => Combat(35, red, second);
        Check((await provider.ReadAsync(token)).HunterRange == HunterRange.TooClose, "35 码红色走近战。");
        reader.CombatRead = () => Combat(25, red, second);
        Check((await provider.ReadAsync(token)).HunterRange == HunterRange.TooClose, "超过技能射程中点仍按 35 码划分。");
        reader.CombatRead = () => Combat(25, red, second with { HotkeyInRange = true });
        Check((await provider.ReadAsync(token)).HunterRange == HunterRange.InRange, "有一项可射击就保持远程。");
        reader.CombatRead = () => Combat(35.01f, red, second);
        var far = await provider.ReadAsync(token);
        Check(far.HunterRange == HunterRange.TooFar && far.OpeningKey(first.SpellId) is null,
            "远端红色需要接近。");
        reader.CombatRead = () => Combat(31, gray, second);
        Check((await provider.ReadAsync(token)).ReadyKey(first.SpellId) == "D1", "实测灰色优先于静态最大射程。");
        reader.CombatRead = () => Combat(10, first with { Range = null, RangeVerified = false }, second);
        var previous = target;
        target = Guid.NewGuid();
        var changed = await provider.ReadAsync(token);
        Check(changed.Target != previous && changed.OpeningKey(first.SpellId) is null &&
            await provider.TryCastAsync(ready, second.SpellId, token, opening: true) is null && input.Keys.Count == 1,
            "换目标后旧起手键位和发键许可作废。");

        SkillObservation<SkillCombatFrame> Combat(float distance, CombatSpellReadings a, CombatSpellReadings b, ImmutableArray<SkillCooldown> cooldowns = default) =>
            new(Frame(target, 100), true)
            {
                TargetReadings = new(target, true, false, true, Guid.Empty, []),
                CombatActions = new(100, cooldowns.IsDefault ? [] : cooldowns, distance, 0, true, true, 1, false, 1, [1, 1], [0, 0], [a, b])
            };
    }

    internal static async Task ModuleLossInvalidatesPublicationsAsync()
    {
        var reader = new FakeReader();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var published = await provider.ReadWorldAsync(stop.Token);
        reader.SessionMissing = true;
        reader.SessionReadIssue = new("module_missing", Scope.ProcessId);

        using (var shortWait = new CancellationTokenSource(100))
            await Cancelled(() => provider.ReadWorldAsync(shortWait.Token));
        var dispatched = await provider.TryHuntInputAsync(published,
            (_, _) => throw new InvalidOperationException("A failed session lookup cannot authorize input."), stop.Token);
        Check(!dispatched, "Input still requires a verified session.");
    }

    internal static async Task ChaseSkillLimitAsync()
    {
        var enemy = Guid.NewGuid();
        var id = Opening.SpellId;
        var slot = new SkillBarEntry(1, false, SkillBarActionKind.Spell, id, ["D1"]);
        var reader = new FakeReader();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        foreach (var (limit, distance, range, ready) in new[] { (40, 38, 40, true), (35, 38, 40, false),
            (40, 38, 30, false), (27, 28, 35, false), (27, 27, 35, true) })
        {
            var action = new CombatSpellReadings(id, false, [slot], new(0, range, 0), true, Opening: true);
            reader.CombatRead = () => new(Frame(enemy), true)
            {
                TargetReadings = new(enemy, Attackable: true, Claimed: false, Contest: false, Guid.Empty, []),
                CombatActions = new(100, [], distance, 0, false, true, 1, false, 1, [1], [0], [action], AttackLimit: limit)
            };
            var combat = await provider.ReadAsync(stop.Token);
            Check((combat.ReadyKey(id) != null) == ready && (combat.OpeningSkills![id].Key != null) == ready,
                $"续打上限 {limit} 码，距离 {distance} 码，技能射程 {range} 码");
        }
    }

    internal static async Task RejectedObservationDoesNotChangeDefenseOrCooldownAsync()
    {
        var reader = new FakeReader();
        var enemy = Guid.NewGuid();
        var target = new HuntTarget(enemy, 100, true, false, Point2, 15);
        var world = FrameWorld() with { Target = target };
        var tap = new TargetReadings(enemy, true, true, false, Guid.Empty, []);
        const uint aimed = 20900;
        const uint category = 55;
        var requirements = new byte[] { 1 };
        var resources = new byte[] { 0 };
        var slots = new SkillBarEntry(1, false, SkillBarActionKind.Spell, aimed, ["D1"]);
        var action = new CombatSpellReadings(aimed, false, [slots], new(0, 35, 0), true);
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = stop.Token;
        reader.WorldRead = () => new(world, true) { TargetReadings = tap };
        var first = await provider.ReadWorldAsync(token);
        reader.WorldRead = () =>
        {
            FailScopeCheck();
            return new(world, true) { TargetReadings = tap with { EnemyTarget = Scope.Player } };
        };
        Check(ReferenceEquals(first, await provider.ReadWorldAsync(token)),
            "A target observation rejected by the session check leaves the prior publication unchanged.");
        reader.SessionMissing = false;
        reader.WorldRead = () => new(world, true) { TargetReadings = tap };
        Check((await provider.ReadWorldAsync(token)).Target is { Eligible: false, Defending: false },
            "A rejected defense observation must not grant eligibility on the next capture.");

        reader.CombatRead = () => Combat([]);
        var initial = await provider.ReadAsync(token);
        Check(initial.ReadyKey(aimed) == "D1", "The fixture must publish a usable spell.");
        reader.CombatRead = () =>
        {
            FailScopeCheck();
            return Combat([new(aimed, 0, 0, category, 0, 0, 0, 0, 0)]);
        };
        Check(ReferenceEquals(initial, await provider.ReadAsync(token)), "A rejected combat observation must not publish.");
        reader.SessionMissing = false;
        reader.CombatRead = () => Combat([new(44, 0, 0, category, 1, 500, 0, 0, 0)]);
        Check((await provider.ReadAsync(token)).ReadyKey(aimed) == "D1",
            "The unpublished category cannot block a spell in the next official snapshot.");
        reader.CombatRead = () => Combat([new(aimed, 0, 0, category, 0, 0, 0, 0, 0)]);
        await provider.ReadAsync(token);
        reader.CombatRead = () => Combat([new(44, 0, 0, category, 1, 500, 0, 0, 0)]);
        Check((await provider.ReadAsync(token)).ReadyKey(aimed) is null,
            "A published category still blocks the spell through shared cooldown.");

        void FailScopeCheck()
        {
            reader.SessionMissing = true;
            reader.SessionReadIssue = new("identity_read_changed", Scope.ProcessId);
        }

        SkillObservation<SkillCombatFrame> Combat(System.Collections.Immutable.ImmutableArray<SkillCooldown> cooldowns) =>
            new(Frame(enemy, 100), true)
            {
                TargetReadings = tap with { Claimed = false },
                CombatActions = new(100, cooldowns, 15, 0, false, false, 1, false, 1, requirements, resources, [action])
            };
    }

    internal static void FixedInteractionDoesNotResolveBindings()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        Check(root is not null, "Source tree required for the interaction audit.");
        var vmm = Path.Combine(root!.FullName, "Wow", "Infrastructure", "Vmm");
        var offenders = Directory.EnumerateFiles(vmm, "*.cs")
            .Where(file => File.ReadAllText(file).Contains("\"INTERACTTARGET\"", StringComparison.Ordinal))
            .Select(Path.GetFileName).ToArray();
        Check(offenders.Length == 0, "固定 F 无需查找交互键绑定：" + string.Join(", ", offenders));
    }

    internal static void CollectorsDoNotOwnBusinessDecisions()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "WOWwow.sln"))) root = root.Parent;
        Check(root is not null, "Source tree required for the snapshot boundary audit.");
        var prohibited = new Dictionary<string, string[]>
        {
            ["Wow/Infrastructure/Vmm/WowSkillSnapshotProvider.Equipment.cs"] = [".WithDurability("],
            ["Wow/Infrastructure/Vmm/DmaSkillWorker.cs"] = ["var reconcile = true;"],
            ["Wow/Infrastructure/Vmm/WowSkillReader.Care.cs"] = ["Relative(layout.ActionSlots, ActionBytes)", "input is null ? _careActions"],
            ["Wow/Infrastructure/Vmm/WowSkillReader.Status.cs"] = ["Relative(layout.ActionSlots, ActionBytes)"],
            ["Wow/Infrastructure/Vmm/WowSkillSnapshotProvider.cs"] = ["var radarPosition = value switch", "if (value is HuntWorld publishedWorld)"],
            ["Wow/Infrastructure/Vmm/WowSkillReader.cs"] = ["foreach (var id in _configured)", "_cooldownCategories[", "HunterCombatDistance.AllowsInput", ".Blocks(now,", "SummonLimitReached", "PlayerOutOfCombat"],
            ["Wow/Infrastructure/Vmm/DmaHuntSession.NaturalTracking.cs"] = ["SkillObservation<", "ReadUncached(", "WowSkillReader", "ObserveSelectionTracking("],
            ["Wow.Runtime/Application/Input/FeedbackMouseMover.Tracking.cs"] = ["Wow.Infrastructure", "SkillObservation<", "ReadUncached("],
            ["Wow/Application/Skills/SkillRotation.Rogue.cs"] = ["Wow.Infrastructure", "CombatActionReadings", "SkillObservation<", "ReadRogue(", "ReadUncached("],
            ["Wow/Core/Skills/RoguePlanner.cs"] = ["Wow.Infrastructure", "CombatActionReadings", "SkillObservation<", "ReadRogue(", "ReadUncached("],
            ["Wow/Application/Skills/SkillRotation.cs"] = ["CombatActionReadings", "CombatSpellReadings", "WowSpellRange", "SkillObservation<", "HawkSummonReadings", "ReadHawkSummons("],
            ["Wow/Application/Hunting/HuntController.cs"] = ["ReadHunterRange(", "HotkeyInRange", "CombatSpellReadings", "MeleeStartReadings"],
            ["Wow/Application/Hunting/HuntController.RangedChase.cs"] = ["ReadHunterRange(", "HotkeyInRange", "CombatSpellReadings"],
            ["Wow/Application/Hunting/HuntController.Melee.cs"] = ["ReadHunterRange(", "HotkeyInRange", "MeleeStartReadings", "ReadAttackMode(", "AttackMissed", "CombatActionReadings", "CombatSpellReadings", "WowSpellRange", "SkillObservation<"],
            ["Wow/Infrastructure/Vmm/WowSkillUnits.cs"] = ["ConfirmDefenseLock(", "contest ||", "HuntPetCombat.Priority(", "PetMinimumLevel"],
            ["Wow/Infrastructure/Vmm/WowSkillUnits.Pets.cs"] = ["_defenseLock"],
            ["Wow/Infrastructure/Vmm/WowSkillUnits.Hawks.cs"] = ["SummonLimitReached", "PlayerOutOfCombat"],
            ["Wow/Infrastructure/Vmm/WowSkillUnits.Inventory.cs"] = ["CanEquipFromInventory("],
            ["Wow/Infrastructure/Vmm/WowSkillUnits.SpiritHealer.cs"] = ["FindNearest("],
            ["Wow/Infrastructure/Vmm/WowSkillReader.Status.cs"] = [".Allows(inCombat)", ".MatchBound(", ".Blocks(now,"],
            ["Wow/Infrastructure/Vmm/WowSkillReader.Care.cs"] = ["IsCareOnCooldown("],
            ["Wow/Infrastructure/Vmm/WowRecoveryUi.Exit.cs"] = ["GameExitAction."],
            ["Wow/Infrastructure/Vmm/WowRecoveryUi.Login.cs"] = ["LoginAction.", "GameAutoLogin.Matches("],
            ["Wow/Desktop/Accounts/NavigationRadarForm.Live.cs"] = ["LivePositionExpiry"],
            ["Wow/Application/Hunting/HuntController.Free.cs"] = ["UnverifiedIds", "VerifiedUnits", "CarriedUnits", "SkillObservation<", "candidate_fields_unverified"],
            ["Wow/Core/Hunting/HuntReviveArea.cs"] = ["RevivalCoverageComplete", "UnverifiedIds"]
        };
        var violations = prohibited.SelectMany(pair =>
        {
            var source = File.ReadAllText(Path.Combine(root!.FullName, pair.Key));
            return pair.Value.Where(token => source.Contains(token, StringComparison.Ordinal))
                .Select(token => $"{pair.Key}: {token}");
        }).ToArray();
        Check(violations.Length == 0, string.Join(Environment.NewLine, violations));
    }

    internal static async Task SpiritHealerSelectionUsesPublishedCandidatesAsync()
    {
        var near = new HuntSpiritHealer(Scope, Guid.NewGuid(), 6491, "Near", new(2, 0, 0));
        var far = new HuntSpiritHealer(Scope, Guid.NewGuid(), 6492, "Far", new(9, 0, 0));
        var candidates = new SpiritHealerReadings(default, Guid.Empty, Guid.Empty, [far, near]);
        var reader = new FakeReader { HealerCandidates = candidates };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        Check((await provider.TryReadSpiritHealerAsync(Scope, stop.Token))?.Healer == near,
            "The nearest published healer is the fallback when neither a soft nor a selected target matches.");
        reader.HealerCandidates = candidates with { SoftTarget = far.Id, Selected = near.Id };
        Check((await provider.TryReadSpiritHealerAsync(Scope, stop.Token))?.Healer == far with { IsInteractionTarget = true },
            "The published soft target takes priority for interaction.");
        reader.Fail = true;
        reader.HealerCandidates = candidates;
        Check((await provider.TryReadSpiritHealerAsync(Scope, stop.Token))?.Healer == far with { IsInteractionTarget = true },
            "A failed scan cannot replace the published choice.");
    }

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

    internal static async Task OffMeshDefenseTabVerifiesAttackerAndRangeAsync()
    {
        var attacker = FreeMonster("脱离网格后的防守目标", 15, 8) with { Target = Scope.Player };
        var reader = new FakeReader { Monsters = new(new(Scope, [attacker]), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var world = await provider.ReadWorldAsync(default);
        var sent = 0;
        Check(await TrySelect() && sent == 1, "Provider 确认范围内的防守目标后发键。");

        reader.Monsters = reader.Monsters with { Complete = false, UnobservedMonsterTargets = ImmutableHashSet.Create(attacker.Id) };
        Check(!await TrySelect() && sent == 1, "这次未核实攻击关系时保留已发布怪物并拦截 Tab。");

        reader.Monsters = new(new(Scope, [attacker with { Target = Guid.NewGuid() }]), true);
        Check(!await TrySelect() && sent == 1, "确认怪已改打别的目标时拦截 Tab。");

        reader.Monsters = new(new(Scope, [attacker with { Position = new(46, 0, 0) }]), true);
        Check(!await TrySelect() && sent == 1, "确认怪已离开锁怪范围时拦截 Tab。");

        Task<bool> TrySelect() => provider.TryHuntInputAsync(world, (_, _) =>
        {
            sent++;
            return Task.FromResult(true);
        }, default, action: HuntInput.SelectEnemy, selection: attacker.Id, selectionReach: 45, requireAttacker: true);
    }

    internal static async Task RadarUnitPublicationAsync()
    {
        Check(WowMonsterFactionTable.AreEnemies(3, 5) == true && WowMonsterFactionTable.AreEnemies(5, 3) == true &&
            WowMonsterFactionTable.AreEnemies(3, 3) == false && WowMonsterFactionTable.AreEnemies(0, 5) is null &&
            WowMonsterFactionTable.AreEnemies(7, 3) is null, "只标出明确的敌我阵营。");
        var ally = new RadarPlayer(Guid.NewGuid(), Start, false, 8);
        var world = FrameWorld();
        var unit = FreeMonster("wolf", 5, 12, aggressive: true);
        var scans = 0;
        var idle = new FakeReader
        {
            World = world,
            MonsterRead = () =>
            {
                scans++;
                return new(new(Scope, [unit]), true) { RadarPlayers = [ally] };
            }
        };
        using (var stream = new WowSkillSnapshotProvider(idle, NoOpAppLogger.Instance))
        {
            var initial = stream.CaptureIdleRadar(default);
            var next = stream.CaptureIdleRadar(default);
            Check(scans == 1 && initial?.RadarUnits?.Monsters.Length == 1 &&
                initial.RadarUnits == next?.RadarUnits && idle.PositionReads == 2,
                "空闲雷达更新坐标时复用最近一轮怪物，不按坐标帧率扫描。");
        }
        var enemy = new RadarPlayer(Guid.NewGuid(), Start, true, 4);
        var markers = new[] { ally, enemy };
        var moved = ally with { Position = Start with { X = Start.X + 2 } };
        var partial = WowSkillSnapshotProvider.MergeRadarPlayers(markers, [moved with { ClassId = null }], [enemy.Id]);
        Check(partial.SequenceEqual([moved, enemy]), "按玩家身份保留职业和短读标记，更新已核验的位置。");
        Check(WowSkillSnapshotProvider.MergeRadarPlayers(markers, null, null).SequenceEqual(markers) &&
            WowSkillSnapshotProvider.MergeRadarPlayers(markers, [], []).Length == 0, "玩家表短读保留，完整空表清除。");
        var reader = new FakeReader { World = world, Monsters = new(new(Scope, [unit]), true) { RadarPlayers = markers } };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = deadline.Token;
        await provider.ReadWorldAsync(token);
        await provider.TryReadRadarPositionAsync(token);
        var survey = await provider.ReadHuntMonstersAsync(token);
        markers[0] = ally with { ClassId = 1 };
        var frame = await provider.TryReadRadarPositionAsync(token);
        Check(frame?.RadarUnits?.Players[0] == ally, "采集缓冲区复用不能改变正式雷达快照");
        Check(frame?.RadarUnits is { Monsters: [{ Aggressive: true }], Players.Length: 2 } &&
            survey.Units.Count == 1 && survey.Contacts.Count == 0, "玩家标记仅在雷达发布。");
        var copy = System.Text.Json.JsonSerializer.Deserialize<RoutePosition>(System.Text.Json.JsonSerializer.Serialize(frame));
        Check(copy?.RadarUnits?.Monsters[0] == unit && copy.RadarUnits.Players[0] == ally && copy.RadarUnits.Players[1] == markers[1], "后台传输保留标记。");
        Check((await provider.ReadPositionAsync(token)).RadarUnits is null, "普通坐标不携带雷达数据。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        reader.World = world with { Session = reader.Scope, Position = world.Position with { CapturedAt = DateTimeOffset.UtcNow } };
        await provider.ReadWorldAsync(token);
        Check((await provider.TryReadRadarPositionAsync(token))?.RadarUnits is null, "换角色立即移除上个角色的标记。");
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
            Check(await provider.TryReadRadarPositionAsync(token) == reader.World.Position && reader.PositionReads == 0,
                "保留同会话最后发布的位置，雷达不排队抢 DMA。");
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

    internal static async Task RadarPublishesOnlyActiveNavigationRouteAsync()
    {
        var position = Position(Start) with { CapturedAt = DateTimeOffset.UtcNow };
        var world = FrameWorld() with { Position = position };
        var reader = new FakeReader { World = world, Pose = new(new(Scope, new(position, new(0, 10, Now), false)), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var input = new RecordingInput();
        var movement = new DmaHuntSession(provider, input, input);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var walk = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shouldReplan = 0;
        var firstGoal = new HuntRoutePoint(60, 0, 0);
        var nextGoal = new HuntRoutePoint(70, 0, 0);
        var request = new CoordinateRoute(position.MapId, Start, [firstGoal], 60).ToWalkRequest() with
        {
            RefreshRoute = (current, _, _) => Interlocked.Exchange(ref shouldReplan, 0) == 1
                ? new(current.MapId, current.Point, [new(20, 0, 0), nextGoal], 70) : null,
            WaypointChanged = (points, _) =>
            {
                if (points[^1] == firstGoal) firstReady.TrySetResult();
                if (points[^1] == nextGoal) secondReady.TrySetResult();
            }
        };
        var moving = movement.MoveAsync(world, request, (_, _) => Task.FromResult(true), walk.Token);
        try
        {
            await firstReady.Task.WaitAsync(deadline.Token);
            var first = await ReadRouteAsync();
            Check(first is { } route && route.Waypoints.SequenceEqual([firstGoal]),
                "后台雷达回复应附上正在执行的第一个导航路线。");
            var initialRouteId = first!.Id;
            Interlocked.Exchange(ref shouldReplan, 1);
            await secondReady.Task.WaitAsync(deadline.Token);
            var replaced = await ReadRouteAsync();
            Check(replaced is { } replacement && replacement.Id != initialRouteId &&
                replacement.Waypoints.SequenceEqual([new(20, 0, 0), nextGoal]),
                "实际移动重算时立即替换路线，且原有航点回调仍收到通知。");
            Check((await provider.ReadPositionAsync(deadline.Token)).ActiveRoute is null,
                "普通位置读取只返回角色位置。");
            await provider.ResetGameSessionAsync(deadline.Token);
            Check(await ReadRouteAsync() is null, "会话重置不能把上一份路线附到后来发布的位置。");
        }
        finally
        {
            await walk.CancelAsync();
            try { await moving; }
            catch (OperationCanceledException) when (walk.IsCancellationRequested) { }
        }
        Check(await ReadRouteAsync() is null, "停止移动后雷达不保留旧路线。");

        async Task<RadarActiveRoute?> ReadRouteAsync() => (await provider.TryReadRadarPositionAsync(deadline.Token))?.ActiveRoute;
    }

    internal static void RepeatedDeathStops()
    {
        var clock = new Clock();
        var actor = new SkillGameSession(1, 2, 3, Guid.NewGuid());
        var stops = 0;
        var deaths = new HuntDeathCounter(clock) { Changed = state => { if (state.Stopped) stops++; } };
        deaths.Observe(actor, HuntLife.Dead);
        deaths.Observe(actor, HuntLife.Alive);
        deaths.Observe(actor, HuntLife.Dead);
        deaths.Observe(actor with { Map = 2 }, HuntLife.Ghost);
        clock.Advance(1800001);
        deaths.Observe(actor, HuntLife.Alive);
        deaths.Observe(actor, HuntLife.Dead);
        Check(stops == 0 && deaths.Count == 2, "超出半小时的两次死亡不停止。");
        clock.Advance(1800000);
        deaths.Observe(actor, HuntLife.Alive);
        deaths.Observe(actor, HuntLife.Ghost);
        deaths.Observe(actor, HuntLife.Dead);
        Check(stops == 1 && deaths.Count == 3, "滚动窗口含恰好半小时，鬼魂重复发布只停一次。");

        var custom = new HuntDeathCounter(clock) { Rule = new() { Minutes = 10, Count = 3 } };
        void Die()
        {
            custom.Observe(actor, HuntLife.Alive);
            custom.Observe(actor, HuntLife.Dead);
        }
        Die();
        clock.Advance(360000);
        Die();
        clock.Advance(360000);
        Die();
        Check(!custom.Stopped, "相邻间隔小于十分钟，但三次死亡不在同一个十分钟窗口。");
        clock.Advance(240000);
        Die();
        Check(custom.Stopped, "最近十分钟内第三次死亡触发停挂，含窗口边界。");
        custom = new(clock) { Rule = new() { Enabled = false, Count = 1 } };
        Die();
        Die();
        Check(!custom.Stopped && custom.Count == 2, "关闭死亡保护仍统计死亡次数。");
        custom.Rule = new() { Count = 1 };
        Die();
        Check(custom.Stopped, "一次阈值在首次死亡时停挂。");

        var prior = new DeathWindow(actor.Player, clock.GetUtcNow(), false);
        foreach (var player in new[] { Guid.NewGuid(), actor.Player })
        {
            var restored = new HuntDeathCounter(clock, prior);
            var next = actor with { ProcessId = 5, Player = player };
            restored.Observe(next, HuntLife.Alive);
            restored.Observe(next, HuntLife.Dead);
            Check(restored.Stopped == (player == actor.Player), "恢复时仅同角色延续死亡记录。");
        }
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
        var world = FrameWorld() with { Life = HuntLife.Dead, PetKeys = default };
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

    internal static async Task SelectionInputDiagnosticsAsync()
    {
        var directory = Directory.CreateTempSubdirectory("wow-select-input-log-");
        try
        {
            using var logger = new FileAppLogger(directory.FullName);
            var reader = new FakeReader();
            var input = new RecordingInput();
            using var provider = new WowSkillSnapshotProvider(reader, logger, input);
            var game = new DmaHuntSession(provider, input, input, logger: logger);
            var first = await game.ReadWorldAsync(default);
            var absent = Guid.NewGuid();
            for (var attempt = 0; attempt < 3; attempt++)
                Check(!await game.TryInputAsync(first, HuntInput.SelectEnemy, default, candidate: absent),
                    "缺少候选须在发键前停止。");

            reader.World = first with { Target = new(Guid.NewGuid(), 100, true, false) };
            Check(!await game.TryInputAsync(first, HuntInput.SelectEnemy, default) && input.Keys.Count == 0,
                "当前锁定目标已经改变时拦截旧请求。");

            reader.World = first;
            input.FailKeyPress = true;
            Check(!await game.TryInputAsync(first, HuntInput.SelectEnemy, default), "键鼠盒失败保持原有返回语义。");
            input.FailKeyPress = false;
            Check(await game.TryInputAsync(first, HuntInput.SelectEnemy, default) && input.Keys.SequenceEqual(["Tab", "Tab"]),
                "只在两次放行时调用键鼠，并在成功回执后返回成功。");

            var entries = File.ReadLines(Path.Combine(directory.FullName, "latest.log")).Select(FileLogCodec.Parse)
                .Where(entry => entry.EventName == "hunt.select.input").ToArray();
            Check(entries.Any(entry => Field(entry, "stage") == "preflight" && Field(entry, "reason") == "candidate_missing" &&
                    Field(entry, "targetId") == absent.ToString()) &&
                entries.Count(entry => Field(entry, "reason") == "candidate_missing") == 2 &&
                entries.Any(entry => Field(entry, "reason") == "candidate_missing" && Field(entry, "suppressedCount") == "2") &&
                entries.Any(entry => Field(entry, "stage") == "preflight" && Field(entry, "reason") == "selected_target_changed"),
                "R1 应区分发键前的原因，并汇总重复拦截。");
            Check(entries.Where(entry => Field(entry, "stage") == "keyboard").Select(entry => Field(entry, "result"))
                .SequenceEqual(["failed", "acknowledged"]) &&
                entries.Any(entry => Field(entry, "result") == "failed" && Field(entry, "key") == "Tab" &&
                    Field(entry, "error") == "Simulated lost key acknowledgement."),
                "R1 应保留实际调用后收到的错误，并单独记录恢复后的回执。");
        }
        finally { directory.Delete(recursive: true); }

        static string? Field(FileLogEntry entry, string name) => entry.Fields.GetValueOrDefault(name)?.ToString();
    }
}
