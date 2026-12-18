using System.Drawing;
using System.Numerics;
using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal sealed record CameraProjection(Vector3 Eye, Vector3 Forward, Vector3 Left, Vector3 Up, float HorizontalFov)
{
    internal static bool InMinimapArea(Point point, Rectangle bounds)
    {
        // 游戏固定为 1280×720。小地图控件组实测 256×265，含活动按钮预留区共 303×303。
        // 视口内禁点范围为 X=977～1279、Y=0～302。
        var side = (int)Math.Ceiling(Math.Min(bounds.Width, bounds.Height) * .42);
        return point.X >= bounds.Right - side && point.Y < bounds.Top + side;
    }

    internal Point? Project(HuntRoutePoint target, Rectangle bounds, MonsterSnapSettings settings)
    {
        var delta = new Vector3((float)target.X, (float)target.Y, (float)(target.Z + settings.Height)) - Eye;
        var depth = Vector3.Dot(delta, Forward);
        var fov = settings.HorizontalFov == 0 ? HorizontalFov : settings.HorizontalFov * Math.PI / 180;
        if (!(depth > 0.1f && fov is > 0.5 and < 2.5) || bounds.Width <= 0 || bounds.Height <= 0) return null;
        var factor = bounds.Width / (2 * Math.Tan(fov / 2) * depth);
        var x = Math.Round(bounds.Left + bounds.Width * .5 - Vector3.Dot(delta, Left) * factor);
        var y = Math.Round(bounds.Top + bounds.Height * .5 - Vector3.Dot(delta, Up) * factor);
        var edge = settings.EdgePixels;
        if (!(x >= bounds.Left + edge && x < bounds.Right - edge && y >= bounds.Top + edge && y < bounds.Bottom - edge))
            return null;
        var point = new Point((int)x, (int)y);
        return InMinimapArea(point, bounds) ? null : point;
    }
}
