using System.Drawing;
using System.Numerics;
using Wow.Core.Accounts;

namespace Wow.Core.Paths;

internal sealed record CameraProjection(Vector3 Eye, Vector3 Forward, Vector3 Left, Vector3 Up, float HorizontalFov)
{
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
        return x >= bounds.Left + edge && x < bounds.Right - edge && y >= bounds.Top + edge && y < bounds.Bottom - edge
            ? new Point((int)x, (int)y) : null;
    }
}
