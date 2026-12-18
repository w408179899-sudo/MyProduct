using Wow.Core.Accounts;

namespace Wow.Application.Hunting;

// Keep the random percentile when the user adjusts pace, not the old deadline.
internal sealed class HuntBreakTimer(long started = 0)
{
    private double _interval = Random.Shared.NextDouble();
    private double _duration;
    private long _start = started;
    private long? _lastSafe;
    private long _elapsed;
    private long? _retry;
    private BehaviorProfile _profile = BehaviorProfile.Default;
    internal HuntTempo RestTempo(BehaviorProfile profile, int pace)
    {
        // Preserve the current break across model swaps while allowing live user pace changes.
        if (!Active) _profile = profile;
        return _profile.Tempo(pace);
    }
    internal bool Active { get; private set; }

    internal void Schedule(long now, bool retry = false)
    {
        Active = false;
        _start = now;
        _retry = retry ? now + 180000 : null;
        _interval = Random.Shared.NextDouble();
        _elapsed = 0;
        Pause();
    }

    internal bool BeginIfDue(long now, HuntTempo tempo)
    {
        if (Active) return true;
        if (_retry is { } retry ? now < retry :
            now - _start < 60000 * (tempo.BreakMin + _interval * (tempo.BreakMax - tempo.BreakMin))) return false;
        _duration = Random.Shared.NextDouble();
        Active = true;
        return true;
    }

    internal void Pause() => _lastSafe = null;

    internal bool Wait(long now, HuntTempo tempo)
    {
        if (_lastSafe is { } prior && now - prior is > 0 and <= 2000) _elapsed += now - prior;
        _lastSafe = now;
        return _elapsed >= 1000 * (tempo.RestMin + _duration * (tempo.RestMax - tempo.RestMin));
    }
}
