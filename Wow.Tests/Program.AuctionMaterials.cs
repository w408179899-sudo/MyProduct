using System.ComponentModel;
using System.Reflection;
using Wow.Core.Accounts;
using Wow.Desktop.Accounts;
using Wow.Infrastructure.Accounts;
using Wow.Infrastructure.Config;

namespace Wow.Tests;

internal static partial class Program
{
    private static void AuctionMaterialGrid()
    {
        var completion = new TaskCompletionSource<string>();
        AuctionScanProgress? activeScan = null;
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1) with { Name = "拍卖测试" }, "测试角色", fixture.Online);
        var other = accounts.Add(Profile(2), "第二角色", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        AuctionScanSettings? submitted = null;
        var mailbox = new AuctionMailboxBinding(1, 179896, new(10, 20, 30));
        var mailRuns = 0;
        var postings = 0;
        var sample = Enumerable.Range(1, 407).Select(i =>
            new AuctionMaterial(i, i == 8 ? "银叶草" : $"材料{i}", 100 + i, 1000 - i)).ToArray();
        using var form = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes,
            listScanBags: (rule, _, _) =>
            {
                Require(rule.AuctionNpc == Wow.Core.Paths.StormwindMaintenance.Auction);
                Require(rule is { Item: "银叶草", ItemId: 8 });
                postings++;
                return Task.FromResult("上架完成");
            },
            readScanMailbox: _ => Task.FromResult(mailbox),
            collectScanMail: async (box, _, token) =>
            {
                Require(box == mailbox);
                if (++mailRuns == 1) await Task.Delay(Timeout.Infinite, token);
                return "邮箱已清空";
            },
            readCleanupNpc: _ => Task.FromResult<Wow.Core.Paths.CleanupNpcBinding?>(Wow.Core.Paths.StormwindMaintenance.Auction),
            refreshMaterials: (rule, _, _) =>
            {
                Require(rule.Category == "杂货" && rule.Subcategory == "");
                return Task.FromResult(sample);
            },
            scanAuction: (rule, progress, _) =>
            {
                submitted = rule;
                if (rule.OneKeyPurchase)
                {
                    progress.KeySent();
                    progress.ReportPlugin(new PluginPurchaseStats(8170, "硬甲皮", 5, 2, 3, 2400, 1, 1, 0, 1).Summary());
                }
                else progress.Update(new(2, 799, 28, 3, 1, 390));
                activeScan = progress;
                return completion.Task;
            });
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectTab("auctionScanPage");
            var categories = Find<ListBox>(dialog, "auctionCategories");
            var copper = Find<NumericUpDown>(dialog, "auctionCopper");
            Require(copper.Value == 1);
            Require(Find<NumericUpDown>(dialog, "auctionQuantity").Maximum == 20000);
            var hourly = Find<CheckBox>(dialog, "auctionHourlyService");
            Require(hourly.Checked);
            hourly.Checked = false;
            var reserveGold = Find<NumericUpDown>(dialog, "auctionReserveGold");
            var reserveSilver = Find<NumericUpDown>(dialog, "auctionReserveSilver");
            var reserveCopper = Find<NumericUpDown>(dialog, "auctionReserveCopper");
            Require(reserveGold.Value == 0 && reserveSilver.Value == 20 && reserveCopper.Value == 0);
            reserveGold.Value = 1;
            reserveSilver.Value = 23;
            reserveCopper.Value = 45;
            Find<Button>(dialog, "scanAuctionNpcBind").PerformClick();
            var bindMail = Find<Button>(dialog, "scanMailboxBind");
            var clearMail = Find<Button>(dialog, "scanMailboxClear");
            Require(!clearMail.Enabled);
            bindMail.PerformClick();
            Require(clearMail.Enabled && Find<TextBox>(dialog, "scanMailbox").Text.Contains("179896"));
            clearMail.PerformClick();
            Require(!clearMail.Enabled);
            bindMail.PerformClick();
            var manual = Find<Button>(dialog, "auctionCollectMail");
            var stopMail = Find<Button>(dialog, "auctionStop");
            Require(manual.Visible && manual.Text == "手动收邮件");
            manual.PerformClick();
            var list = Find<Button>(dialog, "auctionListBags");
            Require(!list.Enabled);
            Require(mailRuns == 1 && !manual.Enabled && stopMail.Enabled && !bindMail.Enabled &&
                !Find<Button>(dialog, "auctionStart").Enabled);
            stopMail.PerformClick();
            PumpUntil(() => manual.Enabled && !stopMail.Enabled);
            manual.PerformClick();
            Require(mailRuns == 2 && submitted is null && manual.Enabled);
            Require(list.Enabled && list.Visible && list.Left > manual.Left);
            Find<TextBox>(dialog, "auctionItem").Clear();
            list.PerformClick();
            Require(postings == 0 && submitted is null && mailRuns == 2);
            clearMail.PerformClick();
            manual.PerformClick();
            Require(mailRuns == 2);
            bindMail.PerformClick();
            copper.Value = 21;
            categories.SelectedIndex = 0;
            Require(copper.Value == 1);
            copper.Value = 88;
            var grid = Find<DataGridView>(dialog, "auctionMaterials");
            Find<Button>(dialog, "auctionRefresh").PerformClick();
            PumpUntil(() => grid.RowCount == sample.Length);
            Require(grid.Controls.OfType<VScrollBar>().Any(bar => bar.Visible));
            Require(grid.Height >= 120 && grid.DisplayedRowCount(false) < grid.RowCount);
            Require(submitted is null);
            grid.FirstDisplayedScrollingRowIndex = 300;
            grid.Sort(grid.Columns[0], ListSortDirection.Descending);
            Require((long)grid.Rows[0].Cells[0].Value! == sample[^1].Copper);
            var filter = Find<TextBox>(dialog, "auctionFilter");
            filter.Text = "银叶草";
            Require(grid.RowCount == 1);
            typeof(DataGridView).GetMethod("OnCellClick", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(grid, [new DataGridViewCellEventArgs(1, 0)]);
            Require(submitted is null && Find<TextBox>(dialog, "auctionItem").Text == "银叶草");
            list.PerformClick();
            Require(postings == 1 && submitted is null && mailRuns == 2);
            Require(copper.Value == 1);
            copper.Value = 0;
            Find<NumericUpDown>(dialog, "auctionSilver").Value = 5;
            Find<NumericUpDown>(dialog, "auctionQuantity").Value = 4;
            var add = Find<Button>(dialog, "auctionAddFavorite");
            var favorites = Find<ComboBox>(dialog, "auctionFavorites");
            add.PerformClick();
            Require(favorites.Items.Count == 1 && add.Visible && favorites.Visible &&
                accounts.Load().Single(x => x.Id == other).AuctionFavorites.Length == 0);
            foreach (Control control in new Control[] { add, favorites, Find<Button>(dialog, "auctionRemoveFavorite") })
                Require(dialog.RectangleToScreen(dialog.ClientRectangle).Contains(control.RectangleToScreen(control.ClientRectangle)));
            copper.Value = 12;
            add.PerformClick();
            Require(favorites.Items.Count == 1 && accounts.Load().Single(x => x.Id == id).AuctionFavorites.Single()
                is { Item: "银叶草", ItemId: 8, MaxCopper: 512, Quantity: 4 });
            categories.SelectedIndex = 2;
            Require(favorites.SelectedIndex == -1 && copper.Value == 1);
            Find<NumericUpDown>(dialog, "auctionQuantity").Value = 1;
            favorites.SelectedIndex = 0;
            Require(submitted is null && categories.SelectedIndex == 0 && copper.Value == 12 &&
                Find<NumericUpDown>(dialog, "auctionQuantity").Value == 4);
            Find<TrackBar>(dialog, "auctionTimeout").Value = 1;
            Find<Button>(dialog, "auctionStart").PerformClick();
            var stats = Find<Label>(dialog, "auctionStats");
            Require(stats.Text.EndsWith("当前用时 00:00:00") &&
                dialog.RectangleToScreen(dialog.ClientRectangle).Contains(stats.RectangleToScreen(stats.ClientRectangle)));
            PumpUntil(() => !stats.Text.EndsWith("当前用时 00:00:00"));
            completion.SetResult("完成");
            PumpUntil(() => Find<Button>(dialog, "auctionStart").Enabled);
            Require(activeScan!.Elapsed.TotalSeconds >= 1);
            activeScan.Update(new());
            Require(activeScan.Elapsed.TotalSeconds < 1);
            Require(stats.Visible && stats.Text.Contains("已买 2/4 件") && stats.Text.Contains("花费 7 银 99 铜") &&
                stats.Text.Contains("均价 4 银 0 铜") && stats.Text.Contains("刷新 28 次") &&
                stats.Text.Contains("购买失败 3 次") && stats.Text.Contains("待核实 1 件（另扣 3 银 90 铜）"));
            Require(submitted?.TimeoutSeconds == 1 && submitted.Mailbox == mailbox);
            Require(submitted?.AuctionNpc == Wow.Core.Paths.StormwindMaintenance.Auction);
            Require(submitted is { Item: "银叶草", ItemId: 8, MaxCopper: 512, ReserveCopper: 12345, HourlyService: false });
            categories.SelectedIndex = 2;
            Require(grid.RowCount == 0 && stats.Text.Contains("银叶草"));
            var oneKey = Find<RadioButton>(dialog, "auctionPlugin");
            var picker = Find<Button>(dialog, "auctionPickKey");
            var interval = Find<TrackBar>(dialog, "auctionKeyInterval");
            Require(!interval.Enabled && interval.Value == 23);
            Require(!oneKey.Checked && !picker.Enabled);
            oneKey.Checked = true;
            Require(interval.Enabled && interval.Minimum == 10 && interval.Maximum == 200);
            interval.Value = 40;
            Require(Find<Label>(dialog, "auctionIntervalLabel").Text.Contains("40 ms"));
            Require(picker.Enabled && !Find<RadioButton>(dialog, "auctionStandard").Checked);
            submitted = null;
            Find<Button>(dialog, "auctionStart").PerformClick();
            Require(submitted is null);
            DriveDialog(picker.PerformClick, child => child.Name == "KeyboardPickerDialog", child =>
                child.Controls.OfType<Button>().Single(button => Equals(button.Tag, "Ctrl+D1")).PerformClick());
            Find<Button>(dialog, "auctionStart").PerformClick();
            Require(submitted is { OneKeyPurchase: true, PurchaseKey: "Ctrl+D1", PurchaseIntervalMs: 40 });
            var sales = Find<Label>(dialog, "auctionPluginSales");
            Require(sales.Visible && sales.Text.Contains("成交 2 单 / 3 件") && sales.Text.Contains("花费 24 银 0 铜") &&
                sales.Text.Contains("待核实 1") && dialog.RectangleToScreen(dialog.ClientRectangle).Contains(sales.RectangleToScreen(sales.ClientRectangle)));
            Require(stats.Text.Contains("已发键 1 次") && stats.Text.Contains("平均速度") && stats.Text.Contains("用时"));
            completion = new TaskCompletionSource<string>();
            Find<Button>(dialog, "auctionStart").PerformClick();
            Require(interval.Enabled && !picker.Enabled);
            interval.Value = 50;
            Require(activeScan!.LiveIntervalMs == 50);
            completion.SetResult("完成");
            PumpUntil(() => Find<Button>(dialog, "auctionStart").Enabled);
            Find<Button>(dialog, "saveAccountSettings").PerformClick();
            PumpUntil(() => form.HasSaved && Find<Button>(dialog, "saveAccountSettings").Enabled);
        });
        Require(accounts.Load().Single(x => x.Id == id).Automation.AuctionScan is
            { OneKeyPurchase: true, PurchaseKey: "Ctrl+D1", PurchaseIntervalMs: 50 } saved && saved.Mailbox == mailbox);
        Require(accounts.Load().Single(x => x.Id == other).Automation.AuctionScan is { Mailbox: null, ReserveCopper: 2000, HourlyService: true });
        using var reopened = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes);
        DriveDialog(() => reopened.ShowDialog(), dialog => dialog == reopened, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectTab("auctionScanPage");
            var favorites = Find<ComboBox>(dialog, "auctionFavorites");
            Require(Find<RadioButton>(dialog, "auctionPlugin").Checked &&
                Find<Button>(dialog, "auctionPickKey") is { Enabled: true, Text: "C+1" });
            Require(!Find<CheckBox>(dialog, "auctionHourlyService").Checked);
            Require(Find<TrackBar>(dialog, "auctionTimeout").Value == 1);
            Require(Find<TextBox>(dialog, "scanMailbox").Text.Contains("179896"));
            Require(Find<Button>(dialog, "scanMailboxClear").Enabled);
            Require(favorites.Items.Count == 1);
            favorites.SelectedIndex = 0;
            Require(Find<TextBox>(dialog, "auctionItem").Text == "银叶草");
            Require(Find<NumericUpDown>(dialog, "auctionReserveGold").Value == 1 &&
                Find<NumericUpDown>(dialog, "auctionReserveSilver").Value == 23 &&
                Find<NumericUpDown>(dialog, "auctionReserveCopper").Value == 45);
            Find<Button>(dialog, "auctionRemoveFavorite").PerformClick();
            Require(favorites.Items.Count == 0 && accounts.Load().Single(x => x.Id == id).AuctionFavorites.Length == 0);
        });
    }
}
