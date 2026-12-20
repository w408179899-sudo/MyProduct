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

    private sealed record WaitScope(
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> Dispatch, Action? Restart,
        Func<string, CancellationToken, Task<bool>>? Press, HuntProgressMonitor? Progress)
    {
        internal Func<CancellationToken, Task>? Recover, Common;
    }
    private readonly AsyncLocal<WaitScope?> _waitScope = new();
    private readonly Dictionary<(object Channel, Guid Partition), HuntWait> _huntWaits = new();
    private static readonly TimeSpan WaitGap = TimeSpan.FromSeconds(5);

    private sealed class HuntWait(object channel, Guid partition, SkillGameSession session, long now)
    {
        internal readonly (object Channel, Guid Partition) Key = (channel, partition);
        internal readonly SkillGameSession Session = session;
        internal long Start = now;
        internal long Last = now;
        internal int Attempts;
        internal bool Submitted;
        internal bool Due(TimeSpan age) => age >= HuntProgressMonitor.RestartDelay ||
            !Submitted && Attempts < 2 && age >= (Attempts == 0 ? HuntProgressMonitor.ReadDelay : HuntProgressMonitor.LocalDelay);
    }

    // Only a failed, actively requested publication ages. Never count a business predicate
    // (empty bags, no targets, cooldowns) or waiting for confirmation of a submitted action.
    private HuntWait TrackWait(object channel, Guid partition, SkillGameSession session)
    {
        var now = _accountClock.GetTimestamp();
        var key = (channel, partition);
        if (!_huntWaits.TryGetValue(key, out var fault) || _accountClock.GetElapsedTime(fault.Last, now) > WaitGap)
        {
            foreach (var stale in _huntWaits.Where(x => _accountClock.GetElapsedTime(x.Value.Last, now) > WaitGap)
                         .Select(x => x.Key).ToArray())
                _huntWaits.Remove(stale);
            _huntWaits[key] = fault = new(channel, partition, session, now);
        }
        fault.Last = now;
        return fault;
    }

    private bool CurrentWait(HuntWait fault) => _session == fault.Session &&
        _huntWaits.GetValueOrDefault(fault.Key) == fault && _accountClock.GetElapsedTime(fault.Last) <= WaitGap;

    private async Task RecoverWaitAsync<T>(Channel<T> channel, ActionRead<T>? action, HuntWait fault,
        WaitScope scope, CancellationToken token) where T : class
    {
        if (!_gate.Wait(0, token)) return;
        try
        {
            if (!CurrentWait(fault) || HasPendingTrade() || _uiReloadInProgress) return;
            var age = _accountClock.GetElapsedTime(fault.Start);
            if (age >= HuntProgressMonitor.RestartDelay)
            {
                if (GetPublication(World)?.Value is not ({ OnTaxi: true } or { PlayerCastingOrChanneling: true }))
                    scope.Restart?.Invoke();
                return;
            }
            if (!fault.Due(age)) return;
            fault.Attempts = age >= HuntProgressMonitor.LocalDelay ? 2 : 1;
        }
        finally { _gate.Release(); }
        try
        {
            await TryRecoverUiAsync(channel, fault.Session, null, scope.Dispatch, token, fault: fault, action: action)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidOperationException or TimeoutException)
        {
            logger.Warn("hunt.wait_recovery.failed", new Dictionary<string, object?>
                { ["channel"] = channel.Name, ["partitionId"] = fault.Key.Partition, ["reason"] = error.Message });
        }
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
            if (_huntWaits.Values.Any(CurrentWait) ||
                _session != expected || _uiReloadInProgress || HasPendingTrade() ||
                CapturePublication(channel, token) is not null || _session != expected) return;
        }
        finally { _gate.Release(); }

        // Allow a short read to clear before the final check under the input gate.
        await Task.Delay(TimeSpan.FromMilliseconds(300), token).ConfigureAwait(false);
        await TryRecoverUiAsync(channel, expected, null, dispatch, token).ConfigureAwait(false);
    }

    private sealed record AuctionRecovery(HuntRoutePoint Position, bool Opening);

    private Task<T?> ReloadBlockedChannelAsync<T>(Channel<T> channel, SkillGameSession expected, WaitScope scope,
        Blockage fault, CancellationToken token) where T : class =>
        TryRecoverUiAsync(channel, expected, null, scope.Dispatch, token, common: fault);

    internal Task<AuctionWindowUi?> RecoverAuctionWindowAsync(SkillGameSession expected, HuntRoutePoint position, bool opening,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch, CancellationToken token) =>
        TryRecoverUiAsync(AuctionWindow, expected, null, dispatch, token, auction: new(position, opening));

    private async Task<T?> TryRecoverUiAsync<T>(Channel<T> channel, SkillGameSession expected,
        Func<CancellationToken, Task<bool>>? canRecover, Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch,
        CancellationToken token, AuctionRecovery? auction = null, HuntWait? fault = null, ActionRead<T>? action = null, Blockage? common = null) where T : class
    {
        var hunt = common is not null || fault is not null || ReferenceEquals(channel, RecoveryCharacter) || ReferenceEquals(channel, World) ||
            ReferenceEquals(channel, Nearby);
        var taxi = ReferenceEquals(channel, TaxiMap);
        if (auction is null ? !taxi && !hunt : !ReferenceEquals(channel, AuctionWindow))
            throw new InvalidOperationException("未登记的重载通道。");
        GameUiReloadState? before = null;
        string? blocked = null;
        ulong editor = 0;
        var sent = false;
        var ownsRecovery = false;
        try
        {
            using (var input = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                input.CancelAfter(ReloadChatTimeout);
                using var check = NewRequest();
                if (fault is not null)
                {
                    // A multi-field action can need several observations within one assembly window.
                    // Release the gate between attempts. Never carry these samples across the command.
                    var delay = action is null ? 300 : Math.Min(50, channel.RetryDelayMs);
                    for (var i = 0; i < (action is null ? 1 : 2); i++)
                    {
                        await _gate.WaitAsync(input.Token).ConfigureAwait(false);
                        try
                        {
                            if (!CurrentWait(fault) || HasPendingTrade() || _uiReloadInProgress ||
                                ReadOriginal(input.Token, check) is not null || _session != expected) return null;
                        }
                        finally { _gate.Release(); }
                        await Task.Delay(delay, input.Token).ConfigureAwait(false);
                    }
                }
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
                    if (_uiReloadInProgress || common is null && Volatile.Read(ref _recovering) != 0 ||
                        _session != expected || reader is not IWowUiReloadObservationSource) return null;
                    string step;
                    UiReadFailure failure = default;
                    if (hunt)
                    {
                        if (common is not null && (_publicationGeneration != common.Generation ||
                            _blockages.GetValueOrDefault(channel.Name) != common)) return null;
                        if (fault is not null && !CurrentWait(fault)) return null;
                        step = fault is null ? channel.Name + "_after_local" : "publication_timeout";
                        if (ReadOriginal(input.Token, check) is not null || _session != expected) return null;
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

                    blocked = DispatchBlock(input.Token);
                    before = CapturePublication(UiReload, input.Token)?.Value;
                    blocked ??= UiBlock(before) ?? (before!.ChatEditor != 0 ? "chat_open" : null);
                    if (blocked is not null)
                    {
                        Log("game.ui_reload.skipped", blocked, step);
                        return null;
                    }

                    if (taxi) _uiReadFailures[channel.Name] = failure with { ReloadAttempted = true };
                    _uiReloadInProgress = ownsRecovery = true;
                    Log("game.ui_reload.requested", hunt ? "hunt_read_failed" : auction is not null ? "auction_retry" : "persistent_ui_read", step);
                    sent = await dispatch(WaitForChatAsync, input.Token).ConfigureAwait(false);
                    if (!sent)
                    {
                        Log("game.ui_reload.failed", blocked ?? "chat_input");
                        return null;
                    }
                    if (fault is not null)
                    {
                        fault.Submitted = true;
                        fault.Start = fault.Last = _accountClock.GetTimestamp();
                    }
                    if (!hunt) _published.Remove((channel, Guid.Empty));
                }
                finally { _gate.Release(); }
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(common is null ? ReloadWindowTimeout : CommonRecovery.Confirmation);
            using var confirmation = NewRequest();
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
                        if (current is { ChatEditor: 0 } && current.Identity != before!.Identity &&
                            ReadOriginal(wait.Token, confirmation) is { } restored && _session == expected)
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
        finally
        {
            if (ownsRecovery) _uiReloadInProgress = false;
            if (fault is { Submitted: true }) fault.Last = _accountClock.GetTimestamp();
        }

        ActionRequest<T>? NewRequest() => action is null || fault is null ? null :
            new(action, _accountClock, channel.Name, fault.Key.Partition, logger);

        PublishedWowSnapshot<T>? ReadOriginal(CancellationToken cancellation, ActionRequest<T>? request)
        {
            if (fault is null) return CapturePublication(channel, cancellation, requireComplete: common is not null);
            var partition = fault.Key.Partition;
            var beforeVersion = _publicationVersion;
            var result = CaptureAndPublish(channel, cancellation, partition, false, null, out _, request);
            if (_session != expected) return null;
            if (result is null || result.Stamp.Version <= beforeVersion)
            {
                // Rechecking the same channel counts as continued demand even if the probe is slow.
                fault.Last = _accountClock.GetTimestamp();
                return null;
            }
            if (request is not null) request.Published = result.Stamp;
            _lastHuntRead[channel.Name] = DateTimeOffset.UtcNow;
            _huntWaits.Remove(fault.Key);
            return result;
        }

        string? UiBlock(GameUiReloadState? ui) =>
            _session != expected ? "session_changed" :
            ui is null ? "ui_unavailable" :
            ui.Session != expected ? "session_changed" :
            ui.Blocked ? "ui_blocked" : null;

        string? DispatchBlock(CancellationToken cancellation)
        {
            if (HasPendingTrade()) return "trade_pending";
            if (_session != expected) return "session_changed";
            if (!hunt) return SafeWorld(CapturePublication(World, cancellation)?.Value) ? null : "world_unsafe";
            if (reader is not IWowHuntReloadSource) return "safety_unsupported";
            var safety = CapturePublication(ReloadSafety, cancellation)?.Value;
            if (_session != expected) return "session_changed";
            if (safety is null) return "safety_unavailable";
            if (safety.Session != expected) return "session_changed";
            return safety.Safe ? null : safety.BlockReason ?? "player_unsafe";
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
                if (ui is not null || editor != 0 || _session != expected)
                {
                    blocked = UiBlock(ui) ?? (ui!.Identity != before!.Identity ? "ui_changed" : null);
                    if (blocked is not null) return false;
                }
                if (editor != 0 || ui is { ChatEditor: not 0 })
                {
                    if (editor == 0) editor = ui!.ChatEditor;
                    blocked = ui!.ChatEditor != editor ? "chat_changed" : taxi ? null : DispatchBlock(cancellation);
                    return blocked is null;
                }
                await Task.Delay(ReloadPoll, cancellation).ConfigureAwait(false);
            }
        }

        void Log(string eventName, string reason, string? stage = null) => logger.Info(eventName, new Dictionary<string, object?>
        {
            ["channel"] = channel.Name, ["processId"] = expected.ProcessId, ["reason"] = reason,
            ["readStep"] = stage, ["commandDispatched"] = sent, ["partitionId"] = fault?.Key.Partition
        });
    }

    private readonly record struct UiReadFailure((string Step, ulong Address) Key, int Count, bool ReloadAttempted);
}
