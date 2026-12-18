using BehaviorEngine;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;

namespace Wow.Application.Hunting;

// Driven by the worker on decision boundaries. No callback or timer owns input.
internal sealed class HuntModelRuntime(IAppLogger logger, long? seed = null, Action<WorkerBehavior?>? report = null) : IDisposable
{
    private static readonly IReadOnlyList<BehaviorDefinition> Definitions = BehaviorCatalog.All;
    private EngineSession? _session;
    private long _last;
    private bool _failed;
    private bool _disposed;
    private WorkerBehavior? _published;
    internal long Revision => _published?.Revision ?? 0;
    internal void SetAttached(bool attached) => report?.Invoke(attached && !_disposed ? _published : null);

    // Keep DLL-backed types behind the guarded call so disabled workers need no engine assembly.
    private sealed class EngineSession(long? seed) : IDisposable
    {
        private static readonly Lazy<ProfilePlan> Plan = new(CreatePlan);
        private readonly Session _session = Plan.Value.Start(seed);

        private static ProfilePlan CreatePlan()
        {
            var parameters = Definitions.Select(d => new Parameter(d.Key,
                Step: 8, Deviation: 18, Inertia: .65, Recovery: .25,
                Distribution: Distribution.Normal,
                Lifetime: d.IsPanelWeight ? Lifetime.Session : Lifetime.Periodic,
                GenerateMin: d.IsPanelWeight ? 1 : 0)).ToList();
            var linked = Definitions.Where(d => d.Trait != null).ToArray();
            foreach (var trait in linked.Select(d => d.Trait!).Distinct(StringComparer.Ordinal))
                parameters.Add(new(trait, IsTrait: true, Lifetime: Lifetime.Session));
            return new ProfilePlan(parameters, linked.Select(d => new Link(d.Trait!, d.Key, d.Weight)),
                validate: candidate => candidate.Values.Count == Definitions.Count &&
                    Definitions.Count(d => d.IsPanelWeight && candidate[d.Key] >= .5) >= 2);
        }

        internal bool Advance(long elapsed)
        {
            var previous = _session.Current.Revision;
            if (!_session.Advance(TimeSpan.FromMilliseconds(elapsed)))
                throw new InvalidOperationException(_session.Error);
            return _session.Current.Revision != previous;
        }

        internal (long Revision, long Seed, TimeSpan Remaining, (BehaviorSocket, int)[] Values) Read()
        {
            var snapshot = _session.Current;
            var values = Definitions.Select(d => (d.Socket,
                (int)Math.Round(snapshot[d.Key], MidpointRounding.AwayFromZero))).ToArray();
            return (snapshot.Revision, snapshot.Seed, snapshot.Remaining, values);
        }

        public void Dispose() => _session.Dispose();
    }

    internal void Tick(HuntBehavior target, bool enabled, long now)
    {
        if (_disposed) return;
        if (!enabled)
        {
            if (_session is null && !_failed) return;
            _session?.Dispose();
            _session = null;
            _failed = false;
            target.Apply(BehaviorProfile.Default);
            _published = null;
            report?.Invoke(null);
            logger.Info("hunt.model.disabled");
            return;
        }
        if (_failed) return;
        try
        {
            if (_session is null)
            {
                _session = new EngineSession(seed);
                _last = now;
            }
            else
            {
                var elapsed = now - _last;
                if (elapsed < 1000) return;
                _last = now;
                if (!_session.Advance(elapsed)) return;
            }
            var snapshot = _session.Read();
            if (!target.TryApply(snapshot.Values)) throw new InvalidOperationException("Invalid behavior profile");
            var state = target.Current;
            var applied = DateTimeOffset.UtcNow;
            _published = new(snapshot.Revision, applied, applied + snapshot.Remaining,
                Definitions.ToDictionary(d => (int)d.Socket, d => state.Profile[d.Socket]!.Value),
                state.Panels.First.ToString(), state.Panels.Second?.ToString() ?? "Bags");
            report?.Invoke(_published);
            logger.Info("hunt.model.applied", new Dictionary<string, object?>
            {
                ["revision"] = snapshot.Revision, ["seed"] = snapshot.Seed,
                ["nextSeconds"] = (int)snapshot.Remaining.TotalSeconds,
                ["first"] = target.Current.Panels.First.ToString(),
                ["second"] = target.Current.Panels.Second?.ToString() ?? "Bags"
            });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _failed = true;
            if (_published is null) target.Apply(BehaviorProfile.Default);
            _published = _published is null ? new(0, default, default, new Dictionary<int, int>(), "", "", true)
                : _published with { Suspended = true };
            report?.Invoke(_published);
            logger.Warn("hunt.model.suspended", new Dictionary<string, object?> { ["error"] = error.Message });
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _published = null;
        report?.Invoke(null);
        _session?.Dispose();
    }
}
