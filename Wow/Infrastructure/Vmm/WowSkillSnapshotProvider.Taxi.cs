using Wow.Core.Hunting;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly TimeSpan TaxiPurchaseReadTimeout = TimeSpan.FromMilliseconds(650);
    private static readonly Channel<TaxiInteraction> TaxiTarget = new("maintenance.taxi_target",
        (source, scope, _, token) => ((IWowTaxiObservationSource)source).ObserveTaxiInteraction(scope, token));
    private static readonly Channel<TaxiWindow> TaxiMap = new("maintenance.taxi_map",
        (source, scope, _, token) => ((IWowTaxiObservationSource)source).ObserveTaxiWindow(scope, token));

    internal async Task<TaxiInteraction?> ReadCurrentTaxiTargetAsync(CancellationToken token) =>
        await ReadForHuntAsync(TaxiTarget, token).ConfigureAwait(false);

    internal Task<TaxiWindow> ReadTaxiWindowAsync(CancellationToken token) =>
        ReadAsync(TaxiMap, token);

    internal async Task<bool> TryTaxiInputAsync(HuntWorld expected, Func<TaxiInteraction, TaxiWindow, bool> verify,
        Func<TaxiInteraction, CancellationToken, Task> dispatch, CancellationToken token, ulong? fare = null)
    {
        if (fare is null) return await TryOnceAsync(token).ConfigureAwait(false) == true;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TaxiPurchaseReadTimeout);
        try
        {
            while (true)
            {
                if (await TryOnceAsync(deadline.Token).ConfigureAwait(false) is { } result) return result;
                await Task.Delay(TaxiMap.RetryDelayMs, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return false;
        }

        async Task<bool?> TryOnceAsync(CancellationToken readToken)
        {
            await _gate.WaitAsync(readToken).ConfigureAwait(false);
            try
            {
                var target = CaptureComplete(TaxiTarget, readToken);
                if (target is null) return null;
                if (target is not { Alive: true, OnTaxi: false } || target.Session != expected.Session) return false;
                var wallet = fare.HasValue ? CaptureComplete(Wallet, readToken) : null;
                if (fare is { } cost && wallet is not null && (wallet.Session != expected.Session || wallet.Copper < cost))
                    return false;
                var window = CaptureComplete(TaxiMap, readToken);
                if (window is null) return null;
                if (window.Blocked || window.Session != expected.Session || !verify(target, window)) return false;
                if (fare.HasValue && wallet is null) return null;
                readToken.ThrowIfCancellationRequested();
                await dispatch(target, token).ConfigureAwait(false);
                return true;
            }
            finally { _gate.Release(); }
        }
    }
}
