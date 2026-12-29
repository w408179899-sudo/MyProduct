using System.Runtime.InteropServices;
using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Inventory;
using Wow.Core.Localization;
using Wow.Desktop.Accounts;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
    private static void MaintenanceInventoryShowsRuleColors()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var account = accounts.Load().Single();
        account = account with
        {
            Automation = account.Automation with
            {
                Maintenance = new()
                {
                    BagFilter = new()
                    {
                        Keep = ["精制重皮"], Sell = [" soft cloth roll ", "皮"], Discard = ["破损重皮"], Auction = ["重皮"],
                        AuctionPriceModes = new Dictionary<string, AuctionPriceMode> { ["重皮"] = AuctionPriceMode.Manual }
                    }
                }
            }
        };
        var inventory = new BagInventory([
            Item(1, "精制重皮"), Item(2, "Soft CLOTH Roll"), Item(3, "破损重皮"), Item(4, "重皮"),
            Item(5, "重皮帽"), Item(6, null)
        ]);
        using var form = new AccountSettingsForm(account, accounts, schemes, readInventory: _ => Task.FromResult(inventory));
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectedTab = Find<TabPage>(dialog, "maintenanceSettingsPage");
            var refresh = Find<Button>(dialog, "maintenanceRefreshInventory");
            var bag = Find<DataGridView>(dialog, "maintenanceInventory");
            var colors = new[] { "Keep", "Sell", "Discard", "Auction" }
                .Select(mode => Find<RadioButton>(dialog, $"maintenanceBag{mode}Mode").BackColor).ToArray();
            refresh.PerformClick();
            if (colors.Distinct().Count() != 4 || !Enumerable.Range(0, 4).All(index =>
                    bag.Rows[index].DefaultCellStyle.BackColor == colors[index]))
                throw new InvalidOperationException("刷新背包后，四种名单命中行应与对应选项同色。");
            Require(bag.Rows.Cast<DataGridViewRow>().Take(4).Select(row => row.DefaultCellStyle.SelectionBackColor)
                .Distinct().Count() == 4);
            Require(bag.Rows[4].DefaultCellStyle.BackColor.IsEmpty && bag.Rows[5].DefaultCellStyle.BackColor.IsEmpty);

            Find<RadioButton>(dialog, "maintenanceBagAuctionMode").PerformClick();
            Find<DataGridView>(dialog, "maintenanceBagAuction").Rows.RemoveAt(0);
            PumpUntil(() => bag.Rows[3].DefaultCellStyle.BackColor.IsEmpty);
            bag.Rows[4].Cells["checked"].Value = true;
            Find<Button>(dialog, "maintenanceAddKeep").PerformClick();
            PumpUntil(() => refresh.Enabled && bag.Rows[4].DefaultCellStyle.BackColor == colors[0]);
            refresh.PerformClick();
            Require(bag.Rows[4].DefaultCellStyle.BackColor == colors[0]);
        });

        static BagItem Item(int slot, string? name) =>
            new(Guid.NewGuid(), (uint)slot, name, 0, null, slot, 1) { Quality = ItemQuality.Poor };
    }

    private static void AccountMonsterAvoidanceCanBeEdited()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "TestHunter", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        using (var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes))
        {
            DriveDialog(() => form.ShowDialog(), window => window == form, dialog =>
            {
                Find<TabControl>(dialog, "huntSettingsTabs").SelectedTab = Find<TabPage>(dialog, "monsterAvoidancePage");
                var retreat = Find<CheckBox>(dialog, "autoRetreat");
                Require(retreat.Visible && retreat.Checked);
                retreat.Checked = false;
                var avoidanceSwitch = Find<CheckBox>(dialog, "combatAvoidance");
                Require(avoidanceSwitch.Visible && avoidanceSwitch.Checked);
                var radius = Find<NumericUpDown>(dialog, "combatAvoidanceRadius");
                Require(radius.Visible && radius.Value == 0);
                radius.Value = 12.5m;
                avoidanceSwitch.Checked = false;
                foreach (var name in new[] { "dangerAvoidance", "groupAvoidance", "lowAggressorPriority", "reviveAvoidance" })
                {
                    var toggle = Find<CheckBox>(dialog, name);
                    Require(toggle.Visible && toggle.Checked);
                    toggle.Checked = false;
                }
                var danger = Find<NumericUpDown>(dialog, "monsterDangerRadius");
                var group = Find<NumericUpDown>(dialog, "monsterGroupDistance");
                Require(danger.Visible && group.Visible && danger.Value == 40 && group.Value == 10);
                Find<TabControl>(dialog, "accountSettingsTabs").SelectTab("specialSettingsPage");
                Find<ComboBox>(dialog, "playerStrategy").SelectedIndex = (int)NearbyPlayerStrategy.AvoidCompetition;
                Find<NumericUpDown>(dialog, "playerRadius").Value = 42;
                Find<TabControl>(dialog, "accountSettingsTabs").SelectedIndex = 0;
                danger.Value = 31.5m;
                group.Value = 22;
                Find<TextBox>(dialog, "accountSchemeName").Text = "躲怪自定义";
                Find<Button>(dialog, "saveAccountSettings").PerformClick();
                PumpUntil(() => form.HasSaved);
            });
        }

        using var reopened = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
        reopened.Show();
        Find<TabControl>(reopened, "huntSettingsTabs").SelectTab("monsterAvoidancePage");
        Require(!Find<CheckBox>(reopened, "autoRetreat").Checked);
        Require(!Find<CheckBox>(reopened, "combatAvoidance").Checked);
        Require(Find<NumericUpDown>(reopened, "combatAvoidanceRadius").Value == 12.5m);
        Require(Find<NumericUpDown>(reopened, "monsterDangerRadius").Value == 31.5m &&
            Find<NumericUpDown>(reopened, "monsterGroupDistance").Value == 22);
        var scheme = System.Text.Json.JsonSerializer.SerializeToElement(schemes.Load().Single().Settings, CloudPlanSettings.Json);
        Require(accounts.Load().Single().Automation is { PlayerStrategy: NearbyPlayerStrategy.AvoidCompetition, PlayerRadius: 42 });
        Require(scheme.GetProperty("playerRadius").GetInt32() == 42);
        var avoidance = scheme.GetProperty("monsterAvoidance");
        Require(!avoidance.GetProperty("autoRetreat").GetBoolean());
        foreach (var name in new[] { "dangerAvoidance", "groupAvoidance", "lowAggressorPriority", "reviveAvoidance" })
            Require(!Find<CheckBox>(reopened, name).Checked && !avoidance.GetProperty(name).GetBoolean());
        Require(!avoidance.GetProperty("combatAvoidance").GetBoolean());
        Require(avoidance.GetProperty("combatAvoidanceRadius").GetDecimal() == 12.5m);
        Require(avoidance.GetProperty("dangerRadius").GetDecimal() == 31.5m &&
            avoidance.GetProperty("groupDistance").GetDecimal() == 22);
    }

    private static void MouseMotionPage()
    {
        var previous = UiText.Language;
        try
        {
            foreach (var language in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = language;
                using var fixture = new Fixture();
                var accounts = fixture.NewAccounts();
                accounts.Add(Profile(1), "TestHunter", fixture.Online);
                var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
                using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
                DriveDialog(() => form.ShowDialog(), d => d == form, d =>
                {
                    Find<TabControl>(d, "accountSettingsTabs").SelectTab("mouseMotionPage");
                    var speed = Find<TrackBar>(d, "motionMean");
                    Require(speed.Value == 100);
                    speed.Value = 113;
                    var budget = Find<NumericUpDown>(d, "motionBudgetMsValue");
                    Require(budget.Minimum == 400 && budget.Value == 10_000 && budget.Maximum == 10_000);
                    budget.Value = 3000;
                    Require(Find<TrackBar>(d, "motionBudgetMs").Value == 3000);
                    var test = Find<Button>(d, "simulateMotion");
                    Require(test.Visible && test.Enabled && !Find<Button>(d, "liveMotion").Enabled);
                    test.PerformClick();
                    PumpUntil(() => test.Enabled);
                    Require(Find<Label>(d, "motionResult").Text.Contains("ms"));
                    if (Environment.GetEnvironmentVariable("WOW_MOTION_PREVIEW") is { Length: > 0 } output)
                    {
                        var page = Find<TabPage>(d, "mouseMotionPage");
                        using var bitmap = new Bitmap(page.Width, page.Height);
                        page.DrawToBitmap(bitmap, page.ClientRectangle);
                        bitmap.Save(Path.Combine(output, $"motion-{language}.png"));
                    }
                    Find<Button>(d, "overlayMotion").PerformClick();
                    Require(Find<Label>(d, "motionResult").Text.Contains("100"));
                    var sections = Find<TabControl>(d, "motionSections");
                    foreach (TabPage section in sections.TabPages)
                    {
                        sections.SelectedTab = section;
                        Require(section.Controls.OfType<TableLayoutPanel>().Single().Controls.OfType<TrackBar>()
                            .All(t => t.Visible && t.Width > 40));
                    }
                    Find<TextBox>(d, "accountSchemeName").Text = "Motion";
                    Find<Button>(d, "saveAccountSettings").PerformClick();
                    PumpUntil(() => form.HasSaved);
                    var scheme = schemes.Load().Single().Settings;
                    Require(scheme.MouseMotion.Mean == 113 && scheme.MouseMotion.BudgetMs == 3000);
                    var cloud = System.Text.Json.JsonSerializer.Serialize(scheme, CloudPlanSettings.Json);
                    Require(System.Text.Json.JsonSerializer.Deserialize<AccountAutomationSettings>(cloud, CloudPlanSettings.Json)!
                        .Normalize().MouseMotion == scheme.MouseMotion);
                    d.Close();
                });
                using var saved = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
                DriveDialog(() => saved.ShowDialog(), d => d == saved, d =>
                {
                    Find<TabControl>(d, "accountSettingsTabs").SelectTab("mouseMotionPage");
                    Require(Find<TrackBar>(d, "motionMean").Value == 113);
                    Require(Find<NumericUpDown>(d, "motionBudgetMsValue").Value == 3000);
                    Find<Button>(d, "resetMotion").PerformClick();
                    Require(Find<NumericUpDown>(d, "motionBudgetMsValue").Value == 10_000);
                    Require(Find<TrackBar>(d, "motionMean").Value == 100);
                    d.Close();
                });
            }
        }
        finally { UiText.Language = previous; }
    }

    private static void AccountUsesFixedMotion()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "TestHunter", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);

        var old = System.Text.Json.JsonSerializer.Deserialize<AccountProfile>(
            """{"PointMouseMovement":1,"Automation":{"CameraCalibration":{"PrecisionTurning":false,"YawPixelsPerDegree":8}}}""")!;
        Require(old.PointMouseMovement == Wow.Core.Input.PointMouseMovementMode.Natural &&
            old.Automation.CameraCalibration is { PrecisionTurning: true, YawPixelsPerDegree: 8 });
        var legacySnap = System.Text.Json.JsonSerializer.Deserialize<MonsterSnapSettings>(
            """{"Hybrid":true,"MousePercent":75,"Height":0.5,"TolerancePixels":12,"Corrections":0,"EdgePixels":1,"HorizontalFov":70,"MoveMs":24}""")!;
        Require(legacySnap.Normalize() is { Melee: false, UseLeftClick: true, Hybrid: true, MousePercent: 75, Height: .5m,
            TolerancePixels: 5, Corrections: 19, EdgePixels: 16, HorizontalFov: 0, MoveMs: 24 });
        Require((legacySnap with { TolerancePixels = 0 }).Normalize().TolerancePixels == 1 &&
            (legacySnap with { TolerancePixels = 99 }).Normalize().TolerancePixels == 20);
        Require(legacySnap.Normalize().MaxMoves == 20 &&
            (legacySnap with { MaxMoves = 4 }).Normalize().MaxMoves == 4 &&
            (legacySnap with { MaxMoves = 0 }).Normalize().MaxMoves == 1 &&
            (legacySnap with { MaxMoves = 99 }).Normalize().MaxMoves == 20);
        VerifyAndSwitch(segmented: true, firstOpen: true);
        VerifyAndSwitch(segmented: false);
        VerifyAndSwitch(segmented: true);
        foreach (var restore in new[] { false, true })
        {
            using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                var combat = Find<RadioButton>(dialog, "holdRightCombat");
                Require(combat.Checked == restore);
                Require(Find<RadioButton>(dialog, "holdMiddle").Checked == !restore);
                combat.PerformClick();
                Require(!Find<RadioButton>(dialog, "holdRightAlways").Checked && !Find<RadioButton>(dialog, "holdRightMoving").Checked);
                var mixed = Find<RadioButton>(dialog, "snapHybrid");
                var slider = Find<TrackBar>(dialog, "snapMousePercent");
                var melee = Find<RadioButton>(dialog, "snapMelee");
                var ranged = Find<RadioButton>(dialog, "snapRanged");
                Require(melee.Checked == restore && ranged.Checked != restore);
                if (restore)
                {
                    Require(!mixed.Visible && !slider.Visible);
                    ranged.PerformClick();
                }
                Require(mixed.Checked == restore && slider.Visible == restore && slider.Value == (restore ? 72 : 65));
                mixed.PerformClick();
                slider.Value = 72;
                var attempts = Find<NumericUpDown>(dialog, "snapMaxMoves");
                Require(attempts.Visible && attempts.Minimum == 1 && attempts.Maximum == 20 &&
                    attempts.Value == (restore ? 8 : 20));
                attempts.Value = 8;
                var tolerance = Find<NumericUpDown>(dialog, "snapTolerance");
                Require(tolerance.Visible && tolerance.Minimum == 1 && tolerance.Maximum == 20 &&
                    tolerance.Value == (restore ? 9 : 5));
                tolerance.Value = 9;
                Require(Find<Label>(dialog, "snapRatioLabel").Text.Contains("28%") && slider.Visible);
                if (restore) { dialog.Close(); return; }
                melee.PerformClick();
                Require(!mixed.Visible && !slider.Visible && !attempts.Visible && !tolerance.Visible);
                Find<TextBox>(dialog, "accountSchemeName").Text = "鼠标选项";
                Find<Button>(dialog, "saveAccountSettings").PerformClick();
                PumpUntil(() => form.HasSaved);
                Require(accounts.Load().Single().Automation.ReleaseRightInCombat && schemes.Load().Single().Settings.ReleaseRightInCombat);
                var snap = accounts.Load().Single().Automation.MonsterSnap;
                Require(snap is { Melee: true, Hybrid: true, UseLeftClick: true, MousePercent: 72, Height: .75m, TolerancePixels: 9, MaxMoves: 8 } &&
                    schemes.Load().Single().Settings.MonsterSnap == snap);
            });
        }

        void VerifyAndSwitch(bool segmented, bool firstOpen = false)
        {
            using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                foreach (var name in new[] { "pointMouseStandard", "pointMouseSegmented", "pointMouseNatural",
                    "turnStandard", "turnPrecision", "pointMouseHelp", "turnModeHelp" })
                    Require(dialog.Controls.Find(name, true).Length == 0);
                var mouse = Find<RadioButton>(dialog, "snapMouse");
                var tab = Find<RadioButton>(dialog, "snapTab");
                Require(tab.Checked == segmented && mouse.Checked != segmented);
                if (!mouse.Checked) Require(dialog.Controls.Find("snapHeight", true).Length == 0);
                (segmented ? mouse : tab).PerformClick();
                var height = Find<NumericUpDown>(dialog, "snapHeight");
                Require(mouse.Checked == segmented && height.Enabled == segmented && height.Visible == segmented);
                if (segmented) height.Value = .75m;
                Find<ComboBox>(dialog, "hangupMode").SelectedIndex = (int)(segmented ? HuntMode.Stationary : HuntMode.Path);
                var smart = Find<RadioButton>(dialog, "smartTargeting");
                var classic = Find<RadioButton>(dialog, "classicTargeting");
                Require(classic.Checked == (segmented && !firstOpen) && smart.Checked == (firstOpen || !segmented));
                (segmented ? smart : classic).PerformClick();
                Require(smart.Checked == segmented && classic.Checked != segmented);
                var hold = Find<RadioButton>(dialog, "holdRightAlways");
                var moving = Find<RadioButton>(dialog, "holdRightMoving");
                Require(Find<RadioButton>(dialog, "holdRightCombat").Checked == firstOpen);
                Require(hold.Visible && moving.Visible && hold.Checked == (segmented && !firstOpen) && moving.Checked == !segmented);
                (segmented ? moving : hold).PerformClick();
                Require(hold.Checked == !segmented && moving.Checked == segmented);
                var middle = segmented && !firstOpen;
                if (middle) Find<RadioButton>(dialog, "holdMiddle").PerformClick();
                Find<TextBox>(dialog, "accountSchemeName").Text = "鼠标选项";
                Find<Button>(dialog, "saveAccountSettings").PerformClick();
                PumpUntil(() => form.HasSaved);
                Require(accounts.Load().Single().Automation.SmartTargeting == segmented &&
                    schemes.Load().Single().Settings.SmartTargeting == segmented);
                Require(schemes.Load().Single().Settings.KeepRightMouseDown == !segmented);
                Require(accounts.Load().Single().Automation.UseMiddleMouse == middle &&
                    schemes.Load().Single().Settings.UseMiddleMouse == middle);
                Require(accounts.Load().Single().PointMouseMovement == Wow.Core.Input.PointMouseMovementMode.Natural &&
                    schemes.Load().Single().Settings.CameraCalibration.PrecisionTurning);
                var snap = accounts.Load().Single().Automation.MonsterSnap;
                Require(snap.UseLeftClick == segmented && snap.Height == .75m && schemes.Load().Single().Settings.MonsterSnap == snap);
            });
        }
    }

    private static void AccountMonsterAvoidanceDiagramsShowCurrentValues()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "TestHunter", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        var account = accounts.Load().Single();
        var previousLanguage = UiText.Language;
        try
        {
            foreach (var language in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = language;
                using var form = new AccountSettingsForm(account, accounts, schemes);
                DriveDialog(() => form.ShowDialog(), window => window == form, dialog =>
                {
                    Find<TabControl>(dialog, "huntSettingsTabs").SelectTab("monsterAvoidancePage");
                    VerifyDiagram("monsterDangerDiagram", "危险怪避让",
                        ("monsterDangerRadius", 71.5m), ("monsterDangerLevelDifference", 8), ("monsterFloorTolerance", 4.5m));
                    VerifyDiagram("monsterGroupDiagram", "主动怪抱团（自由打怪）",
                        ("monsterGroupDistance", 31.5m), ("monsterGroupHeightTolerance", 12.5m),
                        ("monsterGroupRadius", 21.5m), ("monsterFloorTolerance", 4.5m));
                    VerifyDiagram("monsterLowAggressorDiagram", "主动怪优先清理（自由打怪）",
                        ("monsterLowAggressorRadius", 17.5m), ("monsterFloorTolerance", 4.5m));
                    VerifyDiagram("reviveAvoidanceDiagram", "复活落点避让",
                        ("reviveEliteRadius", 33.5m), ("reviveAggressiveRadius", 46.5m));

                    Require(!form.HasSaved && accounts.Load().Single().Automation?.MonsterAvoidance is null);

                    void VerifyDiagram(string buttonName, string title, params (string Editor, decimal Value)[] fields)
                    {
                        var button = Find<Button>(dialog, buttonName);
                        var card = Find<NumericUpDown>(dialog, fields[0].Editor).Parent!.Parent!.Parent!;
                        Require(button.Visible && button.Enabled && button.Text == UiText.Get("示意图") && card.Contains(button));
                        Require(card.RectangleToScreen(card.ClientRectangle).Contains(button.RectangleToScreen(button.ClientRectangle)));
                        foreach (var (editor, value) in fields)
                            Find<NumericUpDown>(dialog, editor).Value = value;

                        DriveDialog(button.PerformClick, popup => popup.Name == "monsterAvoidanceDiagramDialog", popup =>
                        {
                            Require(popup.Modal && popup.Owner == form);
                            Require(popup.Text.Contains(UiText.Get(title), StringComparison.Ordinal));
                            var diagram = Find<Control>(popup, "monsterAvoidanceDiagram");
                            var description = diagram.AccessibleDescription ?? "";
                            Require(diagram.Visible && !string.IsNullOrWhiteSpace(description));
                            foreach (var (_, value) in fields)
                                Require(description.Contains(value.ToString(), StringComparison.Ordinal));
                            var close = Find<Button>(popup, "closeMonsterAvoidanceDiagram");
                            Require(close.Visible && popup.CancelButton == close);
                            close.PerformClick();
                        });

                        foreach (var (editor, value) in fields)
                            Require(Find<NumericUpDown>(dialog, editor).Value == value);
                    }
                });
            }
        }
        finally { UiText.Language = previousLanguage; }
    }

    private static void AccountDailyScheduleCanBeEdited()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var fixture = new Fixture();
                var accounts = fixture.NewAccounts();
                accounts.Add(Profile(1), "TestHunter", fixture.Online);
                var paths = new WowDataPaths(fixture.Root);
                using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, new JsonAccountSchemeStore(paths.AccountSchemes));
                DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                {
                    var window = Find<CheckBox>(dialog, "dailyWindowEnabled");
                    var restart = Find<CheckBox>(dialog, "dailyRestartEnabled");
                    var start = Find<TextBox>(dialog, "dailyWindowStart");
                    var end = Find<TextBox>(dialog, "dailyWindowEnd");
                    var slots = Find<TextBox>(dialog, "dailyRestartTimes");
                    Require(window.Visible && restart.Visible && !start.Visible && !slots.Visible);
                    var rest = Find<CheckBox>(dialog, "dailyOnlineRest");
                    Require(rest.Visible && !rest.Checked);
                    window.Checked = restart.Checked = true;
                    Require(rest.Visible);
                    start.Text = "20:00";
                    end.Text = "06:00";
                    slots.Text = "23:30, 02:10";
                    var preview = Find<Label>(dialog, "nextAccountSchedule");
                    Require(preview.Visible && preview.Text.Length > 0);
                    Find<Button>(dialog, "addDailyWindow").PerformClick();
                    var second = Find<TextBox>(dialog, "dailyWindowStart2");
                    second.Text = "05:00";
                    Find<TextBox>(dialog, "dailyWindowEnd2").Text = "10:00";
                    Require(preview.Text.Contains("重叠") || preview.Text.Contains("overlap"));
                    second.Text = "08:00";
                    Find<Button>(dialog, "addDailyWindow").PerformClick();
                    Find<Button>(dialog, "removeDailyWindow3").PerformClick();
                    Require(second.Visible && second.CanSelect);
                    var card = Find<Control>(dialog, "accountDailySchedule");
                    foreach (var field in new[] { start, end, slots })
                    {
                        Require(field.Visible && field.Enabled && field.CanSelect);
                        Require(card.RectangleToScreen(card.ClientRectangle).Contains(field.RectangleToScreen(field.ClientRectangle)));
                    }
                    rest.Checked = true;
                    Require(!window.Checked && !start.Visible && Find<Button>(dialog, "weeklyRestPlan").Visible);
                    var offline = Find<CheckBox>(dialog, "dailyOfflineRest");
                    Require(offline.Visible && !offline.Checked);
                    offline.Checked = true;
                    window.Checked = true;
                    Require(!rest.Checked && !offline.Visible && start.Visible && start.Text == "20:00");
                    rest.Checked = true;
                    Require(!window.Checked);
                    Require(dialog.Controls.Find("addRestWindow", true).Length == 0 &&
                        dialog.Controls.Find("restWindowStart", true).Length == 0 && rest.Text.Contains("7"));
                    Require(Find<NumericUpDown>(dialog, "restLongMax").Value == 270);
                    Find<NumericUpDown>(dialog, "restLongCountMax").Value = 2;
                    Find<NumericUpDown>(dialog, "restLongCountMin").Value = 2;
                    Find<NumericUpDown>(dialog, "restHuntMin").Value = 42;
                    Require(Find<NumericUpDown>(dialog, "restHuntMax").Value == 270);
                    Find<NumericUpDown>(dialog, "restHuntMax").Value = 240;
                    void Generate() => DriveDialog(() => Find<Button>(dialog, "generateWeeklyRest").PerformClick(),
                        d => d.Name == "weeklyRestViewer", d =>
                        {
                            Require(Find<DataGridView>(d, "weeklyRestDays").RowCount == 7);
                            Find<Button>(d, "clearWeeklyRestPlan").PerformClick();
                        });
                    Generate();
                    Find<Button>(dialog, "autoWeeklyRest").PerformClick();
                    Generate();
                    Require(accounts.Load().Single().Schedule is null);
                    Find<Button>(dialog, "saveAccountSettings").PerformClick();
                    PumpUntil(() => form.HasSaved);
                });
                var saved = accounts.Load().Single().Schedule;
                Require(saved?.RestRules is { LongCountMin: 2, LongCountMax: 2, HuntMin: 42, HuntMax: 240, PreviewSeed: not null });
                Require(saved is { OnlineEnabled: false, OnlineRest: true, OfflineRest: true, OnlineStart: "20:00", OnlineEnd: "06:00", RestartEnabled: true } &&
                    saved.AdditionalWindows is [{ Start: "08:00", End: "10:00" }] &&
                    saved.RestartTimes.SequenceEqual(["02:10", "23:30"]));
            }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Require(thread.Join(TimeSpan.FromSeconds(10)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void AccountAutoLoginSettingCanBeSaved()
    {
        Exception? failure = null;
        var windowThread = new Thread(() =>
        {
            try { VerifySettings(); }
            catch (Exception error) { failure = error; }
        }) { IsBackground = true };
        windowThread.SetApartmentState(ApartmentState.STA);
        windowThread.Start();
        Require(windowThread.Join(TimeSpan.FromSeconds(10)));
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();

        static void VerifySettings()
        {
            using var fixture = new Fixture();
            var accounts = fixture.NewAccounts();
            accounts.Add(Profile(1), "", fixture.Online);
            var account = accounts.Load().Single();
            var paths = new WowDataPaths(fixture.Root);
            using var form = new AccountSettingsForm(account, accounts, new JsonAccountSchemeStore(paths.AccountSchemes));
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                var character = Find<TextBox>(dialog, "autoLoginCharacter");
                Require(character.Enabled && dialog.Controls.Find("autoLoginEnabled", true).Length == 0);
                character.Text = "TestHunter";
                Find<Button>(dialog, "saveAccountSettings").PerformClick();
                PumpUntil(() => form.HasSaved);
            });
            using var reopened = new AccountSettingsForm(accounts.Load().Single(), accounts,
                new JsonAccountSchemeStore(paths.AccountSchemes));
            Require(Find<TextBox>(reopened, "autoLoginCharacter").Text == "TestHunter");
        }
    }

    private static void AccountSettingsFieldAlignment()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "", fixture.Online);
        var account = accounts.Load().Single();
        var paths = new WowDataPaths(fixture.Root);
        var schemes = new JsonAccountSchemeStore(paths.AccountSchemes);
        var maintenanceSchemes = new JsonMaintenanceSchemeStore(paths.MaintenanceSchemes);
        var previousLanguage = UiText.Language;
        try
        {
            foreach (var language in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = language;
                using var form = new AccountSettingsForm(account with
                    {
                        Automation = new() { HunterEnabled = true },
                        Schedule = new DailyScheduleSettings { OnlineEnabled = true, RestartEnabled = true, OnlineRest = true,
                            OnlineStart = "06:00", OnlineEnd = "12:00",
                            AdditionalWindows = [new("13:00","17:00"), new("18:00","23:59")] }
                    },
                    accounts, schemes, maintenanceSchemes: maintenanceSchemes,
                    freeHuntPoints: new JsonFreeHuntPointStore(paths.FreeHuntPoints));
                DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                {
                    var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
                    tabs.SelectTab("specialSettingsPage");
                    Require(tabs.SelectedTab?.Text == (language == UiText.English ? "Special settings" : "特殊设置"));
                    var near = Find<ComboBox>(dialog, "playerStrategy");
                    var radius = Find<NumericUpDown>(dialog, "playerRadius");
                    var delay = Find<NumericUpDown>(dialog, "reentrySeconds");
                    Require(near.SelectedIndex == 0 && near.Items.Count == 4 && !delay.Enabled && VisualBounds(radius).Right < VisualBounds(near).Left);
                    near.SelectedIndex = (int)NearbyPlayerStrategy.Logout;
                    Require(delay.Enabled);
                    near.SelectedIndex = (int)NearbyPlayerStrategy.RogueStealth;
                    Require(!delay.Enabled);
                    Require(near.Visible && radius.Visible && delay.Visible && delay.Right <= delay.Parent!.ClientSize.Width);
                    var enabled = Find<CheckBox>(dialog, "deathStopEnabled");
                    var minutes = Find<NumericUpDown>(dialog, "deathStopMinutes");
                    var count = Find<NumericUpDown>(dialog, "deathStopCount");
                    Require(enabled.Visible && count.Visible && count.Right <= count.Parent!.ClientSize.Width);
                    enabled.Checked = false;
                    Require(!minutes.Enabled && !count.Enabled);
                    enabled.Checked = true;
                    Require(minutes.Enabled && count.Enabled);
                    tabs.SelectedIndex = 0;
                    foreach (var key in new[] { "chaseStartAngle", "combatYawTolerance", "meleeReach", "attackDistance", "attackBuffer" })
                    {
                        var slider = Find<TrackBar>(dialog, key);
                        slider.Value = slider.Maximum;
                        var row = slider.Parent!;
                        Require(slider.Visible && row.Controls.Cast<Control>().All(control =>
                            control.Right <= row.ClientSize.Width && control.Top < slider.Bottom && control.Bottom > slider.Top));
                    }
                    var snapMouse = Find<RadioButton>(dialog, "snapMouse");
                    Require(snapMouse.Text == (language == UiText.English ? "Left click" : "鼠标左键") &&
                        snapMouse.Right <= snapMouse.Parent!.ClientSize.Width);
                    var mixed = Find<RadioButton>(dialog, "snapHybrid");
                    mixed.PerformClick();
                    var ratio = Find<Label>(dialog, "snapRatioLabel");
                    Require(mixed.Text == (language == UiText.English ? "Mixed" : "混合") &&
                        mixed.Right <= mixed.Parent!.ClientSize.Width && ratio.Visible &&
                        ratio.Text.Contains("65%") && ratio.Text.Contains("35%") &&
                        ratio.Right <= ratio.Parent!.ClientSize.Width && ratio.Parent.Right <= ratio.Parent.Parent!.ClientSize.Width);
                    snapMouse.PerformClick();
                    Require(!ratio.Visible);
                    var heightField = Find<NumericUpDown>(dialog, "snapHeight");
                    var movesField = Find<NumericUpDown>(dialog, "snapMaxMoves");
                    var toleranceField = Find<NumericUpDown>(dialog, "snapTolerance");
                    Require(toleranceField.Visible && toleranceField.Enabled &&
                        toleranceField.Right <= toleranceField.Parent!.ClientSize.Width);
                    Require(movesField.Visible && movesField.Enabled &&
                        movesField.Right <= movesField.Parent!.ClientSize.Width);
                    Require(heightField.Visible && heightField.Enabled &&
                        heightField.Parent!.Right <= heightField.Parent.Parent!.ClientSize.Width);
                    foreach (var removed in new[] { "snapMoveMs", "snapCorrections", "snapEdge", "snapFov", "resetMonsterSnap" })
                        Require(dialog.Controls.Find(removed, true).Length == 0);
                    Find<RadioButton>(dialog, "snapTab").PerformClick();
                    Require(!heightField.Visible && !toleranceField.Visible && !movesField.Visible && !ratio.Visible);
                    var hold = Find<RadioButton>(dialog, "holdRightAlways");
                    var moving = Find<RadioButton>(dialog, "holdRightMoving");
                    var combat = Find<RadioButton>(dialog, "holdRightCombat");
                    var middle = Find<RadioButton>(dialog, "holdMiddle");
                    Require(middle.Parent == combat.Parent && middle.Parent!.ClientRectangle.Contains(middle.Bounds) &&
                        !middle.Bounds.IntersectsWith(combat.Bounds) && !middle.Checked);
                    Require(combat.Text == (language == UiText.English ? "Hold as needed in combat" : "战斗时按需按住") &&
                        combat.Parent == moving.Parent && combat.Parent!.ClientRectangle.Contains(combat.Bounds) &&
                        !combat.Bounds.IntersectsWith(moving.Bounds) && !combat.Bounds.IntersectsWith(hold.Bounds));
                    Require(hold.Text == (language == UiText.English ? "Always hold" : "始终按住") &&
                        moving.Text == (language == UiText.English ? "Only while moving or turning" : "仅移动或转向时按住") &&
                        hold.Right <= moving.Left && moving.Right <= moving.Parent!.ClientSize.Width &&
                        VisualBounds(Find<TabPage>(dialog, "basicHuntSettingsPage")).Contains(VisualBounds(moving)));
                    Aligned("savedAccountSchemes", "loadAccountScheme");
                    Aligned("hangupMode", "targetAcquireDistance");
                    var offline = Find<CheckBox>(dialog, "dailyWindowEnabled");
                    var onlineRest = Find<CheckBox>(dialog, "dailyOnlineRest");
                    Require(!offline.Checked && onlineRest.Checked);
                    Require(onlineRest.Text.Contains("7"));
                    var card = Find<Control>(dialog, "accountDailySchedule");
                    foreach (var key in new[] { "dailyOnlineRest", "dailyOfflineRest", "weeklyRestPlan", "restLongMax", "restOrdinaryCountMax",
                        "restHuntMin", "restHuntMax", "generateWeeklyRest", "autoWeeklyRest" })
                        Require(card.RectangleToScreen(card.ClientRectangle).Contains(VisualBounds(Find<Control>(dialog, key))));
                    offline.Checked = true;
                    Require(!onlineRest.Checked);
                    Aligned("dailyWindowStart", "dailyWindowEnd");
                    Aligned("dailyWindowStart2", "dailyWindowEnd2");
                    var scheduleCard = Find<Control>(dialog, "accountDailySchedule");
                    var scheduleBounds = scheduleCard.RectangleToScreen(scheduleCard.ClientRectangle);
                    foreach (var scheduleField in new[] { "dailyOnlineRest", "dailyWindowStart", "dailyWindowEnd", "dailyRestartTimes", "nextAccountSchedule",
                        "dailyWindowStart2", "dailyWindowEnd2", "addDailyWindow", "removeDailyWindow2" })
                        Require(scheduleBounds.Contains(VisualBounds(Find<Control>(dialog, scheduleField))));
                    tabs.SelectTab("maintenanceSettingsPage");
                    Aligned("maintenanceSchemeName", "saveNewMaintenanceScheme");
                    Aligned("maintenanceSchemeChoices", "saveNewMaintenanceScheme");
                    Aligned("saveNewMaintenanceScheme", "updateMaintenanceScheme");
                    Aligned("maintenanceBagKeyword", "maintenanceAddBagKeyword");
                    Aligned("maintenanceCleanupNpc", "maintenanceCleanupNpcBind");
                    Aligned("maintenanceRefreshInventory", "maintenanceAddKeep");
                    tabs.SelectTab("pathSettingsPage");
                    Aligned("pathPointSpacing", "openObstacleSettings");
                    tabs.SelectTab("huntSettingsPage");
                    var mode = Find<ComboBox>(dialog, "hangupMode");
                    mode.SelectedIndex = (int)HuntMode.Free;
                    mode.Select();
                    var smart = Find<RadioButton>(dialog, "smartTargeting");
                    Require(smart.Text == (language == UiText.English ? "Smart targeting" : "智能选怪"));
                    var classic = Find<RadioButton>(dialog, "classicTargeting");
                    smart.PerformClick();
                    foreach (var huntMode in Enum.GetValues<HuntMode>())
                    {
                        mode.SelectedIndex = (int)huntMode;
                        Require(smart.Visible && classic.Visible && smart.Checked && !classic.Checked);
                    }
                    mode.SelectedIndex = (int)HuntMode.Free;
                    var name = Find<TextBox>(dialog, "freeHuntPresetName");
                    VerifyTextRendering(name, "placeholder");
                    name.Select();
                    Require(name.Focused && !SettingsFieldFrame(name).Controls.OfType<Label>().Single().Visible);
                    name.Text = UiText.Get("挂机点名称");
                    mode.Select();
                    VerifyTextRendering(name, "entered text");
                    name.Clear();
                    VerifyTextRendering(name, "restored placeholder");

                    void Aligned(string first, string second)
                    {
                        var firstBounds = VisualBounds(Find<Control>(dialog, first));
                        var secondBounds = VisualBounds(Find<Control>(dialog, second));
                        var tolerance = dialog.LogicalToDeviceUnits(2);
                        if (firstBounds.Height < dialog.LogicalToDeviceUnits(28) ||
                            Math.Abs(firstBounds.Height - secondBounds.Height) > tolerance ||
                            Math.Abs(firstBounds.Top + firstBounds.Height / 2 - (secondBounds.Top + secondBounds.Height / 2)) > tolerance)
                            throw new InvalidOperationException($"{language}: {first} {firstBounds} does not align with {second} {secondBounds}.");
                    }

                    void VerifyTextRendering(TextBox editor, string state)
                    {
                        System.Windows.Forms.Application.DoEvents();
                        var frame = SettingsFieldFrame(editor);
                        using var bitmap = new Bitmap(frame.Width, frame.Height);
                        using (var graphics = Graphics.FromImage(bitmap))
                        {
                            var dc = graphics.GetHdc();
                            const uint renderFullContent = 2;
                            try { Require(PrintWindow(frame.Handle, dc, renderFullContent)); }
                            finally { graphics.ReleaseHdc(dc); }
                        }
                        var inset = frame.LogicalToDeviceUnits(4);
                        var ink = from y in Enumerable.Range(inset, frame.Height - 2 * inset)
                                  from x in Enumerable.Range(inset, frame.Width - 2 * inset)
                                  where bitmap.GetPixel(x, y).GetBrightness() < .68f
                                  select new Point(x, y);
                        var pixels = ink.ToArray();
                        if (pixels.Length == 0)
                            throw new InvalidOperationException($"{language}: the name field did not render its {state}. " +
                                $"Editor focused: {editor.Focused}. " + string.Join(", ", frame.Controls.Cast<Control>()
                                    .Select(child => $"{child.GetType().Name}: visible {child.Visible}, handle {child.IsHandleCreated}, bounds {child.Bounds}")));
                        var first = pixels.Min(point => point.Y);
                        var last = pixels.Max(point => point.Y);
                        if (first <= inset || last >= frame.Height - inset - 1 ||
                            Math.Abs(first + last + 1 - frame.Height) > frame.LogicalToDeviceUnits(3))
                            throw new InvalidOperationException($"{language}: {state} covers rows {first}–{last} in a {frame.Height}-pixel field.");
                    }
                });
            }
        }
        finally { UiText.Language = previousLanguage; }

        static Rectangle VisualBounds(Control field)
        {
            var control = SettingsFieldFrame(field);
            return control.RectangleToScreen(control.ClientRectangle);
        }
    }

    private static Control SettingsFieldFrame(Control field) => field.Parent is SettingsLayout.InputFrame frame ? frame : field;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
}
