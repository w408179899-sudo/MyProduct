namespace Wow.Core.Accounts;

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
        Tempo = HuntTempo.From(this);
        Combat = CombatPreferences.From(this);
        // Keep the existing two distinct startup choices, at least one of which is a shortcut.
        var choices = 0;
        foreach (var socket in PanelSockets)
            if (Weight(socket) > 0) choices++;
        if (choices < 2)
            throw new ArgumentException("At least two panel weights must be positive", nameof(sliders));
    }

    internal int? this[BehaviorSocket socket] => _values.TryGetValue(socket, out var value) ? value : null;

    internal static ReadOnlySpan<BehaviorSocket> PanelSockets => BehaviorCatalog.PanelSockets;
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

    internal HuntTempo Tempo { get; }
    internal CombatPreferences Combat { get; }
}
