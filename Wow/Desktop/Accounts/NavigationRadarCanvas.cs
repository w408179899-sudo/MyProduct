using System.Drawing.Drawing2D;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Radar;

namespace Wow.Desktop.Accounts;

internal sealed class NavigationRadarCanvas : Control
{
    private static readonly Color[] Components =
    [
        Color.FromArgb(44, 99, 111), Color.FromArgb(87, 66, 121), Color.FromArgb(111, 75, 52),
        Color.FromArgb(41, 108, 76), Color.FromArgb(66, 86, 139)
    ];
    private double _x;
    private double _y;
    private double _scale = 7;
    private Point? _drag;
    private HuntRoutePoint? _hover;

    public NavigationRadarCanvas()
    {
        Name = "navigationRadarCanvas";
        AccessibleName = UiText.Get("世界坐标雷达");
        Dock = DockStyle.Fill;
        DoubleBuffered = ResizeRedraw = true;
        TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
        BackColor = Color.FromArgb(15, 28, 43);
        ForeColor = Color.FromArgb(221, 236, 248);
    }

    public RadarScene? Scene { get; set; }
    public HuntRoutePoint? Player { get; set; }
    public HuntRoutePoint? Goal { get; set; }
    public HuntRoutePoint? StrokeStart { get; set; }
    public RadarWall[] Walls { get; set; } = [];
    public RadarWall[] LegacyWalls { get; set; } = [];
    public RadarDoor[] Doors { get; set; } = [];
    public NearbyMonster[] Monsters { get; set; } = [];
    public HuntRoutePoint[] Route { get; set; } = [];
    public bool Reached { get; set; }
    public decimal Floor { get; set; }
    public RadarWall? SelectedWall { get; set; }
    public RadarDoor? SelectedDoor { get; set; }
    public RadarDoorCandidate? SelectedCandidate { get; set; }
    public event Action<HuntRoutePoint>? PointPicked;
    public event Action? ToolFinished;
    public double PickRadius => 12 / _scale;

