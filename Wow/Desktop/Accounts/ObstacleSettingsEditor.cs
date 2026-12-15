using System.Drawing.Drawing2D;
using System.Globalization;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed class ObstacleSettingsEditor : UserControl
{
    private readonly CheckBox _enabled = new() { Name = "obstacleEnabled", Text = UiText.Get("启用绕障"), AutoSize = true };
    private readonly NumericUpDown _precision = new()
    {
        Name = "obstaclePrecision", Minimum = 0.10m, Maximum = 100m, Value = 1.70m,
        DecimalPlaces = 2, Increment = 0.01m, Width = 90,
        BackColor = SettingsPalette.Input, ForeColor = SettingsPalette.Text
    };
    private readonly DataGridView _segments = new()
    {
        Name = "obstacleSegments", Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 8),
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
        MultiSelect = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = SettingsPalette.Surface
    };
    private readonly Button _add = CreateButton(UiText.Get("添加线段"), "obstacleAddSegment");
    private readonly Button _delete = CreateButton(UiText.Get("删除选中"), "obstacleDeleteSegment");
    private readonly SegmentPreview _preview = new();
    private bool _loading;

    public ObstacleSettingsEditor(Action? openRadar = null)
    {
        Name = "obstacleSettingsEditor";
        Dock = DockStyle.Fill;
        BackColor = SettingsPalette.Page;
        ForeColor = SettingsPalette.Text;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(12)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
        Controls.Add(layout);

        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
        _enabled.Margin = new Padding(0, 5, 18, 5);
        SettingsLayout.AddRowFields(options, _enabled, new Label
        {
            Text = UiText.Get("绕障精度"), AutoSize = true, Margin = new Padding(0, 5, 4, 5)
        }, _precision);
        if (openRadar is not null)
        {
            var radar = CreateButton(UiText.Get("打开雷达"), "obstacleOpenRadar");
            radar.Click += (_, _) => openRadar();
            SettingsLayout.AddRowFields(options, radar);
        }
        layout.Controls.Add(SettingsLayout.Section(UiText.Get("绕障设置"), options), 0, 0);

        _segments.Columns.AddRange(
            CoordinateColumn("obstacleStartX", UiText.Get("起点 X")), CoordinateColumn("obstacleStartY", UiText.Get("起点 Y")),
            CoordinateColumn("obstacleEndX", UiText.Get("终点 X")), CoordinateColumn("obstacleEndY", UiText.Get("终点 Y")));
        layout.Controls.Add(DesktopTheme.Card(_segments, SettingsPalette.Surface, new Padding(3, 3, 3, 5)), 0, 1);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
        actions.Controls.AddRange([_add, _delete]);
        layout.Controls.Add(actions, 0, 2);
        layout.Controls.Add(DesktopTheme.Card(_preview, SettingsPalette.Surface, new Padding(3, 3, 3, 5)), 0, 3);

        _enabled.CheckedChanged += (_, _) => NotifyChanged();
        _precision.ValueChanged += (_, _) => NotifyChanged();
        _segments.CellValueChanged += (_, _) => NotifyChanged();
        _segments.SelectionChanged += (_, _) => RefreshPreview();
        _segments.CellValidating += (sender, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var valid = TryCoordinate(e.FormattedValue, out _);
            _segments[e.ColumnIndex, e.RowIndex].ErrorText = valid ? "" : UiText.Get("请输入有效的坐标数字。");
            e.Cancel = !valid;
        };
        _segments.CellParsing += (_, e) =>
        {
            if (TryCoordinate(e.Value, out var value))
            {
                e.Value = value;
                e.ParsingApplied = true;
            }
        };
        _segments.CellEndEdit += (_, e) => _segments[e.ColumnIndex, e.RowIndex].ErrorText = "";
        _add.Click += (_, _) => EditRows(() =>
        {
            var index = _segments.Rows.Add(0m, 0m, 1m, 0m);
            _segments.CurrentCell = _segments[0, index];
        });
        _delete.Click += (_, _) =>
        {
            if (_segments.CurrentRow is { } row)
                EditRows(() => _segments.Rows.Remove(row));
        };
        RefreshPreview();
    }

    public void SetAvoidanceEnabled(bool enabled) => _enabled.Checked = enabled;

    public event EventHandler? SettingsChanged;

    public void LoadSettings(ObstacleSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _loading = true;
        try
        {
            _enabled.Checked = settings.Enabled;
            _precision.Value = Math.Clamp(settings.Precision, _precision.Minimum, _precision.Maximum);
            _segments.CancelEdit();
            _segments.Rows.Clear();
            foreach (var segment in settings.Segments ?? [])
                _segments.Rows.Add(segment.X1, segment.Y1, segment.X2, segment.Y2);
        }
        finally { _loading = false; }
        RefreshPreview();
    }

    public ObstacleSettings ReadSettings()
    {
        if (!_segments.EndEdit() || !TryReadSegments(out var segments))
            throw new FormatException(UiText.Get("请检查线段两端的坐标。"));
        return new ObstacleSettings { Enabled = _enabled.Checked, Precision = _precision.Value, Segments = segments };
    }

    private void EditRows(Action edit)
    {
        if (!_segments.EndEdit()) return;
        _loading = true;
        try { edit(); }
        finally { _loading = false; }
        NotifyChanged();
    }

    private void NotifyChanged()
    {
        if (_loading) return;
        RefreshPreview();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshPreview()
    {
        if (_loading) return;
        var selected = _segments.CurrentRow?.Index ?? -1;
        _delete.Enabled = selected >= 0;
        if (TryReadSegments(out var segments))
            _preview.ShowSegments(segments, selected);
    }

    private bool TryReadSegments(out ObstacleSegment[] segments)
    {
        segments = new ObstacleSegment[_segments.Rows.Count];
        for (var index = 0; index < segments.Length; index++)
        {
            var cells = _segments.Rows[index].Cells;
            if (!TryCoordinate(cells[0].Value, out var x1) || !TryCoordinate(cells[1].Value, out var y1) ||
                !TryCoordinate(cells[2].Value, out var x2) || !TryCoordinate(cells[3].Value, out var y2))
                return false;
            segments[index] = new ObstacleSegment(x1, y1, x2, y2);
        }
        return true;
    }

    private static bool TryCoordinate(object? input, out decimal value)
    {
        if (input is decimal coordinate)
        {
            value = coordinate;
            return true;
        }
        return decimal.TryParse(Convert.ToString(input, CultureInfo.CurrentCulture), NumberStyles.Number,
            CultureInfo.CurrentCulture, out value);
    }

    private static DataGridViewTextBoxColumn CoordinateColumn(string name, string title) => new()
    {
        Name = name, HeaderText = title, ValueType = typeof(decimal), SortMode = DataGridViewColumnSortMode.NotSortable
    };

    private static Button CreateButton(string label, string name) => DesktopTheme.Button(label, name);

    private sealed class SegmentPreview : Control
    {
        private ObstacleSegment[] _items = [];
        private int _selected;

        public SegmentPreview()
        {
            Name = "obstaclePreview";
            AccessibleName = UiText.Get("绕障线段预览");
            Dock = DockStyle.Fill;
            Margin = new Padding(0, 8, 0, 0);
            BackColor = SettingsPalette.Surface;
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        public void ShowSegments(ObstacleSegment[] items, int selected)
        {
            _items = items;
            _selected = selected;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var bounds = ClientRectangle;
            if (bounds.Width <= 28 || bounds.Height <= 28) return;
            if (_items.Length == 0)
            {
                TextRenderer.DrawText(e.Graphics, UiText.Get("添加线段以预览"), Font, bounds, SettingsPalette.Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }
            var left = (double)_items.Min(s => Math.Min(s.X1, s.X2));
            var right = (double)_items.Max(s => Math.Max(s.X1, s.X2));
            var bottom = (double)_items.Min(s => Math.Min(s.Y1, s.Y2));
            var top = (double)_items.Max(s => Math.Max(s.Y1, s.Y2));
            var scale = Math.Min((bounds.Width - 28d) / Math.Max(1d, right - left),
                (bounds.Height - 28d) / Math.Max(1d, top - bottom));
            var centerX = (left + right) / 2;
            var centerY = (bottom + top) / 2;
            PointF Project(decimal x, decimal y) => new(
                (float)(bounds.Width / 2d + ((double)x - centerX) * scale),
                (float)(bounds.Height / 2d - ((double)y - centerY) * scale));

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var line = new Pen(SettingsPalette.Border, 2) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var selected = new Pen(SettingsPalette.Primary, 4) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            for (var i = 0; i < _items.Length; i++)
            {
                var segment = _items[i];
                e.Graphics.DrawLine(i == _selected ? selected : line,
                    Project(segment.X1, segment.Y1), Project(segment.X2, segment.Y2));
            }
        }
    }
}
