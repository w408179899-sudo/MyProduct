using Wow.Core.Accounts;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed class RouteSettingsEditor : UserControl
{
    private const decimal CoordinateLimit = 1_000_000m;
    private const int CoordinatePrecision = 4;

    private readonly TextBox _routeName;
    private readonly DataGridView _grid;
    private readonly NumericUpDown _x;
    private readonly NumericUpDown _y;
    private readonly NumericUpDown _z;
    private readonly Button _replacePoint;
    private readonly Button _insertPoint;
    private readonly Button _deletePoint;
    private readonly CheckBox _loop;
    private readonly CheckBox _reverseAtEnd;
    private readonly CheckBox _stopOnDeath;
    private readonly CheckBox _bindStationaryRadius;
    private readonly NumericUpDown _stationaryRadius;
    private readonly NumericUpDown _clearThreatRadius;
    private readonly Label _summary = new() { AutoSize = true, Anchor = AnchorStyles.Left };
    private readonly List<HuntRoutePoint> _points = [];
    private bool _loading;
    private bool _refreshingPoints;

    public RouteSettingsEditor(string name, bool revive)
    {
        Name = name;
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;
        BackColor = SettingsPalette.Page;

        _routeName = new TextBox { Name = name + "Name", Dock = DockStyle.Fill };
        _x = CoordinateInput(name + "X");
        _y = CoordinateInput(name + "Y");
        _z = CoordinateInput(name + "Z");
        var addPoint = ActionButton(name + "AddPoint", "添加到末尾", (_, _) => InsertPoint(_points.Count));
        _replacePoint = ActionButton(name + "ReplacePoint", "替换选中点", (_, _) => ReplaceSelectedPoint());
        _insertPoint = ActionButton(name + "InsertPoint", "后插", (_, _) => InsertPoint(SelectedIndex + 1));
        _deletePoint = ActionButton(name + "DeletePoint", "删除选中点", (_, _) => DeleteSelectedPoint());
        _loop = Option(name + "Loop", "循环路径", true);
        _reverseAtEnd = Option(name + "ReverseAtEnd", "到终点反向", false);
        _stopOnDeath = Option(name + "StopOnDeath", "死亡停止路径", true);
        _bindStationaryRadius = Option(name + "BindStationaryRadius", "绑定原地打半径", false);
        _stationaryRadius = RadiusInput(name + "StationaryRadius", 30m);
        _clearThreatRadius = RadiusInput(name + "ClearThreatRadius", 10m);
        _grid = CreateGrid(name + "Points");
        _grid.CurrentCellChanged += (_, _) => PopulatePointInputs();
        _routeName.TextChanged += SettingsValueChanged;
        _stationaryRadius.ValueChanged += SettingsValueChanged;
        _clearThreatRadius.ValueChanged += SettingsValueChanged;
        _bindStationaryRadius.CheckedChanged += (_, _) => _stationaryRadius.Enabled = _bindStationaryRadius.Checked;
        _stationaryRadius.Enabled = _bindStationaryRadius.Checked;

        var layout = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 7,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty,
            Padding = new Padding(8)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(NameRow(), 0, 0);
        layout.Controls.Add(Toolbar(FieldLabel("X"), _x, FieldLabel("Y"), _y, FieldLabel("Z"), _z), 0, 1);
        layout.Controls.Add(Toolbar(addPoint, _replacePoint, _insertPoint, _deletePoint), 0, 2);
        layout.Controls.Add(_grid, 0, 3);
        layout.Controls.Add(_summary, 0, 4);
        layout.Controls.Add(Toolbar(_loop, _reverseAtEnd, _stopOnDeath), 0, 5);
        var radiusOptions = Toolbar(_bindStationaryRadius, _stationaryRadius, FieldLabel("米"));
        if (revive)
        {
            radiusOptions.Controls.AddRange([FieldLabel("主动怪清除半径"), _clearThreatRadius, FieldLabel("米")]);
        }
        else
        {
            // Keep the hidden value available to round-trip the shared settings model.
            _clearThreatRadius.Visible = false;
            radiusOptions.Controls.Add(_clearThreatRadius);
        }

        layout.Controls.Add(radiusOptions, 0, 6);
        Controls.Add(layout);
        RefreshPoints(-1);
    }

    public event EventHandler? SettingsChanged;

    public void LoadSettings(HuntRouteSettings settings)
    {
        _loading = true;
        try
        {
            _routeName.Text = settings.Name;
            _points.Clear();
            _points.AddRange(settings.Points);
            _loop.Checked = settings.Loop;
            _reverseAtEnd.Checked = settings.ReverseAtEnd;
            _stopOnDeath.Checked = settings.StopOnDeath;
            _bindStationaryRadius.Checked = settings.BindStationaryRadius;
            SetInputValue(_stationaryRadius, settings.StationaryRadius);
            SetInputValue(_clearThreatRadius, settings.ClearThreatRadius);
            RefreshPoints(_points.Count == 0 ? -1 : 0);
        }
        finally
        {
            _loading = false;
        }
    }

    public HuntRouteSettings ReadSettings() => new()
    {
        Name = _routeName.Text.Trim(),
        Points = _points.ToArray(),
        Loop = _loop.Checked,
        ReverseAtEnd = _reverseAtEnd.Checked,
        StopOnDeath = _stopOnDeath.Checked,
        BindStationaryRadius = _bindStationaryRadius.Checked,
        StationaryRadius = _stationaryRadius.Value,
        ClearThreatRadius = _clearThreatRadius.Value
    };

    private int SelectedIndex => _grid.CurrentCell?.RowIndex ?? -1;

    private void InsertPoint(int index)
    {
        _points.Insert(index, ReadPointInputs());
        RefreshPoints(index);
        SettingsValueChanged(this, EventArgs.Empty);
    }

    private void ReplaceSelectedPoint()
    {
        var index = SelectedIndex;
        if (index < 0)
        {
            return;
        }

        _points[index] = ReadPointInputs();
        RefreshPoints(index);
        SettingsValueChanged(this, EventArgs.Empty);
    }

    private void DeleteSelectedPoint()
    {
        var index = SelectedIndex;
        if (index < 0)
        {
            return;
        }

        _points.RemoveAt(index);
        RefreshPoints(Math.Min(index, _points.Count - 1));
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
            for (var index = 0; index < _points.Count; index++)
            {
                var point = _points[index];
                var segment = index == 0 ? 0d : Distance(_points[index - 1], point);
                total += segment;
                _grid.Rows.Add(index + 1, point.X, point.Y, point.Z, segment);
            }

            _grid.CurrentCell = selectedIndex < 0 ? null : _grid.Rows[selectedIndex].Cells[0];
            _summary.Text = $"点数 {_points.Count}　总距 {total:F2} 米";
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
        var hasSelection = index >= 0 && index < _points.Count;
        _replacePoint.Enabled = _insertPoint.Enabled = _deletePoint.Enabled = hasSelection;
        var point = hasSelection ? _points[index] : default;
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
        var row = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Top, AutoSize = true, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.Controls.Add(FieldLabel("路线名称"), 0, 0);
        row.Controls.Add(_routeName, 1, 0);
        return row;
    }

    private static FlowLayoutPanel Toolbar(params Control[] controls)
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Margin = Padding.Empty };
        bar.Controls.AddRange(controls);
        return bar;
    }

    private static Label FieldLabel(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };

    private static Button ActionButton(string name, string text, EventHandler onClick)
    {
        var button = new Button { Name = name, Text = text, AutoSize = true };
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
            MinimumSize = new Size(0, 110),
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
        grid.Columns.AddRange(
            PointColumn("PointIndex", "序号", "0", 46),
            PointColumn("X", "X", "F4", 80),
            PointColumn("Y", "Y", "F4", 80),
            PointColumn("Z", "Z", "F4", 80),
            PointColumn("SegmentDistance", "与上一点距离 (米)", "F2", 125));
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

    private static double Distance(HuntRoutePoint left, HuntRoutePoint right)
    {
        var dx = (double)right.X - (double)left.X;
        var dy = (double)right.Y - (double)left.Y;
        var dz = (double)right.Z - (double)left.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
}
