using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Accounts;
using Wow.Desktop.Shared;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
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
                using var form = new AccountSettingsForm(account with { Automation = new() { HunterEnabled = true } },
                    accounts, schemes, maintenanceSchemes: maintenanceSchemes);
                DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
                {
                    var tabs = Find<TabControl>(dialog, "accountSettingsTabs");
                    Aligned("savedAccountSchemes", "loadAccountScheme");
                    Aligned("hangupMode", "targetAcquireDistance");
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
