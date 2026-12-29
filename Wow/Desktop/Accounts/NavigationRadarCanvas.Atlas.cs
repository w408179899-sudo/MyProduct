using System.Drawing.Drawing2D;
using Wow.Core.Accounts;
using Wow.Core.Radar;
using Wow.Infrastructure.Paths;

namespace Wow.Desktop.Accounts;

internal sealed partial class NavigationRadarCanvas
{
    internal RadarLayer Layers { get; set; } = ~(RadarLayer.Mesh | RadarLayer.Npc | RadarLayer.Creature);
    internal RadarAtlas? Atlas { get; set; }
    internal bool ServiceFocus { get; set; }
    internal bool Overlay { get; set; }
    private readonly ToolTip _tip = new() { InitialDelay = 180, ReshowDelay = 60, AutoPopDelay = 12000 };
    private readonly List<(Point Center, RadarMark Mark)> _markers = [];
    private readonly List<(Rectangle Hit, RadarMark Mark)> _labelHits = [];
    private bool EnabledLayer(RadarLayer kind) => (Layers & kind) != 0;

    internal void FocusServices()
    {
        if (Player is not { } p || Atlas is null || TrackingRoute) return;
        var nearby = Atlas.Visible(new((float)p.X - 180, (float)p.Y - 180, (float)p.X + 180, (float)p.Y + 180), true, false)
            .Where(m => (m.Kind & (RadarLayer.Auction | RadarLayer.Flight)) != 0)
            .Select(m => m.Point).Prepend(p).ToArray();
        if (nearby.Length == 1) return;
        if (TrackingPlayer)
        {
            var vertical = nearby.Max(a => (double)Math.Abs(a.X - p.X)) + 20;
            var horizontal = nearby.Max(a => (double)Math.Abs(a.Y - p.Y)) + 18;
            _normalScale = Math.Clamp(Math.Min(Height / (2 * vertical), Width / (2 * horizontal)), MinimumScale, MaximumScale);
            FollowPosition(immediate: true);
            return;
        }
        FitTerrain(new((float)nearby.Min(a => a.X) - 20, (float)nearby.Min(a => a.Y) - 18,
            (float)nearby.Max(a => a.X) + 20, (float)nearby.Max(a => a.Y) + 18));
    }

    private void DrawOverview(Graphics graphics, RadarMapImage image)
    {
        if (image.Pixels.Length == 0) return;
        var hasTerrain = Terrain is { View.IsOverview: false };
        var palette = new int[256];
        for (var i = 0; i < palette.Length; i++)
        {
            var p = (RadarPixel)i;
            palette[i] = ((p & RadarPixel.Wall) != 0 && EnabledLayer(RadarLayer.Blocked) ? Color.FromArgb(90, 51, 31) :
                (p & RadarPixel.Ground) != 0 && EnabledLayer(RadarLayer.Ground) ? Color.FromArgb(136, 136, 136) :
                (p & RadarPixel.OtherFloor) != 0 && Overlay ? Color.FromArgb(155, 133, 140, 147) :
                (p & RadarPixel.Water) != 0 && EnabledLayer(RadarLayer.Water) ? Color.FromArgb(43, 107, 153) :
                (p & RadarPixel.Steep) != 0 && EnabledLayer(RadarLayer.Blocked) ? Color.FromArgb(118, 77, 49) :
                !hasTerrain && (p & RadarPixel.Terrain) != 0 ? Color.FromArgb(43, 54, 65) : Color.Transparent).ToArgb();
        }
        var pixels = new int[image.Pixels.Length];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = palette[image.Pixels[i]];
        using var bitmap = new Bitmap(image.Width, image.Height);
        var bits = bitmap.LockBits(new(Point.Empty, bitmap.Size), System.Drawing.Imaging.ImageLockMode.WriteOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try { System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bits.Scan0, pixels.Length); }
        finally { bitmap.UnlockBits(bits); }
        var start = Project(image.Bounds.MaxX, image.Bounds.MaxY);
        var end = Project(image.Bounds.MinX, image.Bounds.MinY);
        graphics.DrawImage(bitmap, RectangleF.FromLTRB(start.X, start.Y, end.X, end.Y));
    }

