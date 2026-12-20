namespace Wow.Core.Input;

// Percentages are stored as integers. Tick, BendRatio and RareRatio use tenths.
// Distance and gains use hundredths. Each move captures one immutable profile.
internal sealed record MouseMotionSettings
{
    internal static MouseMotionSettings Default { get; } = new();
    public int Mean { get; init; } = 100;
    public int Spread { get; init; } = 20;
    public int MinSpeed { get; init; } = 50;
    public int MaxSpeed { get; init; } = 150;
    public int BaseMs { get; init; } = 150;
    public int Distance { get; init; } = 30;
    public int MinMs { get; init; } = 110;
    public int MaxMs { get; init; } = 580;
    internal const int MaximumBudgetMs = 10_000;
    public int BudgetMs { get; init; } = MaximumBudgetMs;
    public int Retries { get; init; } = 1;
    public int MinBend { get; init; } = 2;
    public int MaxBend { get; init; } = 6;
    public int BendRatio { get; init; } = 18;
    public int RareChance { get; init; } = 3;
    public int RareBend { get; init; } = 30;
    public int RareRatio { get; init; } = 60;
    public int EaseIn { get; init; } = 100;
    public int EaseOut { get; init; } = 100;
    public int Tolerance { get; init; } = 3;
    public int StableMs { get; init; } = 28;
    public int SettleMs { get; init; } = 30;
    public int RetryMs { get; init; } = 32;
    public int IntervalMs { get; init; } = 16;
    public int Strength { get; init; } = 46;
    public int CorrectionCap { get; init; } = 4;
    public int GapThreshold { get; init; } = 12;
    public int GapPercent { get; init; } = 90;
    public int Tick { get; init; } = 15;
    public int Step { get; init; } = 8;
    public int FeedbackMs { get; init; } = 24;
    public int AuctionMs { get; init; } = 60;
    public int WaitMs { get; init; } = 600;
    public int LagMs { get; init; } = 14;
    public int Gain { get; init; } = 116;
    public int AuctionGain { get; init; } = 100;

    internal MouseMotionSettings Normalize()
    {
        var bounded = this with
        {
            Mean = Math.Clamp(Mean, 50, 200),
            Spread = Math.Clamp(Spread, 0, 60),
            MinSpeed = Math.Clamp(MinSpeed, 20, 100),
            MaxSpeed = Math.Clamp(MaxSpeed, 100, 300),
            BaseMs = Math.Clamp(BaseMs, 50, 400),
            Distance = Math.Clamp(Distance, 0, 80),
            MinMs = Math.Clamp(MinMs, 50, 300),
            MaxMs = Math.Clamp(MaxMs, 300, 800),
            BudgetMs = Math.Clamp(BudgetMs, 400, MaximumBudgetMs),
            Retries = Math.Clamp(Retries, 0, 3),
            MinBend = Math.Clamp(MinBend, 0, 10),
            MaxBend = Math.Clamp(MaxBend, 0, 30),
            BendRatio = Math.Clamp(BendRatio, 0, 100),
            RareChance = Math.Clamp(RareChance, 0, 30),
            RareBend = Math.Clamp(RareBend, 0, 100),
            RareRatio = Math.Clamp(RareRatio, 0, 200),
            EaseIn = Math.Clamp(EaseIn, 0, 100),
            EaseOut = Math.Clamp(EaseOut, 0, 100),
            Tolerance = Math.Clamp(Tolerance, 1, 3),
            StableMs = Math.Clamp(StableMs, 15, 100),
            SettleMs = Math.Clamp(SettleMs, 10, 100),
            RetryMs = Math.Clamp(RetryMs, 10, 100),
            IntervalMs = Math.Clamp(IntervalMs, 8, 60),
            Strength = Math.Clamp(Strength, 10, 100),
            CorrectionCap = Math.Clamp(CorrectionCap, 1, 10),
            GapThreshold = Math.Clamp(GapThreshold, 5, 50),
            GapPercent = Math.Clamp(GapPercent, 50, 100),
            Tick = Math.Clamp(Tick, 10, 50),
            Step = Math.Clamp(Step, 2, 16),
            FeedbackMs = Math.Clamp(FeedbackMs, 10, 100),
            AuctionMs = Math.Clamp(AuctionMs, 20, 150),
            WaitMs = Math.Clamp(WaitMs, 100, 800),
            LagMs = Math.Clamp(LagMs, 0, 50),
            Gain = Math.Clamp(Gain, 50, 200),
            AuctionGain = Math.Clamp(AuctionGain, 50, 200),
        };
        return bounded with
        {
            MinSpeed = Math.Min(bounded.MinSpeed, bounded.Mean),
            MaxSpeed = Math.Max(bounded.MaxSpeed, bounded.Mean),
            MinBend = Math.Min(bounded.MinBend, bounded.MaxBend),
            MaxMs = Math.Min(bounded.MaxMs, bounded.BudgetMs - 100)
        };
    }
}

internal interface IMouseMotionSource
{
    MouseMotionSettings Motion { get; }
}
