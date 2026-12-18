namespace Wow.Core.Accounts;

internal sealed record HuntRhythm
{
    public bool DynamicBehavior { get; init; }
}

internal readonly record struct HuntTempo(int BreakMin, int BreakMax, int RestMin, int RestMax,
    int PanelMin, int PanelMax, int BagPercent, int JumpPercent)
{
    // Each socket owns its five anchors. Missing values preserve the former 80% pace.
    private readonly record struct Curve(int Low, int Quarter, int Middle, int ThreeQuarters, int High)
    {
        internal int At(int value)
        {
            var (from, to) = (value / 25) switch
            {
                0 => (Low, Quarter),
                1 => (Quarter, Middle),
                2 => (Middle, ThreeQuarters),
                _ => (ThreeQuarters, High)
            };
            return value == 100 ? High : (int)Math.Round(from + (to - from) * (value % 25) / 25d);
        }
    }

    private static readonly Curve BreakLower = new(80, 45, 25, 15, 10);
    private static readonly Curve BreakUpper = new(150, 90, 60, 40, 25);
    private static readonly Curve RestLower = new(15, 30, 60, 90, 120);
    private static readonly Curve RestUpper = new(60, 120, 180, 240, 300);
    private static readonly Curve PanelLower = new(300, 180, 90, 60, 30);
    private static readonly Curve PanelUpper = new(600, 420, 300, 180, 120);
    private static readonly Curve Bags = new(3, 8, 12, 20, 30);
    private static readonly Curve Jump = new(10, 25, 38, 50, 65);

    internal static HuntTempo From(BehaviorProfile profile)
    {
        const int fallback = 20;
        var frequency = profile[BehaviorSocket.RestFrequency] ?? fallback;
        var duration = profile[BehaviorSocket.RestDuration] ?? fallback;
        var panels = profile[BehaviorSocket.PanelFrequency] ?? fallback;
        return new(BreakLower.At(frequency), BreakUpper.At(frequency),
            RestLower.At(duration), RestUpper.At(duration),
            PanelLower.At(panels), PanelUpper.At(panels),
            Bags.At(profile[BehaviorSocket.AfterLootFrequency] ?? fallback),
            Jump.At(profile[BehaviorSocket.JumpFrequency] ?? fallback));
    }
}