    private void DrawFloors(Graphics g, RadarScene scene, Pen grid)
    {
        using var ground = new SolidBrush(Color.Gray);
        using var ghost = new SolidBrush(Color.FromArgb(155, 133, 140, 147));
        using var levels = new HatchBrush(HatchStyle.WideUpwardDiagonal, Color.FromArgb(47, 64, 239, 237), Color.Transparent);
        using var edge = new SolidBrush(Color.FromArgb(225, 91, 225, 233));
        using var current = new GraphicsPath(FillMode.Winding);
        using var other = new GraphicsPath(FillMode.Winding);
        using var lower = new GraphicsPath(FillMode.Winding);
        foreach (var polygon in scene.Polygons)
        {
            if (polygon.Boundary.Length < 3) continue;
            var points = polygon.Boundary.Select(Project).ToArray();
            if (polygon.Underground) lower.AddPolygon(points);
            if (RadarFloors.OnFloor(polygon, Floor))
            {
                current.AddPolygon(points);
                var shade = EnabledLayer(RadarLayer.Relief)
                    ? (int)Math.Clamp((polygon.Boundary.Average(p => p.Z) - Floor) * 4, -15, 15) : 0;
                ground.Color = Color.FromArgb(136 + shade, 136 + shade, 136 + shade);
                if (EnabledLayer(RadarLayer.Ground)) g.FillPolygon(ground, points);
                if (EnabledLayer(RadarLayer.Mesh)) g.DrawPolygon(grid, points);
            }
            else
            {
                other.AddPolygon(points);
            }
        }
        if (Overlay && other.PointCount > 0) g.FillPath(ghost, other);
        if (other.PointCount > 0 && current.PointCount > 0 && EnabledLayer(RadarLayer.Levels))
        {
            var saved = g.Save();
            g.SetClip(current, CombineMode.Intersect);
            g.FillPath(levels, other);
            g.Restore(saved);
        }
        if (lower.PointCount > 0 && EnabledLayer(RadarLayer.Caves))
        {
            // Outline the combined silhouette, avoiding interior mesh edges.
            using var region = new Region(lower);
            using var border = region.Clone();
            foreach (var (x, y) in new[] { (2, 0), (-2, 0), (0, 2), (0, -2) })
            {
                using var offset = region.Clone();
                offset.Translate(x, y);
                border.Union(offset);
            }
            border.Exclude(region);
            using var tint = new SolidBrush(Color.FromArgb(32, 54, 228, 236));
            g.FillRegion(tint, region);
            g.FillRegion(edge, border);
            var transitions = new List<PointF>();
            foreach (var polygon in scene.Polygons.Where(p => p.Transition))
            {
                var location = Project((double)polygon.Boundary.Average(p => p.X), (double)polygon.Boundary.Average(p => p.Y));
                if (transitions.Any(q => Math.Abs(q.X - location.X) + Math.Abs(q.Y - location.Y) < 48)) continue;
                transitions.Add(location);
                g.DrawEllipse(Pens.White, location.X - 4, location.Y - 4, 8, 8);
            }
        }
    }

