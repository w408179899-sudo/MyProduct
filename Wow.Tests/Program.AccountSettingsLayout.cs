using Wow.Application.Scheduling;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Accounts;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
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
                    window.Checked = restart.Checked = true;
                    start.Text = "20:00";
                    end.Text = "06:00";
                    slots.Text = "23:30, 02:10";
                    var preview = Find<Label>(dialog, "nextAccountSchedule");
                    Require(preview.Visible && preview.Text.Length > 0);
                    var card = Find<Control>(dialog, "accountDailySchedule");
                    foreach (var field in new[] { start, end, slots })
                    {
                        Require(field.Visible && field.Enabled && field.CanSelect);
                        Require(card.RectangleToScreen(card.ClientRectangle).Contains(field.RectangleToScreen(field.ClientRectangle)));
                    }
                    Require(accounts.Load().Single().Schedule is null);
                    Find<Button>(dialog, "saveAccountSettings").PerformClick();
                    PumpUntil(() => form.HasSaved);
                });
                var saved = accounts.Load().Single().Schedule;
                Require(saved is { OnlineEnabled: true, OnlineStart: "20:00", OnlineEnd: "06:00", RestartEnabled: true } &&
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
                        Schedule = new DailyScheduleSettings { OnlineEnabled = true, RestartEnabled = true }
                    },
                    accounts, schemes, maintenanceSchemes: maintenanceSchemes);
                DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                {
                    var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
                    Aligned("savedAccountSchemes", "loadAccountScheme");
                    Aligned("hangupMode", "targetAcquireDistance");
                    Aligned("dailyWindowStart", "dailyWindowEnd");
                    var scheduleCard = Find<Control>(dialog, "accountDailySchedule");
                    var scheduleBounds = scheduleCard.RectangleToScreen(scheduleCard.ClientRectangle);
                    foreach (var scheduleField in new[] { "dailyWindowStart", "dailyWindowEnd", "dailyRestartTimes", "nextAccountSchedule" })
                        Require(scheduleBounds.Contains(VisualBounds(Find<Control>(dialog, scheduleField))));
                    tabs.SelectTab("maintenanceSettingsPage");
                    Aligned("maintenanceSchemeName", "saveNewMaintenanceScheme");
                    Aligned("maintenanceSchemeChoices", "saveNewMaintenanceScheme");
                    Aligned("saveNewMaintenanceScheme", "updateMaintenanceScheme");
                    Aligned("maintenanceBagKeyword", "maintenanceAddBagKeyword");
                    Aligned("maintenanceCleanupNpc", "maintenanceCleanupNpcBind");
                    Aligned("maintenanceArrowThreshold", "maintenanceSellInventory");
                    Aligned("maintenanceRefreshInventory", "maintenanceAddKeep");
                    tabs.SelectTab("pathSettingsPage");
                    Aligned("pathPointSpacing", "openObstacleSettings");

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
}
