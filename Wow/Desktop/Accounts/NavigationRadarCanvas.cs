using System.Drawing.Drawing2D;
using System.Numerics;
using Wow.Core.Accounts;
using Wow.Core.Localization;
using Wow.Core.Paths;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarCanvas : Control
{
    private const double MinimumScale = .0125;
    private const double MaximumScale = 75;
    private double _x;
    private double _y;
    private double _scale = 7;
    private MouseButtons _panButton;
    private Point _panPoint;
    private bool _panning;
    private HuntRoutePoint? _hover;
    private Bitmap? _mapLayer;
    private MapLayerKey _mapLayerKey;

    public NavigationRadarCanvas()
    {
        Name = "navigationRadarCanvas";
        AccessibleName = UiText.Get("世界坐标雷达");
        Dock = DockStyle.Fill;
        DoubleBuffered = ResizeRedraw = true;
        TabStop = true;
        SetStyle(ControlStyles.Selectable, true);
        _zoomTimer.Tick += (_, _) => AdvanceZoom();
        BackColor = Color.FromArgb(15, 28, 43);
        ForeColor = Color.FromArgb(221, 236, 248);
    }

    public RadarScene? Scene { get; set; }
    public RadarTerrainScene? Terrain { get; set; }
    public string TerrainStatus { get; set; } = "";
    public string SceneStatus { get; set; } = "";
    public HuntRoutePoint? Player { get; set; }
    public HuntRoutePoint? Goal { get; set; }
    public HuntRoutePoint? StrokeStart { get; set; }
    public RadarWall[] Walls { get; set; } = [];
    public RadarWall[] BuiltInWalls { get; set; } = [];
    public RadarWall[] LegacyWalls { get; set; } = [];
    public RadarDoor[] Doors { get; set; } = [];
    public NearbyMonster[] Monsters { get; set; } = [];
    internal bool ManualUnitFloor { get; set; }
    private bool OnUnitFloor(HuntRoutePoint point) => !ManualUnitFloor || Math.Abs(point.Z - Floor) <= 40m;
    internal bool UnitVisible(HuntRoutePoint point) =>
        EnabledLayer(RadarLayer.Monsters) && OnUnitFloor(point);

    internal RadarPlayer[] Players { get; set; } = [];
    internal static readonly Color PassiveColor = Color.FromArgb(48, 220, 112);
    internal static readonly Color AggressiveColor = Color.FromArgb(255, 58, 58);
    internal static readonly Color AllyColor = Color.FromArgb(189, 137, 255);
    internal static string MonsterLabel(NearbyMonster monster) =>
        monster.Level is { } level ? UiText.Format("{0} {1}级", monster.Name, level) : monster.Name;

    internal static readonly Color EnemyColor = Color.FromArgb(151, 0, 26);
    public HuntRoutePoint[] Route { get; set; } = [];
    public HuntRoutePoint? RouteStart { get; set; }
    public RadarActiveRoute? ActiveRoute { get; set; }
    public bool Reached { get; set; }
    public decimal Floor { get; set; }
    public RadarWall? SelectedWall { get; set; }
    public RadarDoor? SelectedDoor { get; set; }
    public RadarDoorCandidate? SelectedCandidate { get; set; }
    public event Action<HuntRoutePoint>? PointPicked;
    public event Action? ToolFinished;
    public event Action? ViewportChanged;
    public double PickRadius => 12 / _scale;

    public RadarTerrainView VisibleTerrain
    {
        get
        {
            var northWest = World(Point.Empty);
            var southEast = World(new(Width, Height));
            var bounds = new RadarBounds((float)southEast.X, (float)southEast.Y, (float)northWest.X, (float)northWest.Y);
            var step = bounds.CanScanScene ? 1 : _scale switch { < .28 => 0, < .45 => 8, < .9 => 4, < 1.8 => 2, _ => 1 };
            if (Math.Max(bounds.Width, bounds.Height) > 4100) step = 0;
            return new(bounds, step);
        }
    }

    public void Center(HuntRoutePoint start, HuntRoutePoint? goal)
    {
        PauseTracking();
        _x = (double)start.X;
        _y = (double)start.Y;
        _scale = 7;
        if (goal is not { } end || Math.Abs(start.X - end.X) > 160 || Math.Abs(start.Y - end.Y) > 160)
        {
            ViewChanged();
            return;
        }
        _x = (double)((start.X + end.X) / 2);
        _y = (double)((start.Y + end.Y) / 2);
        var horizontal = Math.Max(60, Width - 120) / Math.Max(10, (double)Math.Abs(start.Y - end.Y));
        var vertical = Math.Max(60, Height - 120) / Math.Max(10, (double)Math.Abs(start.X - end.X));
        _scale = Math.Clamp(Math.Min(horizontal, vertical), 1.5, 12);
        ViewChanged();
    }

    public void FitTerrain(RadarBounds extent)
    {
        PauseTracking();
        _x = (extent.MinX + extent.MaxX) / 2d;
        _y = (extent.MinY + extent.MaxY) / 2d;
        var horizontal = Math.Max(1, Width - 56) / Math.Max(1d, extent.Height);
        var vertical = Math.Max(1, Height - 56) / Math.Max(1d, extent.Width);
        _scale = Math.Clamp(Math.Min(horizontal, vertical), MinimumScale, MaximumScale);
        ViewChanged();
    }

    private (int Next, HuntRoutePoint From) RemainingRoute(RadarActiveRoute route)
    {
        var next = Math.Clamp(route.NextWaypoint, 0, route.Waypoints.Count - 1);
        return (next, Player ?? (next == 0 ? route.Start : route.Waypoints[next - 1]));
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        FollowPosition(resized: true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Width < 1 || Height < 1) return;
        var g = e.Graphics;
        using var grid = new Pen(Color.FromArgb(37, 54, 72));
        using var collision = new Pen(Color.FromArgb(138, 167, 188));
        using var wall = new Pen(Color.FromArgb(254, 147, 96), 2.6f);
        using var builtIn = new Pen(Color.FromArgb(255, 78, 90), 3f) { DashStyle = DashStyle.Dash };
        using var oldWall = new Pen(Color.FromArgb(164, 117, 96), 1.5f) { DashStyle = DashStyle.Dash };
        using var selection = new Pen(Color.White, 3.5f);
        using var door = new Pen(Color.FromArgb(94, 232, 246), 2.6f);
        using var valid = new Pen(Color.FromArgb(111, 244, 181), 2);
        using var uncheckedPortal = new Pen(Color.FromArgb(166, 186, 201), 1.2f);
        using var preview = new Pen(Color.FromArgb(246, 210, 107), 2.5f);
        using var incomplete = new Pen(Color.FromArgb(246, 210, 107), 2.5f) { DashStyle = DashStyle.Dash };
        using var hint = new Pen(ForeColor) { DashStyle = DashStyle.Dot };

        var step = _scale < 3 ? 20 : 10;
        while (step * _scale < 32) step *= 2;
        DrawMapLayer(g, grid, collision, step, VisibleTerrain.Bounds);
        if (Scene is { } scene)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            foreach (var candidate in scene.Candidates)
            {
                var p = Project(candidate.Center);
                var marker = candidate == SelectedCandidate ? selection : candidate.WalkablePassage.HasValue ? valid : uncheckedPortal;
                g.DrawEllipse(marker, p.X - 4, p.Y - 4, 8, 8);
            }
        }
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (EnabledLayer(RadarLayer.Walls)) foreach (var edge in LegacyWalls) Draw(oldWall, edge.Start, edge.End);
        if (EnabledLayer(RadarLayer.Walls)) foreach (var edge in BuiltInWalls)
            if (edge.IsOnFloor(Floor)) Draw(edge == SelectedWall ? selection : builtIn, edge.Start, edge.End);
        if (EnabledLayer(RadarLayer.Walls)) foreach (var edge in Walls)
            if (edge.IsOnFloor(Floor)) Draw(edge == SelectedWall ? selection : wall, edge.Start, edge.End);
        foreach (var marked in Doors)
        {
            if (!new RadarWall(marked.Outside, marked.Inside).IsOnFloor(Floor)) continue;
            var pen = marked == SelectedDoor ? selection : door;
            Draw(pen, marked.Outside, marked.Inside);
            Dot(pen.Color, marked.Outside, 3);
            Dot(pen.Color, marked.Inside, 3);
        }

        if (EnabledLayer(RadarLayer.Preview) && Route.Length > 0 && (RouteStart ?? Player) is { } routeStart)
            DrawRoute(Reached ? preview : incomplete, routeStart, Route);
        if (EnabledLayer(RadarLayer.Routes) && ActiveRoute is { Waypoints.Count: > 0 } active)
        {
            using var activePen = new Pen(Color.FromArgb(200, 159, 255), 3.5f) { LineJoin = LineJoin.Round };
            using var walkedPen = new Pen(Color.FromArgb(125, 101, 161), 1.7f);
            var (next, from) = RemainingRoute(active);
            if (next > 0)
                g.DrawLines(walkedPen, active.Waypoints.Take(next).Prepend(active.Start).Select(Project).ToArray());
            DrawRoute(activePen, from, active.Waypoints.Skip(next));
            Dot(activePen.Color, active.Waypoints[^1], 4);
        }
        if (EnabledLayer(RadarLayer.Monsters))
        {
            using var small = new Font(Font.FontFamily, Math.Max(5f, Font.SizeInPoints - 3f), FontStyle.Regular);
            var labels = new List<Rectangle>();
            void UnitLabel(string text, HuntRoutePoint point)
            {
                var p = Project(point);
                if (!ClientRectangle.Contains(Point.Round(p))) return;
                const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
                var size = TextRenderer.MeasureText(g, text, small, Size.Empty, flags);
                foreach (var x in new[] { (int)p.X + 9, (int)p.X - 9 - size.Width })
                {
                    var box = new Rectangle(x, (int)p.Y - size.Height / 2, size.Width, size.Height);
                    if (!ClientRectangle.Contains(box) || labels.Any(box.IntersectsWith)) continue;
                    labels.Add(box);
                    TextRenderer.DrawText(g, text, small, box, ForeColor, flags);
                    break;
                }
            }
            foreach (var marker in Players)
                if (UnitVisible(marker.Position) && marker.ClassId.HasValue)
                    UnitLabel(AccountManagerForm.CharacterClassName(marker.ClassId), marker.Position);
            foreach (var monster in Monsters)
                if (monster.Position is { } location && UnitVisible(location))
                    UnitLabel(MonsterLabel(monster), location);
            foreach (var monster in Monsters)
            {
                if (monster.Position is not { } point || !UnitVisible(point)) continue;
                UnitMarker(point, monster.Aggressive ? AggressiveColor : PassiveColor, 4);
            }
            foreach (var marker in Players)
                if (UnitVisible(marker.Position)) UnitMarker(marker.Position, marker.Enemy ? EnemyColor : AllyColor, 6);
        }
        if (EnabledLayer(RadarLayer.Player) && Player is { } player)
        {
            Dot(Color.FromArgb(110, 198, 255), player, 5);
            Label(UiText.Get("角色"), player);
        }
        if (Goal is { } goal)
        {
            Dot(preview.Color, goal, 5);
            if (MarkAt(goal) is not { Place: false }) Label(UiText.Get("目标"), goal);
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
        var status = TerrainStatus.Length != 0 ? TerrainStatus : SceneStatus;
        if (status.Length != 0)
            TextRenderer.DrawText(g, status, Font, new Rectangle(10, 8, Math.Max(0, Width - 20), 23),
                ForeColor, BackColor, TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

        if (EnabledLayer(RadarLayer.Monsters) && (Monsters.Length > 0 || Players.Length > 0))
        {
            var right = Width - 10;
            foreach (var (name, color) in new[] { ("敌对玩家", EnemyColor), ("同阵营玩家", AllyColor), ("主动怪", AggressiveColor), ("被动怪", PassiveColor) })
            {
                var text = UiText.Get(name);
                var width = TextRenderer.MeasureText(text, Font).Width + 24;
                right -= width;
                if (right < 10) break;
                using var bg = new SolidBrush(BackColor);
                g.FillRectangle(bg, right, 8, width, 23);
                Marker(new(right + 11, 19), color, color == EnemyColor || color == AllyColor ? 6 : 4);
                TextRenderer.DrawText(g, text, Font, new Rectangle(right + 20, 8, width - 20, 23), ForeColor,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            }
        }

        void UnitMarker(HuntRoutePoint point, Color color, int radius)
        {
            var p = Project(point);
            Marker(p, color, radius);
            if (Math.Abs(point.Z - Floor) <= 2.5m) return;
            var direction = point.Z > Floor ? -1 : 1;
            var y = p.Y + direction * (radius + 2);
            PointF[] arrow = [new(p.X - 3, y), new(p.X, y + direction * 3), new(p.X + 3, y)];
            using var edge = new Pen(Color.FromArgb(29, 40, 49), 3) { LineJoin = LineJoin.Round };
            g.DrawLines(edge, arrow);
            g.DrawLines(Pens.White, arrow);
        }

        void Marker(PointF p, Color color, int radius)
        {
            using var fill = new SolidBrush(color);
            using var outline = new Pen(color == EnemyColor || color == AllyColor ? Color.White : Color.FromArgb(29, 40, 49), 1.3f);
            g.FillEllipse(fill, p.X - radius, p.Y - radius, radius * 2, radius * 2);
            g.DrawEllipse(outline, p.X - radius, p.Y - radius, radius * 2, radius * 2);
        }

        void DrawRoute(Pen pen, HuntRoutePoint from, IEnumerable<HuntRoutePoint> waypoints)
        {
            using var remote = new Pen(Color.FromArgb(142, pen.Color), pen.Width) { DashStyle = DashStyle.Dash };
            foreach (var to in waypoints)
            {
                var layer = Math.Abs(from.Z - Floor) > 3 && Math.Abs(to.Z - Floor) > 3 ? remote : pen;
                Draw(layer, from, to);
                from = to;
            }
        }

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
        if (e.Button is MouseButtons.Left or MouseButtons.Middle && _panButton == MouseButtons.None)
        {
            _panButton = e.Button;
            _panPoint = e.Location;
            _panning = e.Button == MouseButtons.Middle;
            Capture = true;
        }
        else if (e.Button == MouseButtons.Right) ToolFinished?.Invoke();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        PanTo(e.Location);
        _hover = World(e.Location);
        ShowDetail(e.Location, _hover.Value);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != _panButton) return;
        PanTo(e.Location);
        var pick = e.Button == MouseButtons.Left && !_panning && ClientRectangle.Contains(e.Location);
        EndPan();
        Capture = false;
        if (pick) PointPicked?.Invoke(World(e.Location));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        _tip.Hide(this);
        Invalidate();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) EndPan();
    }

    private void PanTo(Point location)
    {
        if (_panButton == MouseButtons.None || _panPoint == location) return;
        var dx = location.X - _panPoint.X;
        var dy = location.Y - _panPoint.Y;
        if (!_panning)
        {
            var dragSize = SystemInformation.DragSize;
            if (Math.Abs(dx) < dragSize.Width / 2 && Math.Abs(dy) < dragSize.Height / 2) return;
            _panning = true;
            Cursor = Cursors.Hand;
        }
        if (!_manuallyPanned)
        {
            _manuallyPanned = true;
            PauseTracking();
            ManualPanStarted?.Invoke();
        }
        _zoomTimer.Stop();
        var (worldX, worldY) = WorldOffset(dx, dy);
        _x -= worldX;
        _y -= worldY;
        _panPoint = location;
        ViewChanged();
    }

    private void EndPan()
    {
        if (_panning) Cursor = Cursors.Default;
        _panning = false;
        _panButton = MouseButtons.None;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (TrackingPlayer || TrackingRoute)
        {
            var requested = _scale * Math.Pow(1.2, e.Delta / 120d);
            if (TrackingRoute && e.Delta > 0 && requested < _normalScale) return;
            _normalScale = Math.Clamp(requested, MinimumScale, MaximumScale);
            FollowPosition(immediate: true);
            return;
        }
        _zoomTimer.Stop();
        var before = World(e.Location);
        _scale = Math.Clamp(_scale * Math.Pow(1.2, e.Delta / 120d), MinimumScale, MaximumScale);
        var after = World(e.Location);
        _x += (double)(before.X - after.X);
        _y += (double)(before.Y - after.Y);
        ViewChanged();
    }

    private void DrawMapLayer(Graphics target, Pen grid, Pen collision, int step, RadarBounds visible)
    {
        var tracking = TrackingPlayer || TrackingRoute;
        var padX = tracking ? Width / 7 : 0;
        var padY = tracking ? Height / 7 : 0;
        var size = new Size(Width + 2 * padX, Height + 2 * padY);
        var key = new MapLayerKey(size, _x, _y, _scale, step, Floor, BackColor, Terrain, Scene, Layers, Atlas, Overlay, ManualUnitFloor, ServiceFocus, tracking);
        // Reuse the padded ground raster for short movements. Labels and hit targets stay in screen space.
        if (tracking && _mapLayer is not null &&
            _mapLayerKey == (key with { X = _mapLayerKey.X, Y = _mapLayerKey.Y, Scale = _mapLayerKey.Scale }))
        {
            var ratio = (float)(_scale / _mapLayerKey.Scale);
            var center = Project(_mapLayerKey.X, _mapLayerKey.Y);
            var dest = new RectangleF(center.X - size.Width * ratio / 2, center.Y - size.Height * ratio / 2,
                size.Width * ratio, size.Height * ratio);
            if (ratio is >= .92f and <= 1.08f && dest.Contains(ClientRectangle))
            {
                if (ratio == 1) target.DrawImageUnscaled(_mapLayer, Point.Round(dest.Location));
                else target.DrawImage(_mapLayer, dest);
                DrawLabels(target, visible);
                return;
            }
        }
        if (_mapLayer is null || _mapLayerKey != key)
        {
            if (_mapLayer?.Size != size)
            {
                _mapLayer?.Dispose();
                _mapLayer = new Bitmap(size.Width, size.Height);
            }
            using var graphics = Graphics.FromImage(_mapLayer);
            graphics.Clear(BackColor);
            graphics.TranslateTransform(padX, padY);
            var bounds = tracking ? visible.WithMargin() : visible;
            if (Terrain is { } terrain) DrawTerrain(graphics, terrain, bounds);
            if (Scene?.Overview is { } overview) DrawOverview(graphics, overview);
            grid.Color = Color.FromArgb(42, 100, 133, 158);
            for (var x = Math.Floor((double)bounds.MinX / step) * step; x < bounds.MaxX; x += step)
            {
                var screenY = Project(x, _y).Y;
                graphics.DrawLine(grid, -padX, screenY, Width + padX, screenY);
            }
            for (var y = Math.Floor((double)bounds.MinY / step) * step; y < bounds.MaxY; y += step)
            {
                var screenX = Project(_x, y).X;
                graphics.DrawLine(grid, screenX, -padY, screenX, Height + padY);
            }
            if (Scene is { } scene)
            {
                DrawFloors(graphics, scene, grid);
                if (EnabledLayer(RadarLayer.Blocked))
                {
                    collision.Color = Color.FromArgb(90, 51, 31);
                    collision.Width = 2;
                    foreach (var edge in scene.Collision) graphics.DrawLine(collision, Project(edge.Start), Project(edge.End));
                }
            }
            if (!tracking) DrawLabels(graphics, visible);
            _mapLayerKey = key;
        }
        target.DrawImageUnscaled(_mapLayer, -padX, -padY);
        if (tracking) DrawLabels(target, visible);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _zoomTimer.Dispose();
            _tip.Dispose();
            _mapLayer?.Dispose();
            _mapLayer = null;
        }
        base.Dispose(disposing);
    }

    private readonly record struct MapLayerKey(Size Size, double X, double Y, double Scale, int Step, decimal Floor, Color Background,
        RadarTerrainScene? Terrain, RadarScene? Scene, RadarLayer Layers, RadarAtlas? Atlas, bool Overlay, bool ManualUnitFloor,
        bool ServiceFocus, bool Tracking);

    private void DrawTerrain(Graphics graphics, RadarTerrainScene terrain, RadarBounds visible)
    {
        using var fill = new SolidBrush(Color.FromArgb(34, 66, 72));
        if (terrain.View.IsOverview)
        {
            foreach (var region in terrain.Coverage)
            {
                if (!region.Intersects(visible)) continue;
                var a = Project(region.MaxX, region.MaxY);
                var b = Project(region.MinX, region.MinY);
                graphics.FillRectangle(fill, a.X, a.Y, b.X - a.X + .5f, b.Y - a.Y + .5f);
            }
            return;
        }

        PointF[] polygon = new PointF[3];
        var floor = (float)Floor;
        foreach (var (a, b, c, water, model, _) in terrain.Triangles)
        {
            var bounds = new RadarBounds(Math.Min(a.X, Math.Min(b.X, c.X)), Math.Min(a.Y, Math.Min(b.Y, c.Y)),
                Math.Max(a.X, Math.Max(b.X, c.X)), Math.Max(a.Y, Math.Max(b.Y, c.Y)));
            if (!bounds.Intersects(visible)) continue;
            var normal = Vector3.Cross(b - a, c - a);
            if (normal.Z < 0) normal = -normal;
            var slope = normal.LengthSquared() > .0001f ? (normal.X - normal.Y) / normal.Length() : 0;
            var height = (a.Z + b.Z + c.Z) / 3;
            var shade = (int)(Math.Clamp((height - floor) * .14f, -13, 14) + Math.Clamp(slope * 19, -18, 18));
            var steep = !model && normal.LengthSquared() > .0001f &&
                normal.Z < normal.Length() * RadarFloors.WalkableCosine;
            if (!EnabledLayer(RadarLayer.Relief)) shade = 0;
            if (model && height > floor + 2.1 && !Overlay) continue;
            fill.Color = water && EnabledLayer(RadarLayer.Water) ? Color.FromArgb(43, 107, 153) :
                steep && !water && EnabledLayer(RadarLayer.Blocked) ? Color.FromArgb(118 + shade, 77 + shade, 49 + shade) :
                Color.FromArgb(43 + shade, 54 + shade, 65 + shade);
            polygon[0] = Project(a.X, a.Y);
            polygon[1] = Project(b.X, b.Y);
            polygon[2] = Project(c.X, c.Y);
            graphics.FillPolygon(fill, polygon);
        }
    }

    private void ViewChanged()
    {
        if (_hover.HasValue) _hover = World(PointToClient(MousePosition));
        Invalidate();
        ViewportChanged?.Invoke();
    }

    private PointF Project(HuntRoutePoint p) => Project((double)p.X, (double)p.Y);

    // Increasing world X is north. Decreasing world Y is east.
    private PointF Project(double x, double y) => new((float)(Width / 2d + (_y - y) * _scale),
        (float)(Height / 2d + (_x - x) * _scale));

    private (double X, double Y) WorldOffset(double horizontal, double vertical) => (-vertical / _scale, -horizontal / _scale);

    private HuntRoutePoint World(Point p)
    {
        var (x, y) = WorldOffset(p.X - Width / 2d, p.Y - Height / 2d);
        return new(decimal.Round((decimal)(_x + x), 3), decimal.Round((decimal)(_y + y), 3), Floor);
    }
}
