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
    private readonly NumericUpDown _maintenanceArrowThreshold = Number("maintenanceArrowThreshold", 0,
        MaintenanceSettings.MaximumArrowRestockThreshold);
    private readonly CheckBox _sellWhiteEquipment = Check(UiText.Get("自动出售白色装备"), "maintenanceSellWhiteEquipment");
    private readonly TextBox _bagKeep = BagFilterField("maintenanceBagKeep");
    private readonly DataGridView _bagSell = SaleFilterField();
    private readonly TextBox _bagDiscard = BagFilterField("maintenanceBagDiscard");
    private readonly RadioButton _bagKeepMode = BagRuleMode("保留", "maintenanceBagKeepMode");
    private readonly RadioButton _bagSellMode = BagRuleMode("出售", "maintenanceBagSellMode");
    private readonly RadioButton _bagDiscardMode = BagRuleMode("丢弃", "maintenanceBagDiscardMode");
    private MaintenanceSettings _maintenance = new();
    private CancellationTokenSource? _manualMaintenanceRequest;

    private void PopulateMaintenancePage(Func<CancellationToken, Task<CleanupNpcBinding?>>? readNpc,
        Func<CancellationToken, Task<BagInventory>>? readInventory,
        Func<MaintenanceSettings, CancellationToken, Task<MerchantSaleResult>>? sellInventory)
    {
        var cleanup = MaintenanceNpcRow("清包", _maintenanceCleanupNpc, readNpc,
            () => _maintenance.CleanupNpc, npc => _maintenance = _maintenance with { CleanupNpc = npc });
        var repair = MaintenanceNpcRow("修理", _maintenanceRepairNpc, readNpc,
            () => _maintenance.RepairNpc, npc => _maintenance = _maintenance with { RepairNpc = npc }, repair: true);
        var arrows = MaintenanceNpcRow("弓箭补给（猎人）", _maintenanceArrowNpc, readNpc,
            () => _maintenance.ArrowNpc, npc => _maintenance = _maintenance with { ArrowNpc = npc });
        var (inventory, displayInventory) = CreateInventorySection(readInventory);
        var sellNow = CreateManualMaintenanceButton(readInventory, sellInventory, displayInventory);
        var thresholdCaption = Caption(UiText.Get("弓箭补给阈值"));
        var threshold = Row(thresholdCaption, _maintenanceArrowThreshold, sellNow);
        UpdateHunterSettings();
        _hunter.CheckedChanged += (_, _) => UpdateHunterSettings();
        var guide = Caption(string.Join(Environment.NewLine,
            UiText.Get("在游戏里选中能提供相应服务的商人，点对应行的「绑定当前 NPC」，再点「保存账号设置」。同一商人可绑定多项服务。"),
            UiText.Get("猎人挂机时，箭袋有空格且剩余箭量不超过阈值，就会安排补箭。"),
            UiText.Get("点击「出售并整备」会自动走到同地图已绑定的清包商人，按背包规则出售，视商人提供的服务修理和补箭。完成后停在商人处。")));
        if (_maintenanceSchemes is not null)
            guide.Text += Environment.NewLine + UiText.Get("「更新整备」修改共用方案。只保存账号时，整备改动保存为账号自定义。");
        guide.Name = "maintenanceUsage";
        guide.ForeColor = SettingsPalette.Muted;
        guide.Margin = new Padding(3, 1, 4, 7);
        var supplies = SettingsLayout.Section(CreateMaintenanceHeading(), guide, cleanup, repair, arrows, threshold);
        var quality = SettingsLayout.Section(UiText.Get("品质处理"), Row(_sellWhiteEquipment));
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
        TrackChanges(_bagKeep, _bagDiscard, _maintenanceArrowThreshold, _sellWhiteEquipment);

        void UpdateHunterSettings() => arrows.Enabled = thresholdCaption.Enabled = _maintenanceArrowThreshold.Enabled = _hunter.Checked;
    }

    private Control CreateBagRulesSection()
    {
        var keyword = TextField("maintenanceBagKeyword");
        keyword.PlaceholderText = keyword.AccessibleName = UiText.Get("输入关键字");
        keyword.Width = 130;
        keyword.Margin = new(8, 0, 0, 0);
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
        SettingsLayout.AddRowFields(entry, addKeyword, keyword);
        var saleCard = DesktopTheme.Card(_bagSell, SettingsPalette.Input, new Padding(2));
        var editor = new Panel { Height = 154 };
        editor.Controls.AddRange([_bagKeep, saleCard, _bagDiscard]);
        (RadioButton Select, Control Page)[] pages = [(_bagKeepMode, _bagKeep), (_bagSellMode, saleCard), (_bagDiscardMode, _bagDiscard)];
        foreach (var (select, page) in pages)
            select.CheckedChanged += (_, _) =>
            {
                if (!select.Checked) return;
                if (page != saleCard) _bagSell.EndEdit();
                foreach (var (_, editorPage) in pages) editorPage.Visible = editorPage == page;
            };
        var selector = Row(_bagKeepMode, _bagSellMode, _bagDiscardMode, entry);
        _bagSellMode.Checked = true;
        _bagSell.CellContentClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == _bagSell.Columns["remove"].Index)
                _bagSell.Rows.RemoveAt(e.RowIndex);
        };
        _bagSell.RowsAdded += (_, _) => MarkDirty();
        _bagSell.RowsRemoved += (_, _) => MarkDirty();
        _bagSell.CellValueChanged += (_, _) => MarkDirty();
        var section = SettingsLayout.Section(UiText.Get("背包处理名单"),
            Caption(UiText.Get("每行一个关键字，按物品名称包含匹配。保留和丢弃优先于出售。")), selector, editor);
        selector.WrapContents = true;
        return section;

        void AddKeyword()
        {
            var value = keyword.Text.Trim();
            if (value.Length == 0) return;
            if (_bagSellMode.Checked)
            {
                if (!HasKeyword(ReadSaleEntries(), value)) _bagSell.Rows.Add(value);
            }
            else
            {
                var list = _bagKeepMode.Checked ? _bagKeep : _bagDiscard;
                var lines = list.Lines;
                if (!HasKeyword(lines, value)) list.Lines = [.. lines, value];
            }
            keyword.Clear();
            keyword.Focus();
        }

        static bool HasKeyword(IEnumerable<string> entries, string value) =>
            entries.Any(entry => string.Equals(entry.Trim(), value, StringComparison.OrdinalIgnoreCase));
    }

    private Control MaintenanceNpcRow(string title, TextBox display, Func<CancellationToken, Task<CleanupNpcBinding?>>? readNpc,
        Func<CleanupNpcBinding?> current, Action<CleanupNpcBinding?> apply, bool repair = false)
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
            if (npc is not { IsValid: true } || !(repair ? npc.CanRepair : npc.SellsGoods))
            {
                _status.Text = UiText.Get(repair ? "请在游戏中选中支持修理的 NPC，再点绑定。" : "请在游戏中选中一位商人，再点绑定。");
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
        var labelWidth = TextRenderer.MeasureText(UiText.Get("弓箭补给（猎人）"), Font).Width + 10;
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
        foreach (var action in new[] { refresh, sell, discard, keep })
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
        AddColumn("bag", "背包", 110);
        AddColumn("slot", "格位", 48);
        AddColumn("item", "物品", null);
        AddColumn("quality", "品质", 100);
        AddColumn("quantity", "数量", 74);
        grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (grid.IsCurrentCellDirty && grid.CurrentCell?.OwningColumn == selection)
                grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        grid.CellValueChanged += (_, e) =>
        {
            if (e.RowIndex >= 0 && e.ColumnIndex == selection.Index) UpdateActions();
        };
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
        sell.Click += (_, _) => Assign(_bagSell);
        discard.Click += (_, _) => Assign(_bagDiscard);
        keep.Click += (_, _) => Assign(_bagKeep);
        var actions = Row(refresh, sell, discard, keep);
        var section = SettingsLayout.Section(UiText.Get("背包物品"), actions, grid);
        actions.WrapContents = true;
        return (section, Display);

        void Display(BagInventory inventory)
        {
            if (IsDisposed || Disposing) return;
            grid.Rows.Clear();
            foreach (var item in inventory.Items.OrderBy(item => item.Bag).ThenBy(item => item.Slot))
            {
                var bag = item.Bag == 0 ? UiText.Get("行囊") : item.BagName ?? UiText.Format("背包 {0}", item.Bag);
                var name = item.Name?.Trim() is { Length: > 0 } itemName ? itemName : null;
                var index = grid.Rows.Add(false, bag, item.Slot, name ?? $"#{item.EntryId}", FormatQuality(item.Quality), item.Quantity);
                var row = grid.Rows[index];
                row.Tag = name;
                if (name is null) row.Cells[selection.Index].ReadOnly = true;
            }
            grid.ClearSelection();
            UpdateActions();
        }

        void AddColumn(string name, string caption, int? width)
        {
            var column = new DataGridViewTextBoxColumn { Name = name, HeaderText = UiText.Get(caption), ReadOnly = true };
            if (width is { } fixedWidth)
            {
                column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                column.Width = fixedWidth;
            }
            grid.Columns.Add(column);
        }

        IEnumerable<DataGridViewRow> CheckedRows() => grid.Rows.Cast<DataGridViewRow>()
            .Where(row => row.Tag is string && row.Cells[selection.Index].Value is true);

        void UpdateActions() => sell.Enabled = discard.Enabled = keep.Enabled = CheckedRows().Any();

        void Assign(Control destination)
        {
            grid.EndEdit();
            var rows = CheckedRows().ToArray();
            if (rows.Length == 0) return;
            var names = rows.Select(row => row.Tag).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var list in new[] { _bagKeep, _bagDiscard })
            {
                var remaining = list.Lines.Where(name => !names.Contains(name.Trim()));
                list.Lines = (list == destination ? remaining.Concat(names) : remaining).ToArray();
            }
            var remainingSaleEntries = ReadSaleEntries().Where(name => !names.Contains(name.Trim()));
            SetSaleEntries((destination == _bagSell ? remainingSaleEntries.Concat(names) : remainingSaleEntries).ToArray());
            var mode = destination == _bagSell ? _bagSellMode : destination == _bagKeep ? _bagKeepMode : _bagDiscardMode;
            mode.Checked = true;
            foreach (var row in rows) row.Cells[selection.Index].Value = false;
        }
    }

    private Button CreateManualMaintenanceButton(Func<CancellationToken, Task<BagInventory>>? readInventory,
        Func<MaintenanceSettings, CancellationToken, Task<MerchantSaleResult>>? sellInventory, Action<BagInventory> displayInventory)
    {
        var button = Button(UiText.Get("出售并整备"), "maintenanceSellInventory");
        button.Margin = new(12, 3, 0, 3);
        button.Enabled = sellInventory is not null;
        button.Click += async (_, _) => await EditSettingsAsync(async () =>
        {
            if (sellInventory is null) return;
            using var request = new CancellationTokenSource();
            _manualMaintenanceRequest = request;
            _status.Text = UiText.Get("正在前往清包商人并整备…");
            try
            {
                var result = await sellInventory(ReadMaintenanceSettings(), request.Token);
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
            RepairOutcome.Unconfirmed => UiText.Get(" 修理结果未确认。"),
            _ => ""
        };
        _status.Text += result.Arrows switch
        {
            ArrowSupplyOutcome.Full => UiText.Format(" 箭袋已满（{0}/{1}），补给 {2} 组。", result.Quiver!.Quantity,
                result.Quiver.Capacity, result.ArrowPurchases),
            ArrowSupplyOutcome.NoFreeSlots => UiText.Format(" 箭袋无空格（{0}/{1}），补给 {2} 组。", result.Quiver!.Quantity,
                result.Quiver.Capacity, result.ArrowPurchases),
            ArrowSupplyOutcome.NoOffer => UiText.Format(" 当前商人的商品无法继续补满箭袋（{0}/{1}）。", result.Quiver!.Quantity,
                result.Quiver.Capacity),
            ArrowSupplyOutcome.Interrupted => UiText.Get(" 补箭已中断。"),
            ArrowSupplyOutcome.Unconfirmed => UiText.Get(" 补箭结果未确认。"),
            ArrowSupplyOutcome.InsufficientFunds => UiText.Format(" 铜币余额不足，已补给 {0} 组。", result.ArrowPurchases),
            _ => ""
        };
    }

    private static string FormatQuality(ItemQuality? quality) => UiText.Get(quality switch
    {
        ItemQuality.Poor => "粗糙（灰）", ItemQuality.Common => "普通（白）", ItemQuality.Uncommon => "优秀（绿）",
        ItemQuality.Rare => "精良（蓝）", ItemQuality.Epic => "史诗（紫）", ItemQuality.Legendary => "传说（橙）",
        ItemQuality.Artifact => "神器", ItemQuality.Heirloom => "传家宝", ItemQuality.Token => "时光徽章", _ => "未知"
    });

    private void ApplyMaintenanceSettings(MaintenanceSettings settings)
    {
        ApplyMaintenanceNpcSettings(FindMaintenanceScheme(settings.SchemeId)?.Npcs.ApplyTo(settings) ?? settings);
        _sellWhiteEquipment.Checked = settings.BagFilter.SellWhiteEquipment;
        _bagKeep.Lines = settings.BagFilter.Keep.ToArray();
        SetSaleEntries(settings.BagFilter.Sell);
        _bagDiscard.Lines = settings.BagFilter.Discard.ToArray();
    }

    private void ApplyMaintenanceNpcSettings(MaintenanceSettings settings, bool refreshChoices = true)
    {
        _maintenance = settings;
        _maintenanceCleanupNpc.Text = FormatMaintenanceNpc(settings.CleanupNpc);
        _maintenanceRepairNpc.Text = FormatMaintenanceNpc(settings.RepairNpc);
        _maintenanceArrowNpc.Text = FormatMaintenanceNpc(settings.ArrowNpc);
        _maintenanceArrowThreshold.Value = settings.ArrowRestockThreshold;
        _maintenanceSchemeBaseline = MaintenanceNpcSettings.From(settings);
        if (refreshChoices) DisplayMaintenanceSchemeSelection();
    }

    private MaintenanceSettings ReadMaintenanceSettings()
    {
        var draft = ReadMaintenanceNpcDraft();
        return draft with
        {
            SchemeId = MaintenanceNpcSettings.From(draft) == _maintenanceSchemeBaseline ? draft.SchemeId : null,
            BagFilter = new()
            {
                SellWhiteEquipment = _sellWhiteEquipment.Checked,
                Keep = _bagKeep.Lines,
                Sell = ReadSaleEntries(),
                Discard = _bagDiscard.Lines
            }
        };
    }

    private MaintenanceSettings ReadMaintenanceNpcDraft() => _maintenance with
        { ArrowRestockThreshold = (int)_maintenanceArrowThreshold.Value };

    private string[] ReadSaleEntries()
    {
        _bagSell.EndEdit();
        return _bagSell.Rows.Cast<DataGridViewRow>().Select(row => row.Cells["item"].Value).OfType<string>().ToArray();
    }

    private void SetSaleEntries(IEnumerable<string> entries)
    {
        _bagSell.Rows.Clear();
        foreach (var entry in entries) _bagSell.Rows.Add(entry);
    }

    private static string FormatMaintenanceNpc(CleanupNpcBinding? npc) => npc?.Position is { } point
        ? UiText.Format("{0} · 地图 {1} · X {2:0.0} · Y {3:0.0} · Z {4:0.0}", npc.Name, npc.MapId, point.X, point.Y, point.Z)
        : UiText.Get("未绑定");

    private static TextBox MaintenanceNpcField(string name) => new()
    {
        Name = name, ReadOnly = true, BackColor = SettingsPalette.Input
    };

    private static RadioButton BagRuleMode(string title, string name) => new()
    {
        Name = name, Text = UiText.Get(title), AutoSize = true, Margin = new Padding(3, 6, 10, 3)
    };

    private static TextBox BagFilterField(string name) => new()
    {
        Name = name, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical,
        Dock = DockStyle.Fill, BackColor = SettingsPalette.Input
    };

    private static DataGridView SaleFilterField()
    {
        var list = new DataGridView
        {
            Name = "maintenanceBagSell", Dock = DockStyle.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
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
