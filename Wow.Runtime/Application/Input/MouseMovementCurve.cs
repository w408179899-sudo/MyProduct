using System.Drawing;

namespace Wow.Application.Input;

internal readonly record struct MouseMovementCurve(Point Origin, Point FirstControl, Point SecondControl, Point Target, int DurationMs)
{
    public static MouseMovementCurve Create(Point origin, Point target, Rectangle bounds, Size targetSize)
    {
        var dx = (double)target.X - origin.X;
        var dy = (double)target.Y - origin.Y;
        var distance = Math.Sqrt(dx * dx + dy * dy);
        var width = Math.Min(targetSize.Width, targetSize.Height);
        if (width <= 0) width = 24;
        var duration = (int)Math.Clamp(60 + 34 * Math.Log2(1 + distance / width), 90, 310);

        var normalX = -dy / distance;
        var normalY = dx / distance;
        var first = OnLine(0.12);
        var second = OnLine(0.90);
        var bend = Math.Clamp(distance * (0.045 + Random.Shared.NextDouble() * 0.025), 5, 32);
        var positive = AvailableBend(1);
        var negative = AvailableBend(-1);
        var side = Random.Shared.Next(2) == 0 ? 1 : -1;
        var room = side > 0 ? positive : negative;
        var otherRoom = side > 0 ? negative : positive;
        if (room < bend && room < otherRoom)
        {
            side = -side;
            room = otherRoom;
        }
        bend = Math.Min(bend, room) * side;
        return new MouseMovementCurve(origin, Offset(first, bend), Offset(second, bend * 0.75), target, duration);

        (double X, double Y) OnLine(double fraction) => (origin.X + dx * fraction, origin.Y + dy * fraction);
        Point Offset((double X, double Y) point, double amount) => new(
            (int)Math.Clamp(Math.Round(point.X + normalX * amount), bounds.Left, bounds.Right - 1),
            (int)Math.Clamp(Math.Round(point.Y + normalY * amount), bounds.Top, bounds.Bottom - 1));
        double AvailableBend(int direction) => Math.Min(Available(first, direction), Available(second, direction) / 0.75);
        double Available((double X, double Y) point, int direction) => Math.Min(
            Room(point.X, normalX * direction, bounds.Left, bounds.Right - 1),
            Room(point.Y, normalY * direction, bounds.Top, bounds.Bottom - 1));
    }

    public Point At(double time)
    {
        var inverse = 1 - time;
        var first = 3 * inverse * inverse * time;
        var second = 3 * inverse * time * time;
        var start = inverse * inverse * inverse;
        var end = time * time * time;
        return new Point(
            (int)Math.Round(Origin.X * start + FirstControl.X * first + SecondControl.X * second + Target.X * end),
            (int)Math.Round(Origin.Y * start + FirstControl.Y * first + SecondControl.Y * second + Target.Y * end));
    }

    private static double Room(double position, double direction, int min, int max) => direction switch
    {
        > 0 => Math.Max(0, (max - position) / direction),
        < 0 => Math.Max(0, (min - position) / direction),
        _ => double.PositiveInfinity
    };
}
