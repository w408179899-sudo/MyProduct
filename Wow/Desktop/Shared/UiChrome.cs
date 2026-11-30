using System.Drawing.Drawing2D;
using System.Diagnostics.CodeAnalysis;

namespace Wow.Desktop.Shared
{
    internal static class UiChrome
    {
        public static GraphicsPath RoundedRect(RectangleF bounds, float radius)
        {
            var path = new GraphicsPath();
            var diameter = Math.Min(Math.Min(bounds.Width, bounds.Height), radius * 2F);
            if (diameter <= 1F)
            {
                if (bounds.Width > 0 && bounds.Height > 0) path.AddRectangle(bounds);
                return path;
            }
            var arc = new RectangleF(bounds.X, bounds.Y, diameter, diameter);

            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - diameter;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - diameter;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.X;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();

            return path;
        }

        public static Color Blend(Color from, Color to, int amount)
        {
            amount = Math.Clamp(amount, 0, 255);
            var inverse = 255 - amount;
            return Color.FromArgb(
                (from.R * inverse + to.R * amount) / 255,
                (from.G * inverse + to.G * amount) / 255,
                (from.B * inverse + to.B * amount) / 255);
        }

        public static Rectangle DrawButton(Graphics graphics, RectangleF bounds, float radius, float scale,
            Color color, Color outline, ButtonFrame frame, float shadowDepth)
        {
            var inset = Math.Min(1.5f * scale, Math.Min(bounds.Width, bounds.Height) / 4) * frame.Press;
            bounds.Inflate(-inset, -inset / 3);
            bounds.Offset(0, 2f * scale * frame.Press);
            var shadow = bounds;
            shadow.Offset(0, shadowDepth * scale * (1 - frame.Press));
            using (var shadowPath = RoundedRect(shadow, radius))
            using (var shadowFill = new SolidBrush(Color.FromArgb(26 - (int)(17 * frame.Press), SettingsPalette.Border)))
                graphics.FillPath(shadowFill, shadowPath);

            var top = Blend(Blend(color, Color.White, (int)(20 + 19 * frame.Hover)),
                SettingsPalette.Border, (int)(48 * frame.Press));
            var bottom = Blend(Blend(color, Color.White, (int)(21 * frame.Hover)),
                SettingsPalette.Border, (int)(66 * frame.Press));
            using var path = RoundedRect(bounds, radius);
            using var fill = new LinearGradientBrush(bounds, top, bottom, LinearGradientMode.Vertical);
            using var border = new Pen(outline);
            graphics.FillPath(fill, path);
            graphics.DrawPath(border, path);
            return Rectangle.Round(bounds);
        }
    }

    internal sealed class RoundedButton : Button
    {
        private bool _hovered;
        private bool _mouseDown;
        private bool _keyDown;
        private ButtonMotion? _motion;

        private ButtonMotion Motion => _motion ??= new(Invalidate);

