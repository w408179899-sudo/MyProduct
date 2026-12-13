using System.Drawing.Drawing2D;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal enum MonsterAvoidanceDiagram
{
    Danger,
    Group,
    LowAggressor,
    Revival
}

internal sealed class MonsterAvoidanceDiagramForm : Form
{
    public MonsterAvoidanceDiagramForm(string title, MonsterAvoidanceDiagram kind, MonsterAvoidanceSettings settings)
    {
        Name = "monsterAvoidanceDiagramDialog";
        Text = UiText.Format("{0} · 示意图", title);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 10);
        ClientSize = new Size(650, 360);

        var (rule, measurements) = kind switch
        {
            MonsterAvoidanceDiagram.Danger => (
                UiText.Format("精英直接按危险怪避让。普通主动怪比角色高至少 {0} 级时，也按危险怪避让。", settings.DangerLevelDifference),
                $"{UiText.Get("水平半径")} {Yards(settings.DangerRadius)}, {UiText.Get("避让高差上限")} {Yards(settings.FloorTolerance)}"),
            MonsterAvoidanceDiagram.Group => (
                UiText.Format("两只主动怪同时满足水平距离和高差条件才算抱团。绕行每只成员时，避让高差上限为 {0}。", Yards(settings.FloorTolerance)),
                $"{UiText.Get("抱团水平距离")} < {Yards(settings.GroupDistance)}, " +
                $"{UiText.Get("抱团高差上限")} ≤ {Yards(settings.GroupHeightTolerance)}, " +
                $"{UiText.Get("抱团成员避让半径")} {Yards(settings.GroupRadius)}"),
            MonsterAvoidanceDiagram.LowAggressor => (
                UiText.Format("低于打怪等级下限的主动怪，在原目标圈内且高差不超过 {0} 时，能打就先清。", Yards(settings.FloorTolerance)),
                $"{UiText.Get("目标周围先清半径")} {Yards(settings.LowAggressorRadius)}"),
            MonsterAvoidanceDiagram.Revival => (
                UiText.Get("落点到怪物的三维直线距离须大于标注值。未识别怪按精英与普通主动怪中较大的距离避让。"),
                $"{UiText.Get("精英")} {Yards(settings.ReviveEliteRadius)}, " +
                $"{UiText.Get("普通主动怪")} {Yards(settings.ReviveAggressiveRadius)}, " +
                $"{UiText.Get("未识别怪")} {Yards(UnknownRadius(settings))}"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var image = new Diagram(kind, settings)
        {
            Name = "monsterAvoidanceDiagram", AccessibleName = Text,
            AccessibleDescription = measurements + Environment.NewLine + rule
        };
        var caption = new Label { AutoSize = true, Dock = DockStyle.Fill, Text = rule, Margin = new Padding(4, 10, 4, 10) };
        var close = DesktopTheme.Button(UiText.Get("关闭"), "closeMonsterAvoidanceDiagram", primary: true);
        close.Anchor = AnchorStyles.Right;
        close.DialogResult = DialogResult.Cancel;
        CancelButton = close;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(14) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(DesktopTheme.Card(image, SettingsPalette.Surface, Padding.Empty), 0, 0);
        layout.Controls.Add(caption, 0, 1);
        layout.Controls.Add(close, 0, 2);
        Controls.Add(layout);
        DesktopTheme.Apply(this);
    }

    private static string Yards(decimal distance) => $"{distance:0.0} {UiText.Get("码")}";

    private static decimal UnknownRadius(MonsterAvoidanceSettings settings) =>
        Math.Max(settings.ReviveEliteRadius, settings.ReviveAggressiveRadius);

    private sealed class Diagram : Control
    {
        private readonly MonsterAvoidanceDiagram _kind;
        private readonly MonsterAvoidanceSettings _settings;

        public Diagram(MonsterAvoidanceDiagram kind, MonsterAvoidanceSettings settings)
        {
            _kind = kind;
            _settings = settings;
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
            BackColor = SettingsPalette.Surface;
            AccessibleRole = AccessibleRole.Graphic;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (ClientSize.Width == 0 || ClientSize.Height == 0) return;
            const float width = 616, height = 232;
            var graphics = e.Graphics;
            var state = graphics.Save();
            try
            {
                var scale = Math.Min(ClientSize.Width / width, ClientSize.Height / height);
                graphics.TranslateTransform((ClientSize.Width - width * scale) / 2, (ClientSize.Height - height * scale) / 2);
                graphics.ScaleTransform(scale, scale);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                DrawDiagram(graphics);
            }
            finally { graphics.Restore(state); }
        }

        private void DrawDiagram(Graphics graphics)
        {
            var danger = SettingsPalette.Danger;
            var blue = SettingsPalette.Primary;
            var muted = SettingsPalette.Muted;
            using var font = new Font(Font.FontFamily, 14, GraphicsUnit.Pixel);
            using var titleFont = new Font(Font.FontFamily, 15, FontStyle.Bold, GraphicsUnit.Pixel);
            using var centered = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var guide = new Pen(SettingsPalette.Outline) { DashStyle = DashStyle.Dash };
            using var divider = new Pen(SettingsPalette.Outline);
            using var arrow = new AdjustableArrowCap(4, 5);
            using var measure = new Pen(muted, 1.4f) { CustomStartCap = arrow, CustomEndCap = arrow };

            switch (_kind)
            {
                case MonsterAvoidanceDiagram.Danger:
                    Divide("俯视 · 水平半径", "侧视 · 避让高差");
                    Circle(151, 112, 72, danger);
                    Radius(151, 112, 72, $"≤ {Yards(_settings.DangerRadius)}");
                    Mark(151, 112, "危险怪", danger);
                    using (var route = new Pen(blue, 2) { CustomEndCap = arrow })
                        graphics.DrawBezier(route, 28, 121, 90, 230, 212, 230, 274, 121);
                    Text(UiText.Get("绕行路线"), 151, 218, blue);

                    using (var band = new SolidBrush(Color.FromArgb(22, danger)))
                        graphics.FillRectangle(band, 338, 62, 247, 114);
                    graphics.DrawLine(guide, 338, 62, 585, 62);
                    graphics.DrawLine(guide, 338, 176, 585, 176);
                    graphics.DrawLine(guide, 338, 119, 585, 119);
                    Mark(414, 119, "危险怪", danger);
                    graphics.DrawLine(measure, 495, 62, 495, 119);
                    Text($"≤ {Yards(_settings.FloorTolerance)}", 546, 90, muted);
                    break;

                case MonsterAvoidanceDiagram.Group:
                    Divide("抱团判定", "抱团成员避让半径");
                    graphics.DrawLine(guide, 65, 136, 248, 136);
                    graphics.DrawLine(guide, 248, 73, 248, 184);
                    graphics.DrawLine(guide, 65, 136, 65, 184);
                    Mark(65, 136, "主动怪 A", danger, -21);
                    Mark(248, 73, "主动怪 B", danger, -21);
                    graphics.DrawLine(measure, 248, 83, 248, 136);
                    Text($"≤ {Yards(_settings.GroupHeightTolerance)}", 193, 110, muted);
                    graphics.DrawLine(measure, 65, 184, 248, 184);
                    Text($"< {Yards(_settings.GroupDistance)}", 157, 206, muted);

                    Circle(463, 125, 78, danger);
                    Radius(463, 125, 78, $"< {Yards(_settings.GroupRadius)}");
                    Mark(463, 125, "抱团成员", danger);
                    break;

                case MonsterAvoidanceDiagram.LowAggressor:
                    Circle(307, 114, 88, blue);
                    Radius(307, 114, 88, $"≤ {Yards(_settings.LowAggressorRadius)}");
                    Mark(307, 114, "原目标", blue);
                    Mark(280, 153, "先清", danger);
                    Mark(471, 151, "圈外", muted);
                    break;

                case MonsterAvoidanceDiagram.Revival:
                    ReviveCircle(104, "精英", _settings.ReviveEliteRadius);
                    ReviveCircle(308, "普通主动怪", _settings.ReviveAggressiveRadius);
                    ReviveCircle(512, "未识别怪", UnknownRadius(_settings));
                    Mark(410, 194, "候选落点", SettingsPalette.Success);
                    break;
            }

            void Divide(string left, string right)
            {
                Text(UiText.Get(left), 153, 23, SettingsPalette.Border, titleFont);
                Text(UiText.Get(right), 462, 23, SettingsPalette.Border, titleFont);
                graphics.DrawLine(divider, 308, 19, 308, 213);
            }

            void Circle(int x, int y, float radius, Color color)
            {
                using var fill = new SolidBrush(Color.FromArgb(22, color));
                using var edge = new Pen(color, 1.6f) { DashStyle = DashStyle.Dash };
                var area = new RectangleF(x - radius, y - radius, radius * 2, radius * 2);
                graphics.FillEllipse(fill, area);
                graphics.DrawEllipse(edge, area);
            }

            void Radius(int x, int y, int radius, string value)
            {
                graphics.DrawLine(measure, x + 8, y, x + radius, y);
                Text(value, x + (radius + 8) / 2, y - 17, muted);
            }

            void Mark(int x, int y, string label, Color color, int labelOffset = 21)
            {
                using var dot = new SolidBrush(color);
                graphics.FillEllipse(dot, x - 5, y - 5, 10, 10);
                Text(UiText.Get(label), x, y + labelOffset, color);
            }

            void ReviveCircle(int x, string label, decimal distance)
            {
                var radius = (float)(64 * distance / UnknownRadius(_settings));
                Circle(x, 104, radius, danger);
                using var dot = new SolidBrush(danger);
                graphics.FillEllipse(dot, x - 5, 99, 10, 10);
                Text(UiText.Get(label), x, 22, SettingsPalette.Border, titleFont);
                Text($"> {Yards(distance)}", x, 190, muted);
            }

            void Text(string text, int x, int y, Color color, Font? type = null)
            {
                using var ink = new SolidBrush(color);
                graphics.DrawString(text, type ?? font, ink, x, y, centered);
            }
        }
    }
}
