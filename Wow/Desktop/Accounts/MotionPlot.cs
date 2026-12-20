using System.Drawing.Drawing2D;
using Wow.Application.Accounts;
using Wow.Application.Input;
using Wow.Core.Input;
using Wow.Core.Localization;
using Wow.Desktop.Shared;

namespace Wow.Desktop.Accounts;

internal sealed class MotionPlot : Control
{
    internal Point Start { get; private set; } = new(176, 540);
    internal Point End { get; private set; } = new(1080, 170);
    internal event Action? Updated;
    private MouseMotionSettings _settings = new();
    private bool _auction;
    private MouseTrial? _trial;
    private readonly List<PointF[]> _paths = [];
    private readonly int[] _bins = new int[45];
    private Rectangle Viewport
    {
        get
        {
            var w = Math.Max(16, Math.Min(Width, (Height - 96) * 16 / 9));
            return new((Width - w) / 2, 0, w, w * 9 / 16);
        }
    }

    internal MotionPlot()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        Cursor = Cursors.Cross;
        BackColor = SettingsPalette.Surface;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        var r = Viewport;
        if (!r.Contains(e.Location)) return;
        var point = new Point((e.X - r.X) * 1280 / r.Width, (e.Y - r.Y) * 720 / r.Height);
        if (e.Button == MouseButtons.Left && point != Start) End = point;
        else if (e.Button == MouseButtons.Right && point != End) Start = point;
        else return;
        Updated?.Invoke();
    }

    internal void UpdateProfile(MouseMotionSettings profile, bool auction)
    {
        _settings = profile;
        _auction = auction;
        _paths.Clear();
        _trial = null;
        Array.Clear(_bins);
        var rng = new Random(91);
        for (var i = 0; i < 3000; i++)
        {
            var speed = NaturalMotion.SampleSpeed(rng, profile) * 100;
            var ratio = profile.MinSpeed == profile.MaxSpeed ? .5 :
                (speed - profile.MinSpeed) / (profile.MaxSpeed - profile.MinSpeed);
            _bins[Math.Clamp((int)(ratio * _bins.Length), 0, _bins.Length - 1)]++;
        }
        Invalidate();
    }

    internal void ShowTrial(MouseTrial trial)
    {
        _paths.Clear();
        _trial = trial;
        Invalidate();
    }

    internal string Overlay()
    {
        _trial = null;
        _paths.Clear();
        var times = new List<double>();
        for (int i = 0; i < 100; i++)
        {
            var path = new FeedbackMouseMover.NaturalPath(Start, End, MouseTrial.View, _auction, _settings);
            times.Add(path.Duration);
            var points = new PointF[81];
            for (int j = 0; j < points.Length; j++)
            {
                var p = path.At(path.Duration * j / 80);
                points[j] = new((float)p.X, (float)p.Y);
            }
            _paths.Add(points);
        }
        Invalidate();
        return UiText.Format("100 条计划轨迹    {0:0}–{1:0} ms    ·    平均 {2:0} ms", times.Min(), times.Max(), times.Average());
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        var r = Viewport;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var background = new LinearGradientBrush(r, Color.FromArgb(16, 45, 69), Color.FromArgb(20, 67, 89), 45);
        g.FillRectangle(background, r);
        using var grid = new Pen(Color.FromArgb(24, Color.White));
        for (int i = 1; i < 16; i++) g.DrawLine(grid, r.X + r.Width * i / 16, 0, r.X + r.Width * i / 16, r.Height);
        for (int i = 1; i < 9; i++) g.DrawLine(grid, r.X, r.Height * i / 9, r.Right, r.Height * i / 9);
        PointF Map(PointF p) => new(r.Left + p.X * r.Width / 1280, p.Y * r.Height / 720);
        var samples = _trial?.Trace.ToArray();
        var origin = samples is { Length: > 0 } ? samples[0].Position : Start;
        var a = Map(origin);
        var b = Map(End);
        using var guide = new Pen(Color.FromArgb(135, Color.White), 1) { DashStyle = DashStyle.Dash };
        g.DrawLine(guide, a, b);
        using var orbit = new Pen(Color.FromArgb(65, 71, 232, 218), 1.4f);
        foreach (var p in _paths) g.DrawLines(orbit, p.Select(Map).ToArray());
        using var trail = new Pen(Color.FromArgb(77, 235, 212), 2.3f) { LineJoin = LineJoin.Round };
        using var ink = new SolidBrush(trail.Color);
        using var gold = new Pen(Color.FromArgb(255, 196, 90), 2);
        if (samples is { Length: > 1 })
        {
            var line = samples.Select(s => Map(s.Position)).ToArray();
            g.DrawLines(trail, line);
            var last = -40d;
            for (int i = 0; i < line.Length; i++)
            {
                if (samples[i].Ms < last + 40) continue;
                last = samples[i].Ms;
                g.FillEllipse(Brushes.White, line[i].X - 2, line[i].Y - 2, 4, 4);
            }
            var p = line[^1];
            g.FillPolygon(Brushes.White, new PointF[] { p, new(p.X + 2, p.Y + 16), new(p.X + 6, p.Y + 11), new(p.X + 13, p.Y + 10) });
        }
        g.FillEllipse(ink, a.X - 5, a.Y - 5, 10, 10);
        g.DrawEllipse(gold, b.X - 9, b.Y - 9, 18, 18);
        g.DrawLine(gold, b.X - 13, b.Y, b.X + 13, b.Y);
        g.DrawLine(gold, b.X, b.Y - 13, b.X, b.Y + 13);
        g.DrawString("1280 × 720", Font, Brushes.White, r.Left + 12, 8);
        var description = $"({origin.X}, {origin.Y})   →   ({End.X}, {End.Y})";
        g.DrawString(description, Font, Brushes.White, r.Left + 12, r.Bottom - Font.Height - 9);
        var y = r.Bottom + 8;
        using var text = new SolidBrush(SettingsPalette.Text);
        g.DrawString(UiText.Get("速度分布"), Font, text, r.Left, y);
        var label = $"μ {_settings.Mean}%     σ {_settings.Spread}%";
        g.DrawString(label, Font, text, r.Right - g.MeasureString(label, Font).Width, y);
        var floor = Height - Font.Height - 4;
        var height = Math.Max(8, floor - y - Font.Height - 4);
        var max = Math.Max(1, _bins.Max());
        using var bar = new SolidBrush(Color.FromArgb(30, 147, 181));
        float step = (float)r.Width / _bins.Length;
        for (int i = 0; i < _bins.Length; i++)
        {
            var h = (float)_bins[i] * height / max;
            if (h > 0) g.FillRectangle(bar, r.Left + i * step, floor - h, Math.Max(1, step - 2), h);
        }
        g.DrawString($"{_settings.MinSpeed}%", Font, text, r.Left, floor);
        var high = $"{_settings.MaxSpeed}%";
        g.DrawString(high, Font, text, r.Right - g.MeasureString(high, Font).Width, floor);
    }
}
