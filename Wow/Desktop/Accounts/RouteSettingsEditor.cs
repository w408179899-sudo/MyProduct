using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed partial class RouteSettingsEditor : UserControl
{
    private const decimal CoordinateLimit = 1_000_000m;
    private const int CoordinatePrecision = 4;

    private readonly TextBox _routeName;
    private readonly DataGridView _grid;
    private readonly NumericUpDown _x;
    private readonly NumericUpDown _y;
    private readonly NumericUpDown _z;
    private readonly Button _replacePoint;
    private readonly Button _insertBefore;
    private readonly Button _insertPoint;
    private readonly Button _deletePoint;
    private readonly Button _undo;
    private readonly Button _addPoint;
    private readonly CheckBox _loop;
    private readonly CheckBox _reverseAtEnd;
    private readonly CheckBox _stopOnDeath;
    private readonly CheckBox _bindStationaryRadius;
    private readonly NumericUpDown _stationaryRadius;
    private readonly NumericUpDown _clearThreatRadius;
    private readonly Label _summary = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
        Margin = new Padding(3, 0, 3, 0), ForeColor = SettingsPalette.Muted, AutoEllipsis = true
    };
    private readonly PathRecordingBuffer _buffer = new();
    private bool _loading;
    private bool _refreshingPoints;

    public RouteSettingsEditor(string name, bool revive, Func<CancellationToken, Task<RoutePosition>>? readPosition,
        Func<decimal> spacing, ISharedRouteStore? routes, string? routesFolder, ExecuteRoute? runRoute = null,
        Func<decimal>? reach = null, bool cleanup = false, Func<CancellationToken, Task<CleanupNpcBinding?>>? readCleanupNpc = null)
    {
        _isCleanup = cleanup;
        _readCleanupNpc = readCleanupNpc;
        Name = name;
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;
        BackColor = SettingsPalette.Page;

        _routeName = new TextBox { Name = name + "Name", Anchor = AnchorStyles.Left | AnchorStyles.Right };
        _x = CoordinateInput(name + "X");
        _y = CoordinateInput(name + "Y");
        _z = CoordinateInput(name + "Z");
        _addPoint = ActionButton(name + "AddPoint", UiText.Get("手填点到末尾"), (_, _) => InsertPoint(_buffer.Points.Count));
        _replacePoint = ActionButton(name + "ReplacePoint", UiText.Get("替换选中点"), (_, _) => ReplaceSelectedPoint());
        _insertBefore = ActionButton(name + "InsertBeforePoint", UiText.Get("在选中点前插入"), (_, _) => InsertPoint(SelectedIndex));
        _insertPoint = ActionButton(name + "InsertPoint", UiText.Get("在选中点后插入"), (_, _) => InsertPoint(SelectedIndex + 1));
        _deletePoint = ActionButton(name + "DeletePoint", UiText.Get("删除选中点"), (_, _) => DeleteSelectedPoint());
        _undo = ActionButton(name + "Undo", UiText.Get("撤销上一步"), (_, _) => CommitPointEdit(_buffer.Undo(), UiText.Get("已撤销上一步。")));
        _loop = Option(name + "Loop", UiText.Get("循环路径"), true);
        _reverseAtEnd = Option(name + "ReverseAtEnd", UiText.Get("到终点反向"), false);
        _stopOnDeath = Option(name + "StopOnDeath", UiText.Get("死亡停止路径"), true);
        _bindStationaryRadius = Option(name + "BindStationaryRadius", UiText.Get("绑定原地打半径"), false);
        _stationaryRadius = RadiusInput(name + "StationaryRadius", 30m);
        _clearThreatRadius = RadiusInput(name + "ClearThreatRadius", 10m);
        _grid = CreateGrid(name + "Points");
        _grid.CurrentCellChanged += (_, _) => PopulatePointInputs();
        _routeName.TextChanged += SettingsValueChanged;
        _stationaryRadius.ValueChanged += SettingsValueChanged;
        _clearThreatRadius.ValueChanged += SettingsValueChanged;
        _bindStationaryRadius.CheckedChanged += (_, _) => _stationaryRadius.Enabled = _bindStationaryRadius.Checked;
        _stationaryRadius.Enabled = _bindStationaryRadius.Checked;
        _readPosition = readPosition;
        _spacing = spacing;
        _routes = routes;
        _routesFolder = routesFolder;
        _summary.Name = name + "Summary";
        _status.Name = name + "Status";
        _readCurrent = ActionButton(name + "ReadPosition", UiText.Get("读取当前位置"), async (_, _) => await CapturePositionAsync(append: false));
        _appendCurrent = ActionButton(name + "AppendCurrent", UiText.Get("添加当前位置到末尾"), async (_, _) => await CapturePositionAsync(append: true));
        _cancelRead = ActionButton(name + "CancelPositionRead", UiText.Get("取消读取"), (_, _) => _positionRead?.Cancel());
        _runRoute = runRoute;
        _reach = reach;
        _execute = new RoundedButton
        {
            Name = name + "Execute", Text = UiText.Get("执行路径"), Visible = runRoute is not null,
            AutoSize = true, MinimumSize = new Size(106, 30), Padding = new Padding(9, 0, 9, 0),
            Anchor = AnchorStyles.Right,
            BackColor = SettingsPalette.Primary, ForeColor = Color.White, BorderColor = SettingsPalette.Border
        };
        _execute.Click += async (_, _) => await ToggleExecutionAsync();
        Disposed += (_, _) => CancelExecution();

        var layout = new TableLayoutPanel
        {
            ColumnCount = 1,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = new Padding(8)
        };
        layout.SuspendLayout();
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var routeFields = new List<Control>();
        if (_routes is not null) routeFields.Add(AtHeight(CreateLibraryRow(name), 36));
        routeFields.Add(AtHeight(NameRow(), 36));
        if (cleanup) routeFields.Add(AtHeight(CreateCleanupNpcRow(name), 36));
        routeFields.Add(AtHeight(CreateExecutionRow(), 38));
        AddSection(UiText.Get("路线选择与录制"), routeFields.ToArray());
        var table = DesktopTheme.Card(_grid, SettingsPalette.Surface, new Padding(12, 3, 12, 5));
        table.Margin = new Padding(0, 3, 0, 0);
        layout.Controls.Add(table, 0, layout.RowCount++);
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var information = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty
        };
        information.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 47));
        information.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 53));
        information.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        information.Controls.Add(_summary, 0, 0);
        information.Controls.Add(_status, 1, 0);
        layout.Controls.Add(AtHeight(information, 24), 0, layout.RowCount++);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        var coordinates = AtHeight(Toolbar(FieldLabel("X"), _x, FieldLabel("Y"), _y, FieldLabel("Z"), _z, _readCurrent), 36);
        var edits = AtHeight(Toolbar(_replacePoint, _insertBefore, _insertPoint, _deletePoint, _undo), 36);
        _loop.Visible = _reverseAtEnd.Visible = !cleanup;
        var options = AtHeight(Toolbar(_loop, _reverseAtEnd, _stopOnDeath), 27);
        // Keep legacy shared-route values on round trips without offering a hunt-radius binding.
        var radiusOptions = Toolbar(_bindStationaryRadius, _stationaryRadius);
        foreach (Control legacy in radiusOptions.Controls) legacy.Visible = false;
        if (revive)
        {
            SettingsLayout.AddRowFields(radiusOptions, FieldLabel(UiText.Get("主动怪清除半径")), _clearThreatRadius, FieldLabel(UiText.Get("米")));
        }
        else
        {
            // Keep the hidden value available to round-trip the shared settings model.
            var clearThreat = SettingsLayout.Field(_clearThreatRadius);
            clearThreat.Visible = false;
            radiusOptions.Controls.Add(clearThreat);
        }
        radiusOptions.Visible = revive;
        AddSection(UiText.Get("编辑路线点与运行选项"), coordinates, edits, options, AtHeight(radiusOptions, 36));
        layout.ResumeLayout(false);
        Controls.Add(layout);
        RefreshPoints(-1);

        void AddSection(string title, params Control[] fields)
        {
            var section = SettingsLayout.Section(title, fields);
            section.Margin = new Padding(0, 0, 0, 5);
            layout.Controls.Add(section, 0, layout.RowCount++);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        }

        static Control AtHeight(Control control, int height)
        {
            control.Height = height;
            return control;
        }
    }

    public event EventHandler? SettingsChanged;

    public void LoadSettings(HuntRouteSettings settings)
    {
        _loading = true;
        try
        {
            _routeName.Text = settings.Name;
            _buffer.Load(settings.Points, settings.MapId);
            SetCleanupNpc(settings.CleanupNpc);
            _loop.Checked = settings.Loop;
            _reverseAtEnd.Checked = settings.ReverseAtEnd;
            _stopOnDeath.Checked = settings.StopOnDeath;
            _bindStationaryRadius.Checked = settings.BindStationaryRadius;
            SetInputValue(_stationaryRadius, settings.StationaryRadius);
            SetInputValue(_clearThreatRadius, settings.ClearThreatRadius);
            _loadedRoute = null;
            RefreshPoints(_buffer.Points.Count == 0 ? -1 : 0);
            MarkDraftSaved();
        }
        finally
        {
            _loading = false;
        }
    }

    public HuntRouteSettings ReadSettings() => new()
    {
        Name = _routeName.Text.Trim(),
        MapId = RouteMap,
        Points = _buffer.Points.ToArray(),
        Loop = !_isCleanup && _loop.Checked,
        ReverseAtEnd = !_isCleanup && _reverseAtEnd.Checked,
        StopOnDeath = _stopOnDeath.Checked,
        BindStationaryRadius = _bindStationaryRadius.Checked,
        StationaryRadius = _stationaryRadius.Value,
        ClearThreatRadius = _clearThreatRadius.Value,
        CleanupNpc = _cleanupNpc
    };

    private int SelectedIndex => _grid.CurrentCell?.RowIndex ?? -1;

    private void InsertPoint(int index)
    {
        if (IsReading || index < 0) return;
        _buffer.Insert(index, ReadPointInputs(), SelectedIndex);
        CommitPointEdit(index);
    }

    private void ReplaceSelectedPoint()
    {
        var index = SelectedIndex;
        if (IsReading || index < 0)
        {
            return;
        }

        _buffer.Replace(index, ReadPointInputs());
        CommitPointEdit(index);
    }

    private void DeleteSelectedPoint()
    {
        var index = SelectedIndex;
        if (IsReading || index < 0)
        {
            return;
        }

        _buffer.Delete(index);
        CommitPointEdit(Math.Min(index, _buffer.Points.Count - 1));
    }

    private void CommitPointEdit(int selection, string? status = null)
    {
        RefreshPoints(selection);
        _status.Text = status ?? UiText.Get("已更新路径点，可撤销。");
        SettingsValueChanged(this, EventArgs.Empty);
    }

    private HuntRoutePoint ReadPointInputs() => new(
        decimal.Round(_x.Value, CoordinatePrecision),
        decimal.Round(_y.Value, CoordinatePrecision),
        decimal.Round(_z.Value, CoordinatePrecision));

    private void RefreshPoints(int selectedIndex)
    {
        _refreshingPoints = true;
        _grid.SuspendLayout();
        try
        {
            _grid.Rows.Clear();
            var total = 0d;
            var points = _buffer.Points;
            for (var index = 0; index < points.Count; index++)
            {
                var point = points[index];
                var segment = index == 0 ? 0d : PathRecordingBuffer.Distance(points[index - 1], point);
                total += segment;
                _grid.Rows.Add(index + 1, point.X, point.Y, point.Z, segment);
            }

            _grid.CurrentCell = selectedIndex < 0 ? null : _grid.Rows[selectedIndex].Cells[0];
            _summary.Text = UiText.Format("点数 {0}　总距 {1:F2} 米　跳过 {2}", points.Count, total, _buffer.Skipped);
            if (RouteMap is { } map) _summary.Text += UiText.Format("　地图 {0}", map);
        }
        finally
        {
            _grid.ResumeLayout();
            _refreshingPoints = false;
        }

        PopulatePointInputs();
    }

    private void PopulatePointInputs()
    {
        if (_refreshingPoints)
        {
            return;
        }

        var index = SelectedIndex;
        var hasSelection = index >= 0 && index < _buffer.Points.Count;
        UpdateActionState();
        var point = hasSelection ? _buffer.Points[index] : default;
        SetInputValue(_x, point.X);
        SetInputValue(_y, point.Y);
        SetInputValue(_z, point.Z);
    }

    private void SettingsValueChanged(object? sender, EventArgs args)
    {
        if (!_loading)
        {
            SettingsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private CheckBox Option(string name, string text, bool value)
    {
        var option = new CheckBox { Name = name, Text = text, Checked = value, AutoSize = true, Anchor = AnchorStyles.Left };
        option.CheckedChanged += SettingsValueChanged;
        return option;
    }

    private TableLayoutPanel NameRow()
    {
        var row = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.Controls.Add(FieldLabel(UiText.Get("路线名称")), 0, 0);
        row.Controls.Add(SettingsLayout.Field(_routeName), 1, 0);
        return row;
    }

    private static FlowLayoutPanel Toolbar(params Control[] controls)
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        SettingsLayout.AddRowFields(bar, controls);
        return bar;
    }

    private static Label FieldLabel(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };

    private static Button ActionButton(string name, string text, EventHandler onClick)
    {
        var button = DesktopTheme.Button(text, name);
        button.MinimumSize = new Size(52, 29);
        button.Click += onClick;
        return button;
    }

    private static NumericUpDown CoordinateInput(string name) => new()
    {
        Name = name,
        Width = 108,
        DecimalPlaces = CoordinatePrecision,
        Minimum = -CoordinateLimit,
        Maximum = CoordinateLimit,
        Increment = 0.1m
    };

    private static NumericUpDown RadiusInput(string name, decimal value) => new()
    {
        Name = name,
        Width = 66,
        DecimalPlaces = 1,
        Minimum = 1m,
        Maximum = 500m,
        Increment = 0.1m,
        Value = value
    };

    private static void SetInputValue(NumericUpDown input, decimal value) =>
        input.Value = Math.Clamp(value, input.Minimum, input.Maximum);

    private static DataGridView CreateGrid(string name)
    {
        var grid = new DataGridView
        {
            Name = name,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            MultiSelect = false,
            ReadOnly = true,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            BackgroundColor = SystemColors.Window,
            BorderStyle = BorderStyle.FixedSingle
        };
        var index = PointColumn("PointIndex", UiText.Get("序号"), "0", 46);
        index.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
        index.Width = 64;
        index.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        index.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
        grid.Columns.AddRange(
            index,
            PointColumn("X", "X", "F4", 80),
            PointColumn("Y", "Y", "F4", 80),
            PointColumn("Z", "Z", "F4", 80),
            PointColumn("SegmentDistance", UiText.Get("与上一点距离 (米)"), "F2", 125));
        return grid;
    }

    private static DataGridViewTextBoxColumn PointColumn(string name, string label, string format, float width) => new()
    {
        Name = name,
        HeaderText = label,
        FillWeight = width,
        SortMode = DataGridViewColumnSortMode.NotSortable,
        DefaultCellStyle = new DataGridViewCellStyle { Format = format }
    };

}
