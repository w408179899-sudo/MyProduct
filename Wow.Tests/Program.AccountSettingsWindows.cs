using System.Reflection;
using Wow.Core.Accounts;
using Wow.Core.Inventory;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Config;
using Wow.Updater;

namespace Wow.Tests;

internal static partial class Program
{
    private static void AccountSettingsAllowsOtherAccountsDuringMaintenance()
    {
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var first = accounts.Add(Profile(1), "First", fixture.Online);
        var second = accounts.Add(Profile(2), "Second", fixture.Online);
        var runtime = new FakeAccountRuntime();
        var workspace = new ConsoleWorkspace(fixture.Root, new WowDataPaths(fixture.Root), new ProductConfiguration(), runtime);
        using var workspaceCleanup = new TestWorkspaceCleanup(workspace);
        var maintenanceStarted = new TaskCompletionSource<CancellationToken>();
        var maintenanceStopped = new TaskCompletionSource();
        using var manager = new AccountManagerForm(accounts, fixture.Setup, workspace, sellInventory: async (account, _, token) =>
        {
            Require(account.Id == first);
            maintenanceStarted.SetResult(token);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { maintenanceStopped.SetResult(); }
            return new MerchantSaleResult(0, [], [], null);
        }) { ShowInTaskbar = false, Opacity = 0 };
        manager.Show();
        var grid = Find<DataGridView>(manager, "accountList");
        var managerStatus = Find<Label>(manager, "accountStatus");
        PumpUntil(() => grid.Rows.Count == 2 && managerStatus.Text == "账号配置已载入。");

        // Close the old modal window from its nested message loop so the regression fails without hanging.
        var openedModally = false;
        using var modalGuard = new System.Windows.Forms.Timer { Interval = 20 };
        modalGuard.Tick += (_, _) =>
        {
            foreach (var window in SettingsWindows().Where(window => window.Modal))
            {
                openedModally = true;
                window.Close();
            }
        };
        modalGuard.Start();
        Click(first, "settings");
        modalGuard.Stop();
        if (openedModally || !manager.Enabled || !grid.Enabled)
            throw new InvalidOperationException("Account settings blocked the account manager.");

        var firstSettings = SettingsWindows().Single();
        firstSettings.Opacity = 0;
        Require(firstSettings.Owner is null && firstSettings.MinimizeBox && firstSettings.ShowInTaskbar);
        Find<TabControl>(firstSettings, "accountSettingsTabs").SelectTab("maintenanceSettingsPage");
        Find<Button>(firstSettings, "maintenanceSellInventory").PerformClick();
        PumpUntil(() => maintenanceStarted.Task.IsCompleted);
        Require(!Find<Button>(firstSettings, "saveAccountSettings").Enabled && grid.Enabled);

        firstSettings.WindowState = FormWindowState.Minimized;
        Click(first, "settings");
        Require(SettingsWindows().Single() == firstSettings && firstSettings.WindowState != FormWindowState.Minimized);
        Click(second, "workerToggle");
        PumpUntil(() => Row(second).Cells["workerToggle"].Value is true);
        Click(second, "workerToggle");
        PumpUntil(() => Row(second).Cells["workerToggle"].Value is false);

        Click(second, "settings");
        var secondSettings = SettingsWindows().Single(window => window != firstSettings);
        secondSettings.Opacity = 0;
        Find<TextBox>(secondSettings, "autoLoginCharacter").Text = "UpdatedSecond";
        Find<Button>(secondSettings, "saveAccountSettings").PerformClick();
        PumpUntil(() => ((AccountProfile)Row(second).Tag!).CharacterName == "UpdatedSecond" &&
            Find<Button>(secondSettings, "saveAccountSettings").Enabled);
        Require(accounts.Load().Single(account => account.Id == first).CharacterName == "First");
        Require(!maintenanceStarted.Task.Result.IsCancellationRequested && !maintenanceStopped.Task.IsCompleted);

        secondSettings.Close();
        Click(second, "settings");
        var reopened = SettingsWindows().Single(window => window != firstSettings);
        reopened.Opacity = 0;
        Require(reopened != secondSettings && Find<TextBox>(reopened, "autoLoginCharacter").Text == "UpdatedSecond");

        Find<Button>(manager, "exitApp").PerformClick();
        PumpUntil(() => manager.IsDisposed);
        Require(maintenanceStarted.Task.Result.IsCancellationRequested && maintenanceStopped.Task.IsCompleted &&
            firstSettings.IsDisposed && reopened.IsDisposed && runtime.StopAllCalls == 1);

        DataGridViewRow Row(Guid id) => grid.Rows.Cast<DataGridViewRow>().Single(row => ((AccountProfile)row.Tag!).Id == id);
        void Click(Guid id, string column) => typeof(DataGridView)
            .GetMethod("OnCellContentClick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(grid, [new DataGridViewCellEventArgs(grid.Columns[column].Index, Row(id).Index)]);
        static AccountSettingsForm[] SettingsWindows() => System.Windows.Forms.Application.OpenForms
            .OfType<AccountSettingsForm>().ToArray();
    }

    private static void UseAccountSettingsWindow(AccountManagerForm manager, Action open, Action<AccountSettingsForm> use)
    {
        open();
        using var dialog = System.Windows.Forms.Application.OpenForms.OfType<AccountSettingsForm>().SingleOrDefault()
            ?? throw new InvalidOperationException($"Account settings did not open: {Find<Label>(manager, "accountStatus").Text}");
        dialog.Opacity = 0;
        use(dialog);
        dialog.Close();
    }
}
