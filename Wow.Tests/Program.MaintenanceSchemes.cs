using System.Text.Json;
using System.Reflection;
using Wow.Application.Accounts;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
    private static void SharedBagCompatibility()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var a = accounts.Add(Profile(1), "甲", fixture.Online);
        var b = accounts.Add(Profile(2), "乙", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var store = new JsonAccountProfileStore(fixture.AccountsPath);
        var first = new BagFilterSettings
        {
            Keep = [" 留下 "], Sell = ["冲突", "轻皮", "Wool"], Discard = ["破布"],
            Auction = ["铜矿"], AuctionPriceModes = new Dictionary<string, AuctionPriceMode> { ["铜矿"] = AuctionPriceMode.Manual }
        };
        var second = new BagFilterSettings
        {
            Keep = ["留下"], Sell = ["wool"], Discard = ["冲突", "留下"], Auction = ["轻皮", "铜矿"],
            SellGreenEquipment = true
        };
        var old = store.Load().Select(p => p with
        {
            Automation = new() { Maintenance = new() { BagFilter = p.Id == a ? first : second } }
        }).ToArray();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        File.WriteAllText(fixture.AccountsPath, JsonSerializer.Serialize(new { version = 1, profiles = old }, options));
        var baseline = SharedBagRules.Rules(accounts.Load().First());
        Require(baseline.Keep.SequenceEqual(["留下", "冲突"]) && baseline.Sell.SequenceEqual(["Wool"]) &&
            baseline.Discard.SequenceEqual(["破布"]) && baseline.Auction!.SequenceEqual(["铜矿", "轻皮"]) &&
            baseline.AuctionPriceModes!["铜矿"] == AuctionPriceMode.Manual);
        Require(store.ReadPublished().All(p => SharedBagRules.SameLists(baseline, SharedBagRules.Rules(p))));
        var initial = accounts.Load().Last();
        AccountRunConfiguration Resolve(AccountProfile profile) =>
            AccountRunConfiguration.FromLocal(profile.Automation, null, null);
        long revision = 1;
        var worker = new WorkerLiveSettings(initial, Resolve(initial), revision, () => revision, _ =>
        {
            var updated = store.ReadPublished().Single(p => p.Id == b);
            return Task.FromResult((updated, Resolve(updated)));
        }, NoOpAppLogger.Instance);
        using var other = new AccountSettingsForm(initial, accounts, schemes);
        other.Opacity = 0;
        other.ShowInTaskbar = false;
        other.Show();
        var tabs = Find<TabControl>(other, "accountSettingsTabs");
        tabs.SelectedTab = Find<TabPage>(other, "maintenanceSettingsPage");
        var grid = Find<DataGridView>(other, "maintenanceBagKeep");
        grid.Rows.Add("草稿");
        accounts.SaveBagAssignments(a, new HashSet<string> { "破布" }, new() { Sell = ["破布", "不要保存"] });
        revision++;
        Require(worker.Filter(baseline) is { Sell: ["Wool", "破布"], Discard: [], SellGreenEquipment: true } &&
            worker.Pending is null);
        other.RefreshSharedBagLists(SharedBagRules.Rules(accounts.Load().Last()));
        Require(grid.Rows.Cast<DataGridViewRow>().Any(r => Equals(r.Cells["item"].Value, "草稿")) &&
            Find<DataGridView>(other, "maintenanceBagDiscard").Rows.Count == 0);
        var stale = baseline with { Sell = [], Keep = [.. baseline.Keep, "草稿"], SellGreenEquipment = true };
        accounts.SaveConfiguration(b, "", new() { Maintenance = new() { BagFilter = stale } }, schemes, bagBaseline: baseline);
        using var document = JsonDocument.Parse(File.ReadAllText(fixture.AccountsPath));
        Require(document.RootElement.GetProperty("version").GetInt32() == 1);
        var legacy = document.RootElement.GetProperty("profiles").Deserialize<AccountProfile[]>(options)!;
        Require(legacy.All(p => SharedBagRules.Rules(p) is { Sell: ["破布"], Discard: [], Keep: ["留下", "冲突", "草稿"] } &&
            SharedBagRules.Rules(p).SellGreenEquipment == (p.Id == b)));
        accounts.SaveConfiguration(a, "", new(), schemes);
        accounts.Add(Profile(3), "丙", fixture.Online);
        Require(accounts.Load().All(p => SharedBagRules.Rules(p) is { Keep: [], Sell: [], Discard: [], Auction: null }));
    }

    private static void MaintenanceSchemeCompatibility()
    {
        var reference = Guid.Parse("b2182141-857f-4fb7-9bee-84bd35f6f920");
        var raw = $$$$"""
            {"Maintenance":{"SchemeId":"{{{{reference:D}}}}","ArrowRestockThreshold":200,
                "BagFilter":{"Keep":["皮革"],"SellWhiteEquipment":true}}}
            """;
        var settings = JsonSerializer.Deserialize<AccountAutomationSettings>(raw)!.Normalize();
        using var saved = JsonDocument.Parse(JsonSerializer.Serialize(new AccountScheme("21级猎人", settings)));
        var maintenance = saved.RootElement.GetProperty("Settings").GetProperty("Maintenance");
        Require(maintenance.TryGetProperty("SchemeId", out var scheme) && scheme.GetGuid() == reference);
        Require(maintenance.GetProperty("ArrowRestockThreshold").GetInt32() == 200 && settings.Maintenance.BagFilter.Keep.SequenceEqual(["皮革"]));

        var legacy = JsonSerializer.Deserialize<AccountAutomationSettings>("""
            {"Maintenance":{"CleanupNpc":{"EntryId":7,"Name":"清包商人","MapId":1,"Position":{"X":9,"Y":8,"Z":7}},
              "ArrowRestockThreshold":400,"BagFilter":{"Sell":["灰色物品"]}}}
            """)!.Normalize();
        Require(legacy.Maintenance.CleanupNpc?.EntryId == 7 && legacy.Maintenance.AuctionNpc is null &&
            legacy.Maintenance.ArrowRestockThreshold == 400 &&
            legacy.Maintenance.BagFilter.Sell.SequenceEqual(["灰色物品"]));
        using var legacyJson = JsonDocument.Parse(JsonSerializer.Serialize(legacy));
        Require(!legacyJson.RootElement.GetProperty("Maintenance").TryGetProperty("SchemeId", out _));
    }

    private static async Task MaintenanceSchemeCompositionAsync()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var store = new JsonMaintenanceSchemeStore(paths.MaintenanceSchemes);
        var accounts = fixture.NewAccounts();
        var first = accounts.Add(Profile(1), "", fixture.Online);
        var second = accounts.Add(Profile(2), "", fixture.Online);
        var accountSchemes = new JsonAccountSchemeStore(paths.AccountSchemes);
        var original = new MaintenanceNpcSettings(
            new(311, "清包商人", 1) { Position = new(11, 12, 13) },
            new(312, "修理商人", 1) { Position = new(21, 22, 23), CanRepair = true, SellsGoods = false },
            new(313, "补给商人", 1) { Position = new(31, 32, 33) }, 200);
        var draft = store.Save("  阿瑟罗克  ", original);
        Require(draft.Id != Guid.Empty && draft.Name == "阿瑟罗克" && draft.Npcs == original);
        using (var json = JsonDocument.Parse(File.ReadAllText(paths.MaintenanceSchemes)))
        {
            var payload = json.RootElement.GetProperty("profiles")[0].GetProperty("npcs");
            Require(payload.EnumerateObject().Select(property => property.Name).ToHashSet()
                .SetEquals(["cleanupNpc", "repairNpc", "arrowNpc", "arrowRestockThreshold"]));
        }
        Expect<InvalidOperationException>(() => store.Save("阿瑟罗克", original));

        Save(first, "21级猎人", "轻皮");
        Save(second, "25级猎人", "亚麻布");
        var auctioneer = new CleanupNpcBinding(314, "拍卖师", 1)
            { Position = new(40, 41, 42), SellsGoods = false, CanAuction = true };
        var changed = original with { AuctionNpc = auctioneer, ArrowRestockThreshold = 400 };
        Require((changed with { AuctionNpc = original.CleanupNpc }).Normalize().AuctionNpc is null &&
            (changed with { AuctionNpc = auctioneer with { Position = null } }).Normalize().AuctionNpc is null);
        var updated = store.Save("阿瑟罗克新名", changed, draft);
        Require(updated.Id == draft.Id);
        Expect<InvalidOperationException>(() => store.Save("过期编辑", original, draft));

        using var cloud = new CloudPlanClient(paths, new WowServiceEnvironment(_ => null));
        foreach (var saved in accounts.Load())
        {
            var runtime = await AccountRunConfiguration.ResolveAsync(saved, cloud, null!, null!, NoOpAppLogger.Instance,
                default, store);
            Require(MaintenanceNpcSettings.From(runtime.Automation.Maintenance) == changed &&
                runtime.Automation.Maintenance.BagFilter.Keep.SequenceEqual(["亚麻布"]) &&
                runtime.Automation.Maintenance.BagFilter.SellWhiteEquipment);
            Require(MaintenanceNpcSettings.From(saved.Automation.Maintenance) == original);
        }
        var whole = accountSchemes.Load().Single(row => row.Name == "21级猎人");
        var imported = AccountRunConfiguration.FromLocal(whole.Settings, null, null, new JsonMaintenanceSchemeStore(paths.MaintenanceSchemes));
        Require(MaintenanceNpcSettings.From(imported.Automation.Maintenance) == changed);
        var portable = new CloudPlanSettings { Automation = imported.Automation }.ToJson();
        var bundled = portable.GetProperty("automation").GetProperty("maintenance");
        Require(!bundled.TryGetProperty("schemeId", out _) && bundled.GetProperty("arrowRestockThreshold").GetInt32() == 400 &&
            bundled.GetProperty("auctionNpc").GetProperty("entryId").GetUInt32() == auctioneer.EntryId &&
            bundled.GetProperty("auctionNpc").GetProperty("canAuction").GetBoolean());
        var fallback = AccountRunConfiguration.FromLocal(whole.Settings, null, null,
            new JsonMaintenanceSchemeStore(Path.Combine(paths.Config, "missing.json")));
        Require(MaintenanceNpcSettings.From(fallback.Automation.Maintenance) == original &&
            fallback.Automation.Maintenance.BagFilter.Keep.SequenceEqual(["轻皮"]));

        void Save(Guid account, string name, string keep) => accounts.SaveConfiguration(account, name,
            new() { AutoHuntEnabled = true, Skills = new() { Enabled = true, Priority = [new(12, "测试技能")] },
                Maintenance = original.ApplyTo(new() { SchemeId = draft.Id, BagFilter = new() { Keep = [keep], SellWhiteEquipment = true } }) },
            accountSchemes);
    }

    private static void MaintenanceSchemeEditorFlow()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var accounts = fixture.NewAccounts();
        var account = accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(paths.AccountSchemes);
        var store = new JsonMaintenanceSchemeStore(paths.MaintenanceSchemes);
        var firstNpc = new CleanupNpcBinding(311, "原清包商人", 1) { Position = new(11, 12, 13) };
        var secondNpc = new CleanupNpcBinding(312, "另一区域商人", 1) { Position = new(21, 22, 23) };
        var firstAuctioneer = new CleanupNpcBinding(313, "原拍卖师", 1)
            { Position = new(31, 32, 33), SellsGoods = false, CanAuction = true };
        var secondAuctioneer = firstAuctioneer with { EntryId = 314, Name = "另一区域拍卖师", Position = new(41, 42, 43) };
        var second = store.Save("另一区域", new(secondNpc, null, null, 900) { AuctionNpc = secondAuctioneer });
        var selectedNpc = firstNpc;
        accounts.SaveConfiguration(account, "21级猎人", new()
        {
            HunterEnabled = true, Maintenance = new() { CleanupNpc = firstNpc, ArrowRestockThreshold = 200,
                BagFilter = new() { Keep = ["炉石"], Sell = ["猫眼"], Discard = ["破布"], SellWhiteEquipment = true } }
        }, schemes);

        using (var editor = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes,
                   readCleanupNpc: _ => Task.FromResult<CleanupNpcBinding?>(selectedNpc), maintenanceSchemes: store))
        DriveDialog(() => editor.ShowDialog(), dialog => dialog == editor, form =>
        {
            var tabs = Find<TabControl>(form, "accountSettingsTabs");
            tabs.SelectTab("maintenanceSettingsPage");
            var choices = Find<ComboBox>(form, "maintenanceSchemeChoices");
            PumpUntil(() => choices.Items.Count == 2 && choices.Enabled);
            VerifyCenteredInput("maintenanceSchemeName", "整备方案名");
            VerifyCenteredInput("maintenanceBagKeyword", "输入物品全名");
            var frame = SettingsFieldFrame(choices);
            var header = frame.Parent!;
            var title = Find<CheckBox>(form, "maintenanceEnabled");
            Require(title.Checked && title.Visible && header.Contains(title));
            title.Checked = false;
            Require(frame.Top < title.Bottom && frame.Left > title.Left && frame.Right <= header.ClientSize.Width &&
                choices.GetItemText(choices.Items[0]) == "账号自定义");
            var auctionField = form.Controls.Find("maintenanceAuctionNpc", true).OfType<TextBox>().SingleOrDefault()
                ?? throw new InvalidOperationException("整备方案缺少拍卖行 NPC 绑定行。");
            var bindAuction = Find<Button>(form, "maintenanceAuctionNpcBind");
            var clearAuction = Find<Button>(form, "maintenanceAuctionNpcClear");
            var statusLabel = Find<Label>(form, "accountSettingsStatus");
            Require(auctionField.Visible && auctionField.Text == "未绑定" && !clearAuction.Enabled);
            bindAuction.PerformClick();
            Require(auctionField.Text == "未绑定" && statusLabel.Text.Contains("拍卖师"));
            selectedNpc = firstAuctioneer with { Position = null };
            bindAuction.PerformClick();
            Require(auctionField.Text == "未绑定" && statusLabel.Text.Contains("NPC 坐标"));
            selectedNpc = firstAuctioneer;
            bindAuction.PerformClick();
            Require(auctionField.Text.Contains(firstAuctioneer.Name) && auctionField.Text.Contains("地图 1") && clearAuction.Enabled);
            clearAuction.PerformClick();
            Require(auctionField.Text == "未绑定" && !clearAuction.Enabled);
            bindAuction.PerformClick();
            Find<TextBox>(form, "maintenanceSchemeName").Text = "阿瑟罗克";
            Find<Button>(form, "saveNewMaintenanceScheme").PerformClick();
            PumpUntil(() => tabs.Enabled && choices.SelectedItem is MaintenanceScheme { Name: "阿瑟罗克" });
            var first = (MaintenanceScheme)choices.SelectedItem!;
            Require(first.Npcs.CleanupNpc == firstNpc && first.Npcs.AuctionNpc == firstAuctioneer && first.Npcs.ArrowRestockThreshold == 200);
            var secondChoice = choices.Items.OfType<MaintenanceScheme>().Single(row => row.Id == second.Id);
            choices.SelectedIndex = choices.Items.IndexOf(secondChoice);
            typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(choices, [EventArgs.Empty]);
            PumpUntil(() => Find<TextBox>(form, "maintenanceCleanupNpc").Text.Contains(secondNpc.Name) &&
                auctionField.Text.Contains(secondAuctioneer.Name));
            Require(ContainsOnly("maintenanceBagKeep", "炉石") && ContainsOnly("maintenanceBagDiscard", "破布") &&
                ContainsOnly("maintenanceBagSell", "猫眼") &&
                Find<CheckBox>(form, "maintenanceSellWhiteEquipment").Checked);
            var greenEquipment = Find<CheckBox>(form, "maintenanceSellGreenEquipment");
            var whiteEquipment = Find<CheckBox>(form, "maintenanceSellWhiteEquipment");
            Require(greenEquipment.Visible && !greenEquipment.Checked && greenEquipment.Text == "自动出售绿色装备" &&
                greenEquipment.PointToScreen(Point.Empty).Y > whiteEquipment.PointToScreen(Point.Empty).Y);
            greenEquipment.Checked = true;
            bool ContainsOnly(string name, string keyword) => Find<DataGridView>(form, name).Rows.Cast<DataGridViewRow>()
                .Select(row => row.Cells["item"].Value).SequenceEqual([keyword]);
            bindAuction.PerformClick();
            var update = Find<Button>(form, "updateMaintenanceScheme");
            Require(update.Enabled);
            update.PerformClick();
            try
            {
                PumpUntil(() => tabs.Enabled && choices.SelectedItem is MaintenanceScheme { Npcs.ArrowRestockThreshold: 900 } scheme &&
                    scheme.Npcs.AuctionNpc == firstAuctioneer);
            }
            catch (InvalidOperationException error)
            {
                var selected = choices.SelectedItem as MaintenanceScheme;
                var status = Find<Label>(form, "accountSettingsStatus").Text;
                throw new InvalidOperationException($"整备方案更新未显示。{status} · {selected?.Name} · {selected?.Npcs.ArrowRestockThreshold}", error);
            }
            Find<Button>(form, "saveAccountSettings").PerformClick();
            PumpUntil(() => editor.HasSaved && tabs.Enabled);

            void VerifyCenteredInput(string name, string hint)
            {
                choices.Select();
                var input = Find<TextBox>(form, name);
                var placeholder = SettingsFieldFrame(input).Controls.OfType<Label>().SingleOrDefault();
                if (input.TextAlign != HorizontalAlignment.Center ||
                    placeholder is not { Visible: true, TextAlign: ContentAlignment.MiddleCenter } ||
                    placeholder.Text != hint || input.AccessibleName != hint || input.PlaceholderText.Length != 0)
                    throw new InvalidOperationException($"「{hint}」的提示文字和输入文字应居中显示。");
                input.Select();
                Require(input.Focused && !placeholder.Visible);
                input.Text = "测试";
                choices.Select();
                Require(!placeholder.Visible);
                input.Clear();
                Require(placeholder.Visible);
            }
        });

        var saved = accounts.Load().Single().Automation.Maintenance;
        Require(saved.SchemeId == second.Id && saved.ArrowRestockThreshold == 900 && saved.BagFilter.Keep.SequenceEqual(["炉石"]) &&
            saved.BagFilter.SellGreenEquipment && saved.AuctionNpc == firstAuctioneer);
        var main = schemes.Load().Single();
        Require(main.Settings.Maintenance.SchemeId == second.Id);
        Require(!saved.Enabled && !main.Settings.Maintenance.Enabled);
        var edited = store.Load().Single(row => row.Id == second.Id);
        store.Save(edited.Name, edited.Npcs with { ArrowRestockThreshold = 600, AuctionNpc = secondAuctioneer }, edited);
        using var reopened = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes, maintenanceSchemes: store);
        DriveDialog(() => reopened.ShowDialog(), dialog => dialog == reopened, dialog =>
        {
            var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
            tabs.SelectTab("maintenanceSettingsPage");
            Require(!Find<CheckBox>(dialog, "maintenanceEnabled").Checked);
            var auctionField = Find<TextBox>(dialog, "maintenanceAuctionNpc");
            PumpUntil(() => auctionField.Text.Contains(secondAuctioneer.Name));
            var latest = store.Load().Single(row => row.Id == second.Id);
            store.Save(latest.Name, latest.Npcs with { ArrowRestockThreshold = 550 }, latest);
            tabs.SelectTab("huntSettingsPage");
            var mainChoices = Find<ComboBox>(dialog, "savedAccountSchemes");
            PumpUntil(() => mainChoices.Items.Count == 1);
            mainChoices.SelectedIndex = 0;
            Find<Button>(dialog, "loadAccountScheme").PerformClick();
            PumpUntil(() => tabs.Enabled && auctionField.Text.Contains(secondAuctioneer.Name));
            tabs.SelectTab("maintenanceSettingsPage");
            Find<Button>(dialog, "maintenanceAuctionNpcClear").PerformClick();
            Find<Button>(dialog, "saveAccountSettings").PerformClick();
            PumpUntil(() => reopened.HasSaved && tabs.Enabled);
        });
        Require(store.Load().Single(row => row.Id == second.Id).Npcs.ArrowRestockThreshold == 550 &&
            store.Load().Single(row => row.Id == second.Id).Npcs.AuctionNpc == secondAuctioneer &&
            accounts.Load().Single().Automation.Maintenance is { SchemeId: null, ArrowRestockThreshold: 550, AuctionNpc: null });
    }
}
