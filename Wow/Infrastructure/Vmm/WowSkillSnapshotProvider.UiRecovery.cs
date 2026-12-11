using Wow.Core.Hunting;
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

    private async Task<T?> TryRecoverUiAsync<T>(Channel<T> channel, SkillGameSession expected,
        Func<CancellationToken, Task<bool>> canRecover, Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch,
        CancellationToken token) where T : class
    {
        GameUiReloadState? before = null;
        ulong editor = 0;
        var sent = false;
        var ownsRecovery = false;
        try
        {
            using (var input = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                input.CancelAfter(ReloadChatTimeout);
                await _gate.WaitAsync(input.Token).ConfigureAwait(false);
                try
                {
                    if (_uiReloadInProgress || _session != expected || reader is not IWowUiReloadObservationSource ||
                        !HasRepeatedFault(out _)) return null;
                }
                finally { _gate.Release(); }
                if (!await canRecover(input.Token).ConfigureAwait(false)) return null;

                await _gate.WaitAsync(input.Token).ConfigureAwait(false);
                try
                {
                    if (_uiReloadInProgress || _session != expected || !HasRepeatedFault(out _)) return null;
                    if (CapturePublication(channel, input.Token) is { } available)
                        return _session == expected ? available.Value : null;
                    if (!HasRepeatedFault(out var failure)) return null;
                    if (HasPendingTrade())
                    {
                        Log("game.ui_reload.skipped", "trade_pending", failure.Key.Step);
                        return null;
                    }

                    var world = CapturePublication(World, input.Token)?.Value;
                    before = CapturePublication(UiReload, input.Token)?.Value;
                    if (world is not { Life: HuntLife.Alive, OnTaxi: false, PlayerCastingOrChanneling: false } ||
                        world.Session != expected ||
                        before is not { Foreground: true, Blocked: false, ChatEditor: 0 } ||
                        before.Session != expected || _session != expected)
                    {
                        Log("game.ui_reload.skipped", "unsafe_game_or_ui", failure.Key.Step);
                        return null;
                    }

                    _uiReadFailures[channel.Name] = failure with { ReloadAttempted = true };
                    _uiReloadInProgress = ownsRecovery = true;
                    Log("game.ui_reload.requested", "persistent_ui_read", failure.Key.Step);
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

        bool HasRepeatedFault(out UiReadFailure failure) =>
            _uiReadFailures.TryGetValue(channel.Name, out failure) && failure is { Count: >= 2, ReloadAttempted: false };

        bool HasPendingTrade() => _pendingSale is not null || _pendingRepair is not null ||
            _pendingArrowPurchase is not null || _pendingAuction is not null;

        async Task<bool> WaitForChatAsync(CancellationToken cancellation)
        {
            while (true)
            {
                var ui = CapturePublication(UiReload, cancellation)?.Value;
                if (_session != expected || ui is { Blocked: true } or { Foreground: false } ||
                    ui is not null && ui.Identity != before!.Identity) return false;
                if (editor != 0) return ui?.ChatEditor == editor;
                if (ui is { ChatEditor: not 0 } active)
                {
                    editor = active.ChatEditor;
                    return true;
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
