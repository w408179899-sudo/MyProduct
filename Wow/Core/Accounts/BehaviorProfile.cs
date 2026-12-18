namespace Wow.Core.Accounts;

// Stable ids. An absent slider inherits the existing setting, including its random distribution.
internal enum BehaviorSocket
{
    JumpFrequency = 1, RepeatJump = 2, JumpCount = 3, FirstJumpDistance = 4,
    JumpSpacing = 5, JumpInterval = 6, PanelFrequency = 7, PanelDuration = 8,
    PanelM = 9, PanelL = 10, PanelP = 11, PanelO = 12, PanelU = 13, PanelC = 14,
    PanelJ = 15, PanelK = 16, BagPreference = 17, AfterLootFrequency = 18,
    BagDuration = 19, BagCooldown = 20, RestFrequency = 21, RestDuration = 22,
    MousePreference = 23
}

internal sealed class BehaviorProfile
{
    internal static BehaviorProfile Default { get; } = new();
    private readonly Dictionary<BehaviorSocket, int> _values = new();

    internal BehaviorProfile(params (BehaviorSocket Socket, int Value)[] sliders)
    {
        foreach (var (socket, value) in sliders)
        {
            if (!Enum.IsDefined(socket) || value is < 0 or > 100)
                throw new ArgumentOutOfRangeException(nameof(sliders), $"{socket} = {value}");
            if (!_values.TryAdd(socket, value))
                throw new ArgumentException($"Duplicate slider {socket}", nameof(sliders));
        }
        // Keep the existing two distinct startup choices, at least one of which is a shortcut.
        var choices = 0;
        foreach (var socket in PanelSockets)
            if (Weight(socket) > 0) choices++;
        if (choices < 2)
            throw new ArgumentException("At least two panel weights must be positive", nameof(sliders));
    }

    internal int? this[BehaviorSocket socket] => _values.TryGetValue(socket, out var value) ? value : null;

    internal static ReadOnlySpan<BehaviorSocket> PanelSockets =>
        [BehaviorSocket.PanelM, BehaviorSocket.PanelL, BehaviorSocket.PanelP, BehaviorSocket.PanelO,
         BehaviorSocket.PanelU, BehaviorSocket.PanelC, BehaviorSocket.PanelJ, BehaviorSocket.PanelK,
         BehaviorSocket.BagPreference];
    internal int Weight(BehaviorSocket socket) => this[socket] ?? 50;

    internal bool SameWeights(BehaviorProfile other)
    {
        foreach (var socket in PanelSockets)
            if (Weight(socket) != other.Weight(socket)) return false;
        return true;
    }

    // Keep a quarter of the original variation within the existing bounds.
    internal int Sample(BehaviorSocket socket, Random random, int min, int max)
    {
        var roll = random.Next(min, max + 1);
        return this[socket] is { } value
            ? min + (int)Math.Round((max - min) * value * .0075 + (roll - min) * .25)
            : roll;
    }

    internal int BagCooldownMs => 45000 + (this[BehaviorSocket.BagCooldown] ?? 0) * 300;
    internal const int MaxPanelMs = 10000;

    // Slide a quarter-width window inside the user's limits. Higher frequency means less waiting.
    private (int Min, int Max) Window(BehaviorSocket socket, int min, int max, bool frequency)
    {
        if (this[socket] is not { } value) return (min, max);
        var width = (max - min + 3) / 4;
        var start = min + (max - min - width) * (frequency ? 100 - value : value) / 100;
        return (start, start + width);
    }

    internal HuntTempo Tempo(int pace)
    {
        var tempo = HuntTempo.At(pace);
        var panel = Window(BehaviorSocket.PanelFrequency, tempo.PanelMin, tempo.PanelMax, frequency: true);
        var interval = Window(BehaviorSocket.RestFrequency, tempo.BreakMin, tempo.BreakMax, frequency: true);
        var duration = Window(BehaviorSocket.RestDuration, tempo.RestMin, tempo.RestMax, frequency: false);
        return new(interval.Min, interval.Max, duration.Min, duration.Max, panel.Min, panel.Max,
            (tempo.BagPercent * (this[BehaviorSocket.AfterLootFrequency] ?? 100) + 50) / 100,
            (tempo.JumpPercent * (this[BehaviorSocket.JumpFrequency] ?? 100) + 50) / 100);
    }
}
