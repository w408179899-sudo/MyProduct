using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Application.Skills;

// Session-local net HP change during feedback. It is never an attributed spell hit.
internal sealed class RecentSkillLoss(TimeProvider clock)
{
    private readonly record struct Key(byte Class, uint Entry, long Maximum, string Group, int Stars = 0);
    // No rank, binding or raw player-supplied name in the training file.
    internal static string? Group(ConfiguredSkill skill)
    {
        var name = skill.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name == "技能" || name.StartsWith("技能 #",StringComparison.Ordinal) ||
            skill.SpellId is 0 or 75 or MeleeStart.Spell || HunterHawkSummon.IsSpell(skill.SpellId)) return null;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(name.ToUpperInvariant())))[..16];
    }
    private readonly Dictionary<Key, Queue<(long At, double Loss)>> _history = [];
    internal void Clear() => _history.Clear();

    internal void Learn(CombatRecord record, BattleTimeline timeline)
    {
        if (!timeline.Clean || record.ClassId == 0 || record.EntryId == 0 || record.MaxHealth <= 0 ||
            timeline.PetActive != false || timeline.PetAttacking != false || timeline.AddedEnemy ||
            timeline.Observations.Count != record.Steps.Length) return;
        foreach (var action in timeline.Observations)
        {
            var step = record.Steps[action.StepIndex];
            if (step is not { Feedback: "confirmed", Acknowledged: true, FeedbackMs: > 0 and <= 500,
                    SpellId: > 0, AfterHealth: > 0 } ||
                action.RetryCount != 0 || action.SubmittedSpellId != step.SpellId ||
                action.After is not {} after || unchecked(after.Tick - step.Tick) is 0 or > 500 ||
                step.MaxHealth != record.MaxHealth || step.Health > step.MaxHealth ||
                action.TargetHealthLossPercent is not (> 0 and < 100)) continue;
            Key key;
            if (record.ClassId != 4 && action.SkillGroup is {} group && !action.DelayedCast &&
                step.Reason is "priority" or "melee")
                key = new(record.ClassId,record.EntryId,record.MaxHealth,group);
            else if (record.ClassId == 4 && step.SpellId == step.Builder && step.AfterPoints > step.Points)
                key = new(4,record.EntryId,record.MaxHealth,"build");
            else if (record.ClassId == 4 && step.SpellId == step.Finisher && step.Points is >= 1 and <= 5 && step.AfterPoints == 0)
                key = new(4,record.EntryId,record.MaxHealth,"finish",step.Points);
            else continue;
            if (!_history.TryGetValue(key, out var window))
            {
                if (_history.Count >= 128) _history.Remove(_history.MinBy(p => p.Value.Last().At).Key);
                _history[key] = window = new();
            }
            if (window.Count == 5) window.Dequeue();
            window.Enqueue((clock.GetTimestamp(), action.TargetHealthLossPercent.Value));
        }
    }

    private double? Estimate(Key key)
    {
        if (!_history.TryGetValue(key, out var window)) return null;
        while (window.TryPeek(out var first) && clock.GetElapsedTime(first.At).TotalMinutes >= 5)
            window.Dequeue();
        if (window.Count == 0) _history.Remove(key);
        if (window.Count < 4) return null;
        Span<double> values = stackalloc double[window.Count];
        int i = 0;
        foreach (var sample in window) values[i++] = sample.Loss;
        var latest = values[^1];
        values.Sort();
        // Require four mutually consistent hits, tolerate one high outlier.
        // One sudden decrease suspends advice until the new range stabilizes.
        var low = values[0];
        if (values[3] > low * 1.4)
        {
            low = values[^4];
            if (values[^1] > low * 1.4 || latest < low * .8) return null;
        }
        return Math.Round(Math.Min(low, latest) * .9, 6);
    }

    internal double? Forecast(byte classId, uint entry, long maximum, string group) =>
        Estimate(new(classId,entry,maximum,group));

    internal LossForecast? Forecast(uint entry, RogueState state)
    {
        var build = Estimate(new(4,entry,state.MaximumHealth,"build"));
        var finish = state.Points > 0 ? Estimate(new(4,entry,state.MaximumHealth,"finish",state.Points)) : null;
        return build == null && finish == null ? null : new(build, finish);
    }
}
