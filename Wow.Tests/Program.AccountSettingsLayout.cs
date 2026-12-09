using System.Runtime.InteropServices;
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
    private static void AccountPointMouseModeCanBeEdited()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        accounts.Add(Profile(1), "TestHunter", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);

        VerifyAndSwitch(segmented: false);
        VerifyAndSwitch(segmented: true);
        VerifyAndSwitch(segmented: false);

        void VerifyAndSwitch(bool segmented)
        {
            using var form = new AccountSettingsForm(accounts.Load().Single(), accounts, schemes);
            DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
            {
                var standard = Find<RadioButton>(dialog, "pointMouseStandard");
                var planned = Find<RadioButton>(dialog, "pointMouseSegmented");
                Require(standard.Visible && planned.Visible && standard.Enabled && planned.Enabled && standard.Parent == planned.Parent);
                Require(standard.Checked == !segmented && planned.Checked == segmented);
                (segmented ? standard : planned).PerformClick();
                Require(standard.Checked == segmented && planned.Checked == !segmented);
                Find<Button>(dialog, "saveAccountSettings").PerformClick();
                PumpUntil(() => form.HasSaved);
            });
        }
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
                    accounts, schemes, maintenanceSchemes: maintenanceSchemes,
                    freeHuntPoints: new JsonFreeHuntPointStore(paths.FreeHuntPoints));
                DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                {
                    var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
                    var standardMouse = Find<RadioButton>(dialog, "pointMouseStandard");
                    var segmentedMouse = Find<RadioButton>(dialog, "pointMouseSegmented");
                    Require(standardMouse.Text == (language == UiText.English ? "Standard" : "现有移动") &&
                        segmentedMouse.Text == (language == UiText.English ? "Segmented" : "分段移动") &&
                        standardMouse.Right <= segmentedMouse.Left &&
                        VisualBounds(Find<TabPage>(dialog, "basicHuntSettingsPage")).Contains(VisualBounds(segmentedMouse)));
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
                    tabs.SelectTab("huntSettingsPage");
                    var mode = Find<ComboBox>(dialog, "hangupMode");
                    mode.SelectedIndex = (int)HuntMode.Free;
                    mode.Select();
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
