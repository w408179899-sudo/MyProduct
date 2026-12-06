using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Wow.Desktop.Shared;

internal static class DesktopTheme
{
    internal static Icon ApplicationIcon { get; } = new(typeof(DesktopTheme), "ApplicationIcon.ico");

    public static RoundedButton Button(string text, string name = "", bool primary = false) => new()
    {
        Name = name, Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        MinimumSize = new Size(76, 30),
        Padding = new Padding(8, 0, 8, 0), Margin = new Padding(3, 3, 5, 3),
        BackColor = primary ? SettingsPalette.Primary : SettingsPalette.Input,
        ForeColor = primary ? Color.White : SettingsPalette.Text,
        BorderColor = primary ? SettingsPalette.Border : SettingsPalette.Outline
    };

    public static RoundedPanel Card(Control content, Color fill, Padding padding)
    {
        var panel = new RoundedPanel
        {
            BackColor = fill, Padding = padding, Dock = DockStyle.Fill, CornerRadius = 12,
            Margin = content.Margin
        };
        if (content.MinimumSize.Height > 0)
            panel.MinimumSize = new Size(0, content.MinimumSize.Height + padding.Vertical);
        content.Dock = DockStyle.Fill;
        content.Margin = Padding.Empty;
        panel.Controls.Add(content);
        return panel;
    }

