namespace Wow.Core.Hunting;

internal sealed partial class BattleTimeline
{
    public ThrowOpening? ThrowOpening { get; set; }
    public ThrowGapObservation? ThrowGap { get; set; }
    // Geometric inference only. An observed retreat is not proof of a game fear state.
    public RetreatObservation? Retreat { get; set; }
    public long PursuitMs { get; set; }
    public double PursuitYards { get; set; }
}

internal sealed record ThrowOpening(double InitialRange, double Range, double TravelYards, int ApproachMs,
    bool Approached, bool Walking);

// ActionIndex links the observed conditions to the choice, estimates, receipt and final cost.
internal sealed record ThrowGapObservation(uint FirstTick, uint Tick, int Frames, long WorldVersion, uint[] Prefix,
    long Health, long MaximumHealth, int Points, int Energy, double Distance, int? ActionIndex = null);

internal sealed record RetreatObservation(uint Tick, int OffsetMs, long Health, long MaximumHealth,
    double Distance, double Speed, string ThrowStatus);
