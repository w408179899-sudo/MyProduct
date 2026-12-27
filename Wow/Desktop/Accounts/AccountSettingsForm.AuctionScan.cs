using Wow.Core.Accounts;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly TextBox _scanCategory = TextField("auctionCategory");
    private readonly TextBox _scanSubcategory = TextField("auctionSubcategory");
    private readonly TextBox _scanItem = TextField("auctionItem");
    private readonly NumericUpDown _scanGold = Number("auctionGold", 0, 999999);
    private readonly NumericUpDown _scanSilver = Number("auctionSilver", 0, 99);
    private readonly NumericUpDown _scanCopper = Number("auctionCopper", 0, 99);
    private readonly NumericUpDown _scanQuantity = Number("auctionQuantity", 1, 999);
    private readonly TrackBar _scanTimeout = ChaseSlider("auctionTimeout", 5, 60, 15);
    private readonly CheckBox _retryUncharged = Check("重开后未扣款就补买（延迟成交可能超买）", "auctionRetryUncharged");
    private int _scanItemId;
    private Action? _resetMaterials;
    private bool _closeAfterScan;
    private CancellationTokenSource? _auctionRequest;

    private void ApplyAuctionScan(AuctionScanSettings rule)
    {
        _scanTimeout.Value = rule.TimeoutSeconds;
        _retryUncharged.Checked = rule.RetryUncharged;
        _scanQuantity.Value = rule.Quantity;
        _scanCategory.Text = rule.Category;
        _scanSubcategory.Text = rule.Subcategory;
        _scanItem.Text = rule.Item;
        _scanItemId = rule.ItemId;
        _resetMaterials?.Invoke();
        _scanGold.Value = rule.MaxCopper / 10000;
        _scanSilver.Value = rule.MaxCopper / 100 % 100;
        _scanCopper.Value = rule.MaxCopper % 100;
    }

    private AuctionScanSettings ReadAuctionScan() => new AuctionScanSettings(_scanItem.Text,
        (long)(_scanGold.Value * 10000 + _scanSilver.Value * 100 + _scanCopper.Value),
        _scanCategory.Text, _scanSubcategory.Text, _scanTimeout.Value, (int)_scanQuantity.Value, _retryUncharged.Checked, _scanItemId).Normalize();

    private TabPage CreateScanPage(Func<AuctionScanSettings, AuctionScanProgress, CancellationToken, Task<string>>? run,
        Func<AuctionScanSettings, IProgress<string>, CancellationToken, Task<AuctionMaterial[]>>? refresh)
    {
        var page = Page("扫拍卖", "auctionScanPage");
        BuildOnSelection(_tabs, page, () => PopulateScanPage(page, run, refresh));
        return page;
    }

    private void PopulateScanPage(TabPage page, Func<AuctionScanSettings, AuctionScanProgress, CancellationToken, Task<string>>? run,
        Func<AuctionScanSettings, IProgress<string>, CancellationToken, Task<AuctionMaterial[]>>? refresh)
    {
        var categories = new ListBox
        {
            Name = "auctionCategories", Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.None,
            BackColor = SettingsPalette.Surface, ForeColor = SettingsPalette.Text, DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = 32, ScrollAlwaysVisible = true, Margin = new Padding(0, 0, 8, 0)
        };
        categories.Items.AddRange(["全部杂货", "零件", "布料", "皮革", "金属和矿石", "烹饪", "草药", "附魔", "元素", "其它"]);
        categories.DrawItem += (_, e) =>
        {
            if (e.Index < 0) return;
            var selected = (e.State & DrawItemState.Selected) != 0;
            var bounds = e.Bounds;
            using var brush = new SolidBrush(selected ? SettingsPalette.Primary :
                e.Index == 0 ? SettingsPalette.Header : SettingsPalette.Surface);
            e.Graphics.FillRectangle(brush, bounds);
            bounds.X += e.Index == 0 ? 9 : 25;
            TextRenderer.DrawText(e.Graphics, categories.Items[e.Index].ToString(), categories.Font, bounds,
                selected ? Color.White : SettingsPalette.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        };
        var grid = new DataGridView
        {
            Name = "auctionMaterials", Dock = DockStyle.Fill, ReadOnly = true, MultiSelect = false,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, ScrollBars = ScrollBars.Vertical,
            ColumnHeadersHeight = 32, RowTemplate = { Height = 28 }, Margin = Padding.Empty
        };
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "price", HeaderText = "价格", FillWeight = 32,
            ValueType = typeof(long), SortMode = DataGridViewColumnSortMode.Automatic });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "name", HeaderText = "名称", FillWeight = 47,
            SortMode = DataGridViewColumnSortMode.Automatic });
        grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "available", HeaderText = "可用", FillWeight = 21,
            ValueType = typeof(int), SortMode = DataGridViewColumnSortMode.Automatic,
            DefaultCellStyle = new DataGridViewCellStyle { Format = "N0" } });
        grid.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex != 0 || e.RowIndex < 0 || grid.Rows[e.RowIndex].Tag is not AuctionMaterial material) return;
            e.Value = material.Price;
            e.FormattingApplied = true;
        };
        var filter = TextField("auctionFilter");
        filter.PlaceholderText = "筛选材料名称";
        var load = Button("刷新材料", "auctionRefresh");
        var count = Caption("请选择分类并刷新");
        AuctionMaterial[] materials = [];
        var syncing = false;
        var status = Caption("选择分类后点击刷新材料");
        void Render()
        {
            grid.Rows.Clear();
            var query = filter.Text.Trim();
            foreach (var item in materials.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                var index = grid.Rows.Add(item.Copper, item.Name, item.Available);
                grid.Rows[index].Tag = item;
            }
            grid.ClearSelection();
            var selected = grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(row => row.Tag is AuctionMaterial material &&
                material.Name == _scanItem.Text && (_scanItemId == 0 || _scanItemId == material.Id));
            if (selected is not null) selected.Selected = true;
            count.Text = materials.Length == 0 ? "请选择分类并刷新" : $"显示 {grid.RowCount} / {materials.Length} 种";
        }
        void Choose(int index)
        {
            if (index < 0 || grid.Rows[index].Tag is not AuctionMaterial item) return;
            if (_scanItem.Text != item.Name || _scanItemId > 0 && _scanItemId != item.Id)
                _scanGold.Value = _scanSilver.Value = _scanCopper.Value = 0;
            _scanItem.Text = item.Name;
            _scanItemId = item.Id;
            status.Text = $"已选 {item.Name}，刷新时最低价 {item.Price}，可用 {item.Available:N0}";
            MarkDirty();
        }
        _scanItem.TextChanged += (_, _) => _scanItemId = 0;
        grid.CellClick += (_, e) => Choose(e.RowIndex);
        grid.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter || grid.CurrentRow is null) return;
            Choose(grid.CurrentRow.Index);
            e.SuppressKeyPress = true;
        };
        filter.TextChanged += (_, _) => Render();
        _resetMaterials = () =>
        {
            syncing = true;
            categories.SelectedIndex = _scanCategory.Text == "杂货"
                ? (_scanSubcategory.Text.Length == 0 ? 0 : categories.Items.IndexOf(_scanSubcategory.Text)) : -1;
            syncing = false;
            materials = [];
            status.Text = "选择分类后点击刷新材料";
            filter.Clear();
            Render();
        };
        _resetMaterials();
        categories.SelectedIndexChanged += (_, _) =>
        {
            if (syncing || categories.SelectedIndex < 0) return;
            syncing = true;
            _scanItem.Clear();
            _scanGold.Value = _scanSilver.Value = _scanCopper.Value = 0;
            _scanCategory.Text = "杂货";
            _scanSubcategory.Text = categories.SelectedIndex == 0 ? "" : categories.SelectedItem!.ToString();
            syncing = false;
            _resetMaterials();
        };
        _scanCategory.TextChanged += (_, _) => { if (!syncing) _resetMaterials(); };
        _scanSubcategory.TextChanged += (_, _) => { if (!syncing) _resetMaterials(); };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(12, 8, 12, 8), ColumnCount = 2, RowCount = 3,
            AutoScroll = true
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 172));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _scanCategory.Width = 100;
        _scanSubcategory.Width = 128;
        var top = Row(Caption("分类"), _scanCategory, Caption("子分类"), _scanSubcategory, Caption("搜索"), filter, load, count);
        layout.Controls.Add(top, 0, 0);
        layout.SetColumnSpan(top, 2);
        layout.Controls.Add(categories, 0, 1);
        layout.Controls.Add(grid, 1, 1);
        var start = Button("开始扫拍卖", "auctionStart", primary: true);
        var stop = Button("停止", "auctionStop");

        start.Enabled = run is not null;
        load.Enabled = refresh is not null;
        stop.Enabled = false;
        Control[] fields = [_scanCategory, _scanSubcategory, _scanItem, _scanGold, _scanSilver, _scanCopper, _scanQuantity, _retryUncharged];
        TrackChanges(fields);
        var timeoutLabel = Caption($"{_scanTimeout.Value} 秒");
        _scanTimeout.ValueChanged += (_, _) =>
        {
            timeoutLabel.Text = $"{_scanTimeout.Value} 秒";
            MarkDirty();
        };
        var stats = Caption("本轮统计    尚未开始");
        stats.Name = "auctionStats";
        stats.ForeColor = Color.FromArgb(9, 84, 137);
        var options = SettingsLayout.Section("逐件购买",
            Row(Caption("物品全名"), _scanItem, Caption("购买数量"), _scanQuantity,
                Caption("最高单价（含）"), _scanGold, Caption("金"), _scanSilver, Caption("银"), _scanCopper, Caption("铜")),
            Row(Caption("转圈后重开拍卖行"), _scanTimeout, timeoutLabel, _retryUncharged),
            Row(stats),
            Row(start, stop, status));
        layout.Controls.Add(options, 0, 2);
        layout.SetColumnSpan(options, 2);
        page.Controls.Add(layout);
        stop.Click += (_, _) => _auctionRequest?.Cancel();
        start.Click += async (_, _) => await Execute(false);
        load.Click += async (_, _) => await Execute(true);
        async Task Execute(bool refreshing)
        {
            if (_auctionRequest is not null || (refreshing ? refresh is null : run is null)) return;
            var rule = ReadAuctionScan();
            using var request = new CancellationTokenSource();
            _auctionRequest = request;
            foreach (var field in fields) field.Enabled = false;
            _scanTimeout.Enabled = _save.Enabled = false;
            categories.Enabled = grid.Enabled = filter.Enabled = load.Enabled = start.Enabled = false;
            stop.Enabled = true;
            status.Text = "正在连接";
            AuctionScanProgress? scan = null;
            void RenderStats()
            {
                if (scan is null) return;
                var value = scan.Latest;
                var detail = value.UnverifiedDebit > 0 ? $"（另扣 {AuctionMaterial.Money(value.UnverifiedDebit)}）" : "";
                var text = $"本轮 · {rule.Item}     已买 {value.Purchased}/{rule.Quantity} 件     " +
                    $"花费 {AuctionMaterial.Money(value.Spent)}     均价 {value.Average}     " +
                    $"刷新 {value.Refreshes} 次     购买失败 {value.Misses} 次     待核实 {value.Pending} 件{detail}";
                if (stats.Text != text) stats.Text = text;
            }
            var progress = new Progress<string>(message =>
            {
                if (IsDisposed || _auctionRequest != request) return;
                status.Text = message;
                RenderStats();
            });
            try
            {
                if (refreshing)
                {
                    var result = await refresh!(rule, progress, request.Token);
                    request.Token.ThrowIfCancellationRequested();
                    materials = result;
                    filter.Clear();
                    Render();
                    status.Text = $"刷新完成，共 {result.Length} 种。单击材料后设置限价。";
                }
                else
                {
                    scan = new(progress);
                    RenderStats();
                    status.Text = await run!(rule, scan, request.Token);
                }
            }
            catch (OperationCanceledException) { status.Text = request.IsCancellationRequested ? "已停止" : "操作超时，请检查分类和物品是否可见"; }
            catch (Exception error) { status.Text = error.Message; }
            finally
            {
                _auctionRequest = null;
                if (!IsDisposed)
                {
                    RenderStats();
                    foreach (var field in fields) field.Enabled = true;
                    _scanTimeout.Enabled = _save.Enabled = true;
                    categories.Enabled = grid.Enabled = filter.Enabled = true;
                    start.Enabled = run is not null;
                    load.Enabled = refresh is not null;
                    stop.Enabled = false;
                    if (_closeAfterScan)
                    {
                        _closeAfterScan = false;
                        BeginInvoke(Close);
                    }
                }
            }
        }
    }
}
