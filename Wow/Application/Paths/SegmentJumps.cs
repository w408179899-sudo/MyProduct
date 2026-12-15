using Wow.Application.Hunting;

namespace Wow.Application.Paths;

// One plan per actual waypoint. A late plan cannot trigger a jump near a turn.
internal sealed class SegmentJumps(double length, Task<ActionPlan> decision)
{
    private double _next;
    private int _count;

    internal bool Take(double remaining, TimeSpan sinceJump)
    {
        if (length < 32 || !double.IsFinite(remaining) || remaining < 16 || !decision.IsCompletedSuccessfully)
            return false;
        var plan = decision.Result;
        var traveled = length - remaining;
        if (plan.Action != OptionalAction.Jump || _count >= Math.Min(plan.Count, 12) ||
            traveled < Math.Max(10, plan.FirstYard) || traveled < _next ||
            sinceJump.TotalMilliseconds < (_count == 0 ? 1100 : Math.Max(1100, plan.IntervalMs))) return false;
        _next = traveled + Math.Max(7, plan.Spacing);
        _count++;
        return true;
    }
}
