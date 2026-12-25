using System.Drawing.Drawing2D;
using System.Windows.Forms.Layout;

namespace Wow.Desktop.Shared;

internal static class SettingsLayout
{
    internal const int FieldHeight = 30;

    public static Label Heading(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = SettingsPalette.Border,
        Font = new Font("Microsoft YaHei UI", 11, FontStyle.Bold),
        Margin = new Padding(3, 0, 3, 5)
    };

    public static Control Section(string title, params Control[] rows) => Section(Heading(title), rows);

    public static Control Section(Control heading, params Control[] rows)
    {
        var content = new SectionPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
            Padding = new Padding(12, 9, 12, 8), Margin = new Padding(0, 0, 0, 10), BackColor = SettingsPalette.Surface
        };
        content.SuspendLayout();
        content.Controls.Add(heading);
        foreach (var row in rows)
        {
            if (row is FlowLayoutPanel flow)
                flow.WrapContents = false;
            content.Controls.Add(row);
        }
        content.ResumeLayout(false);
        return content;
    }

    public static Panel Column(Padding margin, params Control[] sections)
    {
        var column = new VerticalPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = margin
        };
        column.Controls.AddRange(sections);
        return column;
    }

    public static void AddSideCard(Control section, Control firstRow, Control rowBelowCard, Control card, int width) =>
        ((VerticalPanel)section).AddSideCard(firstRow, rowBelowCard, card, width);

    public static void AddRowFields(FlowLayoutPanel row, params Control[] controls)
    {
        row.SuspendLayout();
        foreach (var control in controls)
        {
            var field = Field(control);
            var margin = field.Margin;
            var vertical = margin.Vertical / 2;
            field.Margin = new Padding(margin.Left, vertical, margin.Right, vertical);
            field.Anchor = AnchorStyles.Left;
            row.Controls.Add(field);
        }
        row.ResumeLayout(false);
    }

    public static Control Field(Control editor)
    {
        if (editor is ComboBox combo)
        {
            combo.FontChanged += (_, _) => FitComboHeight(combo);
            combo.HandleCreated += (_, _) => FitComboHeight(combo);
            combo.DpiChangedAfterParent += (_, _) => FitComboHeight(combo);
            FitComboHeight(combo);
        }

        return editor is TextBox { Multiline: false } or NumericUpDown or ComboBox ? new InputFrame(editor) : editor;

        static void FitComboHeight(ComboBox combo)
        {
            var height = Math.Max(combo.LogicalToDeviceUnits(FieldHeight - 8), combo.Font.Height + 3);
            if (combo.ItemHeight != height) combo.ItemHeight = height;
        }
    }

    public static Control Field(TextBox editor, string centeredPlaceholder)
    {
        editor.AccessibleName = centeredPlaceholder;
        editor.TextAlign = HorizontalAlignment.Center;
        return new InputFrame(editor, centeredPlaceholder);
    }

    internal sealed class InputFrame : Panel
    {
        private readonly Control _editor;
        private readonly Label? _placeholder;

        internal InputFrame(Control editor, string? centeredPlaceholder = null)
        {
            _editor = editor;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            TabStop = false;
            Margin = editor.Margin;
            Anchor = editor.Anchor;
            Dock = editor.Dock;
            Size = new Size(editor.Width, FieldHeight);
            if (editor is TextBox text) text.BorderStyle = BorderStyle.None;
            if (editor is NumericUpDown number) number.BorderStyle = BorderStyle.None;
            editor.BackColor = SettingsPalette.Input;
            editor.Dock = DockStyle.None;
            editor.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            editor.Margin = Padding.Empty;
            editor.TabIndex = 0;
            editor.Enter += (_, _) => Invalidate();
            editor.Leave += (_, _) => Invalidate();
            if (editor is ComboBox) editor.SizeChanged += (_, _) => PerformLayout();
            Controls.Add(editor);

            if (editor is TextBox textEditor && centeredPlaceholder is not null)
            {
                textEditor.AutoSize = false;
                var label = _placeholder = new Label
                {
                    Text = centeredPlaceholder, TextAlign = ContentAlignment.MiddleCenter,
                    ForeColor = SettingsPalette.Muted, BackColor = SettingsPalette.Input,
                    UseMnemonic = false, AutoEllipsis = true
                };
                label.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) textEditor.Focus(); };
                textEditor.TextChanged += UpdatePlaceholder;
                textEditor.GotFocus += UpdatePlaceholder;
                textEditor.LostFocus += UpdatePlaceholder;
                Controls.Add(label);
                label.BringToFront();
                UpdatePlaceholder(this, EventArgs.Empty);

                void UpdatePlaceholder(object? sender, EventArgs e) =>
                    label.Visible = textEditor.TextLength == 0 && !textEditor.Focused;
            }
        }

        protected override void OnLayout(LayoutEventArgs levent)
        {
            base.OnLayout(levent);
            // Center each native editor at its own text height inside the shared field height.
            var (inset, lineHeight, padding) = _editor switch
            {
                NumericUpDown number => (4, number.PreferredHeight, 6),
                ComboBox combo => (1, combo.Height, 2),
                _ => (6, ((TextBox)_editor).PreferredHeight, 6)
            };
            var horizontalInset = LogicalToDeviceUnits(inset);
            var nativeHeight = lineHeight + (_placeholder is null ? 0 : LogicalToDeviceUnits(4));
            var minimumHeight = Math.Max(LogicalToDeviceUnits(FieldHeight), nativeHeight + LogicalToDeviceUnits(padding));
            if (MinimumSize.Height != minimumHeight) MinimumSize = new Size(0, minimumHeight);
            var top = (Height - lineHeight) / 2;
            // Account for the low native text and placeholder baselines in a single-line edit.
            if (_editor is TextBox) top -= LogicalToDeviceUnits(_placeholder is null ? 2 : 1);
            _editor.SetBounds(horizontalInset, Math.Max(0, top), Math.Max(1, Width - horizontalInset * 2), nativeHeight);
            var placeholderInset = LogicalToDeviceUnits(2);
            _placeholder?.SetBounds(horizontalInset, placeholderInset - LogicalToDeviceUnits(1),
                Math.Max(1, Width - horizontalInset * 2), Math.Max(1, Height - placeholderInset * 2));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) _editor.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 2 || Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var shape = UiChrome.RoundedRect(new RectangleF(0, 0, Width - 1, Height - 1), 6 * DeviceDpi / 96f);
            using var fill = new SolidBrush(SettingsPalette.Input);
            using var border = new Pen(ContainsFocus ? SettingsPalette.Primary : SettingsPalette.Outline);
            e.Graphics.FillPath(fill, shape);
            e.Graphics.DrawPath(border, shape);
        }
    }

    private class VerticalPanel : Panel
    {
        private static readonly LayoutEngine RowsLayout = new VerticalLayout();
        private Control? _sideCard;
        private Control? _firstBesideCard;
        private Control? _rowBelowCard;
        private int _sideCardWidth;

        public override LayoutEngine LayoutEngine => RowsLayout;

        public override Size GetPreferredSize(Size proposedSize) => MeasureRows(proposedSize.Width, arrange: false);

        internal void AddSideCard(Control firstRow, Control rowBelowCard, Control card, int width)
        {
            _firstBesideCard = firstRow;
            _rowBelowCard = rowBelowCard;
            _sideCard = card;
            _sideCardWidth = width;
            Controls.Add(card);
        }

        private Size MeasureRows(int width, bool arrange)
        {
            var y = Padding.Top;
            var widestRow = 0;
            var card = _sideCard is { Visible: true } ? _sideCard : null;
            var sideWidth = 0;
            var cardBottom = 0;
            foreach (Control row in Controls)
            {
                if (!row.Visible || row == _sideCard) continue;
                if (card is not null && row == _firstBesideCard)
                {
                    var height = card.GetPreferredSize(new(_sideCardWidth, 0)).Height;
                    sideWidth = _sideCardWidth + card.Margin.Horizontal;
                    cardBottom = y + height + card.Margin.Vertical;
                    if (arrange)
                        card.SetBounds(width - Padding.Right - card.Margin.Right - _sideCardWidth,
                            y + card.Margin.Top, _sideCardWidth, height);
                }
                if (row == _rowBelowCard)
                {
                    y = Math.Max(y, cardBottom);
                    sideWidth = 0;
                }
                var margin = row.Margin;
                var available = width > 0 ? Math.Max(1, width - Padding.Horizontal - margin.Horizontal - sideWidth) : 0;
                var constraint = row is FlowLayoutPanel { WrapContents: false } ? Size.Empty : new Size(available, 0);
                var preferred = row.AutoSize ? row.GetPreferredSize(constraint) : row.Size;
                y += margin.Top;
                if (arrange)
                    row.SetBounds(Padding.Left + margin.Left, y, available, preferred.Height);
                y += preferred.Height + margin.Bottom;
                widestRow = Math.Max(widestRow, preferred.Width + margin.Horizontal + sideWidth);
            }
            return new Size(widestRow + Padding.Horizontal, Math.Max(y, cardBottom) + Padding.Bottom);
        }

        private sealed class VerticalLayout : LayoutEngine
        {
            public override bool Layout(object container, LayoutEventArgs layoutEventArgs)
            {
                var panel = (VerticalPanel)container;
                if (!panel.IsHandleCreated) return false;
                var preferred = panel.MeasureRows(panel.ClientSize.Width, arrange: true);
                return panel.AutoSize && panel.Height != preferred.Height;
            }
        }
    }

    private sealed class SectionPanel : VerticalPanel
    {
        public SectionPanel() => SetStyle(ControlStyles.ResizeRedraw, true);

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (IsHandleCreated) UpdateRegion();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UpdateRegion();
        }

        private void UpdateRegion()
        {
            if (Width < 2 || Height < 2) return;
            using var shape = UiChrome.RoundedRect(ClientRectangle, 10 * DeviceDpi / 96f);
            Region = new Region(shape);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (Width < 2 || Height < 2) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var outline = UiChrome.RoundedRect(new RectangleF(0, 0, Width - 1, Height - 1), 10 * DeviceDpi / 96f);
            using var pen = new Pen(SettingsPalette.Outline);
            e.Graphics.DrawPath(pen, outline);
        }
    }
}
