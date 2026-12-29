namespace Wow.Core.Input;

internal static class InputTiming
{
    internal static TimeSpan MouseHold() => Sample(45, 5);
    internal static TimeSpan ExitMouseHold() => Sample(110, 15);
    internal static TimeSpan ExitEscapeHold() => Sample(75, 12.5);
    internal static TimeSpan DiscardDragLead() => Sample(120, 15);
    internal static TimeSpan Combat() => Sample(85, 20);
    internal static TimeSpan Care() => Sample(105, 25);
    internal static TimeSpan Tab() => Sample(90, 20);
    internal static TimeSpan Interaction() => Sample(100, 25);
    internal static TimeSpan Step() => Sample(65, 15);
    internal static TimeSpan Jump() => Sample(110, 25);
    internal static TimeSpan ModifierLead() => Sample(55, 12.5);
    internal static TimeSpan Chord() => Sample(80, 15);
    internal static TimeSpan ModifierTail() => Sample(42.5, 11.25);
    internal static TimeSpan TabInterval() => Sample(280, 60);
    internal static TimeSpan TabRetry() => Sample(400, 25);
    internal static TimeSpan SelectionVetoRetry() => Sample(900, 50);
    internal static TimeSpan MerchantSelection() => Sample(400, 25);
    internal static TimeSpan AuctionKeyGap() => Sample(120, 20);
    internal static TimeSpan AuctionWheelGap() => Sample(40, 7.5);
    internal static TimeSpan AuctionScrollSettle() => Sample(100, 15);
    internal static TimeSpan AuctionRetry() => Sample(300, 25);
    internal static TimeSpan TaxiJumpGap() => Sample(1100, 50);
    internal static TimeSpan TaxiRetry() => Sample(2150, 75);
    internal static TimeSpan TaxiSettle() => Sample(400, 50);
    internal static TimeSpan SkillSwitch() => Sample(200, 30);
    internal static TimeSpan PanelInterval() => Sample(320, 70);
    internal static TimeSpan Poll() => Sample(80, 5);
    internal static TimeSpan Retry() => Sample(175, 30);

    internal static int TextHold(int center) =>
        center <= 0 ? 0 : Draw(center, Math.Min(20, center * (20.0 / 95)));

    internal static int TextInterval(int center) =>
        center <= 0 ? 0 : Draw(2.0 * center, Math.Min(45, center * (45.0 / 95)));

    private static TimeSpan Sample(double center, double sigma) => TimeSpan.FromMilliseconds(Draw(center, sigma));

    // Box-Muller with rejection outside two standard deviations to avoid piles at the limits.
    private static int Draw(double center, double sigma)
    {
        double z;
        do
        {
            z = Math.Sqrt(-2 * Math.Log(1 - Random.Shared.NextDouble())) *
                Math.Cos(Math.Tau * Random.Shared.NextDouble());
        } while (Math.Abs(z) > 2);
        return (int)Math.Clamp(Math.Round(center + sigma * z), 1, int.MaxValue);
    }
}

// One instance per action family and session. Wait before the provider's final input check.
internal sealed class InputCadence(Func<TimeSpan> sample, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _started;
    private TimeSpan _interval;

    internal void MarkPress()
    {
        _started = _clock.GetTimestamp();
        _interval = sample();
    }

    internal TimeSpan Remaining => _interval == TimeSpan.Zero ? TimeSpan.Zero :
        TimeSpan.FromTicks(Math.Max(0, (_interval - _clock.GetElapsedTime(_started)).Ticks));

    internal Task WaitAsync(CancellationToken token) => Task.Delay(Remaining, _clock, token);
}
