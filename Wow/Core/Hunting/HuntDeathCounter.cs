using Wow.Core.Accounts;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal sealed record DeathWindow(Guid Player, DateTimeOffset LastDeath, bool Stopped,
    DateTimeOffset[]? History = null, DeathStopSettings? Rule = null);

internal sealed class HuntDeathCounter(TimeProvider? clock = null, DeathWindow? previous = null)
{
    internal DeathStopSettings Rule { get; set; } = new();
    private DeathWindow? _window = previous;
    internal bool Stopped => _window?.Stopped == true;
    internal Action<DeathWindow>? Changed { get; init; }
    private (uint Process, ulong Module, Guid Character)? _actor;
    private bool _wasAlive;
    private long _count;

    internal long Count => Interlocked.Read(ref _count);

    // Snapshot publication serializes observations. Status reads can run concurrently.
    internal void Observe(SkillGameSession session, HuntLife life)
    {
        var actor = (session.ProcessId, session.Module, session.Player);
        if (_actor != actor)
        {
            _actor = actor;
            _wasAlive = false;
        }

        var alive = life == HuntLife.Alive;
        var died = _wasAlive && !alive;
        _wasAlive = alive;
        if (!died) return;

        Interlocked.Increment(ref _count);
        if (Stopped) return;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var rule = Rule;
        // Older workflow files only stored LastDeath. Keep enough history for live threshold edits.
        DateTimeOffset[] prior = _window is { } last && last.Player == session.Player && last.Rule?.Enabled != false
            ? last.History ?? [last.LastDeath] : [];
        var history = rule.Enabled
            ? prior.Where(at => at <= now && now - at <= TimeSpan.FromMinutes(DeathStopSettings.MaxMinutes))
                .Append(now).TakeLast(DeathStopSettings.MaxCount).ToArray()
            : [];
        var stop = history.Length >= rule.Count && now - history[^rule.Count] <= TimeSpan.FromMinutes(rule.Minutes);
        _window = new(session.Player, now, stop, history, rule);
        Changed?.Invoke(_window);
    }
}