        public RoundedButton()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.UserPaint,
                true);

            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            BackColor = SettingsPalette.Input;
            ForeColor = SettingsPalette.Text;
        }

        public int CornerRadius { get; set; } = 8;

        public int ShadowDepth { get; set; } = 2;

        public Color BorderColor { get; set; } = SettingsPalette.Outline;

        protected override void OnMouseEnter(EventArgs e)
        {
            _hovered = true;
            UpdateMotion();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hovered = false;
            UpdateMotion();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _hovered = ClientRectangle.Contains(e.Location);
                _mouseDown = true;
                UpdateMotion();
            }

            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _mouseDown = false;
                UpdateMotion();
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture && _mouseDown)
            {
                _mouseDown = false;
                UpdateMotion();
            }
            base.OnMouseCaptureChanged(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyData == Keys.Space)
            {
                _keyDown = true;
                UpdateMotion();
            }
            base.OnKeyDown(e);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space)
            {
                _keyDown = false;
                UpdateMotion();
            }
            base.OnKeyUp(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            _keyDown = false;
            UpdateMotion();
            base.OnLostFocus(e);
        }

        protected override void OnClick(EventArgs e)
        {
            if (Enabled && Visible) Motion.Activate();
            base.OnClick(e);
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            if (!Enabled) ResetMotion();
            base.OnEnabledChanged(e);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible) ResetMotion();
            base.OnVisibleChanged(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _motion?.Reset();
            base.Dispose(disposing);
        }

        private void UpdateMotion()
        {
            if (Enabled && Visible)
                Motion.SetState(_hovered, _keyDown || _hovered && _mouseDown);
        }

        private void ResetMotion()
        {
            _hovered = _mouseDown = _keyDown = false;
            _motion?.Reset();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var parentBrush = new SolidBrush(Parent?.BackColor ?? SettingsPalette.Page);
            e.Graphics.FillRectangle(parentBrush, ClientRectangle);

            if (Width < 8 || Height < 8)
            {
                return;
            }

            var scale = DeviceDpi / 96f;
            var radius = CornerRadius * scale;
            var buttonBounds = new RectangleF(1, 0, Width - 3, Height - Math.Max(ShadowDepth, 2) * scale - 1);
            if (buttonBounds.Height <= 0) return;
            var baseColor = Enabled ? BackColor : SettingsPalette.Disabled;
            var textBounds = UiChrome.DrawButton(e.Graphics, buttonBounds, radius, scale, baseColor,
                Enabled ? BorderColor : SettingsPalette.Outline, Enabled ? _motion?.Frame ?? default : default, ShadowDepth);

            TextRenderer.DrawText(
                e.Graphics,
                Text,
                Font,
                textBounds,
                Enabled ? ForeColor : SettingsPalette.Muted,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (Enabled && Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(textBounds, -4, -4), ForeColor, baseColor);
        }
    }

    internal sealed class RoundedPanel : Panel
    {
        private int cornerRadius = 12;

        public RoundedPanel()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.UserPaint,
                true);
        }

        public int CornerRadius
        {
            get => cornerRadius;
            set
            {
                cornerRadius = Math.Max(0, value);
                ApplyRoundedRegion();
                Invalidate();
            }
        }

        public int ShadowDepth { get; set; } = 2;

        public Color BorderColor { get; set; } = SettingsPalette.Outline;

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ApplyRoundedRegion();
        }

        private void ApplyRoundedRegion()
        {
            if (Width < 8 || Height < 8 || CornerRadius <= 0)
            {
                Region = null;
                return;
            }

            using var path = UiChrome.RoundedRect(new RectangleF(0, 0, Width, Height), CornerRadius * DeviceDpi / 96f);
            Region = new Region(path);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var parentBrush = new SolidBrush(Parent?.BackColor ?? SettingsPalette.Page);
            e.Graphics.FillRectangle(parentBrush, ClientRectangle);

            if (Width < 8 || Height < 8)
            {
                return;
            }

            var panelBounds = new RectangleF(1, 1, Width - 3, Height - ShadowDepth - 2);
            var shadowBounds = new RectangleF(2, ShadowDepth + 1, Width - 4, Height - ShadowDepth - 2);

            var radius = CornerRadius * DeviceDpi / 96f;
            using (var shadowPath = UiChrome.RoundedRect(shadowBounds, radius))
            using (var shadowBrush = new SolidBrush(Color.FromArgb(26, SettingsPalette.Border)))
            {
                e.Graphics.FillPath(shadowBrush, shadowPath);
            }

            using (var path = UiChrome.RoundedRect(panelBounds, radius))
            using (var fill = new SolidBrush(BackColor))
            using (var border = new Pen(BorderColor))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }
        }
    }

    internal sealed class RoundedTextBox : UserControl
    {
        private readonly TextBox _innerTextBox = new();
        private float _chromeScale = 1F;

        public RoundedTextBox()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.UserPaint,
                true);

            BackColor = SettingsPalette.Input;
            BorderColor = SettingsPalette.Outline;
            ForeColor = SettingsPalette.Text;
            _innerTextBox.BorderStyle = BorderStyle.None;
            _innerTextBox.BackColor = BackColor;
            _innerTextBox.ForeColor = ForeColor;
            _innerTextBox.Location = new Point(8, 6);
            _innerTextBox.TextChanged += (_, _) => base.Text = _innerTextBox.Text;
            Controls.Add(_innerTextBox);
        }

        public int CornerRadius { get; set; } = 8;

        public float ChromeScale
        {
            get => _chromeScale;
            set
            {
                _chromeScale = Math.Max(0.1F, value);
                UpdateInnerBounds();
                Invalidate();
            }
        }

        public Color BorderColor { get; set; }

        [AllowNull]
        public override string Text
        {
            get => _innerTextBox.Text;
            set
            {
                _innerTextBox.Text = value ?? string.Empty;
                base.Text = value ?? string.Empty;
            }
        }

        public string PlaceholderText
        {
            get => _innerTextBox.PlaceholderText;
            set => _innerTextBox.PlaceholderText = value;
        }

        public bool Multiline
        {
            get => _innerTextBox.Multiline;
            set
            {
                _innerTextBox.Multiline = value;
                UpdateInnerBounds();
            }
        }

        public bool ReadOnly
        {
            get => _innerTextBox.ReadOnly;
            set => _innerTextBox.ReadOnly = value;
        }

        public ScrollBars ScrollBars
        {
            get => _innerTextBox.ScrollBars;
            set => _innerTextBox.ScrollBars = value;
        }

        protected override void OnBackColorChanged(EventArgs e)
        {
            _innerTextBox.BackColor = BackColor;
            base.OnBackColorChanged(e);
        }

        protected override void OnForeColorChanged(EventArgs e)
        {
            _innerTextBox.ForeColor = ForeColor;
            base.OnForeColorChanged(e);
        }

        protected override void OnFontChanged(EventArgs e)
        {
            _innerTextBox.Font = Font;
            UpdateInnerBounds();
            base.OnFontChanged(e);
        }

        protected override void OnResize(EventArgs e)
        {
            UpdateInnerBounds();
            Invalidate();
            base.OnResize(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var parentBrush = new SolidBrush(Parent?.BackColor ?? SettingsPalette.Page);
            e.Graphics.FillRectangle(parentBrush, ClientRectangle);

            var shadowBounds = new RectangleF(
                ScaleChromeDimension(2),
                ScaleChromeDimension(3),
                Width - ScaleChromeDimension(4),
                Height - ScaleChromeDimension(4));
            var boxBounds = new RectangleF(
                ScaleChromeDimension(1),
                ScaleChromeDimension(1),
                Width - ScaleChromeDimension(3),
                Height - ScaleChromeDimension(4));

            using (var shadowPath = UiChrome.RoundedRect(shadowBounds, CornerRadius))
            using (var shadowBrush = new SolidBrush(Color.FromArgb(22, SettingsPalette.Border)))
            {
                e.Graphics.FillPath(shadowBrush, shadowPath);
            }

            using var path = UiChrome.RoundedRect(boxBounds, CornerRadius);
            using var fill = new LinearGradientBrush(boxBounds, Color.White, BackColor, LinearGradientMode.Vertical);
            using var border = new Pen(BorderColor);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(border, path);
        }

        private void UpdateInnerBounds()
        {
            var horizontalPadding = ScaleChromeDimension(8);
            var totalHorizontalPadding = ScaleChromeDimension(16);
            _innerTextBox.Bounds = Multiline
                ? new Rectangle(
                    horizontalPadding,
                    ScaleChromeDimension(7),
                    Math.Max(1, Width - totalHorizontalPadding),
                    Math.Max(1, Height - ScaleChromeDimension(14)))
                : new Rectangle(
                    horizontalPadding,
                    Math.Max(ScaleChromeDimension(4), (Height - _innerTextBox.PreferredHeight) / 2),
                    Math.Max(1, Width - totalHorizontalPadding),
                    _innerTextBox.PreferredHeight);
        }

        private int ScaleChromeDimension(int value)
        {
            if (value == 0)
            {
                return 0;
            }

            return Math.Max(1, (int)Math.Round(value * _chromeScale, MidpointRounding.AwayFromZero));
        }
    }

    internal sealed class RoundedComboBox : UserControl
    {
        private readonly ComboBox _comboBox = new();
        private float _chromeScale = 1F;

        public RoundedComboBox()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.UserPaint,
                true);

            BackColor = SettingsPalette.Input;
            BorderColor = SettingsPalette.Outline;
            ForeColor = SettingsPalette.Text;
            _comboBox.DropDownStyle = ComboBoxStyle.DropDownList;
            _comboBox.FlatStyle = FlatStyle.Flat;
            _comboBox.BackColor = BackColor;
            _comboBox.ForeColor = ForeColor;
            _comboBox.SelectedIndexChanged += (_, _) =>
            {
                base.Text = _comboBox.Text;
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
                Invalidate();
            };
            _comboBox.TextChanged += (_, _) =>
            {
                base.Text = _comboBox.Text;
                Invalidate();
            };
            Controls.Add(_comboBox);
        }

        public int CornerRadius { get; set; } = 8;

        public float ChromeScale
        {
            get => _chromeScale;
            set
            {
                _chromeScale = Math.Max(0.1F, value);
                UpdateInnerBounds();
                Invalidate();
            }
        }

        public Color BorderColor { get; set; }

        public event EventHandler? SelectedIndexChanged;

        public event EventHandler? SelectionChangeCommitted
        {
            add => _comboBox.SelectionChangeCommitted += value;
            remove => _comboBox.SelectionChangeCommitted -= value;
        }

        public ComboBox.ObjectCollection Items => _comboBox.Items;

        public ComboBoxStyle DropDownStyle
        {
            get => _comboBox.DropDownStyle;
            set => _comboBox.DropDownStyle = value;
        }

        public int DropDownWidth
        {
            get => _comboBox.DropDownWidth;
            set => _comboBox.DropDownWidth = value;
        }

        public int SelectedIndex
        {
            get => _comboBox.SelectedIndex;
            set => _comboBox.SelectedIndex = value;
        }

        public object? SelectedItem
        {
            get => _comboBox.SelectedItem;
            set => _comboBox.SelectedItem = value;
        }

        [AllowNull]
        public override string Text
        {
            get => _comboBox.Text;
            set
            {
                _comboBox.Text = value ?? string.Empty;
                base.Text = value ?? string.Empty;
            }
        }

        protected override void OnBackColorChanged(EventArgs e)
        {
            _comboBox.BackColor = BackColor;
            base.OnBackColorChanged(e);
        }

        protected override void OnForeColorChanged(EventArgs e)
        {
            _comboBox.ForeColor = ForeColor;
            base.OnForeColorChanged(e);
        }

        protected override void OnFontChanged(EventArgs e)
        {
            _comboBox.Font = Font;
            UpdateInnerBounds();
            base.OnFontChanged(e);
        }

        protected override void OnResize(EventArgs e)
        {
            UpdateInnerBounds();
            Invalidate();
            base.OnResize(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var parentBrush = new SolidBrush(Parent?.BackColor ?? SettingsPalette.Page);
            e.Graphics.FillRectangle(parentBrush, ClientRectangle);

            var shadowBounds = new RectangleF(
                ScaleChromeDimension(2),
                ScaleChromeDimension(3),
                Width - ScaleChromeDimension(4),
                Height - ScaleChromeDimension(4));
            var boxBounds = new RectangleF(
                ScaleChromeDimension(1),
                ScaleChromeDimension(1),
                Width - ScaleChromeDimension(3),
                Height - ScaleChromeDimension(4));

            using (var shadowPath = UiChrome.RoundedRect(shadowBounds, CornerRadius))
            using (var shadowBrush = new SolidBrush(Color.FromArgb(22, SettingsPalette.Border)))
            {
                e.Graphics.FillPath(shadowBrush, shadowPath);
            }

            using var path = UiChrome.RoundedRect(boxBounds, CornerRadius);
            using var fill = new LinearGradientBrush(boxBounds, Color.White, BackColor, LinearGradientMode.Vertical);
            using var border = new Pen(BorderColor);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(border, path);
        }

        private void UpdateInnerBounds()
        {
            var horizontalPadding = ScaleChromeDimension(6);
            _comboBox.Bounds = new Rectangle(
                horizontalPadding,
                Math.Max(ScaleChromeDimension(3), (Height - _comboBox.PreferredHeight) / 2),
                Math.Max(1, Width - ScaleChromeDimension(12)),
                _comboBox.PreferredHeight);
        }

        private int ScaleChromeDimension(int value)
        {
            if (value == 0)
            {
                return 0;
            }

            return Math.Max(1, (int)Math.Round(value * _chromeScale, MidpointRounding.AwayFromZero));
        }
    }

    internal sealed class RoundedCheckBox : Control
    {
        private bool _checked;
        private bool _hovered;

        public RoundedCheckBox()
        {
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.UserPaint,
                true);

            Cursor = Cursors.Hand;
            ForeColor = SettingsPalette.Text;
        }

        public bool Checked
        {
            get => _checked;
            set
            {
                _checked = value;
                Invalidate();
            }
        }

        protected override void OnClick(EventArgs e)
        {
            Checked = !Checked;
            base.OnClick(e);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            _hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hovered = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var parentBrush = new SolidBrush(Parent?.BackColor ?? SettingsPalette.Page);
            e.Graphics.FillRectangle(parentBrush, ClientRectangle);

            var boxBounds = new RectangleF(1, Math.Max(1, (Height - 18) / 2), 18, 18);
            using (var shadowPath = UiChrome.RoundedRect(new RectangleF(2, boxBounds.Y + 2, 17, 17), 5))
            using (var shadowBrush = new SolidBrush(Color.FromArgb(20, SettingsPalette.Border)))
            {
                e.Graphics.FillPath(shadowBrush, shadowPath);
            }

            using (var path = UiChrome.RoundedRect(boxBounds, 5))
            using (var fill = new LinearGradientBrush(boxBounds, Checked ? SettingsPalette.Primary : Color.White,
                Checked ? SettingsPalette.Border : SettingsPalette.Input, LinearGradientMode.Vertical))
            using (var border = new Pen(_hovered ? SettingsPalette.Primary : SettingsPalette.Outline))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(border, path);
            }

            if (Checked)
            {
                using var checkPen = new Pen(Color.White, 2.2F)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                e.Graphics.DrawLines(checkPen, new[]
                {
                    new PointF(5, boxBounds.Y + 9),
                    new PointF(9, boxBounds.Y + 13),
                    new PointF(15, boxBounds.Y + 5)
                });
            }

            TextRenderer.DrawText(
                e.Graphics,
                Text,
                Font,
                new Rectangle(24, 0, Math.Max(1, Width - 24), Height),
                ForeColor,
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
        }
    }
}
