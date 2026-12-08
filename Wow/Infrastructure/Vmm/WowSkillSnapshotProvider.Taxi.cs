using Wow.Core.Hunting;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<TaxiInteraction> TaxiTarget = new("maintenance.taxi_target",
        (source, scope, _, token) => ((IWowTaxiObservationSource)source).ObserveTaxiInteraction(scope, token));
    private static readonly Channel<TaxiWindow> TaxiMap = new("maintenance.taxi_map",
        (source, scope, _, token) => ((IWowTaxiObservationSource)source).ObserveTaxiWindow(scope, token));

    internal async Task<TaxiInteraction?> ReadCurrentTaxiTargetAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return CaptureComplete(TaxiTarget, token); }
        finally { _gate.Release(); }
    }

    internal async Task<TaxiWindow?> ReadCurrentTaxiWindowAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return CaptureComplete(TaxiMap, token); }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryTaxiInputAsync(HuntWorld expected, Func<TaxiInteraction, TaxiWindow, bool> verify,
        Func<TaxiInteraction, CancellationToken, Task> dispatch, CancellationToken token, ulong? fare = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var target = CaptureComplete(TaxiTarget, token);
            if (target is not { Alive: true, OnTaxi: false } || target.Session != expected.Session) return false;
            if (fare is { } cost && (CaptureComplete(Wallet, token) is not { } wallet ||
                wallet.Session != expected.Session || wallet.Copper < cost)) return false;
            var window = CaptureComplete(TaxiMap, token);
            if (window is not { Blocked: false } || window.Session != expected.Session || !verify(target, window)) return false;
            token.ThrowIfCancellationRequested();
            await dispatch(target, token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }
}
