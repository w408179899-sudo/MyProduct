using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly RadioButton _scanStandard = new() { Name = "auctionStandard", Text = "普通扫货", Checked = true, AutoSize = true };
    private readonly RadioButton _scanOneKey = new() { Name = "auctionPlugin", Text = "一键购买", AutoSize = true };
    private readonly Button _scanPickKey = Button("选键", "auctionPickKey");
    private string _scanPurchaseKey = "";
    private readonly TrackBar _scanInterval = ChaseSlider("auctionKeyInterval", AuctionScanSettings.MinPeriodMs,
        AuctionScanSettings.MaxPeriodMs, AuctionScanSettings.DefaultPeriodMs);

    private void SetScanKey(string key)
    {
        _scanPurchaseKey = key;
        _scanPickKey.Text = string.IsNullOrEmpty(key) ? "选键" : KeyboardPickerDialog.DisplayKey(key);
    }

    private readonly TextBox _scanCategory = TextField("auctionCategory");
    private readonly TextBox _scanSubcategory = TextField("auctionSubcategory");
    private readonly TextBox _scanItem = TextField("auctionItem");
    private readonly NumericUpDown _scanGold = Number("auctionGold", 0, 999999);
    private readonly NumericUpDown _scanSilver = Number("auctionSilver", 0, 99);
    private readonly NumericUpDown _scanCopper = Number("auctionCopper", 0, 99);
    private readonly NumericUpDown _reserveGold = Number("auctionReserveGold", 0, 999999);
    private readonly NumericUpDown _reserveSilver = Number("auctionReserveSilver", 0, 99);
    private readonly NumericUpDown _reserveCopper = Number("auctionReserveCopper", 0, 99);
    private readonly NumericUpDown _scanQuantity = Number("auctionQuantity", 1, AuctionScanSettings.MaxQuantity);
    private readonly TextBox _scanNpcDisplay = MaintenanceNpcField("scanAuctionNpc");
    private CleanupNpcBinding? _scanNpc;
    private AuctionMailboxBinding? _scanMailbox;
    private readonly TextBox _scanMailboxDisplay = MaintenanceNpcField("scanMailbox");

    private void SetScanMailbox(AuctionMailboxBinding? value)
    {
        _scanMailbox = value;
        _scanMailboxDisplay.Text = value is null ? "未绑定，请站到邮箱 4 码内" :
            $"地图 {value.MapId} · 邮箱 {value.EntryId} · ({value.Position.X:F1}, {value.Position.Y:F1}, {value.Position.Z:F1})";
    }
    private readonly TrackBar _scanTimeout = ChaseSlider("auctionTimeout", 1, 60, 2);
    private readonly CheckBox _hourlyService = Check("每小时收件并上架", "auctionHourlyService");
    private readonly CheckBox _retryUncharged = Check("重开后未扣款就补买（延迟成交可能超买）", "auctionRetryUncharged");
    private int _scanItemId;
    private Action? _resetMaterials;
    private bool _closeAfterScan;
    private CancellationTokenSource? _auctionRequest;

    private void ApplyAuctionScan(AuctionScanSettings rule)
    {
        SetScanKey(rule.PurchaseKey ?? "");
        _scanInterval.Value = rule.Normalize().PurchaseIntervalMs;
        _scanStandard.Checked = !rule.OneKeyPurchase;
        _scanOneKey.Checked = rule.OneKeyPurchase;
        SetScanMailbox(rule.Mailbox);
        _scanNpc = rule.AuctionNpc;
        _scanNpcDisplay.Text = FormatMaintenanceNpc(_scanNpc);
        _scanTimeout.Value = rule.TimeoutSeconds;
        _hourlyService.Checked = rule.HourlyService;
        _retryUncharged.Checked = rule.RetryUncharged;
        _scanQuantity.Value = rule.Quantity;
        _reserveGold.Value = rule.ReserveCopper / 10000;
        _reserveSilver.Value = rule.ReserveCopper / 100 % 100;
        _reserveCopper.Value = rule.ReserveCopper % 100;
        _scanCategory.Text = rule.Category;
        _scanSubcategory.Text = rule.Subcategory;
        _scanItem.Text = rule.Item;
        _scanItemId = rule.ItemId;
        _resetMaterials?.Invoke();
        SetScanPrice(rule.MaxCopper);
    }

    private void SetScanPrice(long copper = 1)
    {
        copper = Math.Max(1, copper);
        _scanGold.Value = copper / 10000;
        _scanSilver.Value = copper / 100 % 100;
        _scanCopper.Value = copper % 100;
    }

    private AuctionScanSettings ReadAuctionScan() => new AuctionScanSettings(_scanItem.Text,
        (long)(_scanGold.Value * 10000 + _scanSilver.Value * 100 + _scanCopper.Value),
        _scanCategory.Text, _scanSubcategory.Text, _scanTimeout.Value, (int)_scanQuantity.Value, _retryUncharged.Checked, _scanItemId)
        {
            OneKeyPurchase = _scanOneKey.Checked, PurchaseKey = _scanPurchaseKey,
            PurchaseIntervalMs = _scanInterval.Value,
            HourlyService = _hourlyService.Checked,
            AuctionNpc = _scanNpc, Mailbox = _scanMailbox,
            ReserveCopper = (long)(_reserveGold.Value * 10000 + _reserveSilver.Value * 100 + _reserveCopper.Value)
        }.Normalize();

    private enum ScanAction { Purchase, Refresh, CollectMail, ListBags }

    private TabPage CreateScanPage(Func<AuctionScanSettings, AuctionScanProgress, CancellationToken, Task<string>>? run,
        Func<AuctionScanSettings, IProgress<string>, CancellationToken, Task<AuctionMaterial[]>>? refresh,
        Func<CancellationToken, Task<CleanupNpcBinding?>>? readNpc,
        Func<CancellationToken, Task<AuctionMailboxBinding>>? readMailbox,
        Func<AuctionMailboxBinding, IProgress<string>, CancellationToken, Task<string>>? collectMail,
        Func<AuctionScanSettings, IProgress<string>, CancellationToken, Task<string>>? listBags)
    {
        var page = Page("扫拍卖", "auctionScanPage");
        BuildOnSelection(_tabs, page, () => PopulateScanPage(page, run, refresh, readNpc, readMailbox, collectMail, listBags));
        return page;
    }

    private void PopulateScanPage(TabPage page, Func<AuctionScanSettings, AuctionScanProgress, CancellationToken, Task<string>>? run,
        Func<AuctionScanSettings, IProgress<string>, CancellationToken, Task<AuctionMaterial[]>>? refresh,
        Func<CancellationToken, Task<CleanupNpcBinding?>>? readNpc,
        Func<CancellationToken, Task<AuctionMailboxBinding>>? readMailbox,
        Func<AuctionMailboxBinding, IProgress<string>, CancellationToken, Task<string>>? collectMail,
        Func<AuctionScanSettings, IProgress<string>, CancellationToken, Task<string>>? listBags)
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
        var favorites = new ComboBox
        {
            Name = "auctionFavorites", DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 258, DropDownWidth = 360, BackColor = SettingsPalette.Input
        };
        var addFavorite = Button("加入收藏", "auctionAddFavorite");
        var removeFavorite = Button("移除收藏", "auctionRemoveFavorite");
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
                SetScanPrice();
            _scanItem.Text = item.Name;
            _scanItemId = item.Id;
            status.Text = $"已选 {item.Name}，刷新时最低价 {item.Price}，可用 {item.Available:N0}";
            MarkDirty();
        }
        _scanItem.TextChanged += (_, _) =>
        {
            _scanItemId = 0;
            if (!syncing) favorites.SelectedIndex = -1;
        };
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
            if (favorites.SelectedItem is AuctionFavorite selected &&
                (selected.Item != _scanItem.Text || selected.ItemId != _scanItemId ||
                 selected.Category != _scanCategory.Text || selected.Subcategory != _scanSubcategory.Text))
                favorites.SelectedIndex = -1;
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
            SetScanPrice();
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
        void ShowFavorites(AuctionFavorite[] items, int index)
        {
            favorites.Items.Clear();
            foreach (var entry in items)
                if (entry is not null) favorites.Items.Add(entry);
            favorites.SelectedIndex = index;
            removeFavorite.Enabled = index >= 0;
        }
        ShowFavorites(_account.AuctionFavorites ?? [], -1);
        favorites.SelectedIndexChanged += (_, _) =>
        {
            removeFavorite.Enabled = favorites.SelectedIndex >= 0;
            if (syncing || favorites.SelectedItem is not AuctionFavorite item) return;
            var changed = _scanCategory.Text != item.Category || _scanSubcategory.Text != item.Subcategory;
            syncing = true;
            _scanCategory.Text = item.Category;
            _scanSubcategory.Text = item.Subcategory;
            _scanItem.Text = item.Item;
            _scanItemId = item.ItemId;
            SetScanPrice(item.MaxCopper);
            _scanQuantity.Value = item.Quantity;
            syncing = false;
            if (changed) _resetMaterials();
            else { filter.Clear(); Render(); }
            status.Text = $"已载入收藏 {item.Item}，点击开始扫拍卖后执行";
            MarkDirty();
        };
        void SaveFavorite(bool remove)
        {
            var rule = ReadAuctionScan();
            var favorite = remove ? favorites.SelectedItem as AuctionFavorite :
                new AuctionFavorite(rule.Item, rule.ItemId, rule.Category, rule.Subcategory, rule.MaxCopper, rule.Quantity);
            if (favorite is null) return;
            if (!remove && (rule.Item.Length == 0 || rule.Category.Length == 0 || rule.MaxCopper < 1))
            {
                status.Text = "请先填写分类、物品和最高单价";
                return;
            }
            try
            {
                var items = _accounts.UpdateAuctionFavorite(_account.Id, favorite, remove);
                syncing = true;
                ShowFavorites(items, remove ? -1 : 0);
                status.Text = remove ? $"已移除收藏 {favorite.Item}" : $"已保存收藏 {favorite.Item}";
            }
            catch (Exception error) { status.Text = $"保存收藏失败，{error.Message}"; }
            finally { syncing = false; }
        }
        addFavorite.Click += (_, _) => SaveFavorite(false);
        removeFavorite.Click += (_, _) => SaveFavorite(true);

        _scanCategory.Width = 100;
        _scanSubcategory.Width = 128;
        var top = Row(Caption("分类"), _scanCategory, Caption("子分类"), _scanSubcategory, Caption("搜索"), filter, load, count);
        layout.Controls.Add(top, 0, 0);
        layout.SetColumnSpan(top, 2);
        layout.Controls.Add(categories, 0, 1);
        layout.Controls.Add(grid, 1, 1);
        var start = Button("开始扫拍卖", "auctionStart", primary: true);
        _settingsHelpTip.SetToolTip(start, "同时绑定拍卖师和邮箱时，买满后收件、上架并重新购买相同数量，直到点击停止。");
        _settingsHelpTip.SetToolTip(_hourlyService, "勾选后每扫满一小时收件并上架，保留本轮进度。取消勾选后持续购买，直到买满或余额低于保留金额。");
        _settingsHelpTip.SetToolTip(_scanQuantity, "自动循环时按每轮限购，买满后整备并重置。未同时绑定拍卖师和邮箱时只扫一轮。");
        var stop = Button("停止", "auctionStop");
        var list = Button("登录拍卖行", "auctionListBags");
        _settingsHelpTip.SetToolTip(list, "只上架当前扫拍卖物品的全部可拍卖库存，时限 2 小时。右键背包物品，按右侧升序列表第三行单价减 1 铜上架，不足三条则跳过。");
        list.Enabled = listBags is not null;
        var manual = Button("手动收邮件", "auctionCollectMail");
        manual.Enabled = collectMail is not null;
        status.MinimumSize = new Size(285, 0);

        start.Enabled = run is not null;
        load.Enabled = refresh is not null;
        stop.Enabled = false;
        Control[] fields = [_scanCategory, _scanSubcategory, _scanItem, _scanGold, _scanSilver, _scanCopper, _scanQuantity, _retryUncharged,
            _hourlyService, _reserveGold, _reserveSilver, _reserveCopper];
        TrackChanges(fields);
        var timeoutLabel = Caption($"{_scanTimeout.Value} 秒");
        _scanTimeout.ValueChanged += (_, _) =>
        {
            timeoutLabel.Text = $"{_scanTimeout.Value} 秒";
            MarkDirty();
        };
        var stats = Caption("本轮统计    尚未开始");
        stats.Name = "auctionStats";
        var sales = Caption("");
        sales.Name = "auctionPluginSales";
        sales.ForeColor = stats.ForeColor = Color.FromArgb(9, 84, 137);
        const string pluginHelp = "只连按所选热键，直到手动停止。商品、单价、每次数量和保留金由游戏插件控制。";
        AuctionScanProgress? activeRepeat = null;
        string IntervalText() => $"{_scanInterval.Value} ms（约 {1000d / _scanInterval.Value:F1} 次/秒）";
        var intervalLabel = Caption(IntervalText());
        intervalLabel.Name = "auctionIntervalLabel";
        _scanInterval.AccessibleName = "一键购买连按间隔（毫秒）";
        _scanInterval.Width = 220;
        _scanInterval.ValueChanged += (_, _) =>
        {
            intervalLabel.Text = IntervalText();
            if (activeRepeat is not null) activeRepeat.LiveIntervalMs = _scanInterval.Value;
            MarkDirty();
        };
        void ShowMode()
        {
            _scanInterval.Enabled = _scanOneKey.Checked;
            _scanPickKey.Enabled = _scanOneKey.Checked && _auctionRequest is null;
            sales.Visible = _scanOneKey.Checked;
            sales.Text = "按本次开窗和当前商品统计成交，发键次数不等于成交件数。";
            stats.Text = _scanOneKey.Checked ? pluginHelp : "本轮统计    尚未开始";
            _settingsHelpTip.SetToolTip(start, _scanOneKey.Checked ? pluginHelp : "按本页设置扫货，绑定拍卖师和邮箱后自动循环。");
        }
        _scanOneKey.CheckedChanged += (_, _) => { ShowMode(); MarkDirty(); };
        _scanPickKey.Click += (_, _) =>
        {
            using var picker = new KeyboardPickerDialog(_scanPurchaseKey, "选择插件购买热键");
            if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedKey is not { } key) return;
            SetScanKey(key);
            MarkDirty();
        };
        ShowMode();
        var npcRow = MaintenanceNpcRow("拍卖师", _scanNpcDisplay, readNpc, () => _scanNpc,
            npc => _scanNpc = npc, npc => npc.CanAuction, "请在游戏中选中一位拍卖师，再点绑定。");
        var bindMailbox = Button("绑定附近邮箱", "scanMailboxBind");
        var clearMailbox = Button("解除绑定", "scanMailboxClear");
        bindMailbox.Enabled = readMailbox is not null;
        clearMailbox.Enabled = _scanMailbox is not null;
        _scanMailboxDisplay.Width = 365;
        _scanMailboxDisplay.TextChanged += (_, _) => clearMailbox.Enabled = _scanMailbox is not null;
        var mailboxRow = Row(Caption("邮箱"), _scanMailboxDisplay, bindMailbox, clearMailbox,
            Caption("背包保留"), _reserveGold, Caption("金"), _reserveSilver, Caption("银"), _reserveCopper, Caption("铜"));
        foreach (var field in new[] { _reserveGold, _reserveSilver, _reserveCopper })
            _settingsHelpTip.SetToolTip(field, "余额低于保留金额时停止购买并收件。等于时仍会购买，最后一笔可能使余额低于设定值。填 0 关闭低余额触发。");
        bindMailbox.Click += async (_, _) => await EditSettingsAsync(async () =>
        {
            if (readMailbox is null) return;
            using var request = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            status.Text = "正在读取附近邮箱";
            try
            {
                var mailbox = await readMailbox(request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (IsDisposed || Disposing) return;
                SetScanMailbox(mailbox);
                MarkDirty();
                status.Text = "已绑定附近邮箱，保存账号设置后保留";
            }
            catch (OperationCanceledException) { status.Text = "读取邮箱已取消或超时"; }
            catch (Exception error) { status.Text = error.Message; }
        });
        clearMailbox.Click += (_, _) =>
        {
            SetScanMailbox(null);
            MarkDirty();
            status.Text = "已解除邮箱绑定";
        };
        var options = SettingsLayout.Section("购买模式",
            Row(_scanStandard, _scanOneKey, _scanPickKey, Caption("连按间隔"), _scanInterval, intervalLabel,
                Caption("热键须与插件一致。下方交易设置仅用于普通扫货。")),
            npcRow, mailboxRow,
            Row(Caption("物品全名"), _scanItem, Caption("每轮数量"), _scanQuantity,
                Caption("最高单价（含）"), _scanGold, Caption("金"), _scanSilver, Caption("银"), _scanCopper, Caption("铜"), addFavorite, _hourlyService),
            Row(Caption("转圈后重开拍卖行"), _scanTimeout, timeoutLabel, _retryUncharged, Caption("我的收藏"), favorites, removeFavorite),
            Row(stats), Row(sales),
            Row(start, stop, status, manual, list));
        layout.Controls.Add(options, 0, 2);
        layout.SetColumnSpan(options, 2);
        page.Controls.Add(layout);
        stop.Click += (_, _) => _auctionRequest?.Cancel();
        start.Click += async (_, _) => await Execute(ScanAction.Purchase);
        load.Click += async (_, _) => await Execute(ScanAction.Refresh);
        list.Click += async (_, _) => await Execute(ScanAction.ListBags);
        manual.Click += async (_, _) => await Execute(ScanAction.CollectMail);
        async Task Execute(ScanAction action)
        {
            if (_auctionRequest is not null) return;
            if (action == ScanAction.CollectMail && _scanMailbox is null)
            {
                status.Text = "请先绑定附近邮箱";
                return;
            }
            var rule = ReadAuctionScan();
            if (action == ScanAction.Purchase && rule.OneKeyPurchase && string.IsNullOrWhiteSpace(rule.PurchaseKey))
            {
                status.Text = "请先选择插件购买热键";
                return;
            }
            if (action == ScanAction.ListBags && rule.Item.Length == 0)
            {
                status.Text = "请先选择要上架的扫拍卖物品";
                return;
            }
            using var request = new CancellationTokenSource();
            _auctionRequest = request;
            _scanStandard.Enabled = _scanOneKey.Enabled = _scanPickKey.Enabled = false;
            foreach (var field in fields) field.Enabled = false;
            mailboxRow.Enabled = npcRow.Enabled = _scanTimeout.Enabled = _save.Enabled = false;
            categories.Enabled = grid.Enabled = filter.Enabled = load.Enabled = start.Enabled = manual.Enabled = list.Enabled = false;
            favorites.Enabled = addFavorite.Enabled = removeFavorite.Enabled = false;
            stop.Enabled = true;
            status.Text = "正在连接";
            AuctionScanProgress? scan = null;
            using var timer = action == ScanAction.Purchase ? new System.Windows.Forms.Timer { Interval = 1000 } : null;
            void RenderStats()
            {
                if (scan is null || IsDisposed) return;
                var elapsed = scan.Elapsed;
                if (rule.OneKeyPurchase)
                {
                    sales.Text = scan.PluginSummary;
                    var sent = scan.KeyCount;
                    var rate = sent > 0 ? $"{sent / elapsed.TotalSeconds:F1} 次/秒" : "—";
                    var interval = sent > 0 ? $"{elapsed.TotalMilliseconds / sent:F1} ms" : "—";
                    stats.Text = $"一键购买 · {KeyboardPickerDialog.DisplayKey(rule.PurchaseKey)}     已发键 {sent} 次     " +
                        $"平均速度 {rate}     平均间隔 {interval}     用时 {(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
                    return;
                }
                var value = scan.Latest;
                var detail = value.UnverifiedDebit > 0 ? $"（另扣 {AuctionMaterial.Money(value.UnverifiedDebit)}）" : "";
                var text = $"本轮 · {rule.Item}     已买 {value.Purchased}/{rule.Quantity} 件     " +
                    $"花费 {AuctionMaterial.Money(value.Spent)}     均价 {value.Average}     " +
                    $"刷新 {value.Refreshes} 次     购买失败 {value.Misses} 次     待核实 {value.Pending} 件{detail}     " +
                    $"当前用时 {(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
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
                if (action == ScanAction.ListBags)
                {
                    status.Text = await listBags!(rule, progress, request.Token);
                }
                else if (action == ScanAction.CollectMail)
                {
                    status.Text = await collectMail!(rule.Mailbox!, progress, request.Token);
                }
                else if (action == ScanAction.Refresh)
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
                    if (rule.OneKeyPurchase) activeRepeat = scan;
                    timer!.Tick += (_, _) => RenderStats();
                    timer.Start();
                    RenderStats();
                    status.Text = await run!(rule, scan, request.Token);
                }
            }
            catch (OperationCanceledException) { status.Text = request.IsCancellationRequested ? "已停止" : "操作超时，请检查分类和物品是否可见"; }
            catch (Exception error) { status.Text = error.Message; }
            finally
            {
                timer?.Stop();
                activeRepeat = null;
                _auctionRequest = null;
                if (!IsDisposed)
                {
                    RenderStats();
                    _scanStandard.Enabled = _scanOneKey.Enabled = true;
                    _scanPickKey.Enabled = _scanOneKey.Checked;
                    foreach (var field in fields) field.Enabled = true;
                    mailboxRow.Enabled = npcRow.Enabled = _scanTimeout.Enabled = _save.Enabled = true;
                    categories.Enabled = grid.Enabled = filter.Enabled = true;
                    favorites.Enabled = addFavorite.Enabled = true;
                    removeFavorite.Enabled = favorites.SelectedIndex >= 0;
                    list.Enabled = listBags is not null;
                    manual.Enabled = collectMail is not null;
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