    private void DrawLabels(Graphics g, RadarBounds bounds)
    {
        _markers.Clear();
        _labelHits.Clear();
        if (Atlas is null) return;
        var occupied = new List<Rectangle> { new(0, 0, Width, 29), new(0, 29, 280, 27), new(0, Height - 36, Width, 36) };
        if (Player is { } player && EnabledLayer(RadarLayer.Player))
        {
            var p = Point.Round(Project(player));
            occupied.Add(new(p.X - 9, p.Y - 14, 66, 28));
        }
        var names = new HashSet<string>();
        var labels = new List<(RadarMark Mark, Point Center, Color Color)>();
        using var title = new Font("Microsoft YaHei UI", Math.Max(10f, Font.SizeInPoints), FontStyle.Bold);
        using var marker = new SolidBrush(Color.Gold);
        using var label = new SolidBrush(Color.FromArgb(197, 18, 29, 41));
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        const RadarLayer priority = RadarLayer.Auction | RadarLayer.Flight;
        foreach (var m in Atlas.Visible(bounds, _scale >= .68)
            .OrderByDescending(m => (m.Kind & priority) != 0).ThenByDescending(m => m.Observed.HasValue))
        {
            var important = (m.Kind & priority) != 0;
            if (ServiceFocus && !m.Place ? !important : !EnabledLayer(m.Kind)) continue;
            if (m.Place)
            {
                if (_scale < .1 && m.Value < 500 || _scale < .32 && m.Value < 30 ||
                    _scale < 1 && m.Value < 3) continue;
            }
            else if (!important && !OnUnitFloor(m.Point)) continue;
            var p = Point.Round(Project(m.Point));
            var color = m.Place ? Color.WhiteSmoke : m.Kind.HasFlag(RadarLayer.Flight) ? Color.FromArgb(91, 232, 255) : m.Kind.HasFlag(RadarLayer.Auction) ? Color.FromArgb(255, 205, 75) :
                m.Kind.HasFlag(RadarLayer.Creature) ? Color.Salmon : m.Kind.HasFlag(RadarLayer.Repair) ?
                Color.Orange : m.Kind.HasFlag(RadarLayer.Inn) ? Color.LightGreen : Color.Gold;
            if (!m.Place)
            {
                marker.Color = color;
                if (important)
                {
                    g.FillEllipse(Brushes.Black, p.X - 6, p.Y - 6, 13, 13);
                    g.FillEllipse(marker, p.X - 5, p.Y - 5, 11, 11);
                    g.FillEllipse(Brushes.Black, p.X - 2, p.Y - 2, 5, 5);
                }
                else g.FillEllipse(marker, p.X - 3, p.Y - 3, 7, 7);
                _markers.Add((p, m));
                occupied.Add(new(p.X - 5, p.Y - 5, 11, 11));
                if (!important && _scale < 1.7) continue;
            }
            labels.Add((m, p, color));
        }

        // Reserve all visible dots before laying out names in a crowded town.
        foreach (var (m, p, color) in labels)
        {
            if (m.Place && names.Contains(m.Name)) continue;
            var important = (m.Kind & priority) != 0;
            var font = m.Place || important ? title : Font;
            var text = m.Place || m.Name.StartsWith(m.Role, StringComparison.Ordinal) ? m.Name : $"{m.Role} · {m.Name}";
            if (!m.Place && Math.Abs(m.Point.Z - Floor) > 2.1m) text += m.Point.Z > Floor ? " ↑" : " ↓";
            if (important) text += $"  Z {m.Point.Z:F1}";
            var size = TextRenderer.MeasureText(g, text, font, Size.Empty, flags);
            var rect = new Rectangle(p.X + (m.Place ? -size.Width / 2 : 7), p.Y - size.Height / 2,
                size.Width + 8, size.Height + 2);
            if (!m.Place)
            {
                var options = new[] {
                    new Point(p.X + 9, p.Y - rect.Height - 5), new Point(p.X - rect.Width - 9, p.Y - rect.Height - 5),
                    new Point(p.X + 9, p.Y + 6), new Point(p.X - rect.Width - 9, p.Y + 6),
                    new Point(p.X - rect.Width / 2, p.Y + 14), new Point(p.X - rect.Width / 2, p.Y - rect.Height - 14)
                };
                var labelSize = rect.Size;
                rect = options.Select(origin => new Rectangle(origin, labelSize)).FirstOrDefault(candidate =>
                    ClientRectangle.Contains(candidate) && !occupied.Any(r => r.IntersectsWith(candidate)));
            }
            if (rect.IsEmpty || !ClientRectangle.Contains(rect) || occupied.Any(r => r.IntersectsWith(rect))) continue;
            g.FillRectangle(label, rect);
            TextRenderer.DrawText(g, text, font, new Point(rect.X + 4, rect.Y + 1), color, flags);
            occupied.Add(rect);
            _labelHits.Add((rect, m));
            if (m.Place) names.Add(m.Name);
        }
        if (EnabledLayer(RadarLayer.Map))
            TextRenderer.DrawText(g, Atlas.TitleAt(Terrain, World(new(Width / 2, Height / 2))), title, new Point(10, 33), Color.WhiteSmoke, BackColor);
    }

    internal RadarMark? MarkAt(HuntRoutePoint point) => HitMark(Point.Round(Project(point)));

    private RadarMark? HitMark(Point location)
    {
        RadarMark? nearest = null;
        var best = int.MaxValue;
        foreach (var (center, mark) in _markers)
        {
            var dx = center.X - location.X;
            var dy = center.Y - location.Y;
            if (Math.Abs(dx) > 5 || Math.Abs(dy) > 5) continue;
            var distance = dx * dx + dy * dy;
            if (distance >= best) continue;
            nearest = mark;
            best = distance;
        }
        return nearest ?? _labelHits.FirstOrDefault(hit => hit.Hit.Contains(location)).Mark;
    }

    private void ShowDetail(Point location, HuntRoutePoint point)
    {
        var detail = "";
        if (HitMark(location) is { } m)
        {
            var distance = Player is { } player ? $" · {Wow.Core.Paths.PathRecordingBuffer.Distance(player, m.Point):F1} 码" : "";
            var source = m.Place ? "地名" : m.Observed is { } time ? $"实测 {time.LocalDateTime:g}" :
                m.Value == 0 ? "参考位置" : "移动生物 · 参考出生点";
            detail = $"{m.Role} {m.Name}  {Atlas?.MapName}\n{source}{distance}\n" +
                (m.Place ? "" : $"ID {m.Entry}  ") + $"X {m.Point.X:F2}  Y {m.Point.Y:F2}  Z {m.Point.Z:F2}";
        }
        var heights = RadarFloors.At(Scene, point);
        if (heights.Length > 1) detail += $"\n{heights.Length} 层  Z  " + string.Join(" / ", heights);
        if (_tip.GetToolTip(this) != detail.Trim()) _tip.SetToolTip(this, detail.Trim());
    }
}
