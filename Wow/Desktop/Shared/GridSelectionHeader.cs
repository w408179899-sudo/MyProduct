using Wow.Core.Localization;
namespace Wow.Desktop.Shared;

/// <summary>A tri-state header for the writable checkboxes in a grid column.</summary>
public sealed class GridSelectionHeader : CheckBox
{
    private readonly DataGridView _grid;
    private readonly DataGridViewCheckBoxColumn _column;
    private bool _updating;

    internal bool IsApplyingSelection => _updating;

    public GridSelectionHeader(DataGridViewCheckBoxColumn column)
    {
        ArgumentNullException.ThrowIfNull(column);
        _grid = column.DataGridView ?? throw new ArgumentException("Attach the column to a grid first.", nameof(column));
        _column = column;
        AccessibleName = UiText.Get("选择列表中的所有项目");
        AutoCheck = false;
        ThreeState = true;
        Size = new Size(18, 18);
        CheckAlign = ContentAlignment.MiddleCenter;
        BackColor = _grid.ColumnHeadersDefaultCellStyle.BackColor;
        _grid.Controls.Add(this);
        _grid.CellValueChanged += OnCellValueChanged;
        _grid.RowsAdded += Sync;
        _grid.RowsRemoved += Sync;
        _grid.RowStateChanged += Sync;
        _grid.CurrentCellDirtyStateChanged += CommitSelection;
        _grid.SizeChanged += Reposition;
        _grid.ColumnWidthChanged += Reposition;
        _grid.ColumnDisplayIndexChanged += Reposition;
        _grid.ColumnStateChanged += Reposition;
        _grid.ColumnHeadersHeightChanged += Reposition;
        _grid.Scroll += Reposition;
        Sync(this, EventArgs.Empty);
        Reposition(this, EventArgs.Empty);
    }

    protected override void OnClick(EventArgs e)
    {
        _updating = true;
        try
        {
            var selected = CheckState != CheckState.Checked;
            if (_grid.EndEdit())
                foreach (var cell in CheckboxCells()) cell.Value = selected;
        }
        finally
        {
            _updating = false;
            Sync(this, EventArgs.Empty);
        }
        base.OnClick(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _grid.CellValueChanged -= OnCellValueChanged;
            _grid.RowsAdded -= Sync;
            _grid.RowsRemoved -= Sync;
            _grid.RowStateChanged -= Sync;
            _grid.CurrentCellDirtyStateChanged -= CommitSelection;
            _grid.SizeChanged -= Reposition;
            _grid.ColumnWidthChanged -= Reposition;
            _grid.ColumnDisplayIndexChanged -= Reposition;
            _grid.ColumnStateChanged -= Reposition;
            _grid.ColumnHeadersHeightChanged -= Reposition;
            _grid.Scroll -= Reposition;
        }
        base.Dispose(disposing);
    }

    private IEnumerable<DataGridViewCell> CheckboxCells()
    {
        var columnIndex = _column.Index;
        if (columnIndex < 0) yield break;
        foreach (DataGridViewRow row in _grid.Rows)
            if (row.Visible && !row.IsNewRow && !row.Cells[columnIndex].ReadOnly)
                yield return row.Cells[columnIndex];
    }

    private void CommitSelection(object? sender, EventArgs e)
    {
        if (_grid.IsCurrentCellDirty && _grid.CurrentCell?.OwningColumn == _column)
            _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
    }

    private void OnCellValueChanged(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.ColumnIndex == _column.Index) Sync(sender, e);
    }

    private void Sync(object? sender, EventArgs e)
    {
        if (_updating) return;
        var checkedCount = 0;
        var count = 0;
        foreach (var cell in CheckboxCells())
        {
            count++;
            if (cell.Value is true) checkedCount++;
        }
        Enabled = count != 0;
        CheckState = checkedCount == 0 ? CheckState.Unchecked
            : checkedCount == count ? CheckState.Checked : CheckState.Indeterminate;
    }

    private void Reposition(object? sender, EventArgs e)
    {
        var columnIndex = _column.Index;
        var bounds = columnIndex < 0 || !_column.Visible || !_grid.ColumnHeadersVisible
            ? Rectangle.Empty : _grid.GetCellDisplayRectangle(columnIndex, -1, cutOverflow: true);
        Visible = bounds.Width >= Width && bounds.Height >= Height;
        if (!Visible) return;
        Location = new Point(bounds.Left + (bounds.Width - Width) / 2, bounds.Top + (bounds.Height - Height) / 2);
        BringToFront();
    }
}
