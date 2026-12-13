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
    private readonly HashSet<(object Channel, Guid Partition)> _readReloadAttempts = [];
    private readonly AsyncLocal<HuntStep?> _huntStep = new();
    private readonly record struct BlockedRead(Guid Generation, Guid Partition, InputSubject? Input = null);
    private readonly Dictionary<object, (InputSubject Subject, Guid Partition, long Since, long Last, bool Attempted)> _blockedInputs = [];
    private sealed class PublicationWait
    {
        internal SkillGameSession? Session;
        internal Guid Generation;
    }
    private sealed class HuntStep(Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch)
    {
        internal Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> Dispatch => dispatch;
        internal Func<CancellationToken, Task>? Recover;
    }

    // Only the owning hunt flow may request input. Finish the step and unwind any movement first.
    internal async Task RunHuntStepAsync(Func<CancellationToken, Task> step,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch,
        Func<bool> reloadSent, CancellationToken token)
    {
        var owner = new HuntStep(dispatch);
        _huntStep.Value = owner;
        try { await step(token).ConfigureAwait(false); }
        finally { _huntStep.Value = null; }
        if (owner.Recover is not { } recover || token.IsCancellationRequested || reloadSent()) return;
        try { await recover(token).ConfigureAwait(false); }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            logger.Warn("game.ui_reload.failed", new Dictionary<string, object?>
                { ["reason"] = "recovery_error", ["error"] = error.Message });
        }
    }

    // A confirmed missing target or unavailable action is a valid decision, even when other units failed.
    private static bool InputReadable<T>(PublishedWowSnapshot<T>? publication, InputSubject subject, InputFields fields)
        where T : class => publication is not null && (subject.MonsterId == Guid.Empty || fields.Monster ||
            publication.Value is HuntMonsters roster && !roster.Units.Any(unit => unit.Id == subject.MonsterId));

    private void TrackInputRead<T>(HuntStep step, Channel<T> channel, SkillGameSession session, Guid partition,
        InputSubject subject, bool readable) where T : class
    {
        if (readable || HasPendingTrade())
        {
            _blockedInputs.Remove(channel);
            return;
        }
        var now = Environment.TickCount64;
        if (!_blockedInputs.TryGetValue(channel, out var last) || last.Subject != subject ||
            last.Partition != partition || !last.Attempted && now - last.Last > 5000)
        {
            _blockedInputs[channel] = (subject, partition, now, now, false);
            return;
        }
        _blockedInputs[channel] = last with { Last = now };
        if (last.Attempted || now - last.Since < HuntReadTimeout.TotalMilliseconds) return;
        var request = new BlockedRead(_publicationGeneration, partition, subject);
        step.Recover ??= cancel => TryRecoverUiAsync(channel, session, null, step.Dispatch, cancel, blocked: request);
    }

    // Supervisor must not wait on the same capture gate as a potentially blocked operation.
    internal bool HasPendingTrade() => Volatile.Read(ref _pendingSale) is not null ||
        Volatile.Read(ref _pendingRepair) is not null || Volatile.Read(ref _pendingArrowPurchase) is not null ||
        Volatile.Read(ref _pendingAuction) is not null;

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

    internal Task RecoverMovementAsync(HuntWorld movement,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch,
        Action onTimeout, CancellationToken token) =>
        TryRecoverUiAsync(Pose, movement.Session, null, dispatch, token, movement, onTimeout);

    internal Task RecoverIdleAsync(HuntWorld expected,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch, CancellationToken token) =>
        TryRecoverUiAsync(World, expected.Session, null, dispatch, token, expected);

    private async Task<T?> TryRecoverUiAsync<T>(Channel<T> channel, SkillGameSession expected,
        Func<CancellationToken, Task<bool>>? canRecover, Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch,
        CancellationToken token, HuntWorld? movement = null, Action? onTimeout = null, BlockedRead? blocked = null) where T : class
    {
        GameUiReloadState? before = null;
        var idle = blocked is null && ReferenceEquals(channel, World);
        var partition = blocked?.Partition ?? Guid.Empty;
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
                    var step = idle ? "hunt_progress" : "route_turn";
                    UiReadFailure failure = default;
                    if (blocked is { } request)
                    {
                        if (_publicationGeneration != request.Generation) return null;
                        if (request.Input is { } subject)
                        {
                            if (!_blockedInputs.TryGetValue(channel, out var last) || last.Subject != subject ||
                                last.Partition != partition || last.Attempted) return null;
                        }
                        else if (_readReloadAttempts.Contains((channel, partition)) ||
                            GetPublication(channel, partition) is not null) return null;
                        step = request.Input is null ? "publication_timeout" : "input_verification";
                        if (!HasPendingTrade() && (ReadRecoveryChannel(input.Token) is not null ||
                            _publicationGeneration != request.Generation)) return null;
                    }
                    else if (movement is null)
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
                    if (blocked is { } fault && fault.Generation != _publicationGeneration || !SafeWorld(world) ||
                        before is not { Foreground: true, Blocked: false, ChatEditor: 0 } ||
                        before.Session != expected || _session != expected)
                    {
                        Log("game.ui_reload.skipped", "unsafe_game_or_ui", step);
                        return null;
                    }

                    if (blocked?.Input is not null) _blockedInputs[channel] = _blockedInputs[channel] with { Attempted = true };
                    else if (blocked is not null) _readReloadAttempts.Add((channel, partition));
                    else if (movement is null) _uiReadFailures[channel.Name] = failure with { ReloadAttempted = true };
                    _uiReloadInProgress = ownsRecovery = true;
                    Log("game.ui_reload.requested", blocked is not null ? "snapshot_timeout" : idle ? "hunt_stalled" :
                        movement is null ? "persistent_ui_read" : "movement_stalled", step);
                    sent = await dispatch(WaitForChatAsync, input.Token).ConfigureAwait(false);
                    if (!sent)
                    {
                        Log("game.ui_reload.failed", "chat_input");
                        return null;
                    }
                    if (movement is null && blocked is null) _published.Remove((channel, Guid.Empty));
                }
                finally { _gate.Release(); }
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(idle ? TimeSpan.FromMinutes(2) :
                movement is null ? ReloadWindowTimeout : TimeSpan.FromSeconds(60));
            try
            {
                while (true)
                {
                    await _gate.WaitAsync(wait.Token).ConfigureAwait(false);
                    try
                    {
                        var current = CapturePublication(UiReload, wait.Token)?.Value;
                        if (_session != expected || blocked is { } fault && fault.Generation != _publicationGeneration)
                        {
                            Log("game.ui_reload.failed", "session_changed");
                            return null;
                        }
                        if (current is { Foreground: true, ChatEditor: 0 } && current.Identity != before.Identity &&
                            ReadRecoveryChannel(wait.Token) is { } restored &&
                            _session == expected && MovementRestored(restored.Value, wait.Token))
                        {
                            Log("game.ui_reload.completed", blocked is not null ? "snapshot_published" : idle ? "world_published" :
                                movement is null ? "window_published" : "movement_published");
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
                onTimeout?.Invoke();
                return null;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (ownsRecovery) Log("game.ui_reload.failed", "input_timeout");
            return null;
        }
        finally { if (ownsRecovery) _uiReloadInProgress = false; }

        PublishedWowSnapshot<T>? ReadRecoveryChannel(CancellationToken cancellation)
        {
            if (blocked?.Input is not { } subject)
                return CapturePublication(channel, cancellation, partition, requireComplete: movement is not null && !idle);
            var result = CaptureAndPublish(channel, cancellation, partition, false, subject, out var fields);
            if (!InputReadable(result, subject, fields)) return null;
            _blockedInputs.Remove(channel);
            return result;
        }

        bool SafeWorld(HuntWorld? world) =>
            world is { OnTaxi: false, PlayerCastingOrChanneling: false } && world.Session == expected &&
            (movement is null ? world.Life == HuntLife.Alive :
                (world.Life == HuntLife.Alive && movement.Life == HuntLife.Alive || world.MatchesGhostCorpse(movement)) &&
                PathRecordingBuffer.Distance(world.Position.Point, movement.Position.Point) < .5);

        bool MovementRestored(T value, CancellationToken cancellation)
        {
            if (movement is null || idle) return true;
            var world = CapturePublication(World, cancellation)?.Value;
            return world?.Session == expected && value is HuntPoseObservation pose &&
                PathRecordingBuffer.Distance(world.Position.Point, pose.Fields.Position.Point) <= 1.5;
        }

        bool HasRepeatedFault(out UiReadFailure failure) =>
            _uiReadFailures.TryGetValue(channel.Name, out failure) && failure is { Count: >= 2, ReloadAttempted: false };

        async Task<bool> WaitForChatAsync(CancellationToken cancellation)
        {
            while (true)
            {
                var ui = CapturePublication(UiReload, cancellation)?.Value;
                if (_session != expected || blocked is { } fault && fault.Generation != _publicationGeneration ||
                    ui is { Blocked: true } or { Foreground: false } ||
                    ui is not null && ui.Identity != before!.Identity) return false;
                if (editor != 0) return ui?.ChatEditor == editor &&
                    (movement is null && blocked is null || SafeWorld(CapturePublication(World, cancellation)?.Value));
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
