using Wow.Application.Hunting;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly TimeSpan ReloadChatTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReloadWindowTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ReloadPoll = TimeSpan.FromMilliseconds(100);
    private static readonly Channel<HuntReloadSafety> ReloadSafety = new("hunt.reload_safety",
        (source, scope, _, token) => ((IWowHuntReloadSource)source).ObserveHuntReloadSafety(scope, token));
    private static readonly Channel<GameUiReloadState> UiReload = new("game.ui_reload",
        (source, scope, _, token) => ((IWowUiReloadObservationSource)source).ObserveUiReload(scope, token));
    private readonly Dictionary<string, UiReadFailure> _uiReadFailures = [];
    private volatile bool _uiReloadInProgress;

    // Supervisor must not wait on the same capture gate as a potentially blocked operation.
    private object? CurrentTrade => (object?)Volatile.Read(ref _pendingSale) ?? Volatile.Read(ref _pendingRepair) ??
        (object?)Volatile.Read(ref _pendingArrowPurchase) ?? Volatile.Read(ref _pendingAuction);
    internal bool HasPendingTrade() => CurrentTrade is not null;

    // Deferred orders still forbid reload and resubmission, but no longer suspend hunt supervision.
    private object? _deferredTrade;
    internal bool HasActiveTrade() => CurrentTrade is { } current &&
        !ReferenceEquals(current, Volatile.Read(ref _deferredTrade));

    private void TrackUiReadFailure<T>(Channel<T> channel, Exception error) where T : class
    {
        if (channel.UiReloadFailure is not { } match) return;
        if (match(error) is not { } failure)
        {
            if (_uiReadFailures.TryGetValue(channel.Name, out var last))
                _uiReadFailures[channel.Name] = last with { Count = 0 };
            return;
        }

        if (_uiReadFailures.TryGetValue(channel.Name, out var previous))
            _uiReadFailures[channel.Name] = new(failure, previous.Key == failure ? previous.Count + 1 : 1, previous.ReloadAttempted);
        else _uiReadFailures[channel.Name] = new(failure, 1, false);
    }

    internal Task RecoverHuntReadAsync(SkillGameSession expected, HuntReadStall fault,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch, CancellationToken token) =>
        fault switch
        {
            HuntReadStall.World => RecheckAsync(World, expected, dispatch, token),
            HuntReadStall.Monsters => RecheckAsync(Nearby, expected, dispatch, token),
            _ => RecheckAsync(RecoveryCharacter, expected, dispatch, token)
        };

    private async Task RecheckAsync<T>(Channel<T> channel, SkillGameSession expected,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch, CancellationToken token) where T : class
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_session != expected || _uiReloadInProgress || HasPendingTrade() ||
                CapturePublication(channel, token) is not null || _session != expected) return;
        }
        finally { _gate.Release(); }

        // Allow a short read to clear before the final check under the input gate.
        await Task.Delay(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
        await TryRecoverUiAsync(channel, expected, null, dispatch, token).ConfigureAwait(false);
    }

    private sealed record AuctionRecovery(HuntRoutePoint Position, bool Opening);

    internal Task<AuctionWindowUi?> RecoverAuctionWindowAsync(SkillGameSession expected, HuntRoutePoint position, bool opening,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch, CancellationToken token) =>
        TryRecoverUiAsync(AuctionWindow, expected, null, dispatch, token, auction: new(position, opening));

    private async Task<T?> TryRecoverUiAsync<T>(Channel<T> channel, SkillGameSession expected,
        Func<CancellationToken, Task<bool>>? canRecover, Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch,
        CancellationToken token, AuctionRecovery? auction = null) where T : class
    {
        var hunt = ReferenceEquals(channel, RecoveryCharacter) || ReferenceEquals(channel, World) ||
            ReferenceEquals(channel, Nearby);
        var taxi = ReferenceEquals(channel, TaxiMap);
        if (auction is null ? !taxi && !hunt : !ReferenceEquals(channel, AuctionWindow))
            throw new InvalidOperationException("未登记的重载通道。");
        GameUiReloadState? before = null;
        ulong editor = 0;
        var sent = false;
        var ownsRecovery = false;
        try
        {
            using (var input = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                input.CancelAfter(ReloadChatTimeout);
                if (canRecover is not null)
                {
                    await _gate.WaitAsync(input.Token).ConfigureAwait(false);
                    try
                    {
                        if (_uiReloadInProgress || _session != expected || reader is not IWowUiReloadObservationSource ||
                            !HasRepeatedFault(out _)) return null;
                    }
                    finally { _gate.Release(); }
                    if (!await canRecover(input.Token).ConfigureAwait(false)) return null;
                }

                await _gate.WaitAsync(input.Token).ConfigureAwait(false);
                try
                {
                    if (_uiReloadInProgress || _session != expected || reader is not IWowUiReloadObservationSource) return null;
                    string step;
                    UiReadFailure failure = default;
                    if (hunt)
                    {
                        step = channel.Name + "_after_local";
                        if (CapturePublication(channel, input.Token) is not null || _session != expected) return null;
                    }
                    else if (auction is not null)
                    {
                        step = auction.Opening ? "auction_open" : "auction_registration";
                        var window = CapturePublication(AuctionWindow, input.Token)?.Value;
                        if (window is { Blocked: true } || auction.Opening && window is not null || _session != expected)
                            return null;
                    }
                    else
                    {
                        if (!HasRepeatedFault(out _)) return null;
                        if (CapturePublication(channel, input.Token) is { } available)
                            return _session == expected ? available.Value : null;
                        if (!HasRepeatedFault(out failure)) return null;
                        step = failure.Key.Step;
                    }
                    if (HasPendingTrade())
                    {
                        Log("game.ui_reload.skipped", "trade_pending", step);
                        return null;
                    }

                    var safe = CanDispatch(input.Token);
                    before = CapturePublication(UiReload, input.Token)?.Value;
                    if (!safe ||
                        before is not { Foreground: true, Blocked: false, ChatEditor: 0 } ||
                        before.Session != expected || _session != expected)
                    {
                        Log("game.ui_reload.skipped", "unsafe_game_or_ui", step);
                        return null;
                    }

                    if (taxi) _uiReadFailures[channel.Name] = failure with { ReloadAttempted = true };
                    _uiReloadInProgress = ownsRecovery = true;
                    Log("game.ui_reload.requested", hunt ? "hunt_read_failed" : auction is not null ? "auction_retry" : "persistent_ui_read", step);
                    sent = await dispatch(WaitForChatAsync, input.Token).ConfigureAwait(false);
                    if (!sent)
                    {
                        Log("game.ui_reload.failed", "chat_input");
                        return null;
                    }
                    if (!hunt) _published.Remove((channel, Guid.Empty));
                }
                finally { _gate.Release(); }
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(ReloadWindowTimeout);
            try
            {
                while (true)
                {
                    await _gate.WaitAsync(wait.Token).ConfigureAwait(false);
                    try
                    {
                        var current = CapturePublication(UiReload, wait.Token)?.Value;
                        if (_session != expected)
                        {
                            Log("game.ui_reload.failed", "session_changed");
                            return null;
                        }
                        if (current is { Foreground: true, ChatEditor: 0 } && current.Identity != before.Identity &&
                            CapturePublication(channel, wait.Token) is { } restored && _session == expected)
                        {
                            Log("game.ui_reload.completed", hunt ? "hunt_snapshot_published" : "window_published");
                            return restored.Value;
                        }
                    }
                    finally { _gate.Release(); }
                    await Task.Delay(ReloadPoll, wait.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && wait.IsCancellationRequested)
            {
                Log("game.ui_reload.failed", "confirmation_timeout");
                return null;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (ownsRecovery) Log("game.ui_reload.failed", "input_timeout");
            return null;
        }
        finally { if (ownsRecovery) _uiReloadInProgress = false; }

        bool CanDispatch(CancellationToken cancellation)
        {
            if (HasPendingTrade() || _session != expected) return false;
            if (!hunt) return SafeWorld(CapturePublication(World, cancellation)?.Value);
            // World itself can be unavailable. Never use retained values to authorize input.
            return reader is IWowHuntReloadSource &&
                CapturePublication(ReloadSafety, cancellation)?.Value is { Safe: true } safety &&
                safety.Session == expected && _session == expected;
        }

        bool SafeWorld(HuntWorld? world) =>
            world is { Life: HuntLife.Alive, OnTaxi: false, PlayerCastingOrChanneling: false } && world.Session == expected &&
            (taxi || world.Target is not { Defending: true, Health: > 0 }) &&
            (auction is null ||
                Math.Abs(world.Position.Point.Z - auction.Position.Z) <= 2.5m &&
                PathRecordingBuffer.Distance(world.Position.Point, auction.Position) <= CleanupNpcBinding.AuctionApproachReach);

        bool HasRepeatedFault(out UiReadFailure failure) =>
            _uiReadFailures.TryGetValue(channel.Name, out failure) && failure is { Count: >= 2, ReloadAttempted: false };

        async Task<bool> WaitForChatAsync(CancellationToken cancellation)
        {
            while (true)
            {
                var ui = CapturePublication(UiReload, cancellation)?.Value;
                if (_session != expected ||
                    ui is { Blocked: true } or { Foreground: false } ||
                    ui is not null && ui.Identity != before!.Identity) return false;
                if (editor != 0) return ui?.ChatEditor == editor &&
                    (taxi || CanDispatch(cancellation));
                if (ui is { ChatEditor: not 0 } active)
                {
                    editor = active.ChatEditor;
                    return taxi || CanDispatch(cancellation);
                }
                await Task.Delay(ReloadPoll, cancellation).ConfigureAwait(false);
            }
        }

        void Log(string eventName, string reason, string? stage = null) => logger.Info(eventName, new Dictionary<string, object?>
        {
            ["channel"] = channel.Name, ["processId"] = expected.ProcessId, ["reason"] = reason,
            ["readStep"] = stage, ["commandDispatched"] = sent
        });
    }

    private readonly record struct UiReadFailure((string Step, ulong Address) Key, int Count, bool ReloadAttempted);
}
