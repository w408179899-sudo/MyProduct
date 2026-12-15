namespace Wow.Core.Accounts;

internal sealed record HuntRhythm
{
    internal const int DefaultPace = 80;
    public int Pace { get; init; } = DefaultPace;

    internal HuntRhythm Normalize() => this with { Pace = Math.Clamp(Pace, 0, 100) };
}

internal readonly record struct HuntTempo(int BreakMin, int BreakMax, int RestMin, int RestMax,
    int PanelMin, int PanelMax, int BagPercent, int JumpPercent)
{
    private static readonly HuntTempo[] Steps =
    [
        new(10, 25, 120, 300, 30, 120, 30, 65),
        new(15, 40, 90, 240, 60, 180, 20, 50),
        new(25, 60, 60, 180, 90, 300, 12, 38),
        new(45, 90, 30, 120, 180, 420, 8, 25),
        new(80, 150, 15, 60, 300, 600, 3, 10)
    ];

    internal static HuntTempo At(int pace)
    {
        pace = Math.Clamp(pace, 0, 100);
        var index = Math.Min(3, pace / 25);
        var a = Steps[index];
        var b = Steps[index + 1];
        int Mix(int from, int to) => (int)Math.Round(from + (to - from) * (pace - index * 25) / 25d);
        return new(Mix(a.BreakMin, b.BreakMin), Mix(a.BreakMax, b.BreakMax), Mix(a.RestMin, b.RestMin),
            Mix(a.RestMax, b.RestMax), Mix(a.PanelMin, b.PanelMin), Mix(a.PanelMax, b.PanelMax),
            Mix(a.BagPercent, b.BagPercent), Mix(a.JumpPercent, b.JumpPercent));
    }
}
