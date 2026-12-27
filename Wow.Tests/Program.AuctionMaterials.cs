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
        using var fixture = new Fixture();
        var accounts = fixture.NewAccounts();
        var id = accounts.Add(Profile(1) with { Name = "拍卖测试" }, "测试角色", fixture.Online);
        var schemes = new JsonAccountSchemeStore(new WowDataPaths(fixture.Root).AccountSchemes);
        AuctionScanSettings? submitted = null;
        var sample = Enumerable.Range(1, 407).Select(i =>
            new AuctionMaterial(i, i == 8 ? "银叶草" : $"材料{i}", 100 + i, 1000 - i)).ToArray();
        using var form = new AccountSettingsForm(accounts.Load().Single(x => x.Id == id), accounts, schemes,
            refreshMaterials: (rule, _, _) =>
            {
                Require(rule.Category == "杂货" && rule.Subcategory == "");
                return Task.FromResult(sample);
            },
            scanAuction: (rule, progress, _) =>
            {
                submitted = rule;
                progress.Update(new(2, 799, 28, 3, 1, 390));
                return Task.FromResult("完成");
            });
        DriveDialog(() => form.ShowDialog(), dialog => dialog == form, dialog =>
        {
            Find<TabControl>(dialog, "accountSettingsTabs").SelectTab("auctionScanPage");
            var categories = Find<ListBox>(dialog, "auctionCategories");
            categories.SelectedIndex = 0;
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
            Find<NumericUpDown>(dialog, "auctionSilver").Value = 5;
            Find<NumericUpDown>(dialog, "auctionQuantity").Value = 4;
            Find<Button>(dialog, "auctionStart").PerformClick();
            var stats = Find<Label>(dialog, "auctionStats");
            Require(stats.Visible && stats.Text.Contains("已买 2/4 件") && stats.Text.Contains("花费 7 银 99 铜") &&
                stats.Text.Contains("均价 4 银 0 铜") && stats.Text.Contains("刷新 28 次") &&
                stats.Text.Contains("购买失败 3 次") && stats.Text.Contains("待核实 1 件（另扣 3 银 90 铜）"));
            Require(submitted is { Item: "银叶草", ItemId: 8, MaxCopper: 500 });
            categories.SelectedIndex = 2;
            Require(grid.RowCount == 0 && stats.Text.Contains("银叶草"));
        });
    }
}
