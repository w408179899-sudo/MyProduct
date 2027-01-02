using Wow.Core.Accounts;
using Wow.Core.Inventory;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class AccountSettingsForm
{
    private readonly TabPage _maintenancePage = Page(UiText.Get("整备"), "maintenanceSettingsPage");
    private readonly TextBox _maintenanceCleanupNpc = MaintenanceNpcField("maintenanceCleanupNpc");
    private readonly TextBox _maintenanceRepairNpc = MaintenanceNpcField("maintenanceRepairNpc");
    private readonly TextBox _maintenanceArrowNpc = MaintenanceNpcField("maintenanceArrowNpc");
    private readonly TextBox _maintenanceAuctionNpc = MaintenanceNpcField("maintenanceAuctionNpc");
    private readonly CheckBox _allAuction = Check(UiText.Get("全拍卖整备模式"), "maintenanceAllAuction");
    private readonly ComboBox _poorDiscount = AuctionDiscount("Poor");
    private readonly ComboBox _commonDiscount = AuctionDiscount("Common");
    private readonly ComboBox _uncommonDiscount = AuctionDiscount("Uncommon");

    private static ComboBox AuctionDiscount(string quality)
    {
        var box = new ComboBox { Name = "maintenanceDiscount" + quality, DropDownStyle = ComboBoxStyle.DropDownList, Width = 82 };
        for (int percent = 100; percent >= 80; percent--)
            box.Items.Add(UiText.Format("{0} 折", (percent / 10m).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)));
        box.SelectedIndex = 1;
        return box;
    }

    private void ApplySaleMode()
    {
        _sellWhiteEquipment.Enabled = _sellGreenEquipment.Enabled = !_allAuction.Checked;
        _poorDiscount.Enabled = _commonDiscount.Enabled = _uncommonDiscount.Enabled = _allAuction.Checked;
    }

    private readonly CheckBox _sellWhiteEquipment = Check(UiText.Get("自动出售白色装备"), "maintenanceSellWhiteEquipment");
    private readonly CheckBox _sellGreenEquipment = Check(UiText.Get("自动出售绿色装备"), "maintenanceSellGreenEquipment");
    private BagFilterSettings _bagBaseline = new();
    private readonly CheckBox _stopAfterBagHearth = Check(UiText.Get("包满炉石回程，落地后停止脚本"), "maintenanceStopAfterBagHearth");
    private readonly CheckBox _autoDiscardPoor = Check(UiText.Get("4级起自动丢弃灰色物品（单价铜币数 ≤ 角色等级）"), "maintenanceAutoDiscardPoor");
    private readonly CheckBox _cityBuff = Check(UiText.Get("每"), "maintenanceCityBuffEnabled");
    private readonly NumericUpDown _cityBuffMinutes = Number("maintenanceCityBuffMinutes", 1, MaintenanceSettings.MaxCityBuffMinutes);
    private readonly CheckBox _discardMinLevelEnabled = Check(UiText.Get("限制背包丢弃起始等级"), "maintenanceDiscardMinLevelEnabled");
    private readonly NumericUpDown _discardMinLevel = Number("maintenanceDiscardMinLevel", 1, BagFilterSettings.MaximumDiscardLevel);
    private readonly DataGridView _bagKeep = BagFilterList("maintenanceBagKeep");
    private readonly DataGridView _bagSell = BagFilterList("maintenanceBagSell");
    private readonly DataGridView _bagDiscard = BagFilterList("maintenanceBagDiscard");
    private readonly DataGridView _bagAuction = AuctionBagFilterList();
    private readonly RadioButton _bagKeepMode = BagRuleMode(BagRuleKind.Keep, "maintenanceBagKeepMode");
    private readonly RadioButton _bagSellMode = BagRuleMode(BagRuleKind.Sell, "maintenanceBagSellMode");
    private readonly RadioButton _bagDiscardMode = BagRuleMode(BagRuleKind.Discard, "maintenanceBagDiscardMode");
    private readonly RadioButton _bagAuctionMode = BagRuleMode(BagRuleKind.Auction, "maintenanceBagAuctionMode");
    private MaintenanceSettings _maintenance = new();
    private readonly CheckBox _fixedCity = Check(UiText.Get("使用固定整备路线"), "maintenanceFixedCity");
    private readonly CheckBox _cityHearth = Check(UiText.Get("使用炉石回程"), "maintenanceCityHearth");
    private readonly ComboBox _cityChoice = new()
    {
        Name = "maintenanceCityChoice", DropDownStyle = ComboBoxStyle.DropDownList, Width = 130,
        Items = { UiText.Get("暴风城"), UiText.Get("奥格瑞玛"), UiText.Get("铁炉堡") }, SelectedIndex = 0
    };
    private bool _loadingCity;
    private CancellationTokenSource? _manualMaintenanceRequest;

    private void PopulateMaintenancePage(Func<CancellationToken, Task<CleanupNpcBinding?>>? readNpc,
        Func<CancellationToken, Task<BagInventory>>? readInventory,
        Func<MaintenanceSettings, CancellationToken, Task<MerchantSaleResult>>? sellInventory,
        Func<CancellationToken, Task<CampNpcSaveResult>>? scanCampNpcs)
    {
        var cleanup = MaintenanceNpcRow("清包", _maintenanceCleanupNpc, readNpc,
            () => _maintenance.CleanupNpc, npc => _maintenance = _maintenance with { CleanupNpc = npc });
        var repair = MaintenanceNpcRow("修理", _maintenanceRepairNpc, readNpc,
            () => _maintenance.RepairNpc, npc => _maintenance = _maintenance with { RepairNpc = npc },
            npc => npc.CanRepair, "请在游戏中选中支持修理的 NPC，再点绑定。");
        var arrows = MaintenanceNpcRow("弹药补给（猎人）", _maintenanceArrowNpc, readNpc,
            () => _maintenance.ArrowNpc, npc => _maintenance = _maintenance with { ArrowNpc = npc });
        var auctioneer = MaintenanceNpcRow("拍卖行", _maintenanceAuctionNpc, readNpc,
            () => _maintenance.AuctionNpc, npc => _maintenance = _maintenance with { AuctionNpc = npc },
            npc => npc.CanAuction, "请在游戏中选中一位拍卖师，再点绑定。");
        var (inventory, displayInventory) = CreateInventorySection(readInventory);
        var sellNow = CreateManualMaintenanceButton(readInventory, sellInventory, displayInventory);
        UpdateHunterSettings();
        var guide = Caption(string.Join(Environment.NewLine,
            UiText.Get("在游戏里选中能提供相应服务的 NPC，点对应行的「绑定当前 NPC」，再点「保存账号设置」。同一 NPC 可绑定多项服务。"),
            UiText.Get("猎人在清包或修理时按远程武器补给。枪只买轻弹丸，需装备弹药袋。弓和弩补充箭袋。"),
            UiText.Get("点击「出售并整备」会到同地图的清包商人出售物品，并按商人提供的服务修理和补充弹药。仅在已绑定拍卖师且包内有可按最低价上架的物品时前往拍卖行。固定路线需绑定该城指定拍卖师。")));
        guide.Text += Environment.NewLine + UiText.Get("全拍卖模式保留修理和补给，停用商人出售。满包先清理，仍满才自动前往拍卖行。拍卖名单按原设置处理，其余灰、白、绿物品按最低单价打折，无报价则保留。");
        if (_maintenanceSchemes is not null)
            guide.Text += Environment.NewLine + UiText.Get("「更新整备」修改共用方案。只保存账号时，整备改动保存为账号自定义。");
        guide.Name = "maintenanceUsage";
        guide.ForeColor = SettingsPalette.Muted;
        guide.Margin = new Padding(3, 1, 4, 7);
        var routeHint = UiText.Get("商人 → 按需前往邮箱和拍卖师 → 飞行师（挂机返程）");
        var hint = new Label { AutoSize = true, ForeColor = SettingsPalette.Muted };
        void UpdateBuff()
        {
            _cityBuff.Enabled = _maintenanceEnabled.Checked && _fixedCity.Checked;
            _cityBuffMinutes.Enabled = _cityBuff.Enabled && _cityBuff.Checked;
        }
        _maintenanceEnabled.CheckedChanged += (_, _) => UpdateBuff();
        _cityBuff.CheckedChanged += (_, _) => UpdateBuff();
        void UpdateCity()
        {
            UpdateBuff();
            var enabled = _fixedCity.Checked;
            hint.Text = _cityChoice.SelectedIndex == 2
                ? routeHint + Environment.NewLine + UiText.Get("在铁炉堡，枪找楼下的布雷塔，弓和弩找楼上的斯克米。")
                : routeHint;
            cleanup.Enabled = repair.Enabled = !enabled;
            _cityChoice.Enabled = _cityHearth.Enabled = hint.Visible = enabled;
            UpdateHunterSettings();
            if (!_loadingCity)
                _maintenance = _maintenance with
                {
                    FixedCity = enabled ? _cityChoice.SelectedIndex switch
                    {
                        1 => "Orgrimmar", 2 => "Ironforge", _ => "Stormwind"
                    } : null,
                    UseCityHearthstone = _cityHearth.Checked
                };
        }
        _cityChoice.SelectedIndexChanged += (_, _) => UpdateCity();
        _fixedCity.CheckedChanged += (_, _) => UpdateCity();
        _cityHearth.CheckedChanged += (_, _) => UpdateCity();
        UpdateCity();
        TrackChanges(_fixedCity, _cityChoice, _cityHearth, _cityBuff, _cityBuffMinutes);
        var controls = new List<Control>
        {
            guide, Row(_cityBuff, _cityBuffMinutes, Caption(UiText.Get("分钟回主城飞行师，等两个 Buff 到齐再挂机（需固定整备路线）"))),
            Row(_discardMinLevelEnabled, _discardMinLevel), Row(_autoDiscardPoor, _stopAfterBagHearth),
            Row(_allAuction),
            Row(Caption(UiText.Get("灰色折扣")), _poorDiscount, Caption(UiText.Get("白色折扣")), _commonDiscount),
            Row(Caption(UiText.Get("绿色折扣")), _uncommonDiscount),
            auctioneer, cleanup, repair, arrows,
            Row(_fixedCity, _cityChoice, _cityHearth), hint, Row(sellNow)
        };
        if (_cloudDraft is null && scanCampNpcs is not null) controls.Add(Row(CreateCampNpcScanButton(scanCampNpcs)));
        var supplies = SettingsLayout.Section(CreateMaintenanceHeading(), controls.ToArray());
        var quality = SettingsLayout.Section(UiText.Get("品质处理"), Row(_sellWhiteEquipment), Row(_sellGreenEquipment));
        _discardMinLevel.Enabled = _discardMinLevelEnabled.Checked;
        _discardMinLevelEnabled.CheckedChanged += (_, _) => _discardMinLevel.Enabled = _discardMinLevelEnabled.Checked;
        var bagRules = CreateBagRulesSection();
        if (_cloudDraft is not null)
        {
            var body = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(12, 8, 12, 8) };
            body.Controls.Add(SettingsLayout.Column(Padding.Empty, supplies, quality, bagRules, inventory));
            _maintenancePage.Controls.Add(body);
        }
        else
        {
            var left = SettingsLayout.Column(new Padding(0, 0, 6, 0), supplies, quality);
            left.Name = "maintenanceSettingsLeft";
            var right = SettingsLayout.Column(new Padding(6, 0, 0, 0), bagRules, inventory);
            right.Name = "maintenanceSettingsRight";
            var columns = new TableLayoutPanel
            {
                ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, AutoScroll = true,
                Padding = new Padding(12, 8, 12, 8)
            };
            columns.ColumnStyles.Add(new(SizeType.Percent, 58));
            columns.ColumnStyles.Add(new(SizeType.Percent, 42));
            columns.RowStyles.Add(new(SizeType.AutoSize));
            columns.Controls.Add(left, 0, 0);
            columns.Controls.Add(right, 1, 0);
            _maintenancePage.Controls.Add(columns);
        }
        _allAuction.CheckedChanged += (_, _) => ApplySaleMode();
        ApplySaleMode();
        TrackChanges(_allAuction, _poorDiscount, _commonDiscount, _uncommonDiscount);
        TrackChanges(_sellWhiteEquipment, _sellGreenEquipment, _discardMinLevelEnabled, _discardMinLevel, _autoDiscardPoor, _stopAfterBagHearth);

        void UpdateHunterSettings() => arrows.Enabled = !_fixedCity.Checked;
    }

    private Button CreateCampNpcScanButton(Func<CancellationToken, Task<CampNpcSaveResult>> scan)
    {
        var button = Button(UiText.Get("扫描附近 NPC"), "maintenanceScanCampNpcs");
        button.Click += async (_, _) => await EditSettingsAsync(async () =>
        {
            using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            _status.Text = UiText.Get("正在扫描附近 NPC…");
            try
            {
                var result = await scan(request.Token);
                UpdateSettingsUi(() => _status.Text = result.Found == 0
                    ? UiText.Get("当前未发现已核实的 NPC。")
                    : UiText.Format("已保存 {0} 个 NPC，新增 {1} 个，更新 {2} 个。", result.Found, result.Added, result.Updated));
            }
            catch (OperationCanceledException)
            {
                UpdateSettingsUi(() => _status.Text = UiText.Get("扫描已取消或超时，请重试。"));
            }
        });
        return button;
    }

    private Control CreateBagRulesSection()
    {
        (RadioButton Mode, DataGridView List)[] lists =
            [(_bagKeepMode, _bagKeep), (_bagSellMode, _bagSell), (_bagDiscardMode, _bagDiscard), (_bagAuctionMode, _bagAuction)];
        var keyword = TextField("maintenanceBagKeyword");
        keyword.Width = 130;
        keyword.Margin = new(8, 0, 0, 0);
        var keywordField = SettingsLayout.Field(keyword, UiText.Get("输入物品全名"));
        var addKeyword = Button(UiText.Get("添加"), "maintenanceAddBagKeyword");
        addKeyword.MinimumSize = new(52, SettingsLayout.FieldHeight);
        addKeyword.Margin = new(4, 0, 0, 0);
        addKeyword.Enabled = false;
        addKeyword.Click += (_, _) => AddKeyword();
        keyword.TextChanged += (_, _) => addKeyword.Enabled = !string.IsNullOrWhiteSpace(keyword.Text);
        keyword.PreviewKeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter) e.IsInputKey = true;
        };
        keyword.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            AddKeyword();
        };
        var entry = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        SettingsLayout.AddRowFields(entry, addKeyword, keywordField);
        var pages = lists.Select(rule => (rule.Mode, rule.List,
            Card: DesktopTheme.Card(rule.List, SettingsPalette.Input, new Padding(2)))).ToArray();
        var editor = new Panel { Height = 154 };
        editor.Controls.AddRange(pages.Select(page => page.Card).ToArray());
        foreach (var (mode, list, card) in pages)
        {
            mode.CheckedChanged += (_, _) =>
            {
                if (!mode.Checked)
                {
                    list.EndEdit();
                    return;
                }
                foreach (var (_, _, page) in pages) page.Visible = page == card;
            };
            list.CellContentClick += (_, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex == list.Columns["remove"].Index)
                    list.Rows.RemoveAt(e.RowIndex);
            };
            list.RowsAdded += (_, _) => MarkDirty();
            list.RowsRemoved += (_, _) => MarkDirty();
            list.CellValueChanged += (_, _) => MarkDirty();
        }
        var selector = Row(_bagKeepMode, _bagSellMode, _bagDiscardMode, _bagAuctionMode, entry);
        _bagSellMode.Checked = true;
        var section = SectionWithHelp("背包处理名单", "maintenanceBagHelp",
            [
                "请填写物品全名，英文不区分大小写。填「厚皮」只匹配「厚皮」，不会匹配「厚皮帽」。",
                "同一物品碰上多条规则时，顺序是保留、丢弃、拍卖行、出售。比如「厚皮」同时在保留和出售名单里，就会留在包里。",
                "「出售」交给商人处理。「丢弃」名单和可自动丢弃的灰色物品合计达到每批随机的 3～10 件后整组删除。满包时不等数量。任务物品也会自动点「是」，可能同时放弃相关任务。"
            ],
            Caption(UiText.Get(_cloudDraft is null ? "所有账号共享名单。按物品全名匹配，保留、丢弃和拍卖行优先于出售。" :
                "每行一个物品全名，精确匹配。保留、丢弃和拍卖行优先于出售。")), selector, editor);
        selector.WrapContents = true;
        return section;

        void AddKeyword()
        {
            var value = keyword.Text.Trim();
            if (value.Length == 0) return;
            var list = lists.First(rule => rule.Mode.Checked).List;
            if (!ReadBagEntries(list).Any(item => string.Equals(item.Trim(), value, StringComparison.OrdinalIgnoreCase)))
            {
                if (list == _bagAuction) _bagAuction.Rows.Add(value, AuctionPriceMode.LowestAuction);
                else list.Rows.Add(value);
            }
            keyword.Clear();
            keyword.Focus();
        }
    }

    private Control MaintenanceNpcRow(string title, TextBox display, Func<CancellationToken, Task<CleanupNpcBinding?>>? readNpc,
        Func<CleanupNpcBinding?> current, Action<CleanupNpcBinding?> apply, Func<CleanupNpcBinding, bool>? supportsService = null,
        string invalidTarget = "请在游戏中选中一位商人，再点绑定。")
    {
        var caption = Caption(UiText.Get(title));
        var bind = Button(UiText.Get("绑定当前 NPC"), display.Name + "Bind");
        bind.Enabled = readNpc is not null;
        var clear = Button(UiText.Get("解除绑定"), display.Name + "Clear");
        clear.Enabled = current() is not null;
        display.TextChanged += (_, _) => clear.Enabled = current() is not null;
        clear.Click += (_, _) =>
        {
            apply(null);
            display.Text = FormatMaintenanceNpc(null);
            MarkDirty();
        };
        bind.Click += async (_, _) => await EditSettingsAsync(async () =>
        {
            if (readNpc is null) return;
            using var request = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _status.Text = UiText.Get("正在读取游戏中选中的 NPC…");
            CleanupNpcBinding? npc;
            try
            {
                npc = await readNpc(request.Token);
                request.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed) _status.Text = UiText.Get("读取已取消或超时，请重试。");
                return;
            }
            if (IsDisposed || Disposing) return;
            if (npc is not { IsValid: true } || !(supportsService?.Invoke(npc) ?? npc.SellsGoods))
            {
                _status.Text = UiText.Get(invalidTarget);
                return;
            }
            if (npc.Position is null)
            {
                _status.Text = UiText.Get("未读到 NPC 坐标，请重新选中后绑定。");
                return;
            }
            apply(npc);
            display.Text = FormatMaintenanceNpc(npc);
            MarkDirty();
        });
        var row = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 4, RowCount = 1,
            Dock = DockStyle.Top, Margin = new Padding(0, 1, 0, 2)
        };
        var labelWidth = TextRenderer.MeasureText(UiText.Get("弹药补给（猎人）"), Font).Width + 10;
        row.ColumnStyles.Add(new(SizeType.Absolute, Math.Max(124, labelWidth)));
        row.ColumnStyles.Add(new(SizeType.Percent, 100));
        row.ColumnStyles.Add(new(SizeType.AutoSize));
        row.ColumnStyles.Add(new(SizeType.AutoSize));
        caption.Anchor = AnchorStyles.Left;
        caption.Margin = new Padding(3, 3, 4, 3);
        display.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        foreach (var action in new[] { bind, clear })
        {
            action.Anchor = AnchorStyles.Left;
            action.Margin = new Padding(2, 3, 4, 3);
            action.Padding = new Padding(4, 0, 4, 0);
        }
        row.Controls.Add(caption, 0, 0);
        row.Controls.Add(SettingsLayout.Field(display), 1, 0);
        row.Controls.Add(bind, 2, 0);
        row.Controls.Add(clear, 3, 0);
        return row;
    }

    private (Control Section, Action<BagInventory> Display) CreateInventorySection(
        Func<CancellationToken, Task<BagInventory>>? readInventory)
    {
        var refresh = Button(UiText.Get("刷新背包"), "maintenanceRefreshInventory");
        refresh.Enabled = readInventory is not null;
        var sell = Button(UiText.Get("加入出售"), "maintenanceAddSell");
        var discard = Button(UiText.Get("加入丢弃"), "maintenanceAddDiscard");
        var keep = Button(UiText.Get("加入保留"), "maintenanceAddKeep");
        var auction = Button(UiText.Get("加入拍卖行"), "maintenanceAddAuction");
        foreach (var action in new[] { refresh, sell, discard, keep, auction })
        {
            action.Margin = new Padding(2, 3, 4, 3);
            action.Padding = new Padding(6, 0, 6, 0);
        }
        var grid = new DataGridView
        {
            Name = "maintenanceInventory", Height = 200, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, RowHeadersVisible = false, MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        var selection = new DataGridViewCheckBoxColumn
        {
            Name = "checked", HeaderText = UiText.Get("勾选"), SortMode = DataGridViewColumnSortMode.NotSortable,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.ColumnHeader
        };
        grid.Columns.Add(selection);
        AddColumn("bag", "背包", 83);
        AddColumn("slot", "格位", 45);
        AddColumn("item", "物品", null);
        var vendorPrice = AddColumn("vendorPrice", "商店售价", 100);
        vendorPrice.ValueType = typeof(uint);
        AddColumn("quality", "品质", 83);
        AddColumn("quantity", "数量", 60).ValueType = typeof(long);
        grid.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex != vendorPrice.Index) return;
            e.Value = FormatVendorPrice(e.Value is uint copper ? copper : null);
            e.FormattingApplied = true;
        };
        grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (grid.IsCurrentCellDirty && grid.CurrentCell?.OwningColumn == selection)
                grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        grid.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == selection.Index) UpdateActions();
        };
        var ruleColorsPending = false;
        foreach (var list in new[] { _bagKeep, _bagSell, _bagDiscard, _bagAuction })
        {
            var itemColumn = list.Columns["item"].Index;
            list.RowsAdded += (_, _) => QueueRuleColors();
            list.RowsRemoved += (_, _) => QueueRuleColors();
            list.CellValueChanged += (_, e) =>
            {
                if (e.RowIndex >= 0 && e.ColumnIndex == itemColumn) QueueRuleColors();
            };
        }
        UpdateActions();

        refresh.Click += async (_, _) => await EditSettingsAsync(async () =>
        {
            if (readInventory is null) return;
            using var request = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            BagInventory inventory;
            try
            {
                inventory = await readInventory(request.Token);
                request.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed) _status.Text = UiText.Get("读取已取消或超时，请重试。");
                return;
            }
            Display(inventory);
        });
        sell.Click += async (_, _) => await EditSettingsAsync(() => AssignAsync(_bagSell, _bagSellMode));
        discard.Click += async (_, _) => await EditSettingsAsync(() => AssignAsync(_bagDiscard, _bagDiscardMode));
        keep.Click += async (_, _) => await EditSettingsAsync(() => AssignAsync(_bagKeep, _bagKeepMode));
        auction.Click += async (_, _) => await EditSettingsAsync(() => AssignAsync(_bagAuction, _bagAuctionMode));
        var actions = Row(refresh, sell, discard, keep, auction);
        var section = SettingsLayout.Section(UiText.Get("背包物品"), actions, grid);
        actions.WrapContents = true;
        return (section, Display);

        void Display(BagInventory inventory)
        {
            if (IsDisposed || Disposing) return;
            grid.Rows.Clear();
            // Mining Pick, Skinning Knife, and Hearthstone are hidden from this list.
            var visibleItems = inventory.Items.Where(item => item.EntryId is not (2901 or 7005 or 6948));
            var groupedItems = visibleItems.OrderBy(item => item.Bag).ThenBy(item => item.Slot)
                .GroupBy(item => (item.EntryId, Name: item.Name?.Trim() ?? "", item.Quality, item.VendorSellPriceCopper));
            foreach (var stacks in groupedItems)
            {
                var item = stacks.First();
                var stackCount = stacks.Count();
                var bag = stacks.All(stack => stack.Bag == item.Bag) ? DisplayBag(item) : UiText.Get("多个背包");
                object slot = stackCount == 1 ? item.Slot : UiText.Format("{0} 格", stackCount);
                var name = stacks.Key.Name is { Length: > 0 } itemName ? itemName : null;
                var index = grid.Rows.Add(false, bag, slot, name ?? $"#{item.EntryId}", item.VendorSellPriceCopper,
                    FormatQuality(item.Quality), stacks.Sum(stack => (long)stack.Quantity));
                var row = grid.Rows[index];
                row.Tag = name;
                if (name is null) row.Cells[selection.Index].ReadOnly = true;
                if (stackCount > 1)
                {
                    var slotLabel = UiText.Get("格位");
                    var locations = string.Join(Environment.NewLine, stacks.Select(stack => $"{DisplayBag(stack)} · {slotLabel} {stack.Slot}"));
                    row.Cells["bag"].ToolTipText = row.Cells["slot"].ToolTipText = locations;
                }
            }
            UpdateRuleColors();
            grid.ClearSelection();
            UpdateActions();
        }

        void QueueRuleColors()
        {
            if (ruleColorsPending || grid.Rows.Count == 0 || !IsHandleCreated || Disposing) return;
            ruleColorsPending = true;
            // A batch assignment can change several lists. Color the final draft once.
            BeginInvoke((Action)(() =>
            {
                ruleColorsPending = false;
                if (!grid.IsDisposed) UpdateRuleColors();
            }));
        }

        void UpdateRuleColors()
        {
            var rules = new BagFilterSettings
            {
                Keep = BagEntries(_bagKeep).ToArray(), Sell = BagEntries(_bagSell).ToArray(),
                Discard = BagEntries(_bagDiscard).ToArray(), Auction = BagEntries(_bagAuction).ToArray()
            };
            foreach (DataGridViewRow row in grid.Rows)
            {
                var name = row.Tag as string;
                var rule = name is null ? null : rules.MatchListedRule(name);
                var (background, selected) = BagRuleColors(rule);
                row.DefaultCellStyle.BackColor = background;
                row.DefaultCellStyle.SelectionBackColor = selected;
                row.Cells["item"].ToolTipText = rule is { } match ? $"{name} · {BagRuleLabel(match)}" : "";
            }
        }

        static string DisplayBag(BagItem item) => item.Bag == 0 ? UiText.Get("行囊") : item.BagName ?? UiText.Format("背包 {0}", item.Bag);

        DataGridViewTextBoxColumn AddColumn(string name, string caption, int? width)
        {
            var column = new DataGridViewTextBoxColumn { Name = name, HeaderText = UiText.Get(caption), ReadOnly = true };
            if (width is { } fixedWidth)
            {
                column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                column.Width = fixedWidth;
            }
            grid.Columns.Add(column);
            return column;
        }

        IEnumerable<DataGridViewRow> CheckedRows() => grid.Rows.Cast<DataGridViewRow>()
            .Where(row => row.Tag is string && row.Cells[selection.Index].Value is true);

        void UpdateActions() => sell.Enabled = discard.Enabled = keep.Enabled = auction.Enabled = CheckedRows().Any();

        async Task AssignAsync(DataGridView destination, RadioButton mode)
        {
            grid.EndEdit();
            var rows = CheckedRows().ToArray();
            if (rows.Length == 0) return;
            var names = rows.Select(row => row.Tag).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var list in new[] { _bagKeep, _bagSell, _bagDiscard })
            {
                var remaining = ReadBagEntries(list).Where(name => !names.Contains(name.Trim()));
                SetBagEntries(list, list == destination ? remaining.Concat(names) : remaining);
            }
            if (destination == _bagAuction)
            {
                var existing = ReadBagEntries(_bagAuction).Select(name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var name in names)
                {
                    if (existing.Add(name)) _bagAuction.Rows.Add(name, AuctionPriceMode.LowestAuction);
                }
            }
            else
            {
                _bagAuction.EndEdit();
                var reassigned = _bagAuction.Rows.Cast<DataGridViewRow>()
                    .Where(row => row.Cells["item"].Value is string name && names.Contains(name.Trim())).ToArray();
                foreach (var row in reassigned) _bagAuction.Rows.Remove(row);
            }
            mode.Checked = true;
            if (_cloudDraft is not null)
                await SaveCloudDraftLocallyAsync();
            else
            {
                var draft = ReadMaintenanceSettings().BagFilter;
                Task SaveAssignmentsAsync() => Task.Run(() => _accounts.SaveBagAssignments(_account.Id, names, draft));
                await (SaveAndRefreshAsync?.Invoke(SaveAssignmentsAsync) ?? SaveAssignmentsAsync());
                _bagBaseline = SharedBagRules.Assign(_bagBaseline, draft, names);
                HasSaved = true;
                _status.Text = UiText.Get("已自动保存所选物品的处理方式。其他修改请单独保存。");
                TrackSavedSettings();
            }
            foreach (var row in rows) row.Cells[selection.Index].Value = false;
        }
    }

    private Button CreateManualMaintenanceButton(Func<CancellationToken, Task<BagInventory>>? readInventory,
        Func<MaintenanceSettings, CancellationToken, Task<MerchantSaleResult>>? sellInventory, Action<BagInventory> displayInventory)
    {
        var button = Button(UiText.Get("出售并整备"), "maintenanceSellInventory");
        void UpdateCaption() => button.Text = UiText.Get(_allAuction.Checked ? "拍卖并整备" : "出售并整备");
        _allAuction.CheckedChanged += (_, _) => UpdateCaption();
        UpdateCaption();
        button.Margin = new(12, 3, 0, 3);
        void UpdateEnabled() => button.Enabled = sellInventory is not null && _maintenanceEnabled.Checked;
        _maintenanceEnabled.CheckedChanged += (_, _) => UpdateEnabled();
        UpdateEnabled();
        button.Click += async (_, _) => await EditSettingsAsync(async () =>
        {
            if (sellInventory is null || !_maintenanceEnabled.Checked) return;
            using var request = new CancellationTokenSource();
            _manualMaintenanceRequest = request;
            try
            {
                var settings = CityRoute.Resolve(ReadMaintenanceSettings());
                _status.Text = UiText.Get(settings.BagFilter.AllAuction ? "正在执行全拍卖整备…" : "正在前往清包商人并整备…");
                var result = await sellInventory(settings, request.Token);
                if (IsDisposed || Disposing) return;
                ShowMaintenanceResult(result);
                if (readInventory is not null)
                {
                    using var refreshDeadline = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                    refreshDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                    try { displayInventory(await readInventory(refreshDeadline.Token)); }
                    catch (OperationCanceledException) when (refreshDeadline.IsCancellationRequested) { }
                }
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed && !request.IsCancellationRequested)
                    _status.Text = UiText.Get("整备已超时，请在游戏中核对实际结果。");
            }
            finally { _manualMaintenanceRequest = null; }
        });
        return button;
    }

    private void ShowMaintenanceResult(MerchantSaleResult result)
    {
        if (result.Unconfirmed is { } pending)
            _status.Text = UiText.Format("已确认出售 {0} 格，无法确认「{1}」的出售结果，操作已停止。", result.Sold.Length, pending.Name);
        else if (result.NoVendorValue.Length != 0)
            _status.Text = UiText.Format("已出售 {0} 格，跳过 {1} 格（{2} 格无商人售价）。", result.Sold.Length,
                result.Candidates - result.Sold.Length, result.NoVendorValue.Length);
        else
            _status.Text = UiText.Format("已出售 {0} 格，跳过 {1} 格。", result.Sold.Length, result.Candidates - result.Sold.Length);
        _status.Text += result.Repair switch
        {
            RepairOutcome.Repaired => UiText.Get(" 已修理装备。"),
            RepairOutcome.Interrupted => UiText.Get(" 修理已中断。"),
            RepairOutcome.Unavailable => UiText.Get(" 修理未执行。"),
            RepairOutcome.Unconfirmed => UiText.Get(" 修理结果未确认。"),
            _ => ""
        };
        _status.Text += result.Arrows switch
        {
            ArrowSupplyOutcome.Full => UiText.Format(" 弹药已满（{0}/{1}），补给 {2} 组。", result.Quiver!.Quantity,
                result.Quiver.Capacity, result.ArrowPurchases),
            ArrowSupplyOutcome.NoFreeSlots => UiText.Format(" 没有空余弹药格（{0}/{1}），补给 {2} 组。", result.Quiver!.Quantity,
                result.Quiver.Capacity, result.ArrowPurchases),
            ArrowSupplyOutcome.NoOffer => UiText.Format(" 当前商人的商品无法继续补充弹药（{0}/{1}）。", result.Quiver!.Quantity,
                result.Quiver.Capacity),
            ArrowSupplyOutcome.Interrupted => UiText.Get(" 补充弹药已中断。"),
            ArrowSupplyOutcome.Unavailable when result.ArrowPurchases > 0 =>
                UiText.Format(" 已补给 {0} 组，未继续购买弹药。", result.ArrowPurchases),
            ArrowSupplyOutcome.Unavailable => UiText.Get(" 未执行弹药补给。"),
            ArrowSupplyOutcome.Unconfirmed => UiText.Get(" 补充弹药结果未确认。"),
            ArrowSupplyOutcome.InsufficientFunds => UiText.Format(" 铜币余额不足，已补给 {0} 组。", result.ArrowPurchases),
            _ => ""
        };
        if (result.AuctionTravel is { } travel)
        {
            _status.Text += travel.Failure is { } error
                ? UiText.Format(" 前往拍卖师「{0}」未完成（{1}）", travel.Auctioneer, UiText.Get(error))
                : UiText.Format(" 已到达拍卖师「{0}」附近并面向拍卖师。", travel.Auctioneer);
            if (travel.Listing is { } listing)
            {
                _status.Text += UiText.Format(" 拍卖行已上架 {0}/{1} 格，共 {2} 件。", listing.Listed, listing.Candidates, listing.Quantity);
                if (listing.Pending is { } item)
                    _status.Text += UiText.Format(" 「{0}」已提交，上架结果未确认，操作已停止。", item.Name);
                else if (listing.Failure is { } failure)
                    _status.Text += UiText.Format(" 上架未完成（{0}）。", UiText.Get(failure));
                if (listing.WindowClosed is { } closed)
                    _status.Text += UiText.Get(closed ? " 拍卖窗口已关闭。" : " 拍卖窗口关闭未确认。");
            }
        }
    }

    private static string FormatQuality(ItemQuality? quality) => UiText.Get(quality switch
    {
        ItemQuality.Poor => "粗糙（灰）", ItemQuality.Common => "普通（白）", ItemQuality.Uncommon => "优秀（绿）",
        ItemQuality.Rare => "精良（蓝）", ItemQuality.Epic => "史诗（紫）", ItemQuality.Legendary => "传说（橙）",
        ItemQuality.Artifact => "神器", ItemQuality.Heirloom => "传家宝", ItemQuality.Token => "时光徽章", _ => "未知"
    });

    private static string FormatVendorPrice(uint? copper)
    {
        if (copper is not { } amount) return UiText.Get("未知");
        if (amount == 0) return UiText.Get("不可出售");
        var coins = new List<string>(3);
        if (amount >= 10_000) coins.Add(UiText.Format("{0}金", amount / 10_000));
        if (amount / 100 % 100 is > 0 and var silver) coins.Add(UiText.Format("{0}银", silver));
        if (amount % 100 is > 0 and var remainder) coins.Add(UiText.Format("{0}铜", remainder));
        return string.Join(" ", coins);
    }

    private void ApplyMaintenanceSettings(MaintenanceSettings settings)
    {
        _maintenanceEnabled.Checked = settings.Enabled;
        _cityBuff.Checked = settings.CityBuffEnabled;
        _cityBuffMinutes.Value = settings.CityBuffMinutes;
        ApplyMaintenanceNpcSettings(FindMaintenanceScheme(settings.SchemeId)?.Npcs.ApplyTo(settings) ?? settings);
        _allAuction.Checked = settings.BagFilter.AllAuction;
        _poorDiscount.SelectedIndex = 100 - settings.BagFilter.PoorPercent;
        _commonDiscount.SelectedIndex = 100 - settings.BagFilter.CommonPercent;
        _uncommonDiscount.SelectedIndex = 100 - settings.BagFilter.UncommonPercent;
        _sellWhiteEquipment.Checked = settings.BagFilter.SellWhiteEquipment;
        _sellGreenEquipment.Checked = settings.BagFilter.SellGreenEquipment;
        _discardMinLevel.Value = settings.BagFilter.DiscardMinLevel;
        _discardMinLevelEnabled.Checked = settings.BagFilter.DiscardMinLevelEnabled;
        _stopAfterBagHearth.Checked = settings.StopAfterBagHearthstone;
        _autoDiscardPoor.Checked = settings.BagFilter.AutoDiscardPoor;
        ApplyBagLists(settings.BagFilter);
    }

    internal void RefreshSharedBagLists(BagFilterSettings saved)
    {
        if (_cloudDraft is not null || IsDisposed || Disposing || SharedBagRules.SameLists(_bagBaseline, saved)) return;
        var loading = _loading;
        _loading = true;
        try
        {
            var draft = ReadMaintenanceSettings().BagFilter;
            var merged = SharedBagRules.Rebase(_bagBaseline, draft, saved);
            if (!SharedBagRules.SameLists(draft, merged)) ApplyBagLists(merged);
            _bagBaseline = saved;
        }
        finally { _loading = loading; }
    }

    private void ApplyBagLists(BagFilterSettings filter)
    {
        SetBagEntries(_bagKeep, filter.Keep);
        SetBagEntries(_bagSell, filter.Sell);
        SetBagEntries(_bagDiscard, filter.Discard);
        _bagAuction.Rows.Clear();
        foreach (var keyword in filter.Auction ?? [])
        {
            var mode = filter.AuctionPriceModes?.TryGetValue(keyword, out var savedMode) == true
                ? savedMode : AuctionPriceMode.LowestAuction;
            _bagAuction.Rows.Add(keyword, mode);
        }
    }

    private void ApplyMaintenanceNpcSettings(MaintenanceSettings settings, bool refreshChoices = true)
    {
        _maintenance = settings;
        _loadingCity = true;
        try
        {
            _cityChoice.SelectedIndex = settings.FixedCity switch { "Orgrimmar" => 1, "Ironforge" => 2, _ => 0 };
            _fixedCity.Checked = settings.City is not null;
            _cityHearth.Checked = settings.UseCityHearthstone;
        }
        finally { _loadingCity = false; }
        _maintenanceCleanupNpc.Text = FormatMaintenanceNpc(settings.CleanupNpc);
        _maintenanceRepairNpc.Text = FormatMaintenanceNpc(settings.RepairNpc);
        _maintenanceArrowNpc.Text = FormatMaintenanceNpc(settings.ArrowNpc);
        _maintenanceAuctionNpc.Text = FormatMaintenanceNpc(settings.AuctionNpc);
        _maintenanceSchemeBaseline = MaintenanceNpcSettings.From(settings);
        if (refreshChoices) DisplayMaintenanceSchemeSelection();
    }

    private MaintenanceSettings ReadMaintenanceSettings()
    {
        var draft = _maintenance;
        var auction = ReadBagEntries(_bagAuction);
        var priceModes = new Dictionary<string, AuctionPriceMode>(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in _bagAuction.Rows)
        {
            if (row.Cells["item"].Value is string keyword && row.Cells["auctionPriceMode"].Value is AuctionPriceMode mode)
                priceModes.TryAdd(keyword.Trim(), mode);
        }
        return draft with
        {
            Enabled = _maintenanceEnabled.Checked,
            StopAfterBagHearthstone = _stopAfterBagHearth.Checked,
            CityBuffEnabled = _cityBuff.Checked,
            CityBuffMinutes = (int)_cityBuffMinutes.Value,
            SchemeId = MaintenanceNpcSettings.From(draft) == _maintenanceSchemeBaseline ? draft.SchemeId : null,
            BagFilter = new()
            {
                AllAuction = _allAuction.Checked,
                PoorPercent = 100 - _poorDiscount.SelectedIndex,
                CommonPercent = 100 - _commonDiscount.SelectedIndex,
                UncommonPercent = 100 - _uncommonDiscount.SelectedIndex,
                SellWhiteEquipment = _sellWhiteEquipment.Checked,
                SellGreenEquipment = _sellGreenEquipment.Checked,
                DiscardMinLevel = (int)_discardMinLevel.Value,
                DiscardMinLevelEnabled = _discardMinLevelEnabled.Checked,
                AutoDiscardPoor = _autoDiscardPoor.Checked,
                Keep = ReadBagEntries(_bagKeep),
                Sell = ReadBagEntries(_bagSell),
                Discard = ReadBagEntries(_bagDiscard),
                Auction = auction,
                AuctionPriceModes = priceModes.Count > 0 ? priceModes : null
            }
        };
    }

    private static string[] ReadBagEntries(DataGridView list)
    {
        list.EndEdit();
        return BagEntries(list).ToArray();
    }

    private static IEnumerable<string> BagEntries(DataGridView list) =>
        list.Rows.Cast<DataGridViewRow>().Select(row => row.Cells["item"].Value).OfType<string>();

    private static void SetBagEntries(DataGridView list, IEnumerable<string> entries)
    {
        list.Rows.Clear();
        foreach (var entry in entries) list.Rows.Add(entry);
    }

    private static string FormatMaintenanceNpc(CleanupNpcBinding? npc) => npc?.Position is { } point
        ? UiText.Format("{0} · 地图 {1} · X {2:0.0} · Y {3:0.0} · Z {4:0.0}", npc.Name, npc.MapId, point.X, point.Y, point.Z)
        : UiText.Get("未绑定");

    private static TextBox MaintenanceNpcField(string name) => new()
    {
        Name = name, ReadOnly = true, BackColor = SettingsPalette.Input
    };

    private static RadioButton BagRuleMode(BagRuleKind rule, string name) => new()
    {
        Name = name, Text = BagRuleLabel(rule), AutoSize = true, Margin = new Padding(3, 6, 10, 3),
        BackColor = BagRuleColors(rule).Background, UseVisualStyleBackColor = false
    };

    private static string BagRuleLabel(BagRuleKind rule) => UiText.Get(rule switch
    {
        BagRuleKind.Keep => "保留", BagRuleKind.Sell => "出售", BagRuleKind.Discard => "丢弃",
        BagRuleKind.Auction => "拍卖行", _ => throw new ArgumentOutOfRangeException(nameof(rule))
    });

    private static (Color Background, Color Selected) BagRuleColors(BagRuleKind? rule) => rule switch
    {
        BagRuleKind.Keep => (Color.FromArgb(220, 245, 221), Color.FromArgb(183, 226, 190)),
        BagRuleKind.Sell => (Color.FromArgb(255, 239, 190), Color.FromArgb(248, 216, 137)),
        BagRuleKind.Discard => (Color.FromArgb(255, 221, 218), Color.FromArgb(245, 185, 182)),
        BagRuleKind.Auction => (Color.FromArgb(237, 224, 255), Color.FromArgb(214, 192, 244)),
        _ => (Color.Empty, Color.Empty)
    };

    private static DataGridView AuctionBagFilterList()
    {
        var list = BagFilterList("maintenanceBagAuction");
        var pricing = EnumChoiceColumn<AuctionPriceMode>("auctionPriceMode", "定价方式", 150,
        [
            (AuctionPriceMode.LowestAuction, "拍卖行最低价"),
            (AuctionPriceMode.Manual, "手动输入价格"),
            (AuctionPriceMode.SearchThenEnter, "搜索后输入价格")
        ]);
        list.Columns.Insert(list.Columns["remove"].Index, pricing);
        list.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (list.IsCurrentCellDirty && list.CurrentCell is DataGridViewComboBoxCell)
                list.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        return list;
    }

    private static DataGridView BagFilterList(string name)
    {
        var list = new DataGridView
        {
            Name = name, Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false, RowHeadersVisible = false, ColumnHeadersVisible = false, MultiSelect = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, ScrollBars = ScrollBars.Vertical
        };
        list.Columns.Add(new DataGridViewTextBoxColumn { Name = "item", SortMode = DataGridViewColumnSortMode.NotSortable });
        list.Columns.Add(new DataGridViewButtonColumn
        {
            Name = "remove", Text = "×", UseColumnTextForButtonValue = true, ToolTipText = UiText.Get("删除"),
            FlatStyle = FlatStyle.Flat, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = 28, Resizable = DataGridViewTriState.False
        });
        return list;
    }
}
