using System.Drawing.Drawing2D;

namespace Wow.Desktop.Shared;

// Keep native button-cell hit testing, keyboard actions and accessibility.
internal sealed class SettingsActionCell : DataGridViewButtonCell
{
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
            var dpi = DataGridView?.DeviceDpi ?? 96;
            var enabled = DataGridView?.Enabled != false;
            UiChrome.DrawButton(graphics, bounds, 8 * dpi / 96f,
                enabled ? SettingsPalette.Primary : SettingsPalette.Disabled,
                enabled ? SettingsPalette.Border : SettingsPalette.Outline);
            using var font = new Font(cellStyle.Font ?? Control.DefaultFont, FontStyle.Bold);
            TextRenderer.DrawText(graphics, formattedValue?.ToString() ?? "", font, bounds, enabled ? Color.White : SettingsPalette.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (DataGridView?.Focused == true && DataGridView.CurrentCell == this)
                ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(bounds, -3, -3), Color.White, SettingsPalette.Primary);
        }
        finally { graphics.Restore(state); }
    }
}
