using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;

namespace Wow.Desktop.Shared;

// Keep native button-cell hit testing, keyboard actions and accessibility.
internal sealed class SettingsActionCell : DataGridViewButtonCell
{
    private static readonly ConditionalWeakTable<DataGridView, GridMotion> Animations = new();

    internal static void EnableMotion(DataGridView grid) => Animations.GetValue(grid, static value => new GridMotion(value));

    protected override void Paint(Graphics graphics, Rectangle clipBounds, Rectangle cellBounds, int rowIndex,
        DataGridViewElementStates cellState, object? value, object? formattedValue, string? errorText,
        DataGridViewCellStyle cellStyle, DataGridViewAdvancedBorderStyle advancedBorderStyle, DataGridViewPaintParts paintParts)
    {
        base.Paint(graphics, clipBounds, cellBounds, rowIndex, cellState, value, formattedValue, errorText,
            cellStyle, advancedBorderStyle, paintParts & ~(DataGridViewPaintParts.ContentForeground | DataGridViewPaintParts.ContentBackground | DataGridViewPaintParts.Focus));
        if (!paintParts.HasFlag(DataGridViewPaintParts.ContentForeground)) return;
        var bounds = Rectangle.Inflate(cellBounds, -4, -6);
        if (bounds.Width < 8 || bounds.Height < 8) return;
        var state = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var grid = DataGridView;
            var scale = (grid?.DeviceDpi ?? 96) / 96f;
            var enabled = grid?.Enabled != false;
            var frame = enabled && grid is not null && Animations.TryGetValue(grid, out var motion)
                ? motion.GetFrame(new Point(ColumnIndex, rowIndex)) : default;
            var textBounds = UiChrome.DrawButton(graphics, bounds, 8 * scale, scale,
                enabled ? SettingsPalette.Primary : SettingsPalette.Disabled,
                enabled ? SettingsPalette.Border : SettingsPalette.Outline, frame, shadowDepth: 1);
            using var font = new Font(cellStyle.Font ?? Control.DefaultFont, FontStyle.Bold);
            TextRenderer.DrawText(graphics, formattedValue?.ToString() ?? "", font, textBounds, enabled ? Color.White : SettingsPalette.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (grid?.Focused == true && grid.CurrentCellAddress == new Point(ColumnIndex, rowIndex))
                ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(textBounds, -3, -3), Color.White, SettingsPalette.Primary);
        }
        finally { graphics.Restore(state); }
    }

    private sealed class GridMotion
    {
        private static readonly Point None = new(-1, -1);
        private readonly DataGridView _grid;
        private readonly Dictionary<Point, ButtonMotion> _cells = [];
        private Point _hover = None;
        private Point _mouseDown = None;
        private Point _keyDown = None;

        public GridMotion(DataGridView grid)
        {
            _grid = grid;
            grid.CellMouseEnter += (_, args) => Set(ref _hover, ButtonAt(new(args.ColumnIndex, args.RowIndex)));
            grid.CellMouseLeave += (_, args) =>
            {
                if (_hover == new Point(args.ColumnIndex, args.RowIndex)) Set(ref _hover, None);
            };
            grid.MouseLeave += (_, _) => Set(ref _hover, None);
            grid.CellMouseDown += (_, args) =>
            {
                if (args.Button != MouseButtons.Left) return;
                var point = ButtonAt(new(args.ColumnIndex, args.RowIndex));
                Set(ref _hover, point);
                Set(ref _mouseDown, point);
            };
            grid.MouseUp += (_, args) => { if (args.Button == MouseButtons.Left) Set(ref _mouseDown, None); };
            grid.MouseCaptureChanged += (_, _) => { if (!grid.Capture) Set(ref _mouseDown, None); };
            grid.KeyDown += (_, args) =>
            {
                if (args.KeyData == Keys.Space) Set(ref _keyDown, ButtonAt(grid.CurrentCellAddress));
            };
            grid.KeyUp += (_, args) => { if (args.KeyCode == Keys.Space) Set(ref _keyDown, None); };
            grid.CellContentClick += (_, args) =>
            {
                var point = ButtonAt(new(args.ColumnIndex, args.RowIndex));
                if (point == None) return;
                var motion = GetMotion(point);
                motion.Activate();
                if (motion.IsIdle) _cells.Remove(point);
            };
            grid.LostFocus += (_, _) => Set(ref _keyDown, None);
            grid.EnabledChanged += (_, _) => { if (!grid.Enabled) Reset(); };
            grid.VisibleChanged += (_, _) => { if (!grid.Visible) Reset(); };
            grid.RowsRemoved += (_, _) => Reset();
            grid.Sorted += (_, _) => Reset();
            grid.Disposed += (_, _) => Reset();
        }

        public ButtonFrame GetFrame(Point point) => _cells.TryGetValue(point, out var motion) ? motion.Frame : default;

        private Point ButtonAt(Point point) =>
            _grid.Enabled && _grid.Visible && IsCell(point) && _grid.Columns[point.X].CellTemplate is SettingsActionCell
                ? point : None;

        private bool IsCell(Point point) => point.X >= 0 && point.Y >= 0 &&
            point.X < _grid.ColumnCount && point.Y < _grid.RowCount;

        private void Set(ref Point current, Point next)
        {
            if (current == next) return;
            var old = current;
            current = next;
            Update(old);
            Update(next);
        }

        private void Update(Point point)
        {
            if (point == None) return;
            var hovered = _hover == point;
            var pressed = _keyDown == point || hovered && _mouseDown == point;
            if (hovered || pressed || _cells.ContainsKey(point)) GetMotion(point).SetState(hovered, pressed);
        }

        private ButtonMotion GetMotion(Point point)
        {
            if (_cells.TryGetValue(point, out var motion)) return motion;
            motion = new ButtonMotion(() =>
            {
                if (_cells.TryGetValue(point, out var current) && current.IsIdle) _cells.Remove(point);
                if (_grid.IsHandleCreated && !_grid.Disposing && IsCell(point)) _grid.InvalidateCell(point.X, point.Y);
            });
            _cells.Add(point, motion);
            return motion;
        }

        private void Reset()
        {
            _hover = _mouseDown = _keyDown = None;
            if (_cells.Count == 0) return;
            foreach (var motion in _cells.Values) motion.Reset();
            _cells.Clear();
            if (_grid.IsHandleCreated && !_grid.Disposing) _grid.Invalidate();
        }
    }
}
