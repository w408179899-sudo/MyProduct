using Wow.Core.Accounts;

namespace Wow.Application.Hunting;

// One instance per worker. Readers keep the same selection and sliders for a whole decision.
internal sealed record HuntBehaviorState(BehaviorProfile Profile, StartupPanels Panels, bool JumpsEnabled);

internal sealed class HuntBehavior
{
    private readonly Random _random;
    private readonly object _gate = new();
    private readonly HuntBehaviorState _startup;
    private volatile HuntBehaviorState _current;
    internal HuntBehaviorState Current => _current;

    internal HuntBehavior(Random? random = null)
    {
        _random = random ?? Random.Shared;
        _current = _startup = new(BehaviorProfile.Default, StartupPanels.Draw(_random), _random.Next(2) == 0);
    }

    // Reject the complete update before changing the running worker.
    internal bool TryApply(params (BehaviorSocket Socket, int Value)[]? sliders)
    {
        if (sliders is null) return false;
        BehaviorProfile profile;
        try { profile = new(sliders); }
        catch (ArgumentException) { return false; }
        Apply(profile);
        return true;
    }

    internal void Apply(BehaviorProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_gate)
        {
            var panels = profile.SameWeights(_startup.Profile) ? _startup.Panels
                : profile.SameWeights(_current.Profile) ? _current.Panels : Draw(profile);
            var enabled = profile[BehaviorSocket.JumpFrequency] is { } percent ? percent > 0 : _startup.JumpsEnabled;
            _current = new(profile, panels, enabled);
        }
    }

    private StartupPanels Draw(BehaviorProfile profile)
    {
        var sockets = BehaviorProfile.PanelSockets;
        Span<int> weights = stackalloc int[sockets.Length];
        for (var i = 0; i < weights.Length; i++) weights[i] = profile.Weight(sockets[i]);
        var first = Pick(weights);
        weights[first] = 0;
        var second = Pick(weights);
        if (first == weights.Length - 1) (first, second) = (second, first);
        return new((PanelKey)first, second == weights.Length - 1 ? null : (PanelKey)second);
    }

    private int Pick(ReadOnlySpan<int> weights)
    {
        var sum = 0;
        foreach (var weight in weights) sum += weight;
        var roll = _random.Next(sum);
        for (var i = 0; i < weights.Length; i++)
            if ((roll -= weights[i]) < 0) return i;
        throw new InvalidOperationException("No eligible panel");
    }
}
