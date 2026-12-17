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

    private sealed record AuctionRecovery(HuntRoutePoint Position, bool Opening);

    internal Task<AuctionWindowUi?> RecoverAuctionWindowAsync(SkillGameSession expected, HuntRoutePoint position, bool opening,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch, CancellationToken token) =>
        TryRecoverUiAsync(AuctionWindow, expected, null, dispatch, token, auction: new(position, opening));

    private async Task<T?> TryRecoverUiAsync<T>(Channel<T> channel, SkillGameSession expected,
        Func<CancellationToken, Task<bool>>? canRecover, Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch,
        CancellationToken token, AuctionRecovery? auction = null) where T : class
    {
        if (auction is null ? !ReferenceEquals(channel, TaxiMap) : !ReferenceEquals(channel, AuctionWindow))
            throw new InvalidOperationException("仅飞行和拍卖窗口支持界面重载。");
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
                    if (auction is not null)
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

                    var world = CapturePublication(World, input.Token)?.Value;
                    before = CapturePublication(UiReload, input.Token)?.Value;
                    if (!SafeWorld(world) ||
                        before is not { Foreground: true, Blocked: false, ChatEditor: 0 } ||
                        before.Session != expected || _session != expected)
                    {
                        Log("game.ui_reload.skipped", "unsafe_game_or_ui", step);
                        return null;
                    }

                    if (auction is null) _uiReadFailures[channel.Name] = failure with { ReloadAttempted = true };
                    _uiReloadInProgress = ownsRecovery = true;
                    Log("game.ui_reload.requested", auction is not null ? "auction_retry" : "persistent_ui_read", step);
                    sent = await dispatch(WaitForChatAsync, input.Token).ConfigureAwait(false);
                    if (!sent)
                    {
                        Log("game.ui_reload.failed", "chat_input");
                        return null;
                    }
                    _published.Remove((channel, Guid.Empty));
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
                            Log("game.ui_reload.completed", "window_published");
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

        bool SafeWorld(HuntWorld? world) =>
            world is { Life: HuntLife.Alive, OnTaxi: false, PlayerCastingOrChanneling: false } && world.Session == expected &&
            (auction is null || world.Target is not { Defending: true, Health: > 0 } &&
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
                    (auction is null || !HasPendingTrade() && SafeWorld(CapturePublication(World, cancellation)?.Value));
                if (ui is { ChatEditor: not 0 } active)
                {
                    editor = active.ChatEditor;
                    return auction is null || !HasPendingTrade() && SafeWorld(CapturePublication(World, cancellation)?.Value);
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
