using Wow.Application.Paths;
using Wow.Core.Hunting;
using Wow.Core.Accounts;

namespace Wow.Application.Hunting;

internal enum HuntOpportunity { Segment, PanelCheck, LootFinished }
internal enum OptionalAction { Skip, Jump, Panel, Bags }

// Bags use the loot trigger, never the timed shortcut trigger. At least one shortcut is always drawn.
internal readonly record struct StartupPanels(PanelKey First, PanelKey? Second)
{
    private static readonly PanelKey[] Keys = Enum.GetValues<PanelKey>();
    internal bool IncludesBags => Second is null;
    internal bool Allows(PanelKey key) => key == First || key == Second;
    internal PanelKey Choose(Random random) => Second is { } other && random.Next(2) == 1 ? other : First;

    internal static StartupPanels Draw(Random random)
    {
        // Last index represents bags. Skip the first draw when sampling the remaining items.
        var first = random.Next(Keys.Length + 1);
        var second = random.Next(Keys.Length);
        if (second >= first) second++;
        if (first == Keys.Length) (first, second) = (second, first);
        return new(Keys[first], second == Keys.Length ? null : Keys[second]);
    }
}

// A policy receives gameplay facts and the startup selection, never session handles or input devices.
internal readonly record struct ActionContext(HuntOpportunity Opportunity, double Length = 0,
    bool Defending = false, bool OnTaxi = false, StartupPanels Panels = default,
    BehaviorProfile? Profile = null);
internal readonly record struct ActionPlan(OptionalAction Action, long DurationMs = 0,
    int Count = 0, int FirstYard = 0, int Spacing = 0, int IntervalMs = 0, PanelKey Panel = PanelKey.M);

internal interface IHuntActionPolicy
{
    ValueTask<ActionPlan> DecideAsync(ActionContext context, CancellationToken token);
}

internal sealed class RandomHuntPolicy(Random random) : IHuntActionPolicy
{
    public ValueTask<ActionPlan> DecideAsync(ActionContext context, CancellationToken token)
    {
        var profile = context.Profile ?? BehaviorProfile.Default;
        var tempo = profile.Tempo;
        ActionPlan plan = context.Opportunity switch
        {
            HuntOpportunity.Segment when random.Next(100) < tempo.JumpPercent => Jumps(profile),
            HuntOpportunity.PanelCheck => new(OptionalAction.Panel, PanelDuration(profile),
                Panel: context.Panels.Choose(random)),
            HuntOpportunity.LootFinished when context.Panels.IncludesBags && random.Next(100) < tempo.BagPercent =>
                new(OptionalAction.Bags, profile.Sample(BehaviorSocket.BagDuration, random, 900, 2400)),
            _ => default
        };
        return ValueTask.FromResult(plan);
    }

    private long PanelDuration(BehaviorProfile profile)
    {
        var scale = profile[BehaviorSocket.PanelDuration] is { } duration ? 1200 + duration * 80 : 5200;
        return Math.Min(BehaviorProfile.MaxPanelMs, 1200 + (long)(-Math.Log(1 - random.NextDouble()) * scale));
    }

    private ActionPlan Jumps(BehaviorProfile profile)
    {
        var repeat = profile[BehaviorSocket.RepeatJump] is { } percent ? random.Next(100) < percent : random.Next(3) == 0;
        return new(OptionalAction.Jump, Count: profile.Sample(BehaviorSocket.JumpCount, random, 1, 5),
            FirstYard: profile.Sample(BehaviorSocket.FirstJumpDistance, random, 10, 16),
            Spacing: repeat ? 7 : profile.Sample(BehaviorSocket.JumpSpacing, random, 18, 45),
            IntervalMs: repeat ? 1100 : profile.Sample(BehaviorSocket.JumpInterval, random, 2000, 5000));
    }
}

