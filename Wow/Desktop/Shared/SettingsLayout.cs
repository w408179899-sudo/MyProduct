using System.Drawing.Drawing2D;
using System.Windows.Forms.Layout;

namespace Wow.Desktop.Shared;

internal static class SettingsLayout
{
    public static Label Heading(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = SettingsPalette.Border,
        Font = new Font("Microsoft YaHei UI", 11, FontStyle.Bold),
        Margin = new Padding(3, 0, 3, 5)
    };

    public static Control Section(string title, params Control[] rows)
    {
        var content = new SectionPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top,
            Padding = new Padding(12, 9, 12, 8), Margin = new Padding(0, 0, 0, 10), BackColor = SettingsPalette.Surface
        };
        content.SuspendLayout();
        content.Controls.Add(Heading(title));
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

    private class VerticalPanel : Panel
    {
        private static readonly LayoutEngine RowsLayout = new VerticalLayout();

        public override LayoutEngine LayoutEngine => RowsLayout;

        public override Size GetPreferredSize(Size proposedSize) => MeasureRows(proposedSize.Width, arrange: false);

        private Size MeasureRows(int width, bool arrange)
        {
            var y = Padding.Top;
            var widestRow = 0;
            foreach (Control row in Controls)
            {
                if (!row.Visible) continue;
                var margin = row.Margin;
                var available = width > 0 ? Math.Max(1, width - Padding.Horizontal - margin.Horizontal) : 0;
                var constraint = row is FlowLayoutPanel { WrapContents: false } ? Size.Empty : new Size(available, 0);
                var preferred = row.AutoSize ? row.GetPreferredSize(constraint) : row.Size;
                y += margin.Top;
                if (arrange)
                    row.SetBounds(Padding.Left + margin.Left, y, available, preferred.Height);
                y += preferred.Height + margin.Bottom;
                widestRow = Math.Max(widestRow, preferred.Width + margin.Horizontal);
            }
            return new Size(widestRow + Padding.Horizontal, y + Padding.Bottom);
        }

        private sealed class VerticalLayout : LayoutEngine
        {
            public override bool Layout(object container, LayoutEventArgs layoutEventArgs)
            {
                var panel = (VerticalPanel)container;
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
