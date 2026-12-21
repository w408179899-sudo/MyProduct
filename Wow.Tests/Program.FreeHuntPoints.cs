using System.Reflection;
using System.Text.Json;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
    private static void AreaSettingsRoundTrip()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1), "", fixture.Online);
        var paths = new WowDataPaths(fixture.Root);
        var schemes = new JsonAccountSchemeStore(paths.AccountSchemes);
        var library = new JsonFreeHuntPointStore(paths.FreeHuntPoints);
        library.Save("A", new(1, new(10, 20, 30)));
        library.Save("B", new(1, new(40, 50, 60)));
        var language = UiText.Language;
        try
        {
            foreach (var lang in new[] { UiText.Chinese, UiText.English })
            {
                UiText.Language = lang;
                accounts.SaveConfiguration(id, "", new() { Mode = HuntMode.Stationary }, schemes);
                using (var dialog = Open())
                {
                    Choose(dialog, "stationaryAreaPoint", "A");
                    var mode = Find<ComboBox>(dialog, "hangupMode");
                    mode.SelectedIndex = (int)HuntMode.Path;
                    var add = Find<Button>(dialog, "addHuntArea");
                    add.PerformClick();
                    Choose(dialog, "huntArea0Point", "A");
                    Find<NumericUpDown>(dialog, "huntArea0Radius").Value = 12;
                    Find<Button>(dialog, "addHuntArea").PerformClick();
                    Choose(dialog, "huntArea1Point", "B");
                    Find<NumericUpDown>(dialog, "huntArea1Radius").Value = 24;
                    Find<Button>(dialog, "huntArea1Up").PerformClick();
                    Find<Button>(dialog, "addHuntArea").PerformClick();
                    Find<Button>(dialog, "huntArea2Remove").PerformClick();
                    mode.SelectedIndex = (int)HuntMode.Free;
                    Require(Find<TabControl>(dialog, "accountSettingsTabs").TabPages.ContainsKey("pathSettingsPage"));
                    mode.SelectedIndex = (int)HuntMode.Path;
                    var save = Find<Button>(dialog, "saveAccountSettings");
                    save.PerformClick();
                    PumpUntil(() => dialog.HasSaved && save.Enabled);
                }
                using var reopened = Open();
                var saved = accounts.Load().Single(x => x.Id == id).Automation;
                Require(saved.StationaryCenter?.Point.X == 10 && saved.HuntAreas.Count == 2 &&
                    saved.HuntAreas[0].Center.Point.X == 40 && saved.HuntAreas[1].Center.Point.X == 10);
                Require(Find<NumericUpDown>(reopened, "huntArea0Radius").Value == 24 &&
                    Find<NumericUpDown>(reopened, "huntArea1Radius").Value == 12);
                var remove = Find<Button>(reopened, "huntArea1Remove");
                Require(remove.Visible && remove.Right <= remove.Parent!.ClientSize.Width);
            }
        }
        finally { UiText.Language = language; }

        AccountSettingsForm Open()
        {
            var form = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes,
                freeHuntPoints: library) { ShowInTaskbar = false, Opacity = 0 };
            form.Show();
            System.Windows.Forms.Application.DoEvents();
            return form;
        }

        static void Choose(Form form, string key, string name)
        {
            var combo = Find<ComboBox>(form, key);
            typeof(ComboBox).GetMethod("OnDropDown", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(combo, [EventArgs.Empty]);
            combo.SelectedIndex = combo.Items.IndexOf(name);
            typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(combo, [EventArgs.Empty]);
            Require(combo.Text == name);
        }
    }

    private static void FreeHuntPointPresetPersistence()
    {
        using var fixture = new Fixture();
        var paths = new WowDataPaths(fixture.Root);
        var library = new JsonFreeHuntPointStore(paths.FreeHuntPoints);
        var first = new FreeHuntStart(0, new(123.45m, -67.89m, 12.34m) { RecordedAt = DateTimeOffset.UtcNow });
        var second = new FreeHuntStart(1, new(-100, 420, 33));
        var saved = library.Save("  猎人1级  ", first);
        library.Save("猎人6级", second);
        Expect<InvalidOperationException>(() => library.Save("猎人1级", second));
        Require(saved.Name == "猎人1级" && saved.ToStart() == (first with { Point = first.Point with { RecordedAt = null } }));
        var fresh = new JsonFreeHuntPointStore(paths.FreeHuntPoints).Load();
        Require(fresh.Count == 2 && fresh.Single(point => point.Name == "猎人6级").ToStart() == second);
        using var json = JsonDocument.Parse(File.ReadAllText(paths.FreeHuntPoints));
        var fields = json.RootElement.GetProperty("profiles")[0].EnumerateObject().Select(field => field.Name).ToHashSet();
        Require(fields.SetEquals(["name", "mapId", "x", "y", "z"]));
        Require(!File.Exists(paths.AccountSchemes) && !File.Exists(paths.Accounts));
    }

    private static void AccountFreeHuntPointSelectionRestores()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var accountId = accounts.Add(Profile(1), "", fixture.Online);
        var paths = new WowDataPaths(fixture.Root);
        var schemes = new JsonAccountSchemeStore(paths.AccountSchemes);
        var library = new JsonFreeHuntPointStore(paths.FreeHuntPoints);
        var start = new FreeHuntStart(0, new(123.45m, -67.89m, 12.34m) { RecordedAt = DateTimeOffset.UtcNow });
        var preset = library.Save("猎人25级", start);
        library.Save("另一地图", start with { MapId = 1 });
        accounts.SaveConfiguration(accountId, "", new() { Mode = HuntMode.Free, FreeHunt = new() { Start = start } }, schemes);

        using (var legacy = OpenSettings())
        {
            var choices = LoadedChoices(legacy);
            Require(choices.Text == preset.Name && Equals(choices.SelectedItem, preset));
        }

        var alias = library.Save("猎人26级", start);
        using (var editing = OpenSettings())
        {
            var choices = LoadedChoices(editing);
            Require(choices.Text == UiText.Get("选择挂机点"));
            Select(choices, choices.Items.IndexOf(alias));
            Require(choices.Text == alias.Name);
            Select(choices, 0);
            Require(choices.Text == alias.Name);
            Save(editing);
        }

        using (var reopened = OpenSettings())
        {
            var choices = LoadedChoices(reopened);
            Require(choices.Text == alias.Name && Equals(choices.SelectedItem, alias));
            Find<Button>(reopened, "clearFreeHuntStart").PerformClick();
            Require(choices.Text == UiText.Get("选择挂机点"));
            Save(reopened);
        }

        using var cleared = OpenSettings();
        Require(LoadedChoices(cleared).Text == UiText.Get("选择挂机点") &&
            accounts.Load().Single(account => account.Id == accountId).Automation?.FreeHunt.Start is null);

        AccountSettingsForm OpenSettings()
        {
            var dialog = new AccountSettingsForm(accounts.Load().Single(account => account.Id == accountId), accounts,
                schemes, freeHuntPoints: library) { ShowInTaskbar = false, Opacity = 0 };
            dialog.Show();
            return dialog;
        }

        static ComboBox LoadedChoices(AccountSettingsForm dialog)
        {
            const string controlName = "freeHuntPresetChoices";
            PumpUntil(() => dialog.Controls.Find(controlName, true).SingleOrDefault() is ComboBox { Enabled: true });
            return Find<ComboBox>(dialog, controlName);
        }

        static void Select(ComboBox choices, int index)
        {
            choices.SelectedIndex = index;
            typeof(ComboBox).GetMethod("OnSelectionChangeCommitted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(choices, [EventArgs.Empty]);
        }

        static void Save(AccountSettingsForm dialog)
        {
            var save = Find<Button>(dialog, "saveAccountSettings");
            save.PerformClick();
            PumpUntil(() => dialog.HasSaved && save.Enabled);
        }
    }
}