    public static void Apply(Form form, Action? initialize = null)
    {
        BatchLayout(form, () =>
        {
            form.Icon = ApplicationIcon;
            form.BackColor = SettingsPalette.Page;
            form.ForeColor = SettingsPalette.Text;
            ApplyChildren(form);
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                form.HandleCreated += (_, _) => ApplyWindowFrame(form);
                if (form.IsHandleCreated) ApplyWindowFrame(form);
            }
            else
            {
                Round(form, 11);
            }
            initialize?.Invoke();
        });
    }

    internal static void BatchLayout(Control root, Action update)
    {
        var suspended = new List<Control>();
        Suspend(root);
        try { update(); }
        finally
        {
            for (var index = suspended.Count - 1; index >= 0; index--)
                suspended[index].ResumeLayout(false);
        }

        void Suspend(Control control)
        {
            if (!control.HasChildren || control is NumericUpDown or DataGridView) return;
            control.SuspendLayout();
            suspended.Add(control);
            foreach (Control child in control.Controls) Suspend(child);
        }
    }

    public static void StyleGrid(DataGridView grid)
    {
        grid.EnableHeadersVisualStyles = false;
        grid.BorderStyle = BorderStyle.None;
        grid.BackgroundColor = SettingsPalette.Surface;
        grid.GridColor = SettingsPalette.Outline;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        var headers = grid.ColumnHeadersDefaultCellStyle;
        headers.BackColor = headers.SelectionBackColor = SettingsPalette.Header;
        headers.ForeColor = headers.SelectionForeColor = SettingsPalette.Text;
        grid.DefaultCellStyle.BackColor = SettingsPalette.Surface;
        grid.DefaultCellStyle.ForeColor = grid.DefaultCellStyle.SelectionForeColor = SettingsPalette.Text;
        grid.DefaultCellStyle.SelectionBackColor = SettingsPalette.Selected;
        grid.AlternatingRowsDefaultCellStyle.BackColor = SettingsPalette.Page;
    }

    public static ContextMenuStrip Menu() => new()
    {
        BackColor = SettingsPalette.Surface,
        ForeColor = SettingsPalette.Text,
        Renderer = new ToolStripProfessionalRenderer(new MenuColors()) { RoundedEdges = true }
    };

    internal static void ApplyChildren(Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            switch (control)
            {
                case TabPage page:
                    page.UseVisualStyleBackColor = false;
                    page.BackColor = SettingsPalette.Page;
                    break;
                case DataGridView grid:
                    StyleGrid(grid);
                    Round(grid, 8);
                    break;
                case TextBoxBase text when text.Parent is not (RoundedTextBox or SettingsLayout.InputFrame):
                    text.BackColor = SettingsPalette.Input;
                    text.BorderStyle = BorderStyle.None;
                    text.HandleCreated += (_, _) => SetTextMargins(text);
                    if (text.IsHandleCreated) SetTextMargins(text);
                    Round(text, 5, outline: true);
                    break;
                case ComboBox combo:
                    combo.BackColor = SettingsPalette.Input;
                    combo.FlatStyle = FlatStyle.Flat;
                    combo.DrawMode = DrawMode.OwnerDrawFixed;
                    combo.DrawItem += (_, args) => DrawComboItem(combo, args);
                    Round(combo, 5, outline: combo.Parent is not SettingsLayout.InputFrame);
                    break;
                case NumericUpDown number when number.Parent is not SettingsLayout.InputFrame:
                    number.BackColor = SettingsPalette.Input;
                    number.BorderStyle = BorderStyle.None;
                    Round(number, 5, outline: true);
                    break;
                case ListBox list:
                    list.BackColor = SettingsPalette.Surface;
                    list.BorderStyle = BorderStyle.None;
                    Round(list, 8, outline: list.Parent is not RoundedPanel);
                    break;
                case TreeView tree:
                    tree.BackColor = SettingsPalette.Surface;
                    tree.BorderStyle = BorderStyle.None;
                    Round(tree, 8, outline: true);
                    break;
                case CheckBox check when check is not GridSelectionHeader:
                    check.FlatStyle = FlatStyle.Flat;
                    check.FlatAppearance.CheckedBackColor = SettingsPalette.Selected;
                    break;
            }

            // Native editors and grids manage their own child windows.
            if (control is not (TextBoxBase or NumericUpDown or ComboBox or DataGridView or ListBox or TreeView or RoundedTextBox))
                ApplyChildren(control);
        }
    }

    private static void Round(Control control, int radius, bool outline = false)
    {
        void UpdateRegion()
        {
            if (control is Form { WindowState: not FormWindowState.Normal })
            {
                control.Region = null;
                return;
            }
            if (control.Width <= 1 || control.Height <= 1) return;
            using var path = UiChrome.RoundedRect(new Rectangle(0, 0, control.Width, control.Height),
                radius * control.DeviceDpi / 96f);
            control.Region = new Region(path);
        }

        control.SizeChanged += (_, _) => UpdateRegion();
        control.HandleCreated += (_, _) => UpdateRegion();
        UpdateRegion();
        if (!outline || control.Parent is not { } parent) return;

        parent.Paint += (_, args) =>
        {
            if (!control.Visible || control.Width < 8 || control.Height < 8) return;
            var state = args.Graphics.Save();
            try
            {
                args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using var path = UiChrome.RoundedRect(Rectangle.Inflate(control.Bounds, 1, 1), radius * control.DeviceDpi / 96f + 1);
                using var stroke = new Pen(control.ContainsFocus ? SettingsPalette.Primary : SettingsPalette.Outline);
                args.Graphics.DrawPath(stroke, path);
            }
            finally { args.Graphics.Restore(state); }
        };
        control.Enter += (_, _) => parent.Invalidate(Rectangle.Inflate(control.Bounds, 2, 2));
        control.Leave += (_, _) => parent.Invalidate(Rectangle.Inflate(control.Bounds, 2, 2));
    }

    private static void SetTextMargins(TextBoxBase text)
    {
        var inset = Math.Max(2, 5 * text.DeviceDpi / 96);
        _ = SendMessageW(text.Handle, 0xD3, 3, inset | (inset << 16)); // EM_SETMARGINS
    }

    private static void DrawComboItem(ComboBox combo, DrawItemEventArgs args)
    {
        if (args.Bounds.Width <= 6 || args.Bounds.Height <= 0) return;
        var editing = (args.State & DrawItemState.ComboBoxEdit) != 0;
        var selected = !editing && (args.State & DrawItemState.Selected) != 0;
        using var fill = new SolidBrush(selected ? SettingsPalette.Selected : editing ? SettingsPalette.Input : SettingsPalette.Surface);
        args.Graphics.FillRectangle(fill, args.Bounds);
        var caption = args.Index >= 0 && args.Index < combo.Items.Count ? combo.GetItemText(combo.Items[args.Index]) : combo.Text;
        TextRenderer.DrawText(args.Graphics, caption, combo.Font, Rectangle.Inflate(args.Bounds, -3, 0),
            combo.Enabled ? SettingsPalette.Text : SettingsPalette.Muted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private static void ApplyWindowFrame(Form form)
    {
        var corner = 2; // DWMWCP_ROUND
        var caption = ColorRef(SettingsPalette.Header);
        var border = ColorRef(SettingsPalette.Outline);
        var ink = ColorRef(SettingsPalette.Text);
        _ = DwmSetWindowAttribute(form.Handle, 33, in corner, sizeof(int));
        _ = DwmSetWindowAttribute(form.Handle, 34, in border, sizeof(int));
        _ = DwmSetWindowAttribute(form.Handle, 35, in caption, sizeof(int));
        _ = DwmSetWindowAttribute(form.Handle, 36, in ink, sizeof(int));
    }

    private static int ColorRef(Color color) => color.R | color.G << 8 | color.B << 16;

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint window, int message, nint wParam, nint lParam);

    private sealed class MenuColors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => SettingsPalette.Surface;
        public override Color ImageMarginGradientBegin => SettingsPalette.Input;
        public override Color ImageMarginGradientMiddle => SettingsPalette.Input;
        public override Color ImageMarginGradientEnd => SettingsPalette.Input;
        public override Color MenuBorder => SettingsPalette.Outline;
        public override Color MenuItemBorder => SettingsPalette.Outline;
        public override Color MenuItemSelected => SettingsPalette.Selected;
        public override Color SeparatorDark => SettingsPalette.Outline;
        public override Color SeparatorLight => SettingsPalette.Surface;
    }
}

internal sealed class SkyTabs : TabControl
{
    public SkyTabs()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Padding = new Point(14, 7);
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(SettingsPalette.Page);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        for (var index = 0; index < TabCount; index++)
        {
            var bounds = Rectangle.Inflate(GetTabRect(index), -2, -1);
            if (bounds.Width <= 1 || bounds.Height <= 1) continue;
            var selected = SelectedIndex == index;
            using var path = UiChrome.RoundedRect(bounds, 8 * DeviceDpi / 96f);
            using var fill = new SolidBrush(selected ? SettingsPalette.Primary : SettingsPalette.Input);
            using var border = new Pen(selected ? SettingsPalette.Border : SettingsPalette.Outline);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(border, path);
            TextRenderer.DrawText(e.Graphics, TabPages[index].Text, Font, bounds, selected ? Color.White : SettingsPalette.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (selected && Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(bounds, -5, -4), Color.White, SettingsPalette.Primary);
        }
        base.OnPaint(e);
    }
}
