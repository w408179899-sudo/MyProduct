using Wow.Core.Input;

namespace Wow.Application.Input;

internal static class NaturalMotion
{
    internal const int TickMs = 4;
    internal const int AxisLimit = 8;

    internal static double PointBend(double distance, Random random, MouseMotionSettings? settings = null)
    {
        var s = settings ?? MouseMotionSettings.Default;
        return random.Next(100) < s.RareChance ? Math.Min(s.RareBend, distance * s.RareRatio / 1000)
            : Math.Min(s.MinBend + random.NextDouble() * (s.MaxBend - s.MinBend), distance * s.BendRatio / 1000);
    }

    internal static double PointDurationMs(double distance, Random random, MouseMotionSettings? settings = null)
    {
        var s = settings ?? MouseMotionSettings.Default;
        return Math.Clamp((s.BaseMs + distance * s.Distance / 100) / SampleSpeed(random, s), s.MinMs, s.MaxMs);
    }

    internal static double SampleSpeed(Random random, MouseMotionSettings s)
    {
        if (s.Spread == 0 || s.MinSpeed == s.MaxSpeed) return s.Mean / 100d;
        while (true)
        {
            var speed = SampleNormal(random, s.Mean, s.Spread);
            if (speed >= s.MinSpeed && speed <= s.MaxSpeed) return speed / 100;
        }
    }

    internal static double SampleNormal(Random random, double mean, double standardDeviation)
    {
        var z = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(Math.Tau * random.NextDouble());
        return mean + standardDeviation * z;
    }

    // Minimum-jerk progress, with zero speed and acceleration at both ends.
    internal static double Progress(double fraction)
    {
        var u = Math.Clamp(fraction, 0, 1);
        return u * u * u * (10 - 15 * u + 6 * u * u);
    }

    // Peak derivative is 1.875. Round cumulative positions, never individual deltas.
    internal static int Ticks(int distance, int limit) => (int)Math.Ceiling(1.875 * distance / limit);

    internal static IEnumerable<int> MovingSteps(int distance, int limit)
    {
        var ticks = Ticks(distance, limit);
        var previous = 0;
        for (var i = 1; i <= ticks; i++)
        {
            var position = (int)Math.Round(distance * Progress((double)i / ticks), MidpointRounding.AwayFromZero);
            if (position > previous) yield return position - previous;
            previous = position;
        }
    }
}