    public void Center(HuntRoutePoint start, HuntRoutePoint? goal)
    {
        _x = (double)start.X;
        _y = (double)start.Y;
        _scale = 7;
        if (goal is not { } end || Math.Abs(start.X - end.X) > 160 || Math.Abs(start.Y - end.Y) > 160)
        {
            Invalidate();
            return;
        }
        _x = (double)((start.X + end.X) / 2);
        _y = (double)((start.Y + end.Y) / 2);
        var fitX = Math.Max(60, Width - 120) / Math.Max(10, (double)Math.Abs(start.X - end.X));
        var fitY = Math.Max(60, Height - 120) / Math.Max(10, (double)Math.Abs(start.Y - end.Y));
        _scale = Math.Clamp(Math.Min(fitX, fitY), 1.5, 12);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        using var grid = new Pen(Color.FromArgb(37, 54, 72));
        using var collision = new Pen(Color.FromArgb(138, 167, 188));
        using var wall = new Pen(Color.FromArgb(254, 147, 96), 2.6f);
        using var oldWall = new Pen(Color.FromArgb(164, 117, 96), 1.5f) { DashStyle = DashStyle.Dash };
        using var selection = new Pen(Color.White, 3.5f);
        using var door = new Pen(Color.FromArgb(94, 232, 246), 2.6f);
        using var valid = new Pen(Color.FromArgb(111, 244, 181), 2);
        using var uncheckedPortal = new Pen(Color.FromArgb(166, 186, 201), 1.2f);
        using var preview = new Pen(Color.FromArgb(246, 210, 107), 2.5f);
        using var incomplete = new Pen(Color.FromArgb(246, 210, 107), 2.5f) { DashStyle = DashStyle.Dash };
        using var hint = new Pen(ForeColor) { DashStyle = DashStyle.Dot };

        var min = World(new(0, Height));
        var max = World(new(Width, 0));
        var step = _scale < 3 ? 20 : 10;
        for (var x = Math.Floor((double)min.X / step) * step; x < (double)max.X; x += step)
        {
            var px = Project(new((decimal)x, 0, 0)).X;
            g.DrawLine(grid, px, 0, px, Height);
        }
        for (var y = Math.Floor((double)min.Y / step) * step; y < (double)max.Y; y += step)
        {
            var py = Project(new(0, (decimal)y, 0)).Y;
            g.DrawLine(grid, 0, py, Width, py);
        }
        if (Scene is { } scene)
        {
            using var fill = new SolidBrush(BackColor);
            foreach (var polygon in scene.Polygons)
            {
                fill.Color = Components[(polygon.Component - 1) % Components.Length];
                var points = polygon.Boundary.Select(Project).ToArray();
                g.FillPolygon(fill, points);
                g.DrawPolygon(grid, points);
            }
            foreach (var edge in scene.Collision) Draw(collision, edge.Start, edge.End);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            foreach (var candidate in scene.Candidates)
            {
                var p = Project(candidate.Center);
                var marker = candidate == SelectedCandidate ? selection : candidate.WalkablePassage.HasValue ? valid : uncheckedPortal;
                g.DrawEllipse(marker, p.X - 4, p.Y - 4, 8, 8);
            }
        }
        g.SmoothingMode = SmoothingMode.AntiAlias;
        foreach (var edge in LegacyWalls) Draw(oldWall, edge.Start, edge.End);
        foreach (var edge in Walls)
            if (edge.IsOnFloor(Floor)) Draw(edge == SelectedWall ? selection : wall, edge.Start, edge.End);
        foreach (var marked in Doors)
        {
            if (!new RadarWall(marked.Outside, marked.Inside).IsOnFloor(Floor)) continue;
            var pen = marked == SelectedDoor ? selection : door;
            Draw(pen, marked.Outside, marked.Inside);
            Dot(pen.Color, marked.Outside, 3);
            Dot(pen.Color, marked.Inside, 3);
        }
        foreach (var monster in Monsters)
        {
            if (monster.Position is not { } point || Math.Abs(point.Z - Floor) > 2.5m) continue;
            Dot(Color.FromArgb(226, 148, 224), point, 3);
            if (_scale >= 9) Label(monster.Name, point);
        }
        if (Player is { } player)
        {
            if (Route.Length > 0)
                g.DrawLines(Reached ? preview : incomplete, Route.Prepend(player).Select(Project).ToArray());
            Dot(Color.FromArgb(110, 198, 255), player, 5);
            Label(UiText.Get("角色"), player);
        }
        if (Goal is { } goal)
        {
            Dot(preview.Color, goal, 5);
            Label(UiText.Get("目标"), goal);
        }
        if (StrokeStart is { } anchor)
        {
            Dot(Color.White, anchor, 4);
            if (_hover is { } hover) Draw(hint, anchor, hover);
        }
        var scale = (float)(step * _scale);
        g.DrawLine(collision, 12, Height - 13, 12 + scale, Height - 13);
        TextRenderer.DrawText(g, UiText.Format("{0} 码", step), Font, new Point(10, Height - 34), ForeColor, BackColor);
        if (_hover is { } position)
            TextRenderer.DrawText(g, $"X {position.X:F2}   Y {position.Y:F2}   Z {position.Z:F2}", Font,
                new Rectangle(0, Height - 27, Width - 12, 22), ForeColor, BackColor, TextFormatFlags.Right);

        void Draw(Pen pen, HuntRoutePoint a, HuntRoutePoint b) => g.DrawLine(pen, Project(a), Project(b));
        void Dot(Color color, HuntRoutePoint point, float radius)
        {
            var p = Project(point);
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, p.X - radius, p.Y - radius, radius * 2, radius * 2);
        }
        void Label(string text, HuntRoutePoint point)
        {
            var p = Project(point);
            TextRenderer.DrawText(g, text, Font, new Point((int)p.X + 7, (int)p.Y - 9), ForeColor);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button == MouseButtons.Middle)
        {
            _drag = e.Location;
            Capture = true;
        }
        else if (e.Button == MouseButtons.Left) PointPicked?.Invoke(World(e.Location));
        else if (e.Button == MouseButtons.Right) ToolFinished?.Invoke();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag is { } drag)
        {
            _x -= (e.X - drag.X) / _scale;
            _y += (e.Y - drag.Y) / _scale;
            _drag = e.Location;
        }
        _hover = World(e.Location);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Middle) return;
        _drag = null;
        Capture = false;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) _drag = null;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        var before = World(e.Location);
        _scale = Math.Clamp(_scale * Math.Pow(1.2, e.Delta / 120d), 0.5, 75);
        var after = World(e.Location);
        _x += (double)(before.X - after.X);
        _y += (double)(before.Y - after.Y);
        Invalidate();
    }

    private PointF Project(HuntRoutePoint p) => new((float)(Width / 2d + ((double)p.X - _x) * _scale),
        (float)(Height / 2d - ((double)p.Y - _y) * _scale));

    private HuntRoutePoint World(Point p) => new(decimal.Round((decimal)(_x + (p.X - Width / 2d) / _scale), 3),
        decimal.Round((decimal)(_y - (p.Y - Height / 2d) / _scale), 3), Floor);
}
