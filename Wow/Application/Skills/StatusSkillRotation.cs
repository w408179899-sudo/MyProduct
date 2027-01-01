using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

internal sealed class StatusSkillRotation(AccountSkillSettings settings, IAppLogger logger, TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan ConfirmWait = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<uint, DateTimeOffset> _retry = [];
    private readonly HashSet<uint> _reportedUnbound = [];
    private SkillGameSession? _session;
    private Pending? _pending;
    private DateTimeOffset _nextPoll;

    internal async Task<bool> TickAsync(IStatusSkillSession? game, CancellationToken token, SkillGameSession? expected = null)
    {
        if (game is null || !settings.Enabled || settings.Status.Count == 0) return false;
        var now = _clock.GetUtcNow();
        if (now < _nextPoll) return false;
        _nextPoll = now + PollInterval;
        if (_pending is { } waiting && now < waiting.Deadline)
        {
            var feedback = await game.ReadStatusFeedbackAsync(token).ConfigureAwait(false);
            if (feedback is null || expected is { } required && feedback.Session != required) return false;
            if (feedback.Session != _session || feedback.Life != HuntLife.Alive)
            {
                Reset(feedback.Session);
                if (feedback.Life != HuntLife.Alive) return false;
            }
            else
            {
                if (!feedback.Auras.Contains(waiting.Action.AuraId)) return false;
                Confirm(waiting);
                if (settings.Status.Count == 1) return false;
            }
        }
        var frame = await game.ReadStatusAsync(token).ConfigureAwait(false);
        if (frame is null || expected is { } scope && frame.Session != scope) return false;
        if (frame.Session != _session || frame.Life != HuntLife.Alive)
            Reset(frame.Session);
        if (frame.Life != HuntLife.Alive) return false;

        if (_pending is { } pending)
        {
            if (frame.Auras.Contains(pending.Action.AuraId)) Confirm(pending);
            else _pending = null;
        }

        if (frame.Casting) return false;
        foreach (var skill in settings.Status)
        {
            if (!skill.Allows(frame.InCombat) || skill.AuraId != 0 && frame.Auras.Contains(skill.AuraId)) continue;
            if (!frame.Bindings.ContainsKey(skill.SpellId))
            {
                if (_reportedUnbound.Add(skill.SpellId))
                    logger.Warn("skill.status.binding_missing", new Dictionary<string, object?>
                        { ["spellId"] = skill.SpellId, ["skillName"] = skill.Name });
                continue;
            }
            _reportedUnbound.Remove(skill.SpellId);
            if (frame.ReadyAction(skill) is not { } action || now < _retry.GetValueOrDefault(skill.SpellId) ||
                !await game.TryStatusSkillAsync(frame, skill, action, token).ConfigureAwait(false)) continue;
            var sent = _clock.GetUtcNow();
            _retry[skill.SpellId] = sent + RetryInterval;
            _pending = new(skill.SpellId, action, sent + ConfirmWait);
            logger.Info("skill.status.requested", Fields(action));
            return true;
        }
        return false;
    }

    private void Reset(SkillGameSession session)
    {
        _session = session;
        _pending = null;
        _retry.Clear();
        _reportedUnbound.Clear();
    }

    private void Confirm(Pending pending)
    {
        _retry.Remove(pending.ConfiguredId);
        _pending = null;
        logger.Info("skill.status.confirmed", Fields(pending.Action));
    }

    private static Dictionary<string, object?> Fields(StatusSkillAction action) => new()
        { ["spellId"] = action.SpellId, ["auraId"] = action.AuraId };

    private sealed record Pending(uint ConfiguredId, StatusSkillAction Action, DateTimeOffset Deadline);
}
