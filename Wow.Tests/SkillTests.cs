using System.Collections.Immutable;
using System.Text.Json;
using Wow.Application.Skills;
using Wow.Core.Accounts;
using Wow.Core.Common;
using Wow.Core.Diagnostics;
using Wow.Core.Input;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Vmm;
using Wow.Infrastructure.Diagnostics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class SkillTests
{
    private static readonly SkillGameSession Game = new(42, 0x140000000, 0x110000, Guid.NewGuid());
    private static readonly Guid Monster = Guid.NewGuid();
    private static readonly ConfiguredSkill ArcaneShot = new(3044, "奥术射击");
    private static readonly ConfiguredSkill Sting = new(1978, "毒蛇钉刺");
    private static readonly ConfiguredSkill ConcussiveShot = new(5116, "震荡射击");

    internal static void CatalogAndRules()
    {
        var old = JsonSerializer.Deserialize<AccountAutomationSettings>("{}")!;
        Check(!old.Skills.HasWork);
        var raw = new AccountSkillSettings
        {
            Enabled = true, OpeningEnabled = true, ReleaseAllOpening = true,
            Opening = [Sting, Sting with { Name = "duplicate" }, new(0, "invalid")], Priority = [ArcaneShot, ConcussiveShot]
        };
        var reloaded = JsonSerializer.Deserialize<AccountAutomationSettings>(JsonSerializer.Serialize(old with { Skills = raw }))!.Normalize();
        Check(reloaded.Skills.Priority.SequenceEqual([ArcaneShot, ConcussiveShot]) && reloaded.Skills.Opening.SequenceEqual([Sting]));
        Check(reloaded.Skills.HasWork && reloaded.Skills.ReleaseAllOpening);

        var catalog = new SkillCatalog(2, [new(3044, "奥术射击", false), new(14281, "奥术射击", false),
            new(1978, "毒蛇钉刺", false), new(7371, "冲锋", true)],
            [new(14, false, SkillBarActionKind.Spell, 14281, ["D2"]),
                new(4, true, SkillBarActionKind.PetSpell, 7371, ["Ctrl+D4"])]);
        var refreshed = AccountSettingsForm.RefreshConfigured([ArcaneShot, Sting], catalog);
        Check(refreshed.SequenceEqual([new(14281, "奥术射击"), Sting]));
        var duplicate = catalog with { Slots = catalog.Slots.Add(new(15, false, SkillBarActionKind.Spell, 3044, ["D3"])) };
        Check(AccountSettingsForm.RefreshConfigured([ArcaneShot], duplicate).Single() == ArcaneShot);
    }

    internal static async Task WorkerStartupUsesConfiguredSkillsAsync()
    {
        var higherSting = Sting with { SpellId = 13551 };
        var otherSting = Sting with { SpellId = 13550 };
        var higherArcane = ArcaneShot with { SpellId = 14282 };
        var aimed = new ConfiguredSkill(19434, "瞄准射击");
        var raptor = new ConfiguredSkill(2973, "猛禽一击");
        var higherRaptor = raptor with { SpellId = 14261 };
        var saved = new AccountAutomationSettings
        {
            AutoHuntEnabled = true, HunterEnabled = true,
            Skills = new()
            {
                Enabled = true, OpeningEnabled = true, ReleaseAllOpening = true,
                Opening = [Sting], Priority = [ArcaneShot, aimed], Melee = [raptor]
            }
        };
        var learned = new[] { Sting, higherSting, otherSting, ArcaneShot, higherArcane, aimed, raptor, higherRaptor, ConcussiveShot }
            .Select(skill => new LearnedSkill(skill.SpellId, skill.Name, false)).ToImmutableArray();

        await Run([Slot(3, Sting, "D3"), Slot(2, ArcaneShot, "D2"), Slot(4, raptor, "D4")],
            Sting, ArcaneShot, raptor, Sting, "新版已学但未拖到动作栏时仍放配置的旧版");
        await Run([Slot(3, higherSting, "D3"), Slot(2, higherArcane, "D2"), Slot(4, higherRaptor, "D4")],
            higherSting, higherArcane, higherRaptor, higherSting, "唯一有键位的新版在栏时应放新版起手");
        await Run([Slot(3, higherSting, "D3"), Slot(8, Sting, "D8")],
            Sting, ArcaneShot, raptor, Sting, "新旧都在栏时以已配置 ID 为先");
        await Run([Slot(7, higherSting), Slot(8, Sting), Slot(3, ConcussiveShot, "D3")],
            Sting, ArcaneShot, raptor, aimed, "没有验证键位时保留配置，继续释放已配置的其他技能");
        await Run([Slot(3, higherSting, "D3"), Slot(4, otherSting, "D4")],
            Sting, ArcaneShot, raptor, aimed, "同名新版有多个已绑定的 ID 时不猜等级");
        await Run([Slot(3, higherSting, "D3"), Slot(4, higherSting, "D4")],
            higherSting, ArcaneShot, raptor, higherSting, "同一个新版放在两个键位仍是唯一匹配");
        await Run([Slot(3, higherSting, "D3") with { PetBar = true, Kind = SkillBarActionKind.PetSpell }],
            Sting, ArcaneShot, raptor, aimed, "宠物动作不能替换角色技能");

        Check(saved.Skills.Opening.SequenceEqual([Sting]) && saved.Skills.Priority.SequenceEqual([ArcaneShot, aimed]) &&
            saved.Skills.Melee.SequenceEqual([raptor]), "启动过程中保留账号保存的技能配置");

        async Task Run(SkillBarEntry[] slots, ConfiguredSkill opening, ConfiguredSkill ranged, ConfiguredSkill melee,
            ConfiguredSkill firstCast, string expected)
        {
            var catalog = new SkillCatalog(1, learned, [.. slots, Slot(1, ConcussiveShot, "D1"), Slot(6, aimed, "D6")]);
            var reader = new FakeReader { Catalog = new(catalog, true) };
            var logger = new InMemoryAppLogger();
            using var provider = new WowSkillSnapshotProvider(reader, logger);
            var effective = await StartupSkillConfiguration.ResolveAsync(saved, provider.ReadStartupCatalogAsync, logger, default);
            var keys = catalog.Slots.Where(slot => !slot.PetBar && !slot.Keys.IsEmpty).GroupBy(slot => slot.Id)
                .ToImmutableDictionary(group => group.Key, group => (string?)group.First().Keys[0]);
            var session = new FakeSession(Frame(100) with { Keys = keys });
            await new SkillRotation(effective.Skills, session, NoOpAppLogger.Instance).TickAsync(default);
            Check(session.Sent.SequenceEqual([firstCast.SpellId]), expected);
            Check(effective.Skills.Opening.SequenceEqual([opening]) && effective.Skills.Priority.SequenceEqual([ranged, aimed]) &&
                effective.Skills.Melee.SequenceEqual([melee]) && effective.Skills is { Enabled: true, OpeningEnabled: true, ReleaseAllOpening: true },
                "启动匹配保留开关和三个技能列表的内容顺序");
            if (firstCast == aimed)
                Check(logger.Entries.Any(entry => entry.EventName == "skill.startup.binding_missing" &&
                    Equals(entry.Fields.GetValueOrDefault("spellId"), Sting.SpellId)), "起手无法匹配时记录技能 ID 和原因");
        }

        static SkillBarEntry Slot(int number, ConfiguredSkill skill, string? key = null) =>
            new(number, false, SkillBarActionKind.Spell, skill.SpellId, key is null ? [] : [key]);
    }

    internal static async Task WorkerStartupWaitsForConfirmedCatalogAsync()
    {
        var catalog = new SkillCatalog(1, [new(13551, Sting.Name, false)], [new(3, false, SkillBarActionKind.Spell, 13551, ["D3"])]);
        var reads = 0;
        var reader = new FakeReader { CatalogRead = () => new(catalog, ++reads == 2) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var confirmed = await provider.ReadStartupCatalogAsync(deadline.Token);
        Check(confirmed.Session == Game && reads == 2, "启动只能用当前会话的完整技能栏确定是否换等级");
    }

    internal static async Task WorkerStartupKeepsOneConfirmedCatalogPerSessionAsync()
    {
        var catalog = new SkillCatalog(1, [new(20900, "瞄准射击", false)], [new(6, false, SkillBarActionKind.Spell, 20900, ["D6"])]);
        var alternate = catalog with { Slots = [catalog.Slots[0] with { Keys = ["Shift+F7"] }] };
        var reads = 0;
        var reader = new FakeReader { CatalogRead = () => new(++reads == 1 ? catalog : alternate, true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var first = await provider.ReadStartupCatalogAsync(default);
        var sameSession = await provider.ReadStartupCatalogAsync(default);
        Check(first == sameSession && reads == 1 && sameSession.Slots[0].Keys.SequenceEqual(["D6"]),
            "同会话只采集一次已确认的启动绑定。");

        reader.Scope = Game with { Player = Guid.NewGuid() };
        var newSession = await provider.ReadStartupCatalogAsync(default);
        Check(newSession.Session == reader.Scope && reads == 2 && newSession.Slots[0].Keys.SequenceEqual(["Shift+F7"]),
            "换角色后使用新会话的实际键位。");
    }

    internal static async Task CombatUsesConfirmedStartupBindingsAsync()
    {
        const uint aimed = 20900;
        var unbound = ArcaneShot.SpellId;
        var source = new StartupBindingReader(aimed, unbound);
        var input = new RecordingKeyboard();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);
        var catalog = new SkillCatalog(1, [], [new(6, false, SkillBarActionKind.Spell, aimed, ["D6"]),
            new(2, false, SkillBarActionKind.Spell, unbound, [])]);
        source.CatalogRead = () => new(catalog, true);

        await provider.ReadStartupCatalogAsync(default);
        var ready = await provider.ReadAsync(default);
        Check(ready.ReadyKey(aimed) == "D6" && ready.RangedUnavailableReason(unbound) == SkillReadiness.NoBinding);
        Check(await provider.TryCastAsync(ready, unbound, default) is null && input.Keys.Count == 0);

        var clock = new TestClock();
        var rotation = new SkillRotation(new AccountSkillSettings { Enabled = true, Priority = [ArcaneShot, new(aimed, "瞄准射击")] },
            provider, NoOpAppLogger.Instance, clock);
        await rotation.TickAsync(default);
        clock.Advance(500);
        await rotation.TickAsync(default);
        Check(input.Keys.SequenceEqual(["D6", "D6"]), "第一次出手和未确认后的重试都使用启动键位。");

        source.Target = Guid.NewGuid();
        Check(await provider.TryCastAsync(ready, aimed, default) is null);
        ready = await provider.ReadAsync(default);
        source.Resources[5] = 1;
        await CheckBlocked(SkillReadiness.InsufficientResources);
        source.Resources[5] = 0;
        source.Requirements[5] = 0;
        await CheckBlocked(SkillReadiness.ActionRequirements);
        source.Requirements[5] = 1;
        source.Distance = 40;
        await CheckBlocked(SkillReadiness.OutsideSkillRange);
        source.Distance = 30;
        source.Cooldown = new SkillCooldown(aimed, 100, 6000, 0, 0, 0, 0, 0, 0);
        await CheckBlocked(SkillReadiness.Cooldown);
        source.Cooldown = null;
        source.Special = true;
        await CheckBlocked(SkillReadiness.SpecialActionBar);
        source.Special = false;
        source.Page = 2;
        await CheckBlocked(SkillReadiness.ActionBarPageChanged);
        source.Page = 1;
        Check(await provider.TryCastAsync(ready, aimed, default) is not null && input.Keys.SequenceEqual(["D6", "D6", "D6"]));
        Check(source.CatalogReads == 1, "换目标、轮询、预检、重试和动作页恢复均不重读已确认的目录。");

        source.Scope = Game with { Player = Guid.NewGuid() };
        source.CatalogRead = () => new(catalog with { Slots = catalog.Slots.SetItem(0, catalog.Slots[0] with { Keys = ["Shift+F7"] }) }, true);
        Check(await provider.TryCastAsync(ready, aimed, default) is null && input.Keys.Count == 3 && source.CatalogReads == 1);
        var next = await provider.ReadAsync(default);
        Check(next.Session == source.Scope && await provider.TryCastAsync(next, aimed, default) is not null &&
            input.Keys.Last() == "Shift+F7" && source.CatalogReads == 2);

        async Task CheckBlocked(SkillReadiness reason)
        {
            Check(await provider.TryCastAsync(ready, aimed, default) is null && input.Keys.Count == 2);
            var current = await provider.ReadAsync(default);
            Check(current.RangedUnavailableReason(aimed) == reason, $"当前条件应限制出手 · {reason}");
        }
    }

    internal static async Task StartupCatalogDiagnosticsAsync()
    {
        var folder = Directory.CreateTempSubdirectory("wow-startup-");
        try
        {
            var source = new StartupBindingReader(1757, 6760);
            var catalog = new SkillCatalog(1, [], [new(1, false, SkillBarActionKind.Spell, 1757, ["D1"]),
                new(2, false, SkillBarActionKind.Spell, 6760, [])]);
            using (var log = new FileAppLogger(folder.FullName))
            using (var provider = new WowSkillSnapshotProvider(source, log))
            {
                source.CatalogRead = () => new(catalog, false)
                    { PlayerBookComplete = false, Issue = "bad book row", UnobservedSkillKeys = [(2, false)] };
                using var stop = new CancellationTokenSource(300);
                await Cancelled(() => provider.ReadStartupCatalogAsync(stop.Token));
                source.CatalogRead = () => new(catalog, true);
                using var deadline = new CancellationTokenSource(2000);
                await provider.ReadStartupCatalogAsync(deadline.Token);
            }
            var rows = File.ReadLines(Path.Combine(folder.FullName, "latest.log"))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(FileLogCodec.Decode(line))).ToArray();
            var issue = rows.Single(row => row.GetProperty("EventName").GetString() == "skill.snapshot.read")
                .GetProperty("Fields");
            Check(issue.GetProperty("readStage").GetString() == "startup_book" &&
                issue.GetProperty("reason").GetString() == "bad book row" &&
                issue.GetProperty("incompleteKeySlots").GetString() == "2" &&
                issue.GetProperty("boundSpellIds").GetString() == "1757" &&
                rows.Any(row => row.GetProperty("EventName").GetString() == "skill.startup.catalog_ready" &&
                    row.GetProperty("Fields").GetProperty("recovered").GetBoolean()) &&
                rows.Any(row => row.GetProperty("EventName").GetString() == "skill.snapshot.wait_cancelled" &&
                    row.GetProperty("Fields").GetProperty("lastReason").GetString() == "bad book row"),
                "启动诊断应保留技能书异常、键位核验不完整的格子、已绑定技能及恢复记录");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task StartupBindingsRecoverFromPartialReadsAsync()
    {
        const uint aimed = 20900;
        var arcane = ArcaneShot.SpellId;
        var source = new StartupBindingReader(aimed, arcane);
        var input = new RecordingKeyboard();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);
        var catalog = new SkillCatalog(1, [], [new(6, false, SkillBarActionKind.Spell, aimed, []),
            new(2, false, SkillBarActionKind.Spell, arcane, ["D2"])]);
        source.CatalogRead = () => new(catalog, false) { UnobservedSkillKeys = [(6, false)], PlayerBookComplete = false };
        var incomplete = await provider.ReadAsync(default);
        Check(incomplete.RangedUnavailableReason(aimed) == SkillReadiness.ReadIncomplete && incomplete.ReadyKey(arcane) == "D2");
        Check(await provider.TryCastAsync(incomplete, aimed, default) is null && input.Keys.Count == 0 && source.CatalogReads == 1);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Cancelled(() => provider.ReadStartupCatalogAsync(stop.Token));

        source.CatalogRead = () => new(catalog with
        {
            Slots = [catalog.Slots[0] with { Keys = ["D6"] }, catalog.Slots[1] with { Keys = [] }]
        }, false) { UnobservedSkillKeys = [(2, false)], PlayerBookComplete = false };
        await Task.Delay(1000);
        var recovered = await provider.ReadAsync(default);
        Check(recovered.ReadyKey(aimed) == "D6" && recovered.ReadyKey(arcane) == "D2");
        Check(await provider.TryCastAsync(recovered, aimed, default) is not null && input.Keys.SequenceEqual(["D6"]));
        var scans = source.CatalogReads;
        await provider.ReadAsync(default);
        Check(source.CatalogReads == scans, "已核对键位不受其余技能簿短读影响。");
    }

    internal static async Task StartupPublishesConfirmedKeysBeforeFullCatalogAsync()
    {
        const uint aimed = 20900;
        const uint otherAimed = 20901;
        var arcane = ArcaneShot.SpellId;
        var source = new StartupBindingReader(aimed, arcane);
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, log);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var catalog = new SkillCatalog(1, [new(aimed, "瞄准射击", false), new(arcane, ArcaneShot.Name, false), new(otherAimed, "瞄准射击", false)],
            [new(6, false, SkillBarActionKind.Spell, aimed, []), new(2, false, SkillBarActionKind.Spell, arcane, ["D2"]),
                new(7, false, SkillBarActionKind.Spell, otherAimed, ["D7"])]);
        source.CatalogRead = () => new(catalog, false)
        {
            UnobservedSkillKeys = [(6, false)],
            StartupKeyFailure = new WowDmaShortReadException("short", 0x12345, 8, 0, 0)
        };

        var published = await provider.ReadStartupCatalogAsync(deadline.Token);
        Check(log.Entries.Any(e => e.EventName == "skill.startup.catalog_ready" &&
            Equals(e.Fields["readAddress"], "0x12345")), "部分发布保留未确认键位的失败地址");
        Check(published.Session == source.Scope && published.Slots[0].Keys.IsEmpty &&
            published.Slots[1].Keys.SequenceEqual(["D2"]), "一个格的键位短读时，启动仍能读取已确认键位的技能目录。");
        var configuredAimed = new ConfiguredSkill(19434, "瞄准射击");
        var saved = new AccountAutomationSettings
        {
            Skills = new() { Enabled = true, Priority = [configuredAimed] }
        };
        SkillCatalog? trainingCatalog = null;
        var resolved = await StartupSkillConfiguration.ResolveAsync(saved, provider.ReadStartupCatalogAsync,
            NoOpAppLogger.Instance, deadline.Token, value => trainingCatalog = value);
        Check(trainingCatalog?.Session == source.Scope && trainingCatalog.Learned.Any(s => s.SpellId == aimed),
            "Hunter training uses the same published catalog as rank resolution.");
        Check(resolved.Skills.Priority.SequenceEqual([configuredAimed]), "一个同名等级的键位未核实时，不能用另一个等级替换。");

        source.CatalogRead = () => new(catalog with { Slots = catalog.Slots.SetItem(0, catalog.Slots[0] with { Keys = ["D6"] }) }, true);
        var recovered = await provider.ReadAsync(deadline.Token);
        Check(recovered.ReadyKey(aimed) == "D6" && recovered.ReadyKey(arcane) == "D2",
            "先发布的技能目录不能阻止继续确认其他已配置技能的键位。");
    }

    internal static async Task WorkerStartupMatchesRaptorWhenOtherBindingsAreIncompleteAsync()
    {
        var raptor = new ConfiguredSkill(2973, "猛禽一击");
        var higherRaptor = raptor with { SpellId = 14263 };
        var saved = new AccountAutomationSettings
        {
            AutoHuntEnabled = true, HunterEnabled = true,
            Skills = new() { Enabled = true, Melee = [raptor] }
        };
        var catalog = new SkillCatalog(1,
            [new(raptor.SpellId, raptor.Name, false), new(higherRaptor.SpellId, higherRaptor.Name, false),
                new(ArcaneShot.SpellId, ArcaneShot.Name, false)],
            [new(4, false, SkillBarActionKind.Spell, higherRaptor.SpellId, ["D4"]),
                new(2, false, SkillBarActionKind.Spell, ArcaneShot.SpellId, []),
                new(200, false, SkillBarActionKind.Spell, raptor.SpellId, [])]);
        var source = new StartupBindingReader(raptor.SpellId, higherRaptor.SpellId)
        {
            Melee = true, Distance = 2,
            CatalogRead = () => new(catalog, false) { UnobservedSkillKeys = [(2, false), (4, false)] }
        };
        var keyboard = new RecordingKeyboard();
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, keyboard);

        var effective = await StartupSkillConfiguration.ResolveAsync(saved, provider.ReadStartupCatalogAsync,
            NoOpAppLogger.Instance, default);
        Check(effective.Skills.Melee.SequenceEqual([higherRaptor]), "其他快捷键未读全时，启动仍应匹配已确认按键 4 的猛禽一击。");
        var combat = await provider.ReadAsync(default);
        await new SkillRotation(effective.Skills, provider, NoOpAppLogger.Instance).TickAsync(combat, default, melee: true);
        Check(keyboard.Keys.SequenceEqual(["D4"]), "近战轮转按下启动时核实的按键 4。");
    }

    internal static async Task WorkerStartupPreservesConfiguredEntriesAsync()
    {
        var newer = Sting with { SpellId = 13551 };
        var saved = new AccountAutomationSettings
        {
            Skills = new() { Enabled = true, OpeningEnabled = true, ReleaseAllOpening = true, Opening = [Sting, newer] }
        };
        var catalog = new SkillCatalog(1, [new(Sting.SpellId, Sting.Name, false), new(newer.SpellId, newer.Name, false)],
            [new(3, false, SkillBarActionKind.Spell, newer.SpellId, ["D3"])]);
        var reader = new FakeReader { Catalog = new(catalog, true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var effective = await StartupSkillConfiguration.ResolveAsync(saved, provider.ReadStartupCatalogAsync, NoOpAppLogger.Instance, default);
        Check(effective.Skills.Opening.SequenceEqual([Sting, newer]), "列表已配置新旧两个等级时保留原有条目和顺序");
    }

    internal static async Task WorkerStartupContinuesWithoutConfirmedCatalogAsync()
    {
        var saved = new AccountAutomationSettings { Skills = new() { Enabled = true, Priority = [ArcaneShot] } };
        var reader = new FakeReader { Catalog = new(new(1, [], []), false) { PlayerBookComplete = false } };
        var logger = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, logger);
        var effective = await StartupSkillConfiguration.ResolveAsync(saved, provider.ReadStartupCatalogAsync, logger, default);
        Check(ReferenceEquals(saved, effective) && logger.Entries.Any(entry => entry.EventName == "skill.startup.catalog_unavailable"),
            "当前技能栏持续无法确认时沿用已保存配置并记录原因");

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Cancelled(() => StartupSkillConfiguration.ResolveAsync(saved, provider.ReadStartupCatalogAsync, logger, stop.Token));
    }

    internal static void BindingsAndRange()
    {
        Check(WowActionBindings.ButtonCommands(2, 1, false).SequenceEqual(["ACTIONBUTTON2", "CLICK ActionButton2:LeftButton"]));
        Check(!WowActionBindings.ButtonCommands(2, 2, false).Any());
        Check(WowActionBindings.ButtonCommands(14, 2, false).First() == "ACTIONBUTTON2");
        Check(WowActionBindings.ButtonCommands(49, 1, false).First() == "MULTIACTIONBAR2BUTTON1");
        Check(WowActionBindings.ButtonCommands(4, 1, true).First() == "BONUSACTIONBUTTON4");
        Check(WowActionBindings.TryNormalize("2", out var number) && number == "D2");
        Check(WowActionBindings.TryNormalize("CTRL-0", out var chord) && chord == "Ctrl+D0");
        Check(!WowActionBindings.TryNormalize("SHIFT-CTRL-2", out _));
        Check(!WowActionBindings.TryNormalize("BUTTON2", out _));
        Check(WowActionBindings.Murmur("hello"u8) == 0xCBD8A7B341BD9B02UL);
        Check(WowActionBindings.Jenkins("ctrl-2"u8) == WowActionBindings.Jenkins("CTRL-2"u8));
        Check(WowSkillReader.DecodeAction(3044) == (SkillBarActionKind.Spell, 3044u));
        Check(WowSkillReader.DecodeAction(0x10000000C1001CCB) == (SkillBarActionKind.PetSpell, 7371u));
        Check(WowSkillReader.DecodeAction(0x8000000000000075) == (SkillBarActionKind.Item, 117u));
        Check(WowSkillSignatures.Matches([0x48, 0x8D, 0x05, 0x0], "48 8D 05 ??"));
        Check(!WowSkillSignatures.Matches([0x48, 0x8B, 0x05, 0x0], "48 8D 05 ??"));
        var range = new WowSpellRange(0, 30, 2);
        Check(!range.Contains(4, 3) && range.Contains(12, 3) && !range.Contains(31, 3));
        Check(range.ApproachRange(4, 3) is null && range.ApproachRange(12, 3) is null && range.ApproachRange(31, 3) == 30);
        var melee = new WowSpellRange(0, 5, 1);
        Check(melee.Contains(4, 1) && !melee.Contains(6, 1));
        Check(melee.ApproachRange(6, 1) == 5 && melee.ApproachRange(6, 6) is null &&
            melee.ApproachRange(9, 6) is > 7 and < 8);
    }

    private static WowSkillLayout TestSkillLayout(uint names) =>
        new WowSkillLayout(null!, Book: 0, ActionSlots: 0, MainPage: 0, PetSlots: 0, ActivePets: 0,
            BonusPage: 0, PageFlags: 0, KeyByCommand: 0, CommandByKey: 0, SpellNames: names, SelectedTarget: 0,
            History: 0, GameClock: 0, CastSpellOffset: 0, ChannelSpellOffset: 0, ActionRequirements: 0, ActionResources: 0,
            SpellMisc: 0, SpellRange: 0, MiscCache: 0, CacheDifficulty: 0, WorldDifficulty: 0,
            KeyCommandCount: 0, KeyCommandRows: 0, OverrideKeyCount: 0, OverrideKeyRows: 0, AlternateKeys: 0,
            AlternateKeyFlag1: 0, AlternateKeyFlag2: 0, AlternateKeyFlag3: 0);

    internal static void RangeReadScope()
    {
        const int module = 0x10000, cache = 0x11000, bucket = 0x11100, node = 0x11200, miscRow = 0x11300;
        const int misc = 0x12000, range = 0x13000, storage = 0x14000, columns = 0x15000;
        const int index = 0x16000, row = 0x17000, palettes = 0x18000;
        var layout = TestSkillLayout(0) with { SpellMisc = misc - module, SpellRange = range - module,
            MiscCache = 0x100, CacheDifficulty = 0x110 };
        var data = new byte[0x19000];
        void U64(int address, ulong value) => WriteUInt64LittleEndian(data.AsSpan(address), value);
        void U32(int address, uint value) => WriteUInt32LittleEndian(data.AsSpan(address), value);
        U64(module + 0x100, cache);
        U64(cache + 0x40, 1);
        U64(cache + 0x48, bucket);
        U64(bucket, node);
        U32(node + 8, 14283);
        U64(node + 16, miscRow);
        U64(misc + 0x160, 0x12800);
        U32(miscRow + 0x4C, 7);
        U64(range + 0x160, storage);
        U64(range + 0x10, columns);
        U64(range + 0x40, palettes);
        U64(storage + 8, row);
        U32(storage + 0x38, 16);
        U32(storage + 0x40, 7);
        U32(storage + 0x44, 8);
        U32(storage + 0x48, 2);
        U64(storage + 0xB0, index);
        U64(storage + 0xB8, 2);
        U32(index + 4, 1 | 1 << 16);
        data[row + 16 + 8] = 1 | 1 << 2 | 3 << 4;
        for (var field = 2; field <= 4; field++)
        {
            var column = columns + field * 24;
            U32(column + 8, field == 2 ? 1u : 4u);
            U32(column + 12, (uint)(field - 2) * 2);
            U32(column + 16, 2);
        }
        data[row + 8] = 2 | 1 << 2 | 3 << 4;
        U64(palettes + 0x18, 0x18100);
        U64(palettes + 0x20, 0x18200);
        WriteSingleLittleEndian(data.AsSpan(0x18108), 5);
        WriteSingleLittleEndian(data.AsSpan(0x18218), 35);
        var failIndex = false;
        var indexReads = new List<int>();
        var metadataReads = 0;
        var storageReads = 0;
        var rowReads = 0;
        var reader = new WowSkillRanges(new WowSkillMemory(module, layout, (address, size) =>
        {
            Check(address != miscRow + 0x48, "压缩技能详情字段不得读入下一行。");
            if (address == index)
            {
                indexReads.Add(size);
                if (failIndex) return [];
            }
            if (address == storage) storageReads++;
            if (address is range or (columns + 56) or (palettes + 24)) metadataReads++;
            if (address == row + 8)
            {
                Check(size <= 8, "射程字段不得越过当前记录尾部。");
                rowReads++;
            }
            return data.AsSpan((int)address, size).ToArray();
        }));
        var sample = new WowSkillRanges.Sample(0);
        Check(reader.Read(14283, sample) == new WowSpellRange(5, 35, 2), "射程压缩字段完整");
        U32(node + 8, 20900);
        Check(reader.Read(20900, sample) == new WowSpellRange(5, 35, 2), "同一采集内相同射程编号共享解码结果");
        U32(node + 8, 14283);
        Check(storageReads == 1 && rowReads == 1, "射程存储头和同一字节的三个字段各读一次");
        U32(miscRow + 0x4C, 8);
        U32(node + 8, 20901);
        Check(reader.Read(20901, sample) == new WowSpellRange(5, 35, 1), "同帧不同射程编号分别解码。");
        Check(indexReads.SequenceEqual([7]), "同帧射程索引页只读一次，跳过末项保留字节。");
        Check(storageReads == 1 && metadataReads == 3, "不同射程编号也只读一次表头、存储头、列布局和调色板指针。");
        var retry = new WowSkillRanges.Sample(0);
        failIndex = true;
        try
        {
            reader.Read(20901, retry);
            throw new InvalidOperationException("新采集不能继承旧索引页。");
        }
        catch (InvalidDataException) { }
        failIndex = false;
        Check(reader.Read(20901, retry) == new WowSpellRange(5, 35, 1) && indexReads.Count == 3,
            "射程索引短读不能缓存。");
        U32(node + 8, 14283);
        U32(miscRow + 0x4C, 7);
        U32(columns + 2 * 24 + 8, 3);
        U64(range + 0x28, 0x18300);
        U64(0x18300 + 2 * 24, 0x18400);
        data[0x18400 + 2 * 4] = 9;
        U32(columns + 3 * 24 + 12, 7);
        U32(columns + 4 * 24 + 12, 15);
        U32(row + 8, 2 | 1 << 7 | 3 << 15);
        Check(reader.Read(14283, new(0)) == new WowSpellRange(5, 35, 9), "调色板标记和跨字节距离字段");
        U64(misc + 0x10, columns);
        U64(0x12808, miscRow);
        U32(0x12838, 0x48);
        U32(0x12848, 1);
        U32(columns + 5 * 24 + 8, 1);
        U32(columns + 5 * 24 + 12, 32);
        U32(columns + 5 * 24 + 16, 8);
        try
        {
            reader.Read(14283, new(0));
            throw new InvalidOperationException("跨记录技能详情字段必须拒绝。");
        }
        catch (InvalidDataException) { }
        U32(0x12848, 0);
        U32(columns + 4 * 24 + 12, 63);
        try
        {
            reader.Read(14283, new(0));
            throw new InvalidOperationException("跨记录射程字段必须拒绝。");
        }
        catch (InvalidDataException) { }
        U32(columns + 4 * 24 + 12, 15);
        U32(columns + 4 * 24 + 16, 0);
        try { reader.Read(14283, new(0)); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("无效射程位宽必须拒绝。");
    }

    internal static void ActionPageScope()
    {
        const ulong module = 0x10000;
        var layout = TestSkillLayout(0) with { MainPage = 0x10, BonusPage = 0x20, PageFlags = 0x30 };
        var main = 2;
        var bonusReads = 0;
        var memory = new WowSkillMemory(module, layout, (address, size) =>
        {
            Check(size == 4, "手填消耗品只需要动作页状态");
            if (address == module + layout.BonusPage) bonusReads++;
            return BitConverter.GetBytes(address == module + layout.MainPage ? main : 0);
        });
        var reader = new WowSkillReader(null!);
        typeof(WowSkillReader).GetField("_memory", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.SetValue(reader, memory);
        CareAction[] actions = [new(CareMethod.Potion, Key: "D1")];
        reader.ReadCareActions(10, actions, true, default);
        Check(bonusReads == 0, "普通非首页无需读取额外动作页。");
        main = 0;
        reader.ReadCareActions(11, actions, true, default);
        Check(bonusReads == 2, "首页需要读取并核实额外动作页。");
    }

    internal static void CareResourceScope()
    {
        const ulong module = 0x10000;
        var layout = TestSkillLayout(0) with { ActionSlots = 0x1000, ActionRequirements = 0x2000, ActionResources = 0x3000 };
        var ordinary = new CareAction(CareMethod.Skill, 2061);
        var mend = new CareAction(CareMethod.Skill, CareRule.MendPetSpellId);
        var reads = new List<ulong>();
        var memory = new WowSkillMemory(module, layout, (address, size) =>
        {
            var bytes = new byte[size];
            if (address == module + layout.ActionSlots)
            {
                WriteUInt64LittleEndian(bytes, ordinary.ActionId);
                if (size >= 16) WriteUInt64LittleEndian(bytes.AsSpan(8), mend.ActionId);
            }
            if (address == module + layout.ActionSlots + 8) WriteUInt64LittleEndian(bytes, mend.ActionId);
            if (address >= module + layout.ActionResources)
            {
                reads.Add(address);
                bytes[0] = 1;
            }
            return bytes;
        });
        var reader = new WowSkillReader(null!);
        typeof(WowSkillReader).GetField("_memory", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.SetValue(reader, memory);
        foreach (var input in new[] { false, true })
        {
            reads.Clear();
            var facts = reader.ReadCareActions(10, [ordinary, mend], input, default);
            Check(reads.SequenceEqual([module + layout.ActionResources + 1]) &&
                facts.Bindings[ordinary].Single() is { Requirements: 0, Resources: null } && facts.Bindings[mend].Single().Resources == 1,
                "普通维护条件不满足时跳过资源，治疗宠物仍须区分资源不足。");
        }
    }

    internal static void ActionCooldownReads()
    {
        const int module = 0x10000;
        var layout = TestSkillLayout(0);
        var cooldownReads = 0;
        var cooldownMemory = new WowSkillMemory(module, layout, (address, length) =>
        {
            Check(address == module + 0x10 && length == 8, "只允许读取冷却链表头");
            cooldownReads++;
            return new byte[8];
        });
        WowSkillReader.ReadBarCooldowns(cooldownMemory, default, blocked: true);
        WowSkillReader.ReadBarCooldowns(cooldownMemory, default, blocked: true, [new(CareMethod.Skill, 136)]);
        WowSkillReader.ReadBarCooldowns(cooldownMemory, default, blocked: false, [new(CareMethod.Potion, Key: "D1")]);
        Check(cooldownReads == 0, "动作页不可用或消耗品只有手填键时，不得遍历冷却链");
        WowSkillReader.ReadBarCooldowns(cooldownMemory, default, blocked: false);
        WowSkillReader.ReadBarCooldowns(cooldownMemory, default, blocked: false, [new(CareMethod.Skill, Key: "D2")]);
        WowSkillReader.ReadBarCooldowns(cooldownMemory, default, blocked: false, [new(CareMethod.Potion, 118)]);
        Check(cooldownReads == 6, "战斗、公共冷却、物品冷却保留链表头复核");
        const ulong node = 0x20000;
        var row = new byte[64];
        for (var offset = 16; offset < 64; offset += 4)
            WriteUInt32LittleEndian(row.AsSpan(offset), (uint)offset);
        var chain = new WowSkillMemory(module, layout, (address, length) =>
        {
            if (address == module + 0x10) return BitConverter.GetBytes(node);
            Check(address == node + 8 && length == 56, "冷却链不读未使用的节点前缀");
            return row.AsSpan(8).ToArray();
        });
        Check(WowSkillReader.ReadBarCooldowns(chain, default, false).Single() ==
            new SkillCooldown(16, 28, 32, 36, 40, 44, 56, 52, 60, true, 20), "保留所有冷却字段及物品编号");
    }

    internal static void SpellNamesSurviveShortIndex()
    {
        const int module = 0x10000, table = module + 0x100, metadata = 0x11000, storage = 0x12000,
            dense = 0x13000, index = 0x15000, sparse = 0x16FF0, unavailable = 0x17000, sparseRecord = 0x18000;
        var layout = TestSkillLayout(table - module);
        var data = new byte[0x19000];
        WriteUInt64LittleEndian(data.AsSpan(table + 8), metadata);
        WriteUInt64LittleEndian(data.AsSpan(metadata), metadata + 0x100);
        "SpellName"u8.CopyTo(data.AsSpan(metadata + 0x100));
        WriteUInt64LittleEndian(data.AsSpan(table + 0x160), storage);
        WriteUInt64LittleEndian(data.AsSpan(storage + 8), dense);
        WriteUInt32LittleEndian(data.AsSpan(storage + 0x38), 4);
        WriteUInt32LittleEndian(data.AsSpan(storage + 0x40), 1);
        WriteUInt32LittleEndian(data.AsSpan(storage + 0x44), 30000);
        WriteUInt16LittleEndian(data.AsSpan(storage + 0x48), 1);
        WriteUInt64LittleEndian(data.AsSpan(storage + 0xB0), index);
        WriteUInt64LittleEndian(data.AsSpan(storage + 0xB8), 1);
        WriteUInt32LittleEndian(data.AsSpan(index), 135);
        WriteUInt64LittleEndian(data.AsSpan(storage + 0xD0), sparse);
        WriteUInt64LittleEndian(data.AsSpan(storage + 0xD8), 2);
        WriteUInt32LittleEndian(data.AsSpan(sparse), 13165);
        WriteUInt64LittleEndian(data.AsSpan(sparse + 8), sparseRecord);
        WriteInt32LittleEndian(data.AsSpan(dense), 0x100);
        "治疗宠物"u8.CopyTo(data.AsSpan(dense + 0x100));
        WriteInt32LittleEndian(data.AsSpan(sparseRecord), 0x100);
        "雄鹰守护"u8.CopyTo(data.AsSpan(sparseRecord + 0x100));
        var book = new WowSkillBook(new WowSkillMemory(module, layout, (address, length) =>
            address < unavailable + 0x1000 && address + (uint)length > unavailable ? [] :
                data.AsSpan((int)address, length).ToArray()));

        WriteUInt64LittleEndian(data.AsSpan(storage + 0xB8), 100000);
        var bounded = new WowSkillBook(new WowSkillMemory(module, layout, (address, length) =>
        {
            if (address < storage + 0xE0 && address + (uint)length > storage + 0xD0)
                throw new InvalidOperationException("密集索引命中后不读稀疏索引表头");
            if (address >= index && address + (uint)length > index + 4096)
                throw new InvalidOperationException("首批已找到技能时不读取后续索引页");
            return data.AsSpan((int)address, length).ToArray();
        }));
        Check(bounded.ObserveNames([136u], default).GetValueOrDefault(136u) == "治疗宠物", "名称索引按需分批");
        var delayed = new WowSkillBook(new WowSkillMemory(module, layout, (address, length) =>
        {
            if (address < index) return data.AsSpan((int)address, length).ToArray();
            if (length > 65536) throw new InvalidOperationException("名称索引不应整表读取");
            if (address == index + 4096) return [];
            var page = new byte[length];
            if (address == index + 8192) WriteUInt32LittleEndian(page, 135);
            return page;
        }));
        Check(delayed.ObserveNames([136u], default).GetValueOrDefault(136u) == "治疗宠物",
            "首批未命中，后续批次短读时仍从可读页获得名称");
        WriteUInt64LittleEndian(data.AsSpan(storage + 0xB8), 1);
        var sparseOnly = new WowSkillBook(new WowSkillMemory(module, layout, (address, length) =>
            address == index ? throw new InvalidOperationException("范围外技能不扫密集索引") :
            data.AsSpan((int)address, length).ToArray()));
        WriteUInt32LittleEndian(data.AsSpan(storage + 0x44), 1000);
        Check(sparseOnly.ObserveNames([13165u], default).GetValueOrDefault(13165u) == "雄鹰守护", "范围外技能仅查稀疏索引");
        WriteUInt32LittleEndian(data.AsSpan(storage + 0x44), 30000);
        var single = new WowSkillBook(new WowSkillMemory(module, layout, (address, length) =>
            address == sparse ? throw new InvalidOperationException("已匹配的名称不再查稀疏索引") :
                data.AsSpan((int)address, length).ToArray()));
        Check(single.ObserveNames([136u], default).GetValueOrDefault(136u) == "治疗宠物", "已找到全部名称后停止遍历");
        var names = book.ObserveNames([136u, 13165u, 20900u], default);
        Check(names.Count == 2 && names.GetValueOrDefault(136u) == "治疗宠物" && names.GetValueOrDefault(13165u) == "雄鹰守护",
            "稀疏索引缺页时仍需保留密集索引及已读取稀疏索引中的名称。");

        var startupBook = new WowSkillBook(new WowSkillMemory(module, layout, (address, length) =>
        {
            if (address >= module && address < table) throw new Exception("启动不应访问技能簿");
            return data.AsSpan((int)address, length).ToArray();
        }));
        ImmutableArray<SkillBarEntry> slots = [
            new(1, false, SkillBarActionKind.Spell, 1757, ["D1"]),
            new(2, false, SkillBarActionKind.Spell, 136, ["D2"]),
            new(3, false, SkillBarActionKind.Spell, 1757, ["D3"]),
            new(4, false, SkillBarActionKind.Spell, 1259812, [])];
        var (skills, complete, _) = WowSkillReader.ReadCatalogSkills(startupBook, slots, false, default);
        Check(complete && skills.Length == 3 && skills.Single(s => s.SpellId == 136).Name == "治疗宠物" &&
            RoguePlanner.BoundSkills(new(1, skills, slots)).Select(s => s.SpellId).Order().SequenceEqual([136u, 1757u]),
            "启动仅按快捷栏去重，名称缺失保留技能 ID，未绑定技能不能参与出手。");
        var missingNames = new WowSkillBook(new WowSkillMemory(module, layout, (address, _) =>
            address == table ? [] : throw new Exception("启动不应读取技能簿或其他表")));
        var fallback = WowSkillReader.ReadCatalogSkills(missingNames, slots, false, default);
        Check(fallback.Complete && fallback.Skills.Any(s => s.SpellId == 1757 && s.Name == "技能 #1757"),
            "名称表整页短读也应保留快捷栏技能。");
    }

    internal static void StartupSlotReads()
    {
        uint[] spells = [1757, 6760, 2764];
        var rogue = new AccountSkillSettings { Priority = [new(1757, "邪恶攻击"), new(6760, "剔骨")] };
        Check(WowSkillReader.CombatScope(spells, rogue, 2764, true).SequenceEqual([2764u]) &&
            WowSkillReader.CombatScope(spells, rogue, 1757, false).SequenceEqual([1757u, 6760u]) &&
            WowSkillReader.CombatScope(spells, null, 6760, false).SequenceEqual([6760u]) &&
            WowSkillReader.CombatScope(spells, rogue, 999, false).Length == 0, "临发复核只查本次候选，保留盗贼优先级复核");
        foreach (var page in Enumerable.Range(1, 34))
        {
            var expected = WowActionBindings.PlayerButtonSlots(page).ToHashSet();
            var reads = 0;
            var total = 0;
            var raw = WowSkillReader.ReadStartupSlots(page, (offset, size) =>
            {
                reads++;
                total += size;
                return Enumerable.Repeat((byte)1, size).ToArray();
            });
            Check(reads <= 3 && total == expected.Count * 8 && total <= 768 &&
                Enumerable.Range(1, 408).All(slot => (raw[(slot - 1) * 8] == 1) == expected.Contains(slot)),
                $"启动动作页 {page} 必须只读当前主栏和侧栏，并保留原槽号");
        }
        Check(WowSkillReader.DescribePageType(0x12000, 0x12000, 5) == "compressed" &&
            WowSkillReader.DescribePageType(0x12000, 0x12000, 6) == "pagefile" &&
            WowSkillReader.DescribePageType(0x12000, 0x13000, 5) == "unknown" &&
            WowSkillReader.DescribePageType(0x12000, 0x12000, 99) == "unknown",
            "只根据对应故障页的类型区分压缩和换出");
    }

    internal static void BindingBucketsSurviveShortReads()
    {
        const ulong module = 0x10000, buckets = 0x20000, rows = 0x30000, strings = 0x40000;
        const int count = 511, stride = 24;
        var data = new byte[0x50000];
        var layout = new WowSkillLayout(null!, Book: 0, ActionSlots: 0, MainPage: 0, PetSlots: 0, ActivePets: 0,
            BonusPage: 0, PageFlags: 0, KeyByCommand: 0x200, CommandByKey: 0x300, SpellNames: 0, SelectedTarget: 0,
            History: 0, GameClock: 0, CastSpellOffset: 0, ChannelSpellOffset: 0, ActionRequirements: 0,
            ActionResources: 0, SpellMisc: 0, SpellRange: 0, MiscCache: 0, CacheDifficulty: 0, WorldDifficulty: 0,
            KeyCommandCount: 0x100, KeyCommandRows: 0, OverrideKeyCount: 0x110, OverrideKeyRows: 0,
            AlternateKeys: 0, AlternateKeyFlag1: 0x120, AlternateKeyFlag2: 0, AlternateKeyFlag3: 0);
        WriteUInt64LittleEndian(data.AsSpan(0x10330), buckets);
        WriteUInt32LittleEndian(data.AsSpan(0x10348), count);
        var keys = new[] { ("1", "ACTIONBUTTON1"), ("2", "ACTIONBUTTON2"), ("5", "ACTIONBUTTON5"),
            ("SHIFT-F7", "ACTIONBUTTON2"), ("6", "ACTIONBUTTON6") };
        for (var i = 0; i < keys.Length; i++)
        {
            var (key, command) = keys[i];
            var address = rows + (uint)(i * 0x100);
            var text = strings + (uint)(i * 0x100);
            var keyBytes = System.Text.Encoding.UTF8.GetBytes(key);
            var hash = WowActionBindings.Jenkins(keyBytes);
            var bucket = (int)buckets + (int)(hash % count) * stride;
            var node = data.AsSpan((int)address, 0x48);
            WriteUInt64LittleEndian(node[8..], ReadUInt64LittleEndian(data.AsSpan(bucket + 16)));
            WriteUInt32LittleEndian(node[0x28..], hash);
            WriteUInt64LittleEndian(node[0x30..], text);
            WriteUInt64LittleEndian(node[0x40..], text + 0x40);
            WriteUInt64LittleEndian(data.AsSpan(bucket + 16), address);
            keyBytes.CopyTo(data.AsSpan((int)text));
            System.Text.Encoding.UTF8.GetBytes(command).CopyTo(data.AsSpan((int)text + 0x40));
        }
        var failedBucket = buckets + (WowActionBindings.Jenkins("2"u8) % count & ~63u) * stride;
        var failedTail = buckets + (count - 1) * stride;
        var shortRead = true;
        var forwardReadFails = true;
        var memoryReads = 0;
        var memory = new WowSkillMemory(module, layout, (address, size) =>
        {
            memoryReads++;
            if (forwardReadFails && address == module + layout.KeyByCommand || shortRead &&
                (address <= failedTail && address + (uint)size > failedTail || address == failedBucket && size > stride))
                return [];
            if (address + (uint)size > (ulong)data.Length) return [];
            return data.AsSpan((int)address, size).ToArray();
        });
        var bindings = new WowActionBindings(memory);
        // The reverse scan misses this bucket, but an exact lookup is readable again.
        var missScan = true;
        var direct = new WowActionBindings(new WowSkillMemory(module, layout, (address, size) =>
        {
            if (address + (uint)size > (ulong)data.Length ||
                address == module + layout.KeyByCommand || missScan && address >= buckets && address < rows)
                return [];
            return data.AsSpan((int)address, size).ToArray();
        }));
        direct.RefreshReverseHints(default, force: true);
        missScan = false;
        Check(direct.ObserveKeys(1, 1, false, default, new()).Keys.SequenceEqual(["D1"]),
            "整表扫描缺页后按单键复核，不依赖 UI 标签");
        bindings.RefreshReverseHints(default, force: true);
        var (first, complete) = bindings.ObserveKeys(1, 1, false, default);
        Check(!complete && first.SequenceEqual(["D1"]));
        var (second, _) = bindings.ObserveKeys(2, 1, false, default);
        Check(second.Order().SequenceEqual(new[] { "D2", "Shift+F7" }.Order()));
        Check(bindings.ObserveKeys(5, 1, false, default).Keys.SequenceEqual(["D5"]));

        var command5 = data.AsSpan((int)strings + 2 * 0x100 + 0x40, 0x40);
        command5.Clear();
        "JUMP"u8.CopyTo(command5);
        Check(direct.ObserveKeys(5, 1, false, default, new()).Keys.IsEmpty, "已改绑跳跃不能按默认栏位推断");
        var confirmed = new Dictionary<string, string?>();
        bindings.RefreshReverseHints(default, force: true);
        Check(bindings.ObserveKeys(5, 1, false, default, confirmed).Keys.IsEmpty && confirmed["5"] == "JUMP");
        var newPreview = new WowActionBindings(memory);
        newPreview.RefreshReverseHints(default, force: true);
        Check(newPreview.ConfirmedNonButtonKeys.Contains("D5"));

        shortRead = false;
        bindings.RefreshReverseHints(default, force: true);
        Check(bindings.ObserveKeys(5, 1, false, default) is { Complete: true, Keys.IsEmpty: true });
        forwardReadFails = false;
        Check(bindings.ObserveKeys(6, 1, false, default).Keys.SequenceEqual(["D6"]),
            "正向表读取成功但返回空时，用已核对的反向绑定找到 6。");
        CastWithReverseOnlyKeyAsync().GetAwaiter().GetResult();

        // The command's only key pointer ends exactly at a page boundary.
        // The rest of the vector element and the reverse header prefix are absent.
        WriteUInt64LittleEndian(data.AsSpan(0x10200), 1);
        WriteUInt64LittleEndian(data.AsSpan(0x10208), 0x11000);
        WriteUInt64LittleEndian(data.AsSpan(0x11000), 0x11100);
        WriteUInt64LittleEndian(data.AsSpan(0x11108), strings + 0x40);
        WriteUInt64LittleEndian(data.AsSpan(0x11110), (ulong)"ACTIONBUTTON1"u8.Length);
        WriteUInt64LittleEndian(data.AsSpan(0x11148), 0x11ff8);
        WriteUInt64LittleEndian(data.AsSpan(0x11150), 1);
        WriteUInt64LittleEndian(data.AsSpan(0x11ff8), strings);
        var sparse = new WowActionBindings(new WowSkillMemory(module, layout, (address, size) =>
        {
            if (address == 0x10300 || address == 0x11ff8 && size > 8)
                throw new InvalidOperationException("键位读取越过必要字段");
            return data.AsSpan((int)address, size).ToArray();
        }));
        Check(sparse.ObserveKeys(1, 1, false, default).Keys.SequenceEqual(["D1"]),
            "无关键位页不可读时仍需按有效映射核验");

        var statusLayout = layout with { ActionSlots = 0x5000, ActionRequirements = 0x6000,
            ActionResources = 0x7000, History = 0x8000 };
        WriteUInt64LittleEndian(data.AsSpan(0x15000), 13165);
        HuntTests.VerifyStatusReadDependencies(new WowSkillMemory(module, statusLayout, (address, size) =>
        {
            if (address == module + statusLayout.ActionResources || address == module + statusLayout.History)
                throw new InvalidOperationException("不满足动作条件时不应读取资源或冷却。");
            return data.AsSpan((int)address, size).ToArray();
        }));

        async Task CastWithReverseOnlyKeyAsync()
        {
            const uint aimed = 20900;
            var source = new StartupBindingReader(aimed)
            {
                CatalogRead = () =>
                {
                    var observed = bindings.ObserveKeys(6, 1, false, default);
                    return new(new(1, [], [new(6, false, SkillBarActionKind.Spell, aimed, observed.Keys)]), observed.Complete);
                }
            };
            var input = new RecordingKeyboard();
            using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance, input);
            await provider.ReadStartupCatalogAsync(default);
            var readsAfterStartup = memoryReads;
            for (var i = 0; i < 2; i++)
            {
                source.Target = Guid.NewGuid();
                var ready = await provider.ReadAsync(default);
                Check(await provider.TryCastAsync(ready, aimed, default) is not null);
            }
            Check(input.Keys.SequenceEqual(["D6", "D6"]) && memoryReads == readsAfterStartup);
        }
    }

    internal static void CooldownRules()
    {
        var category = new SkillCooldown(3044, 100, 0, 1173, 100, 6000, 0, 0, 0);
        Check(category.Blocks(100, 3044, 0) && !category.Blocks(6100, 3044, 0));
        Check(category.Blocks(110, 14281, 1173) && !category.Blocks(110, 1978, 0));
        Check((category with { Held = true, CategoryDuration = 0 }).Blocks(8000, 3044, 0));
        Check(!(category with { Held = true, CategoryDuration = 0, ItemId = 1 }).Blocks(8000, 3044, 0));
        Check(SkillCooldown.IsActive(25, uint.MaxValue - 10, 100) && !SkillCooldown.IsActive(100, uint.MaxValue - 10, 100));
    }

    internal static async Task RotationAsync()
    {
        var clock = new TestClock();
        var frames = new FakeSession(Frame(100));
        var rotation = new SkillRotation(new() { Enabled = true, Priority = [ArcaneShot, Sting] }, frames, NoOpAppLogger.Instance, clock);
        await rotation.TickAsync(default);
        Check(frames.Sent.SequenceEqual([3044u]));
        // KMBox success, an unrelated GCD, and then an old occurrence do not acknowledge the spell.
        frames.Frame = Frame(150) with { Cooldowns = [new(17255, 150, 0, 0, 0, 0, 133, 150, 1500)] };
        await rotation.TickAsync(default);
        frames.Frame = Frame(180) with { Cooldowns = [new(3044, 50, 0, 1173, 50, 6000, 0, 0, 0)] };
        await rotation.TickAsync(default);
        Check(frames.Sent.Count == 1);
        frames.Frame = Frame(213) with
        {
            GlobalCooldown = true, Cooldowns = [new(3044, 105, 0, 1173, 105, 6000, 133, 105, 1500)],
            Keys = Frame(213).Keys.SetItem(3044, null)
        };
        await rotation.TickAsync(default);
        await rotation.TickAsync(default);
        Check(frames.Sent.Count == 1);
        frames.Frame = frames.Frame with { GlobalCooldown = false, GameTick = 1700 };
        await rotation.TickAsync(default);
        Check(frames.Sent.SequenceEqual([3044u, 1978u]));
        frames.Frame = Frame(2000) with { Target = Guid.NewGuid() };
        await rotation.TickAsync(default);
        Check(frames.Sent.SequenceEqual([3044u, 1978u, 3044u]));
    }

    internal static async Task OpeningAsync()
    {
        var session = new FakeSession(Frame(100) with { Keys = Frame(100).Keys.SetItem(3044, null) });
        var settings = new AccountSkillSettings
        {
            Enabled = true, OpeningEnabled = true, ReleaseAllOpening = true,
            Opening = [ArcaneShot, Sting, ConcussiveShot], Priority = [ArcaneShot]
        };
        var rotation = new SkillRotation(settings, session, NoOpAppLogger.Instance, new TestClock());
        await rotation.TickAsync(default);
        Check(session.Sent.SequenceEqual([1978u]));
        session.Frame = Frame(150) with { Cooldowns = [new(1978, 0, 0, 0, 0, 0, 133, 120, 1500)] };
        await rotation.TickAsync(default);
        await rotation.TickAsync(default);
        Check(session.Sent.SequenceEqual([1978u, 5116u]));
        session.Frame = Frame(200) with { Cooldowns = [new(5116, 0, 0, 0, 0, 0, 133, 180, 1500)] };
        await rotation.TickAsync(default);
        await rotation.TickAsync(default);
        Check(session.Sent.SequenceEqual([1978u, 5116u, 3044u]));

        var firstOnly = new FakeSession(Frame(100));
        var single = new SkillRotation(settings with { ReleaseAllOpening = false }, firstOnly, NoOpAppLogger.Instance);
        await single.TickAsync(default);
        firstOnly.Frame = Frame(200) with { Cooldowns = [new(3044, 0, 0, 1173, 160, 6000, 0, 0, 0)] };
        await single.TickAsync(default);
        firstOnly.Frame = firstOnly.Frame with { Keys = firstOnly.Frame.Keys.SetItem(3044, null) };
        await single.TickAsync(default);
        Check(firstOnly.Sent.SequenceEqual([3044u]));
    }

    internal static async Task InterruptedCastAsync()
    {
        var clock = new TestClock();
        var state = new FakeSession(Frame(100));
        var rotation = new SkillRotation(new() { Enabled = true, Priority = [ArcaneShot, Sting] }, state, NoOpAppLogger.Instance, clock);
        await rotation.TickAsync(default);
        state.Frame = Frame(200) with
        {
            CastingSpell = 3044, CastStart = 150, CastEnd = 1500,
            Cooldowns = [new(3044, 0, 0, 0, 0, 0, 133, 150, 1500)]
        };
        await rotation.TickAsync(default);
        state.Frame = state.Frame with { CastingSpell = 0, GameTick = 500 };
        await rotation.TickAsync(default);
        Check(state.Sent.SequenceEqual([3044u]));
        clock.Advance(8500);
        await rotation.TickAsync(default);
        await rotation.TickAsync(default);
        Check(state.Sent.SequenceEqual([3044u, 1978u]));
    }

    private sealed class RetryTrainingSink : ICombatSink
    {
        public CombatRecord? Battle;
        public void Enqueue(CombatRecord record) => Battle=record;
    }

    internal static async Task RangedPriorityRetriesUntilConfirmationAsync()
    {
        var clock = new TestClock();
        var state = new FakeSession(Frame(100)) { LastCastInputDuration = TimeSpan.FromMilliseconds(95) };
        var log = new InMemoryAppLogger();
        var sink=new RetryTrainingSink();
        var learning=new CombatLearningSession(3,sink,log,CombatLearningMode.Collect,clock);
        learning.Begin(new(Game,new(0,new(1,2,3),DateTimeOffset.UtcNow),HuntLife.Alive,
            new(Monster,100,true,false),null,14),null,false);
        var rotation = new SkillRotation(new() { Enabled = true, Priority = [ArcaneShot, Sting] }, state, log, clock)
            { Learning = learning, RetryInterval = () => TimeSpan.FromMilliseconds(175) };
        await rotation.TickAsync(default);
        clock.Advance(79);
        await rotation.TickAsync(default);
        Check(state.Sent.SequenceEqual([3044u]));

        clock.Advance(1);
        await rotation.TickAsync(default);
        for (var i = 0; i < 2; i++)
        {
            clock.Advance(80);
            await rotation.TickAsync(default);
        }
        Check(state.Sent.SequenceEqual([3044u, 3044u, 3044u, 3044u]), "远程普通技能应在第三次发键后继续补按。");

        clock.Advance(80);
        state.Frame = Frame(420) with { CastingSpell = 3044, CastStart = 400, CastEnd = 700 };
        await rotation.TickAsync(default);
        Check(state.Sent.Count == 4 && rotation.HasPendingAction);

        state.Frame = Frame(700) with { Cooldowns = [new(3044, 700, 6000, 0, 0, 0, 0, 0, 0)] };
        await rotation.TickAsync(default);
        await rotation.TickAsync(default);
        Check(state.Sent.SequenceEqual([3044u, 3044u, 3044u, 3044u, 1978u]));
        var confirmed = log.Entries.Single(entry => entry.EventName == "skill.cast.confirmed");
        Check(Equals(confirmed.Fields["pressCount"], 4) && Equals(confirmed.Fields["targetId"], Monster));
        learning.End();
        var captured=JsonSerializer.Deserialize<BattleTimeline>(sink.Battle!.Timeline!)!;
        Check(captured.Observations[0] is {SubmittedSpellId:3044,RetryCount:3,LastRetryTick:100,After.Tick:700} &&
            sink.Battle.Steps.Count(s=>s.SpellId==3044)==1,"retries stay on one training action");
        Check(Equals(confirmed.Fields["confirmation"], "spell_or_category_cooldown"));
    }

    internal static async Task RangedPriorityRetryLimitsAsync()
    {
        foreach (var (presses, extraWait) in new[] { (100, 0), (4, 7760) })
        {
            var clock = new TestClock();
            var state = new FakeSession(Frame(100));
            var rotation = new SkillRotation(new() { Enabled = true, Priority = [ArcaneShot, Sting] }, state,
                NoOpAppLogger.Instance, clock) { RetryInterval = () => TimeSpan.FromMilliseconds(80) };
            await rotation.TickAsync(default);
            for (var i = 1; i < presses; i++)
            {
                clock.Advance(80);
                await rotation.TickAsync(default);
            }
            Check(state.Sent.Count == presses && state.Sent.All(id => id == 3044u));

            clock.Advance(extraWait);
            await rotation.TickAsync(default);
            await rotation.TickAsync(default);
            Check(state.Sent.Count == presses + 1 && state.Sent[^1] == 1978u);
        }
    }

    internal static async Task SkillSwitchRechecksAfterWaitAsync()
    {
        var ready = Frame(100);
        var reader = new FakeReader { Combat = new(ready, true) };
        var input = new RecordingKeyboard();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        Check(await provider.TryCastAsync(ready, 3044, default) is not null);
        using var stop = new CancellationTokenSource();
        var cancelled = provider.TryCastAsync(ready, 1978, stop.Token);
        Check(!cancelled.IsCompleted);
        stop.Cancel();
        try { await cancelled; throw new InvalidOperationException("switch did not cancel"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        Check(await provider.TryCastAsync(ready, 3044, default) is not null);
        var pending = provider.TryCastAsync(ready, 1978, default);
        Check(!pending.IsCompleted);
        reader.Combat = new(ready with { Target = Guid.NewGuid(), GameTick = 101 }, true);
        Check((await provider.ReadAsync(default)).Target != ready.Target && !pending.IsCompleted);
        Check(await pending is null && input.Keys.SequenceEqual(["D2", "D2"]));
        var current = reader.Combat.Value;
        Check(await provider.TryCastAsync(current, 1978, default) is not null);
        Check(input.Keys.SequenceEqual(["D2", "D2", "D3"]));
    }

    internal static async Task RangedPriorityYieldsOnUnavailableAsync()
    {
        var clock = new TestClock();
        var ready = Frame(100);
        var reader = new FakeReader { Combat = new(ready, true) };
        var input = new RecordingKeyboard();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, log, input);
        var rotation = new SkillRotation(new() { Enabled = true, Priority = [ArcaneShot, Sting] }, provider, log, clock);
        await rotation.TickAsync(default);

        clock.Advance(80);
        reader.Combat = new(ready with { GameTick = 180, Keys = ready.Keys.Remove(3044) }, false);
        await rotation.TickAsync(default);
        Check(input.Keys.SequenceEqual(["D2"]) && rotation.HasPendingAction);

        var unavailable = ready with { GameTick = 260, Keys = ready.Keys.SetItem(3044, null) };
        clock.Advance(80);
        reader.Combat = new(unavailable with { GlobalCooldown = true }, true);
        await rotation.TickAsync(default);
        Check(input.Keys.SequenceEqual(["D2"]) && rotation.HasPendingAction);

        reader.Combat = new(unavailable, true);
        await rotation.TickAsync(default);
        Check(input.Keys.SequenceEqual(["D2", "D3"]), "公共冷却结束后，已确认不可用的奥术应立即让位。");
        var unconfirmed = log.Entries.Single(entry => entry.EventName == "skill.cast.unconfirmed");
        Check(Equals(unconfirmed.Fields["spellId"], 3044u) && Equals(unconfirmed.Fields["pressCount"], 1));
    }

    internal static async Task RangedPriorityDiagnosticsAsync()
    {
        var clock = new TestClock();
        var state = new FakeSession(Frame(100));
        var log = new InMemoryAppLogger();
        var rotation = new SkillRotation(new() { Enabled = true, Priority = [ArcaneShot, Sting] }, state, log, clock);
        var missing = state.Frame with { Keys = state.Frame.Keys.SetItem(ArcaneShot.SpellId, null) };
        await rotation.TickAsync(missing, default, beforeInput: _ => Task.FromResult(false));
        await rotation.TickAsync(missing, default, beforeInput: _ => Task.FromResult(false));
        Check(state.Sent.Count == 0);
        var skipped = log.Entries.SingleOrDefault(entry => entry.EventName == "skill.ranged.decision" &&
            Equals(entry.Fields["spellId"], ArcaneShot.SpellId));
        Check(skipped is not null && Equals(skipped.Fields["targetId"], Monster) &&
            Equals(skipped.Fields["spellId"], ArcaneShot.SpellId) && Equals(skipped.Fields["reason"], "NotReady"));

        await rotation.TickAsync(state.Frame, default, beforeInput: _ => Task.FromResult(false));
        Check(state.Sent.Count == 0 && log.Entries.Any(entry => entry.EventName == "skill.ranged.decision" &&
            Equals(entry.Fields["reason"], "TargetOrFacingRecheck")));

        await rotation.TickAsync(default);
        Check(state.Sent.SequenceEqual([ArcaneShot.SpellId]) && rotation.HasPendingAction);
        var started = log.Entries.Single(entry => entry.EventName == "skill.ranged.attempt_started");
        Check(Equals(started.Fields["targetId"], Monster) && Equals(started.Fields["spellId"], ArcaneShot.SpellId) &&
            Equals(started.Fields["key"], "D2"));

        state.Frame = Frame(140) with { Cooldowns = [new(ArcaneShot.SpellId, 0, 0, 0, 0, 0, 133, 120, 1500)] };
        await rotation.TickAsync(default);
        var confirmed = log.Entries.Single(entry => entry.EventName == "skill.cast.confirmed");
        Check(Equals(confirmed.Fields["confirmation"], "global_cooldown"));

        rotation.Reset();
        state.Frame = Frame(200);
        await rotation.TickAsync(default);
        state.Frame = Frame(240) with { Target = Guid.NewGuid() };
        await rotation.TickAsync(default);
        var cancelled = log.Entries.Single(entry => entry.EventName == "skill.ranged.attempt_cancelled");
        Check(Equals(cancelled.Fields["targetId"], Monster) && Equals(cancelled.Fields["reason"], "target_changed"));
    }

    internal static async Task RangedSecondaryDiagnosticsAsync()
    {
        var aimed = new ConfiguredSkill(20900, "瞄准射击");
        var cooldown = new SkillCooldown(1293241, 0, 0, 1173, 120, 6000, 0, 0, 0);
        var ready = Frame(100) with { Keys = Frame(100).Keys.Add(aimed.SpellId, "D6") };
        var action = new SkillActionState(6, 0, 0);
        var unavailable = ready with
        {
            GameTick = 140,
            Keys = ready.Keys.SetItem(ArcaneShot.SpellId, null).SetItem(aimed.SpellId, null),
            RangedReadiness = ImmutableDictionary<uint, RangedSkillStatus>.Empty
                .Add(ArcaneShot.SpellId, new(SkillReadiness.Cooldown, 30.74f, cooldown))
                .Add(aimed.SpellId, new(SkillReadiness.ActionRequirements, 30.74f, Action: action)),
            Cooldowns = [cooldown]
        };
        var log = new InMemoryAppLogger();
        var input = new RecordingKeyboard();
        var reader = new FakeReader { Combat = new(ready, true) };
        using var provider = new WowSkillSnapshotProvider(reader, log, input);
        var settings = new AccountSkillSettings { Enabled = true, Priority = [ArcaneShot, aimed, ConcussiveShot] };
        var clock = new TestClock();
        var rotation = new SkillRotation(settings, provider, log, clock);

        var expected = await provider.ReadAsync(default);
        reader.Combat = new(unavailable, true);
        Check(await provider.TryCastAsync(expected, aimed.SpellId, default) is null && input.Keys.Count == 0);
        var blocked = log.Entries.Single(entry => entry.EventName == "skill.ranged.input_blocked");
        Check(Equals(blocked.Fields["spellId"], aimed.SpellId) && Equals(blocked.Fields["expectedKey"], "D6") &&
            Equals(blocked.Fields["reason"], "ActionRequirements") && Equals(blocked.Fields["actionSlot"], 6));

        reader.Combat = new(unavailable with
        {
            Keys = unavailable.Keys.Remove(aimed.SpellId),
            RangedReadiness = unavailable.RangedReadiness.Remove(aimed.SpellId)
        }, false)
        {
            RangedSkillReadFailures = [(aimed.SpellId, new IOException("瞄准射击键位未读完整"))]
        };

        var frame = await provider.ReadAsync(default);
        var readIssue = log.Entries.Single(entry => entry.EventName == "skill.snapshot.read");
        Check(Equals(readIssue.Fields["spellId"], aimed.SpellId) && Equals(readIssue.Fields["targetId"], Monster) &&
            Equals(readIssue.Fields["gameTick"], 140u) && Equals(readIssue.Fields["reason"], "瞄准射击键位未读完整"));
        rotation.LogRangedUnavailable(frame);
        rotation.LogRangedUnavailable(frame);
        var decision = AimedDecisions().SingleOrDefault();
        Check(decision is not null && Equals(decision.Fields["reason"], "ActionRequirements") &&
            Equals(decision.Fields["distance"], 30.74f) && Equals(decision.Fields["targetId"], Monster) &&
            Equals(decision.Fields["actionSlot"], 6) && Equals(decision.Fields["actionRequirements"], (byte)0) &&
            Equals(decision.Fields["actionResources"], (byte)0) && !decision.Fields.ContainsKey("blockingCooldown"),
            "第二远程技能必须独立记录选技原因，同一原因限频");

        var changed = frame with { RangedReadiness = frame.RangedReadiness.SetItem(aimed.SpellId,
            new(SkillReadiness.InsufficientResources, 30.74f, Action: action with { Requirements = 1, Resources = 1 })) };
        rotation.LogRangedUnavailable(changed);
        rotation.LogRangedUnavailable(frame);
        Check(AimedDecisions().Count() == 2 && Equals(AimedDecisions().Last().Fields["reason"], "InsufficientResources"));
        clock.Advance(5000);
        rotation.LogRangedUnavailable(frame);
        Check(AimedDecisions().Count() == 3);

        await rotation.TickAsync(default);
        Check(input.Keys.SequenceEqual(["D1"]), "第三项仍可出手");
        Check(log.Entries.Any(entry => entry.EventName == "skill.ranged.attempt_started" &&
            Equals(entry.Fields["spellId"], ConcussiveShot.SpellId)), "第三项记录首次发键");
        rotation.Reset();
        Check(log.Entries.Any(entry => entry.EventName == "skill.ranged.attempt_cancelled" &&
            Equals(entry.Fields["spellId"], ConcussiveShot.SpellId)), "第三项记录取消原因");

        IEnumerable<AppLogEntry> AimedDecisions() => log.Entries.Where(entry => entry.EventName == "skill.ranged.decision" &&
            Equals(entry.Fields["spellId"], aimed.SpellId));
    }

    internal static async Task RangedPriorityInputBlockDiagnosticsAsync()
    {
        var reader = new FakeReader { Combat = new(Frame(100), true) };
        var input = new RecordingKeyboard();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, log, input);
        var ready = await provider.ReadAsync(default);

        reader.Combat = new(ready with { GameTick = 120, GlobalCooldown = true }, true);
        Check(await provider.TryCastAsync(ready, ArcaneShot.SpellId, default) is null);
        Check(await provider.TryCastAsync(ready, ArcaneShot.SpellId, default) is null);
        reader.Combat = new(ready with { GameTick = 160, Keys = ready.Keys.SetItem(ArcaneShot.SpellId, "D4") }, true);
        Check(await provider.TryCastAsync(ready, ArcaneShot.SpellId, default) is null && input.Keys.Count == 0);

        var blocked = log.Entries.Where(entry => entry.EventName == "skill.ranged.input_blocked").ToArray();
        Check(blocked.Length == 2 && blocked.All(entry => Equals(entry.Fields["targetId"], Monster) &&
            Equals(entry.Fields["spellId"], ArcaneShot.SpellId) && Equals(entry.Fields["expectedKey"], "D2")));
        Check(Equals(blocked[0].Fields["reason"], "GlobalCooldown") && Equals(blocked[0].Fields["gameTick"], 120u));
        Check(Equals(blocked[1].Fields["reason"], "BindingChanged") && Equals(blocked[1].Fields["observedKey"], "D4"));

        reader.Combat = new(ready, true);
        Check(await provider.TryCastAsync(ready, ArcaneShot.SpellId, default) is not null && input.Keys.SequenceEqual(["D2"]));
    }

    internal static async Task RangedPriorityDiagnosticsFollowPublishedKeysAsync()
    {
        var ready = Frame(100);
        var cooldown = new SkillCooldown(14283, 0, 0, 1173, 120, 6000, 0, 0, 0);
        var unavailable = ready with
        {
            GameTick = 140,
            Keys = ready.Keys.SetItem(ArcaneShot.SpellId, null),
            RangedReadiness = ImmutableDictionary<uint, RangedSkillStatus>.Empty
                .Add(ArcaneShot.SpellId, new(SkillReadiness.Cooldown, 27f, cooldown))
        };
        var reader = new FakeReader { Combat = new(ready, true) };
        var input = new RecordingKeyboard();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, log, input);
        var expected = await provider.ReadAsync(default);
        reader.Combat = new(unavailable, true);
        Check(await provider.TryCastAsync(expected, ArcaneShot.SpellId, default) is null);
        var blocked = log.Entries.Single(entry => entry.EventName == "skill.ranged.input_blocked");
        Check(Equals(blocked.Fields["reason"], "Cooldown") && Equals(blocked.Fields["blockingCooldown"], cooldown));

        var partial = ready with { GameTick = 150, Keys = ready.Keys.Remove(ArcaneShot.SpellId) };
        reader.Combat = new(partial, false);
        Check(await provider.TryCastAsync(expected, ArcaneShot.SpellId, default) is null && input.Keys.Count == 0);
        Check(log.Entries.Any(entry => entry.EventName == "skill.ranged.input_blocked" &&
            Equals(entry.Fields["reason"], "ReadIncomplete")));
        var published = await provider.ReadAsync(default);
        Check(published.ReadyKey(ArcaneShot.SpellId) is null &&
            published.RangedStatus(ArcaneShot.SpellId) == unavailable.RangedStatus(ArcaneShot.SpellId));
        var rotation = new SkillRotation(new() { Enabled = true, Priority = [ArcaneShot, Sting] }, provider, log, new TestClock());
        await rotation.TickAsync(default);
        var skipped = log.Entries.Single(entry => entry.EventName == "skill.ranged.decision");
        Check(input.Keys.SequenceEqual(["D3"]) && Equals(skipped.Fields["reason"], "Cooldown") &&
            Equals(skipped.Fields["distance"], 27f) && Equals(skipped.Fields["blockingCooldown"], cooldown));

        reader.Combat = new(partial with { Target = Guid.NewGuid() }, false);
        Check((await provider.ReadAsync(default)).RangedReadiness.IsEmpty);
    }

    internal static async Task OpeningAndMeleeRetryLimitsAsync()
    {
        var settings = new AccountSkillSettings
        {
            Enabled = true, OpeningEnabled = true, Opening = [ArcaneShot], Melee = [ArcaneShot, Sting]
        };
        foreach (var melee in new[] { false, true })
        {
            var clock = new TestClock();
            var state = new FakeSession(Frame(100));
            var rotation = new SkillRotation(settings, state, NoOpAppLogger.Instance, clock);
            await rotation.TickAsync(state.Frame, default, melee);
            for (var i = 0; i < 4; i++)
            {
                clock.Advance(235);
                await rotation.TickAsync(state.Frame, default, melee);
            }
            Check(state.Sent.SequenceEqual([3044u, 3044u, 3044u]) && rotation.HasPendingAction);
        }
    }

    internal static async Task MeleeInputRecheckReportsCurrentReasonAsync()
    {
        const uint raptor = 2973;
        var ready = Frame(100) with
        {
            Keys = ImmutableDictionary<uint, string?>.Empty.Add(raptor, "D4"),
            MeleeReadiness = ImmutableDictionary<uint, SkillReadiness>.Empty.Add(raptor, SkillReadiness.Ready),
            MeleeDistance = 2.4f
        };
        var reader = new FakeReader { Combat = new(ready, true) };
        var input = new RecordingKeyboard();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, log, input);
        var expected = await provider.ReadAsync(default);

        reader.Combat = new(ready with
        {
            Keys = ready.Keys.SetItem(raptor, null),
            MeleeReadiness = ready.MeleeReadiness.SetItem(raptor, SkillReadiness.InsufficientResources),
            MeleeDistance = 2.2f
        }, true);
        Check(await provider.TryCastAsync(expected, raptor, default, melee: true) is null);
        Check(await provider.TryCastAsync(expected, raptor, default, melee: true) is null);
        reader.Combat = new(ready with { Keys = ready.Keys.SetItem(raptor, "D5") }, true);
        Check(await provider.TryCastAsync(expected, raptor, default, melee: true) is null && input.Keys.Count == 0);

        var blocked = log.Entries.Where(entry => entry.EventName == "skill.melee.input_blocked").ToArray();
        Check(blocked.Length == 2 && blocked.All(entry => Equals(entry.Fields["targetId"], ready.Target) &&
            Equals(entry.Fields["spellId"], raptor)) && Equals(blocked[0].Fields["distance"], 2.2f) &&
            Equals(blocked[0].Fields["reason"], "InsufficientResources") && Equals(blocked[1].Fields["reason"], "BindingChanged"));
        reader.Combat = new(ready, true);
        Check(await provider.TryCastAsync(expected, raptor, default, melee: true) is not null && input.Keys.SequenceEqual(["D4"]));
    }

    internal static async Task RogueOpeningColorAsync()
    {
        SkillObservation<SkillCombatFrame> Sample(bool? gray, float distance)
        {
            var frame=Frame(100);
            return new(frame,true)
            {
                TargetReadings=new(frame.Target,true,false,false,Guid.Empty,[]),
                CombatActions=new(100,[],distance,3,false,false,1,false,1,[1],[0],
                    [new(2764,false,[new(1,false,SkillBarActionKind.Spell,2764,["D4"])],
                        new(5,30,0),true,Opening:true,HotkeyInRange:gray,CheckOpeningRange:true)])
            };
        }
        var reader=new FakeReader{Combat=Sample(true,4)};
        var keyboard=new RecordingKeyboard();
        using var provider=new WowSkillSnapshotProvider(reader,NoOpAppLogger.Instance,keyboard);
        var gray=await provider.ReadAsync(default);
        Check(gray.OpeningKey(2764)=="D4" && gray.HunterRange is null);
        reader.Combat=Sample(false,4);
        Check(await provider.TryCastAsync(gray,2764,default,opening:true) is null && keyboard.Keys.Count==0);
        var close=await provider.ReadAsync(default);
        Check(close.OpeningKey(2764) is null && close.OpeningSkills![2764].ApproachRange is null);
        var session=new FakeSession(close);
        var rotation=new SkillRotation(new(){Enabled=true,Rogue=new(){Enabled=true},OpeningEnabled=true,
            Opening=[new(2764,"投掷")],Priority=[new(1752,"邪恶攻击")]},session,NoOpAppLogger.Instance,huntOpening:true);
        await rotation.TickAsync(close,default);
        Check(session.Sent.Count==0 && rotation.RogueMeleePhase(close));
        reader.Combat=Sample(null,4);
        Check(await provider.TryCastAsync(gray,2764,default,opening:true) is null && keyboard.Keys.Count==0);
        reader.Combat=Sample(false,40);
        var far=await provider.ReadAsync(default);
        Check(far.OpeningKey(2764) is null && far.OpeningSkills![2764].ApproachRange>0 && far.HunterRange is null);
    }

    internal static async Task ThrowStationaryAsync()
    {
        var frame = Frame(100) with
        {
            OpeningSkills = ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready))
        };
        foreach (var scenario in new[] { "moving", "short", "session", "target", "stopped" })
        {
            var reader = new FakeReader { Combat = new(frame, true) };
            var keyboard = new RecordingKeyboard();
            using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, keyboard);
            var expected = await provider.ReadAsync(default);
            var samples = 0;
            reader.PositionRead = () =>
            {
                var second = ++samples == 2;
                if (second && scenario == "target") reader.Combat = new(frame with { Target = Guid.NewGuid() }, true);
                if (scenario == "session") reader.Scope = Game with { ProcessId = Game.ProcessId + 1 };
                return new(new(Game.Map, new(second && scenario == "moving" ? .7m : 0, 0, 0), DateTimeOffset.UtcNow),
                    !(second && scenario == "short"));
            };
            var sent = await provider.TryCastAsync(expected, 2764, default, opening: true);
            Check((sent != null) == (scenario == "stopped") && keyboard.Keys.Count == (scenario == "stopped" ? 1 : 0),
                "投掷停步复核 " + scenario);
        }
    }

    internal static async Task ThrowVetoUsesPublicationAsync()
    {
        var first = Frame(100) with
        {
            OpeningSkills = ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready))
        };
        var reader = new FakeReader { Combat = new(first, true) };
        var input = new HuntTests.RecordingInput();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, input);
        var game = new DmaHuntSession(provider, input, input);
        var expected = await game.ReadAsync(default);
        var seen = new List<SkillCombatFrame>();
        Task<SkillCombatFrame?> Cast(bool accept) => game.TryCastAsync(expected, 2764, default, opening: true,
            confirmCast: snapshot => { seen.Add(snapshot); return accept; });
        reader.Combat = new(first with { GameTick = 200, OpeningSkills = first.OpeningSkills!.Clear() }, false);
        Check(await Cast(true) is null && seen.Single().GameTick == 200 && seen[0].OpeningKey(2764) == "D4");
        reader.Combat = new(first with { GameTick = 300 }, true);
        Check(await Cast(false) is null && seen.Count == 2 && seen[1].GameTick == 300);
        reader.Combat = new(first with { GameTick = 400, Target = Guid.NewGuid() }, true);
        Check(await Cast(true) is null && seen.Count == 2);
        reader.Scope = Game with { ProcessId = Game.ProcessId + 1 };
        reader.Combat = new(first with { GameTick = 500, Session = reader.Scope.Value }, true);
        Check(await Cast(true) is null && seen.Count == 2 && input.Keys.Count == 0);
    }

    internal static async Task ThrowRetryAcrossAttackLimitAsync()
    {
        SkillObservation<SkillCombatFrame> Sample(uint tick, float distance, bool confirmed = false)
        {
            ImmutableArray<SkillCooldown> cds = confirmed ? [new(2764, 3500, 700, 0, 0, 0, 0, 0, 0)] : [];
            var frame = Frame(tick) with { Rogue = new(105, 105, 0, 55, 55, false), Cooldowns = cds };
            return new(frame, true)
            {
                TargetReadings = new(frame.Target, true, false, false, Guid.Empty, []),
                CombatActions = new(tick, cds, distance, 3, false, true, 1, false, 1, [1], [0],
                    [new(2764, false, [new(1, false, SkillBarActionKind.Spell, 2764, ["D4"])],
                        new(5, 30, 0), true, Opening: true, HotkeyInRange: distance is >= 5 and <= 30,
                        CheckOpeningRange: true)], AttackLimit: 30)
            };
        }
        var clock = new TestClock();
        var reader = new FakeReader { Combat = Sample(100, 25) };
        var input = new HuntTests.RecordingInput();
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(reader, log, input);
        var game = new DmaHuntSession(provider, input, input);
        var sink = new RetryTrainingSink();
        var learning = new CombatLearningSession(4, sink, log, CombatLearningMode.Collect, clock);
        learning.Begin(new(Game, new(0, new(1,2,3), DateTimeOffset.UtcNow), HuntLife.Alive,
            new(Monster,55,true,false),null,13), null, false);
        var rotation = new SkillRotation(new() { Enabled = true, Rogue = new() { Enabled = true },
            OpeningEnabled = true, Opening = [new(2764, "投掷")], Priority = [new(1752, "邪恶攻击")] },
            game, log, clock, huntOpening: true) { Learning = learning, OpeningThrowLimit = 30 };
        await rotation.TickAsync(await game.ReadAsync(default), default);
        Check(input.Keys.SequenceEqual(["D4"]));
        clock.Advance(3100);
        reader.Combat = Sample(3200, 31);
        var far = await game.ReadAsync(default);
        await rotation.TickAsync(far, default, allowedSpells: new HashSet<uint>(), allowPriority: false);
        Check(rotation.OpeningThrowPending && rotation.OpeningApproachRange(far) == 30,
            "挂机超过距离上限应重新接近，不能按贴脸跳过");
        clock.Advance(200);
        reader.Combat = Sample(3400, 25);
        await rotation.TickAsync(await game.ReadAsync(default), default);
        Check(input.Keys.SequenceEqual(["D4", "D4"]));
        clock.Advance(150);
        reader.Combat = Sample(3550, 25, confirmed: true);
        await rotation.TickAsync(await game.ReadAsync(default), default);
        learning.End();
        var record = sink.Battle!;
        Check(record.Steps is [{ SpellId: 2764, Feedback: "confirmed" }]);
        Check(JsonSerializer.Deserialize<BattleTimeline>(record.Timeline!)!.Observations is
            [{ SubmittedSpellId: 2764, RetryCount: 1, LastRetryTick: 3400, After.Tick: 3550 }]);
        Check(log.Entries.Count(e => e.EventName == "skill.opening.throw_retry") == 1);
    }

    internal static async Task ThrowRetryLifecycleAsync()
    {
        var first = Frame(uint.MaxValue - 2000) with
        {
            Keys = ImmutableDictionary<uint, string?>.Empty.Add(2764, "D4"), TargetDistance = 23,
            Rogue = new(105, 105, 0, 55, 55, false),
            OpeningSkills = ImmutableDictionary<uint, OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready))
        };
        var settings = new AccountSkillSettings { Enabled = true, Rogue = new() { Enabled = true },
            OpeningEnabled = true, Opening = [new(2764, "投掷")], Priority = [new(1752, "邪恶攻击")] };
        foreach (var mode in new[] { "late", "target", "session" })
        {
            var clock = new TestClock();
            var session = new FakeSession(first);
            var log = new InMemoryAppLogger();
            var rotation = new SkillRotation(settings, session, log, clock, huntOpening: true);
            await rotation.TickAsync(first, default);
            clock.Advance(3200);
            session.Frame = first with { GameTick = 1199 };
            await rotation.TickAsync(session.Frame, default);
            Check(session.Sent.SequenceEqual([2764u, 2764u]));
            var old = session.Frame;
            if (mode == "late")
            {
                await rotation.TickAsync(old with { Cooldowns = [new(2764,1199,500,0,0,0,0,0,0)] }, default);
                Check(rotation.HasPendingAction);
                clock.Advance(3050);
                await rotation.TickAsync(old with { GameTick = 4249, Cooldowns = [new(2764,4000,500,0,0,0,0,0,0)] }, default);
                Check(!rotation.HasPendingAction && session.Sent.Count == 2);
                Check(log.Entries.Count(e => e.EventName == "skill.cast.confirmed" && Equals(e.Fields["pressCount"], 2)) == 1);
                continue;
            }
            session.Frame = mode == "target" ? old with { Target = Guid.NewGuid() }
                : old with { Session = old.Session with { ProcessId = old.Session.ProcessId + 1 } };
            await rotation.TickAsync(session.Frame, default);
            Check(session.Sent.Count == 3 && rotation.OpeningThrowPending);
            rotation.ObserveOpeningThrow(old with { GameTick = 1400, Cooldowns = [new(2764,1300,500,0,0,0,0,0,0)] });
            clock.Advance(3100);
            session.Frame = session.Frame with { GameTick = 4299 };
            await rotation.TickAsync(session.Frame, default);
            Check(session.Sent.Count == 4 && log.Entries.Count(e => e.EventName == "skill.opening.throw_retry") == 2);
        }
    }

    internal static async Task ThrowConfirmedBeforeKillAsync()
    {
        foreach (var preflight in new[] { true, false })
        {
            var clock = new TestClock();
            var input = new HuntTests.RecordingInput();
            var first = Frame(100) with
            {
                Rogue = new(105, 105, 0, 55, 55, false), TargetDistance = 25,
                OpeningSkills = ImmutableDictionary<uint, OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready))
            };
            var reader = new FakeReader { Combat = new(first, true) };
            var sink = new RetryTrainingSink();
            var log = new InMemoryAppLogger();
            var learning = new CombatLearningSession(4, sink, log, CombatLearningMode.Collect, clock);
            learning.Begin(new(Game, new(0, new(1,2,3), DateTimeOffset.UtcNow), HuntLife.Alive,
                new(Monster,55,true,false),null,13), null, false);
            using var provider = new WowSkillSnapshotProvider(reader, log, input);
            var game = new DmaHuntSession(provider, input, input);
            var rotation = new SkillRotation(new() { Enabled = true, Rogue = new() { Enabled = true },
                OpeningEnabled = true, Opening = [new(2764, "投掷")], Priority = [new(1752, "邪恶攻击")] },
                game, log, clock, huntOpening: true) { Learning = learning };
            await rotation.TickAsync(await game.ReadAsync(default), default);
            clock.Advance(3200);
            reader.Combat = new(first with { GameTick = 3300 }, true);
            var tick = await game.ReadAsync(default);
            reader.Combat = new(first with { GameTick = 3350, Cooldowns = [new(2764, 3200, 800, 0, 0, 0, 0, 0, 0)] }, true);
            if (preflight) await rotation.TickAsync(tick, default);
            else rotation.ObserveOpeningThrow(await game.ReadAsync(default));
            learning.Kill(Game, Monster);
            Check(input.Keys.Count == 1 && sink.Battle!.Steps is [{ SpellId: 2764, Feedback: "confirmed" }],
                $"首发冷却已确认，不能误记为 kill_pending，临发={preflight}");
            var timeline = JsonSerializer.Deserialize<BattleTimeline>(sink.Battle!.Timeline!)!;
            Check(timeline.Observations is [{ RetryCount: 0, After.Tick: 3350 }]);
        }
    }

    internal static async Task ThrowRetryPreflightAsync()
    {
        var settings = new AccountSkillSettings { Enabled = true, Rogue = new() { Enabled = true },
            OpeningEnabled = true, Opening = [new(2764, "投掷")], Priority = [new(1752, "邪恶攻击")] };
        var first = Frame(100) with
        {
            Keys = ImmutableDictionary<uint,string?>.Empty.Add(2764, "D4"), TargetDistance = 25,
            Rogue = new(105, 105, 0, 55, 55, false),
            OpeningSkills = ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready))
        };
        var failures = new List<string>();
        foreach (var mode in new[] { "cooldown", "damage", "casting", "distance", "late_guard", "late_game",
            "binding", "short_read", "target", "red", "partial" })
        {
            var clock = new TestClock();
            var reader = new FakeReader { Combat = new(first, true) };
            var keyboard = new RecordingKeyboard();
            var log = new InMemoryAppLogger();
            using var provider = new WowSkillSnapshotProvider(reader, log, keyboard);
            var rotation = new SkillRotation(settings, provider, log, clock, huntOpening: true);
            await rotation.TickAsync(await provider.ReadAsync(default), default);
            Check(keyboard.Keys.SequenceEqual(["D4"]));
            clock.Advance(3100);
            var next = first with { GameTick = 3200 };
            reader.Combat = new(next, true);
            var decision = await provider.ReadAsync(default);
            var last = next with { GameTick = 3300 };
            reader.Combat = new(mode switch
            {
                "cooldown" => last with { Cooldowns = [new(2764, 3100, 800, 0, 0, 0, 0, 0, 0)] },
                "damage" => last with { Rogue = first.Rogue! with { Health = 45 } },
                "casting" => last with { CastingSpell = 2764, CastStart = 3200, CastEnd = 3700 },
                "distance" => last with { TargetDistance = 30.1f },
                "late_game" => last with { GameTick = 8100 },
                "target" => last with { Target = Guid.NewGuid() },
                "red" => last with { OpeningSkills = first.OpeningSkills!.SetItem(2764, new(null, SkillReadiness.OutsideSkillRange)) },
                "partial" => last with { OpeningSkills = first.OpeningSkills!.Clear() },
                "binding" => last with { OpeningSkills = first.OpeningSkills!.SetItem(2764, new("D7", SkillReadiness.Ready)) },
                _ => last
            }, mode != "partial");
            reader.Error = mode == "short_read";
            await rotation.TickAsync(decision, default, beforeOpeningInput: _ =>
            {
                if (mode == "late_guard") clock.Advance(5100);
                return Task.FromResult(true);
            });
            if (keyboard.Keys.Count != 1) failures.Add(mode + " dispatched");
            if (mode is "distance" or "late_game" or "late_guard" or "target" or "red") continue;
            reader.Error = false;
            reader.Combat = new(next with { GameTick = 4500 }, true);
            clock.Advance(1300);
            await rotation.TickAsync(await provider.ReadAsync(default), default);
            if (keyboard.Keys.Count != (mode is "binding" or "short_read" or "partial" ? 2 : 1)) failures.Add(mode + " next frame");
            if (mode == "cooldown" && !log.Entries.Any(e => e.EventName == "skill.cast.confirmed"))
                failures.Add("missing late confirmation");
        }
        Check(failures.Count == 0, string.Join(", ", failures));
    }

    internal static async Task RogueOpeningRetryAsync()
    {
        var settings = new AccountSkillSettings { Enabled = true, Rogue = new() { Enabled = true },
            OpeningEnabled = true, Opening = [new(2764, "投掷")], Priority = [new(1752, "邪恶攻击")] };
        var first = Frame(100) with
        {
            Keys = ImmutableDictionary<uint,string?>.Empty.Add(2764, "D4"), TargetDistance = 25,
            Rogue = new(105, 105, 0, 55, 55, false),
            OpeningSkills = ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764, new("D4", SkillReadiness.Ready))
        };
        foreach (var mode in new[] { "retry", "timeout", "confirmed", "casting", "damage", "near", "far", "guard", "blocked" })
        {
            var clock = new TestClock();
            var session = new FakeSession(first);
            var rotation = new SkillRotation(settings, session, NoOpAppLogger.Instance, clock, huntOpening: true);
            await rotation.TickAsync(first, default);
            clock.Advance(3100);
            await rotation.TickAsync(first, default);
            Check(session.Sent.Count == 1);
            var next = first with { GameTick = 3200, TargetDistance = 28 };
            session.Frame = mode switch
            {
                "confirmed" => next with { Cooldowns = [new(2764,0,0,0,0,0,133,3000,1500)] },
                "casting" => next with { CastingSpell = 2764, CastStart = 3150, CastEnd = 3650 },
                "damage" => next with { Rogue = first.Rogue! with { Health = 40 } },
                "blocked" => next with { BlockedByClaim = true },
                "near" or "far" => next with { OpeningSkills = first.OpeningSkills!.SetItem(2764,
                    new(null, SkillReadiness.OutsideSkillRange, mode == "near" ? null : 30f)) },
                _ => next
            };
            await rotation.TickAsync(session.Frame, default, beforeOpeningInput: _ => Task.FromResult(mode != "guard"));
            if (mode is "far" or "guard")
            {
                Check(session.Sent.Count == 1 && rotation.HasPendingAction);
                session.Frame = next with { GameTick = 3400, TargetDistance = 25 };
                await rotation.TickAsync(session.Frame, default);
            }
            var retry = mode is "retry" or "timeout" or "far" or "guard";
            Check(session.Sent.Count == (retry ? 2 : 1));
            if (mode is "confirmed" or "near") Check(rotation.RogueMeleePhase(next));
            if (!retry) continue;
            clock.Advance(3200);
            session.Frame = next with { GameTick = 6600, Cooldowns = mode == "timeout" ? [] :
                [new(2764,0,0,0,0,0,133,3600,1500)] };
            await rotation.TickAsync(session.Frame, default);
            Check(session.Sent.Count == 2 && rotation.RogueMeleePhase(next));
        }
    }

    internal static async Task RogueOpeningAsync()
    {
        var settings = new AccountSkillSettings { Enabled=true, Rogue=new(){Enabled=true},
            OpeningEnabled=true, Opening=[new(2764,"投掷")],
            Priority=[new(2098,"刺骨"),new(1752,"邪恶攻击")] };
        var frame = Frame(100) with
        {
            Keys=ImmutableDictionary<uint,string?>.Empty.Add(2764,"D4"),
            Rogue=new(105,105,0,55,55,false),
            OpeningSkills=ImmutableDictionary<uint,OpeningSkillStatus>.Empty.Add(2764,new("D4",SkillReadiness.Ready))
        };
        var session = new FakeSession(frame);
        var rotation = new SkillRotation(settings,session,NoOpAppLogger.Instance,huntOpening:true);
        Check(rotation.HasReadyOpening(frame));
        await rotation.TickAsync(frame,default);
        Check(session.Sent.SequenceEqual([2764u]));
        var casting = frame with { GameTick=200,CastingSpell=2764,CastStart=100,CastEnd=1100 };
        session.Frame=casting;
        await rotation.TickAsync(casting,default);
        Check(session.Sent.Count==1 && rotation.HasPendingAction);
        var completed = frame with { GameTick=1200,GlobalCooldown=true,
            Cooldowns=[new(2764,0,0,0,0,0,133,100,1500)] };
        session.Frame=completed;
        await rotation.TickAsync(completed,default);
        var near=frame with { GameTick=2200,Keys=frame.Keys.Add(1752,"D2") };
        session.Frame=near;
        await rotation.TickAsync(near,default);
        Check(session.Sent.SequenceEqual([2764u,1752u]));
        var other=near with { GameTick=2400,Target=Guid.NewGuid() };
        session.Frame=other;
        await rotation.TickAsync(other,default);
        Check(session.Sent.SequenceEqual([2764u,1752u,2764u]));
        var plan = StartupSkillConfiguration.ForClass(new() { Skills=settings },4,
            new(1,[new(1752,"邪恶攻击",false)],[new(2,false,SkillBarActionKind.Spell,1752,["D2"])]));
        Check(plan.Skills.OpeningEnabled && plan.Skills.Opening.SequenceEqual(settings.Opening));
    }

    internal static async Task RogueFeedbackAsync()
    {
        var book = new SkillCatalog(1, [new(1752,"邪恶攻击",false),new(2098,"刺骨",false)],
            [new(2,false,SkillBarActionKind.Spell,1752,["D2"]),new(3,false,SkillBarActionKind.Spell,2098,["D3"])]);
        var automatic = StartupSkillConfiguration.ForClass(new()
        {
            AutoHuntEnabled=true, Skills=new() { Enabled=true, SelectionMode=SkillSelectionMode.Automatic }
        },4,book);
        var baseline = Frame(100) with
        {
            Keys = ImmutableDictionary<uint,string?>.Empty.Add(1752,"D2").Add(2098,"D3"),
            Rogue = new(105,105,0,50,55,false)
        };
        var reader = new FakeReader { Combat = new(baseline,true) };
        var keyboard = new RecordingKeyboard();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, keyboard);
        var published = await provider.ReadAsync(default);
        reader.Combat = new(baseline with { Rogue = baseline.Rogue with { Points = 1 } },true);
        Check(await provider.TryCastAsync(published,1752,default) is null && keyboard.Keys.Count == 0);
        reader.Error = true;
        Check(await provider.TryCastAsync(published,1752,default) is null && keyboard.Keys.Count == 0);
        var session = new FakeSession(baseline);
        var rotation = new SkillRotation(automatic.Skills, session, NoOpAppLogger.Instance);
        async Task Tick(SkillCombatFrame frame)
        {
            session.Frame = frame;
            await rotation.TickAsync(frame,default);
        }
        await Tick(baseline);
        await Tick(baseline);
        await Tick(baseline with { GameTick=200, GlobalCooldown=true });
        Check(session.Sent.Count == 1 && rotation.HasPendingAction);
        var gained = baseline with { GameTick=301, Rogue=baseline.Rogue with { Points=1, Energy=60 } };
        await Tick(gained);
        Check(!rotation.HasPendingAction);
        await Tick(gained with { GameTick=1300 });
        Check(session.Sent.SequenceEqual([1752u,1752u]));
        await Tick(gained with { GameTick=1400, CanFight=false });
        Check(!rotation.HasPendingAction);
        for (uint i=0;i<20;i++) await Tick(baseline with { GameTick=2000+i*1000 });
        Check(session.Sent.Count == 5);
        Check(!rotation.HasPendingAction, "第三次无效果仍应结束等待，不得无限挂起。");
        await Tick(baseline with { GameTick = 22000, Rogue = baseline.Rogue with { Health = 45, Energy = 80 } });
        Check(session.Sent.Count == 5 && !rotation.HasPendingAction, "普通掉血和能量变化不能重启失败循环。");
        var rebound = baseline with { GameTick = 23000, Keys = baseline.Keys.SetItem(1752, "D8") };
        await Tick(rebound);
        Check(session.Sent.Count == 6 && rotation.HasPendingAction, "已有新绑定时允许重新决策。");
        await Tick(rebound with { GameTick = 23100, Rogue = gained.Rogue });
        Check(!rotation.HasPendingAction, "新绑定反馈应恢复正常轮转。");

        foreach (var recovery in new[] { "points", "execute", "target" })
        {
            rotation.Reset();
            session.Sent.Clear();
            var two = baseline with { Rogue = baseline.Rogue with { Points = 2 } };
            for (uint i = 0; i < 12; i++) await Tick(two with { GameTick = 25000 + i * 1000 });
            Check(session.Sent.Count == 3 && !rotation.HasPendingAction, "未改绑的失败技能只允许两次重新决策。");
            var fresh = recovery switch
            {
                "points" => two with { Rogue = two.Rogue with { Points = 3 } },
                "execute" => two with { Rogue = two.Rogue with { Health = 8 } },
                _ => two with { Target = Guid.NewGuid() }
            };
            await Tick(fresh with { GameTick = 38000 });
            await Tick(fresh with { GameTick = 38100 });
            Check(session.Sent.Count == 4 && session.Sent[^1] == (recovery == "execute" ? 2098u : 1752u) &&
                rotation.HasPendingAction, $"真实状态变化后应恢复原有技能决策 {recovery}");
        }
        await RoguePreferenceTests.ExhaustedRogueFeedbackAsync();
    }

    internal static async Task ProviderAndGuardAsync()
    {
        var reader = new FakeReader { Combat = new(Frame(100), true) };
        var keyboard = new RecordingKeyboard();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, keyboard);
        var original = await provider.ReadAsync(default);
        reader.Combat = new(Frame(104) with { Keys = ImmutableDictionary<uint, string?>.Empty.Add(3044, "Alt+D4") }, false);
        var merged = await provider.ReadAsync(default);
        Check(merged.ReadyKey(3044) == "Alt+D4" && merged.ReadyKey(1978) == "D3");
        Check(await provider.TryCastAsync(original, 3044, default) is null && keyboard.Keys.Count == 0);
        Check(await provider.TryCastAsync(merged, 1978, default) is null && keyboard.Keys.Count == 0);
        Check(await provider.TryCastAsync(merged, 3044, default) is not null && keyboard.Keys.SequenceEqual(["Alt+D4"]));
        reader.Error = true;
        var retained = await provider.ReadAsync(default);
        Check(retained.ReadyKey(3044) == "Alt+D4" && await provider.TryCastAsync(retained, 3044, default) is null);
        var other = Game with { Player = Guid.NewGuid() };
        reader.Scope = other;
        using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        await Cancelled(() => provider.ReadAsync(wait.Token));
        reader.Error = false;
        reader.Combat = new(Frame(140) with { Session = other, Target = Guid.NewGuid(), Keys = ImmutableDictionary<uint, string?>.Empty }, true);
        var next = await provider.ReadAsync(default);
        Check(next.Session == other && next.Keys.Count == 0 && keyboard.Keys.Count == 1);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Cancelled(() => provider.TryCastAsync(merged, 3044, cancelled.Token));
    }

    private static async Task Cancelled(Func<Task> operation)
    {
        try { await operation(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Expected skill operation cancellation.");
    }

    internal static async Task CatalogSnapshotsAsync()
    {
        var first = new SkillCatalog(1, [new(3044, "奥术射击", false)], [new(2, false, SkillBarActionKind.Spell, 3044, ["D2", "Shift+F7"])]);
        var reader = new FakeReader { Catalog = new(first, true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var published = await provider.ReadCatalogAsync(default);
        Check(published == (first with { Session = Game }));
        reader.Catalog = new(first with { Slots = [first.Slots[0] with { Keys = ["D3"] }] }, false)
        { UnobservedSkillKeys = [(2, false)], ConfirmedSkillKeys = ["D2", "D3"] };
        Check((await provider.ReadCatalogAsync(default)).Slots[0].Keys.SequenceEqual(["D3", "Shift+F7"]));
        var carried = JsonSerializer.Deserialize<SkillCatalog>(JsonSerializer.Serialize(published))!;
        using var nextPreview = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, initialCatalog: carried);
        Check((await nextPreview.ReadCatalogAsync(default)).Slots[0].Keys.SequenceEqual(["D3", "Shift+F7"]));
        reader.Catalog = new(first with { MainPage = 2, Slots = [first.Slots[0] with { Keys = [] }] }, false)
        { UnobservedSkillKeys = [(2, false)] };
        Check((await provider.ReadCatalogAsync(default)).Slots[0].Keys.IsEmpty);
        reader.Catalog = new(first, true);
        await provider.ReadCatalogAsync(default);
        reader.Scope = Game with { Player = Guid.NewGuid() };
        reader.Catalog = new(first with { Slots = [first.Slots[0] with { Keys = [] }] }, false)
        { UnobservedSkillKeys = [(2, false)] };
        Check((await provider.ReadCatalogAsync(default)).Slots[0].Keys.IsEmpty);
        using var switchedPreview = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, initialCatalog: carried);
        Check((await switchedPreview.ReadCatalogAsync(default)).Slots[0].Keys.IsEmpty);
        reader.Scope = Game;
        reader.CatalogRead = () =>
        {
            reader.Scope = Game with { Player = Guid.NewGuid() };
            reader.CatalogRead = null;
            throw new IOException("角色切换期间按键读取失败");
        };
        using var interruptedPreview = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, initialCatalog: carried);
        var afterSwitch = await interruptedPreview.ReadCatalogAsync(default);
        Check(afterSwitch.Session == reader.Scope && afterSwitch.Slots[0].Keys.IsEmpty);
        reader.Catalog = new(first, true);
        await provider.ReadCatalogAsync(default);
        reader.Catalog = new(first with { Slots = [first.Slots[0] with { Keys = [] }] }, true);
        Check((await provider.ReadCatalogAsync(default)).Slots[0].Keys.IsEmpty);
        reader.Catalog = new(first with { Learned = [], Slots = [] }, true);
        Check((await provider.ReadCatalogAsync(default)).Learned.IsEmpty);
    }

    internal static async Task ShortSpellBookChainAsync()
    {
        const uint firstSpell = 3044;
        var secondSpell = Enumerable.Range(3045, 20).Select(value => (uint)value)
            .First(id => ((WowSkillMemory.Mix(id) ^ WowSkillMemory.Mix(firstSpell)) & 1) != 0);
        const ulong bucketsAddress = 0x20000;
        const ulong firstAddress = 0x21000;
        const ulong secondAddress = 0x22000;
        var header = new byte[0x70];
        WriteUInt64LittleEndian(header.AsSpan(0x58), 2);
        WriteUInt64LittleEndian(header.AsSpan(0x60), bucketsAddress);
        WriteUInt64LittleEndian(header.AsSpan(0x68), 2);
        var buckets = new byte[16];
        WriteUInt64LittleEndian(buckets.AsSpan((int)(WowSkillMemory.Mix(firstSpell) & 1) * 8), firstAddress);
        WriteUInt64LittleEndian(buckets.AsSpan((int)(WowSkillMemory.Mix(secondSpell) & 1) * 8), secondAddress);
        var failed = true;
        var book = new WowSkillBook(new WowSkillMemory(0, null!, (address, size) =>
        {
            if (address == bucketsAddress) return buckets;
            if (address == secondAddress && failed) throw new IOException("short spell book row");
            var row = new byte[size];
            WriteUInt32LittleEndian(row.AsSpan(8), address == firstAddress ? firstSpell : secondSpell);
            return row;
        }));
        var pages = new byte[8192];
        var pageHeader = (byte[])header.Clone();
        WriteUInt64LittleEndian(pageHeader.AsSpan(0x58), 1024);
        WriteUInt64LittleEndian(pageHeader.AsSpan(0x68), 1);
        var bucket = (int)(WowSkillMemory.Mix(firstSpell) & 1023);
        WriteUInt64LittleEndian(pages.AsSpan(bucket * 8), 0x40000);
        var partialBook = new WowSkillBook(new WowSkillMemory(0, null!, (address, size) =>
        {
            if (address == 0x40000)
            {
                var row = new byte[12];
                WriteUInt32LittleEndian(row.AsSpan(8), firstSpell);
                return row;
            }
            if (size > 4096 || (int)(address - bucketsAddress) / 4096 != bucket / 512)
                throw new IOException("unrelated bucket page");
            return pages.AsSpan((int)(address - bucketsAddress), size).ToArray();
        }));
        var partial = partialBook.ReadPlayerBook(pageHeader, default);
        Check(!partial.Complete && partial.Skills.SetEquals([firstSpell]));
        var incomplete = book.ReadPlayerBook(header, default);
        Check(!incomplete.Complete && incomplete.Skills.SetEquals([firstSpell]));
        failed = false;
        var complete = book.ReadPlayerBook(header, default);
        Check(complete.Complete && complete.Skills.SetEquals([firstSpell, secondSpell]));
        Array.Clear(buckets);
        WriteUInt64LittleEndian(buckets.AsSpan((int)(WowSkillMemory.Mix(firstSpell) & 1) * 8), secondAddress);
        try
        {
            book.ReadPlayerBook(header, default);
            throw new InvalidOperationException("错桶记录应被拒绝。");
        }
        catch (InvalidDataException error)
        {
            Check(error.Message.Contains($"bucket_mismatch id={secondSpell} ") &&
                error.Message.Contains("expected=") && error.Message.Contains("row="));
        }

        LearnedSkill first = new(firstSpell, "普通技能一", false);
        LearnedSkill second = new(secondSpell, "普通技能二", false);
        LearnedSkill pet = new(17253, "宠物技能", true);
        var reader = new FakeReader { Catalog = new(new(1, [first, second, pet], []), true) };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        await provider.ReadCatalogAsync(default);
        reader.Catalog = new(new(1, [first], []), false) { PlayerBookComplete = false };
        Check((await provider.ReadCatalogAsync(default)).Learned.SequenceEqual([first, second]));
        reader.Scope = Game with { Player = Guid.NewGuid() };
        Check((await provider.ReadCatalogAsync(default)).Learned.SequenceEqual([first]));
        reader.Catalog = new(new(1, [], []), true);
        Check((await provider.ReadCatalogAsync(default)).Learned.IsEmpty);
    }

    private static SkillCombatFrame Frame(uint tick) => new(Game, Monster, true, tick, 0, 0, 0, 0, 0, 0, false, [],
        ImmutableDictionary<uint, string?>.Empty.Add(3044, "D2").Add(1978, "D3").Add(5116, "D1"));

    private sealed class FakeSession(SkillCombatFrame frame) : ISkillCombatSession
    {
        public SkillCombatFrame Frame = frame;
        public TimeSpan LastCastInputDuration { get; init; }
        public List<uint> Sent { get; } = [];
        public Task<SkillCombatFrame> ReadAsync(CancellationToken token) => Task.FromResult(Frame);
        public Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected, uint spellId, CancellationToken token,
            bool opening = false, bool melee = false, CombatPreferences style = default,
            Func<SkillCombatFrame, bool>? confirmCast = null)
        {
            if (confirmCast?.Invoke(Frame) == false) return Task.FromResult<SkillCombatFrame?>(null);
            Check(expected.ReadyKey(spellId) is not null);
            Sent.Add(spellId);
            return Task.FromResult<SkillCombatFrame?>(Frame);
        }
    }

    internal static async Task MeleeStartGuardAsync()
    {
        var reader = new FakeReader();
        var keyboard = new RecordingKeyboard();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, keyboard);
        SkillObservation<SkillCombatFrame> Sample(uint mode, float distance = 3.7f, string key = "D7",
            bool missed = false, bool special = false, Guid? target = null)
        {
            var frame = Frame(100) with { Target = target ?? Monster };
            var slot = new SkillBarEntry(1, false, SkillBarActionKind.Spell, 6603, [key]);
            return new(frame, true)
            {
                TargetReadings = new(frame.Target, true, false, false, Guid.Empty, []),
                AttackMissed = missed,
                CombatActions = new(100, [], distance, 3, true, true, 1, special, 1, [0], [1], [],
                    Attack: missed ? null : new(mode, [slot]))
            };
        }
        reader.Combat = Sample(0);
        var ready = await provider.ReadAsync(default);
        Check(ready.MeleeStartKey == "D7" && !ready.HasReadySkill);
        Check((ready with { CastingSpell = 123, GlobalCooldown = true }).MeleeStartKey == "D7");
        Check((ready with { BlockedByClaim = true }).MeleeStartKey is null);
        reader.Combat = Sample(0, missed: true);
        Check((await provider.ReadAsync(default)).Attack == ready.Attack);
        foreach (var blocked in new[] { reader.Combat, Sample(2), Sample(6), Sample(8), Sample(0, 5.1f),
            Sample(0, key: "D8"), Sample(0, special: true), Sample(0, target: Guid.NewGuid()) })
        {
            reader.Combat = blocked;
            Check(await provider.TryCastAsync(ready, 6603, default, melee: true) is null);
        }
        SkillObservation<SkillCombatFrame> WithShot(bool? inRange)
        {
            var sample = Sample(0);
            return sample with
            {
                CombatActions = sample.CombatActions! with
                {
                    Spells = [new(3044, false, [], new(8, 35, 0), true, HotkeyInRange: inRange, CheckShot: true)]
                }
            };
        }
        reader.Combat = WithShot(false);
        var close = await provider.ReadAsync(default);
        Check(close.HunterRange == HunterRange.TooClose && close.MeleeStartKey == "D7");
        Check(keyboard.Keys.Count == 0);
        foreach (var sample in new[] { WithShot(true), WithShot(null), WithShot(false), Sample(0, 5f) })
        {
            reader.Combat = sample;
            Check(await provider.TryCastAsync(close, 6603, default, melee: true) is not null);
        }
        Check(keyboard.Keys.SequenceEqual(["D7", "D7", "D7", "D7"]));
    }

    private sealed class FakeReader : IWowSkillObservationSource, IWowPositionObservationSource
    {
        internal Func<SkillObservation<RoutePosition>>? PositionRead;
        public SkillObservation<RoutePosition> ObservePosition(SkillGameSession session, CancellationToken token) =>
            PositionRead?.Invoke() ?? new(new(session.Map, default, DateTimeOffset.UtcNow), true);
        public SkillGameSession? Scope = Game;
        public bool Error;
        public SkillObservation<SkillCombatFrame> Combat = null!;
        public SkillObservation<SkillCatalog> Catalog = null!;
        public Func<SkillObservation<SkillCatalog>>? CatalogRead;
        public SkillGameSession? GetSession() => Scope;
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession scope, CancellationToken token) =>
            CatalogRead?.Invoke() ?? Catalog;
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession scope, CancellationToken token) =>
            Error ? throw new IOException("short capture") : Combat;
    }

    private sealed class StartupBindingReader(params uint[] spells) : IWowSkillObservationSource
    {
        private SkillGameSession? _prepared;
        private WowCombatBindings _bindings = new();
        public SkillGameSession Scope = Game;
        public Guid Target = Monster;
        public int Page = 1;
        public bool Special;
        public float Distance = 30;
        public bool Melee;
        private static readonly WowSpellRange Range = new(8, 35, 0);
        public SkillCooldown? Cooldown;
        public byte[] Requirements { get; } = Enumerable.Repeat((byte)1, 408).ToArray();
        public byte[] Resources { get; } = new byte[408];
        public int CatalogReads { get; private set; }
        public Func<SkillObservation<SkillCatalog>> CatalogRead = null!;
        public bool NeedsCombatBindings => _bindings.NeedsCatalog;
        public SkillGameSession? GetSession() => Scope;

        public void PrepareSession(SkillGameSession session)
        {
            if (_prepared == session) return;
            _prepared = session;
            _bindings = new();
            _bindings.Configure(spells);
        }

        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token)
        {
            CatalogReads++;
            return CatalogRead();
        }

        public void AcceptStartupBindings(PublishedWowSnapshot<StartupBindingSnapshot> publication) =>
            _bindings.Accept(publication);

        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token)
        {
            var frame = Frame(100) with { Target = Target, Session = session };
            var keys = ImmutableDictionary.CreateBuilder<uint, string?>();
            var readiness = ImmutableDictionary.CreateBuilder<uint, RangedSkillStatus>();
            var meleeReadiness = ImmutableDictionary.CreateBuilder<uint, SkillReadiness>();
            var range = Melee ? new WowSpellRange(0, 5, 0) : Range;
            foreach (var spell in spells)
            {
                var (key, reason, action) = WowCombatBindings.Resolve(_bindings.Slots(spell), Requirements, Resources);
                reason = _bindings.PageBlock(Page, Special) ?? reason;
                if (reason == SkillReadiness.Ready && Cooldown is { } cooldown && cooldown.Blocks(frame.GameTick, spell, 0))
                    reason = SkillReadiness.Cooldown;
                if (reason == SkillReadiness.Ready && !range.Contains(Distance, 0)) reason = SkillReadiness.OutsideSkillRange;
                keys[spell] = reason == SkillReadiness.Ready ? key : null;
                if (Melee) meleeReadiness[spell] = reason;
                else readiness[spell] = new(reason, Distance, Action: action);
            }
            return new(frame with
            {
                Keys = keys.ToImmutable(), RangedReadiness = readiness.ToImmutable(),
                MeleeReadiness = meleeReadiness.ToImmutable(), MeleeDistance = Melee ? Distance : null
            }, true);
        }
    }

    private sealed class RecordingKeyboard : IKeyboardInput
    {
        public List<string> Keys { get; } = [];
        public Task<OperationResult> PressKeyAsync(string key, TimeSpan holdDuration, CancellationToken token)
        {
            Keys.Add(key);
            return Task.FromResult(OperationResult.Ok());
        }
        public Task<OperationResult> KeyDownAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> KeyUpAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> MouseDownAsync(InputMouseButton button, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> MouseUpAsync(InputMouseButton button, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> MoveMouseRelativeAsync(int x, int y, CancellationToken token) => throw new NotSupportedException();
        public Task<OperationResult> ScrollMouseAsync(int delta, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class TestClock : TimeProvider
    {
        private long _milliseconds;
        public void Advance(long ms) => _milliseconds += ms;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(_milliseconds);
        public override long GetTimestamp() => _milliseconds;
        public override long TimestampFrequency => 1000;
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? expression = null)
    {
        if (!condition) throw new InvalidOperationException($"技能用例失败 · {expression}");
    }
}