internal sealed class HuntActionEngine(IHuntActionPolicy policy, TimeProvider? clock = null, Random? selectionRandom = null,
    Func<HuntRhythm>? readRhythm = null, HuntBehavior? behavior = null, HuntModelRuntime? model = null)
{
    internal HuntBehavior Behavior { get; } = behavior ?? new(selectionRandom);
    internal void UpdateModel() => model?.Tick(Behavior, Rhythm.DynamicBehavior, Environment.TickCount64);
    internal CombatPreferences CombatStyle(Guid player, Guid target)
    {
        var style = Behavior.Current.Profile.Combat;
        return model is null ? style : style.ForEncounter(player, target);
    }
    internal int MousePreference(int configured)
    {
        if (Behavior.Current.Profile[BehaviorSocket.MousePreference] is not { } value) return configured;
        if (model is null) return value;
        if (configured is 0 or 100) return configured;
        return Math.Clamp(configured + (int)Math.Round((value - 50) / 5d), 1, 99);
    }
    internal StartupPanels Panels => Behavior.Current.Panels;
    internal bool JumpsEnabled => Behavior.Current.JumpsEnabled;
    private long _panelStart = Now(clock);
    private double _panelRoll = Random.Shared.NextDouble();
    private long _nextBag;
    private long _nextRead = long.MinValue;
    private HuntRhythm _rhythm = new();
    internal HuntBreakTimer Breaks { get; } = new(Now(clock));
    internal bool BreakActive => Breaks.Active;
    internal long NowMs => Now(clock);
    private static long Now(TimeProvider? timer) => (timer ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();
    internal HuntRhythm Rhythm
    {
        get
        {
            if (readRhythm is not null && NowMs >= _nextRead)
            {
                _nextRead = NowMs + 1000;
                _rhythm = readRhythm();
            }
            return _rhythm;
        }
    }

    internal SegmentJumps? StartSegment(double length, CancellationToken token)
    {
        var state = Behavior.Current;
        return state.JumpsEnabled && !BreakActive && double.IsFinite(length) && length >= 32
            ? new(length, DecideAsync(new(HuntOpportunity.Segment, length, Panels: state.Panels,
                Profile: state.Profile), token)) : null;
    }

    internal async Task<ActionPlan> PanelAsync(HuntWorld frame, HuntOpportunity opportunity, CancellationToken token)
    {
        if (frame.Life != HuntLife.Alive || frame.PlayerCastingOrChanneling ||
            frame.Target is { Defending: true, Health: > 0 }) return default;
        var state = Behavior.Current;
        var now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();
        var bags = opportunity == HuntOpportunity.LootFinished;
        if (bags && (!state.Panels.IncludesBags || now < _nextBag)) return default;
        if (!bags)
        {
            var tempo = state.Profile.Tempo;
            if (opportunity != HuntOpportunity.PanelCheck ||
                now - _panelStart < (tempo.PanelMin + _panelRoll * (tempo.PanelMax - tempo.PanelMin)) * 1000) return default;
            _panelStart = now;
            _panelRoll = Random.Shared.NextDouble();
        }
        var plan = await DecideAsync(new(opportunity, Defending: frame.Target.Defending, OnTaxi: frame.OnTaxi == true,
            Panels: state.Panels, Profile: state.Profile),
            token).ConfigureAwait(false);
        if (plan.Action != (bags ? OptionalAction.Bags : OptionalAction.Panel) ||
            !bags && !state.Panels.Allows(plan.Panel) || plan.DurationMs < 500 || plan.DurationMs > long.MaxValue - Environment.TickCount64 - 60000 ||
            bags && plan.DurationMs > 4000) return default;
        if (bags) _nextBag = now + state.Profile.BagCooldownMs;
        return plan with { DurationMs = Math.Min(plan.DurationMs, bags ? 2400 : BehaviorProfile.MaxPanelMs) };
    }

    private async Task<ActionPlan> DecideAsync(ActionContext context, CancellationToken token)
    {
        if (policy is RandomHuntPolicy) return await policy.DecideAsync(context, token).ConfigureAwait(false);
        // External inference is optional. Ignore late results, even if the adapter ignores cancellation.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(250);
        var ct = budget.Token;
        try
        {
            return await Task.Run(async () => await policy.DecideAsync(context, ct).ConfigureAwait(false), ct)
                .WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return default; }
    }
}
