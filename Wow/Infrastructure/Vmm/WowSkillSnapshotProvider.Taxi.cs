using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly TimeSpan TaxiPurchaseReadTimeout = TimeSpan.FromMilliseconds(650);
    private static readonly Channel<TaxiInteraction> TaxiClickTarget = new("maintenance.taxi_click_target",
        (source, scope, _, token) => ((IWowTaxiObservationSource)source).ObserveTaxiInteraction(scope, token));
    private static readonly Channel<TaxiWindow> TaxiMap = new("maintenance.taxi_map",
        (source, scope, _, token) => ((IWowTaxiObservationSource)source).ObserveTaxiWindow(scope, token),
        UiReloadFailure: error => error is TaxiWindowReadException
        {
            Read: { Step: "taxi_frame" } or { Step: "taxi_buttons", FrameState: "visible" },
            InnerException: WowDmaShortReadException { Address: > 0 } read
        } failure ? (failure.Read.Step, read.Address) : null);
    private (Guid Generation, bool MapOpen, bool GossipOpen, bool Blocked, string? FrameState)? _lastTaxiWindowState;
    private (Guid Generation, TaxiButton[] Buttons, TaxiButtonRejection[] RejectedSlots, long At)? _lastTaxiMapPublicationLog;
    private (Guid Generation, bool GossipOpen, long At)? _lastTaxiMapRetentionLog;
    private (Guid Generation, string? Result, RecoveryButton? Service, long At)? _lastTaxiGossipPublicationLog;
    private (WowSnapshotStamp Stamp, GossipButtonScan? Scan)? _lastPublishedTaxiGossip;

    internal Task<TaxiWindow> ReadTaxiWindowAsync(CancellationToken token) =>
        ReadAsync(TaxiMap, token);

    internal async Task<WowSnapshotStamp> DispatchTaxiInteractionAsync(Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var before = PublicationBoundary(TaxiMap);
            token.ThrowIfCancellationRequested();
            await dispatch(token).ConfigureAwait(false);
            return before;
        }
        finally { _gate.Release(); }
    }

    internal async Task<TaxiWindow?> ReadTaxiWindowAfterAsync(SkillGameSession expected, WowSnapshotStamp sent, CancellationToken token) =>
        (await ReadPublishedAsync(TaxiMap, token, after: sent, expectedSession: expected).ConfigureAwait(false))?.Value;

    internal Task<TaxiWindow?> RecoverTaxiWindowAsync(SkillGameSession expected,
        Func<CancellationToken, Task<bool>> canRecover, Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> dispatch,
        CancellationToken token) =>
        TryRecoverUiAsync(TaxiMap, expected, canRecover, dispatch, token);

    internal async Task<(TaxiInteraction? Actor, TaxiWindow? Window)> ReadTaxiRetryStateAsync(
        SkillGameSession expected, CancellationToken token)
    {
        while (true)
        {
            var state = await ReadOnceAsync(TaxiMap, Guid.Empty, Poll, token).ConfigureAwait(false);
            if (state.HasValue) return state.Value;
            await Task.Delay(TaxiMap.RetryDelayMs, token).ConfigureAwait(false);
        }

        (TaxiInteraction? Actor, TaxiWindow? Window)? Poll()
        {
            var window = CapturePublication(TaxiMap, token);
            if (_sessionObserved && _session != expected) return (null, null);
            if (window is null) return null;
            if (window.Value.Blocked) return (null, window.Value);
            var actor = CapturePublication(TaxiClickTarget, token);
            if (_sessionObserved && _session != expected) return (null, null);
            return actor is not null && actor.Stamp.Generation == window.Stamp.Generation
                ? (actor.Value, window.Value) : null;
        }
    }

    private void LogPublishedTaxiWindow(PublishedWowSnapshot<TaxiWindow> publication, TaxiButtonScan? scan,
        GossipButtonScan? gossip, TaxiFrameRead? frame)
    {
        var window = publication.Value;
        var state = (publication.Stamp.Generation, window.MapOpen, window.GossipOpen, window.Blocked, frame?.FrameState);
        if (_lastTaxiWindowState != state)
        {
            _lastTaxiWindowState = state;
            logger.Info("skill.snapshot.taxi_window_state", new Dictionary<string, object?>
            {
                ["processId"] = window.Session.ProcessId, ["sessionGeneration"] = publication.Stamp.Generation,
                ["snapshotVersion"] = publication.Stamp.Version, ["mapOpen"] = window.MapOpen,
                ["gossipOpen"] = window.GossipOpen, ["blocked"] = window.Blocked, ["taxiButtonCount"] = window.Buttons.Length,
                ["taxiFrameState"] = frame?.FrameState, ["mapBounds"] = frame?.Bounds.ToString(),
                ["invalidTaxiBounds"] = frame?.InvalidBounds
            });
        }
        if (!window.GossipOpen || window.Blocked)
        {
            _lastTaxiGossipPublicationLog = null;
            _lastPublishedTaxiGossip = null;
        }
        else
        {
            _lastPublishedTaxiGossip = (publication.Stamp, gossip);
            var at = Environment.TickCount64;
            var scope = publication.Stamp.Generation;
            if (_lastTaxiGossipPublicationLog is not { } prior || prior.Generation != scope ||
                prior.Result != gossip?.Result || prior.Service != window.Service || at - prior.At >= 1000)
            {
                _lastTaxiGossipPublicationLog = (scope, gossip?.Result, window.Service, at);
                LogTaxiGossipSnapshot(publication, "published", gossip);
            }
        }

        if (!window.MapOpen || window.Blocked)
        {
            _lastTaxiMapPublicationLog = null;
            return;
        }

        var hasButtons = window.Buttons.Length > 0;
        var now = Environment.TickCount64;
        var generation = publication.Stamp.Generation;
        var rejectedSlots = scan?.RejectedSlots ?? [];
        if (_lastTaxiMapPublicationLog is { } last && last.Generation == generation &&
            last.Buttons.AsSpan().SequenceEqual(window.Buttons) &&
            last.RejectedSlots.AsSpan().SequenceEqual(rejectedSlots) &&
            (hasButtons || now - last.At < 1000)) return;
        _lastTaxiMapPublicationLog = (generation, window.Buttons, rejectedSlots, now);
        LogTaxiMapSnapshot(publication, "published", scan);
    }

    private void LogRetainedTaxiMap(PublishedWowSnapshot<TaxiWindow> publication)
    {
        var now = Environment.TickCount64;
        var generation = publication.Stamp.Generation;
        var gossipOpen = publication.Value.GossipOpen;
        if (_lastTaxiMapRetentionLog is { } last && last.Generation == generation && last.GossipOpen == gossipOpen &&
            now - last.At < 1000) return;
        _lastTaxiMapRetentionLog = (generation, gossipOpen, now);
        var scan = _lastPublishedTaxiGossip is { } observed && observed.Stamp == publication.Stamp ? observed.Scan : null;
        if (gossipOpen) LogTaxiGossipSnapshot(publication, "retained", scan);
        else LogTaxiMapSnapshot(publication, "retained", null);
    }

    private void LogTaxiGossipSnapshot(PublishedWowSnapshot<TaxiWindow> publication, string outcome, GossipButtonScan? scan)
    {
        var window = publication.Value;
        var fields = new Dictionary<string, object?>
        {
            ["channel"] = TaxiMap.Name, ["outcome"] = outcome, ["processId"] = window.Session.ProcessId,
            ["sessionGeneration"] = publication.Stamp.Generation, ["snapshotVersion"] = publication.Stamp.Version,
            ["gossipOpen"] = window.GossipOpen, ["mapOpen"] = window.MapOpen, ["serviceFound"] = window.Service is not null,
            ["serviceId"] = window.Service?.Slot, ["serviceBounds"] = window.Service?.Bounds.ToString()
        };
        if (scan is not null)
        {
            fields["result"] = scan.Result;
            fields["panelBounds"] = scan.PanelBounds.ToString();
            fields["optionCount"] = scan.OptionCount;
            fields["matchCount"] = scan.MatchCount;
            fields["optionSamples"] = scan.Options;
            fields["scrollFrameCount"] = scan.FrameCount;
            fields["frameRejections"] = scan.FrameRejections;
            fields["firstWrongButtonType"] = scan.FirstWrongButtonType;
            fields["firstOutsideBounds"] = scan.FirstOutsideBounds?.ToString();
        }
        logger.Info("skill.snapshot.taxi_gossip", fields);
    }

    private void LogTaxiMapSnapshot(PublishedWowSnapshot<TaxiWindow> publication, string outcome, TaxiButtonScan? scan)
    {
        var window = publication.Value;
        var fields = new Dictionary<string, object?>
        {
            ["channel"] = TaxiMap.Name, ["outcome"] = outcome, ["processId"] = window.Session.ProcessId,
            ["sessionGeneration"] = publication.Stamp.Generation, ["snapshotVersion"] = publication.Stamp.Version,
            ["mapOpen"] = window.MapOpen, ["gossipOpen"] = window.GossipOpen, ["blocked"] = window.Blocked,
            ["taxiButtonCount"] = window.Buttons.Length,
            ["taxiButtonSlots"] = string.Join(",", window.Buttons.Select(button => button.Slot))
        };
        if (scan is { } buttons)
        {
            fields["declaredButtonCount"] = buttons.DeclaredCount;
            fields["missingButtonFrames"] = buttons.MissingFrames;
            fields["hiddenButtonFrames"] = buttons.HiddenFrames;
            fields["emptyButtonBounds"] = buttons.EmptyBounds;
            fields["outsideMapButtons"] = buttons.OutsideMap;
            fields["rejectedSlots"] = string.Join(",", buttons.RejectedSlots.Select(slot => $"{slot.Slot}:{slot.Reason}"));
            fields["mapBounds"] = buttons.MapBounds.ToString();
            fields["viewportBounds"] = buttons.ViewportBounds.ToString();
            fields["firstOutsideSlot"] = buttons.FirstOutsideMap?.Slot;
            fields["firstOutsideBounds"] = buttons.FirstOutsideMap?.Bounds.ToString();
        }
        logger.Info("skill.snapshot.taxi_map", fields);
    }

    internal async Task<bool> TryTaxiInputAsync(SkillGameSession expected, TaxiStation from, Func<TaxiWindow, bool> verify,
        Func<CancellationToken, Task> dispatch, CancellationToken token, ulong? fare = null,
        Func<CancellationToken, Task<bool>>? stillSafe = null, Action<string>? rejected = null)
    {
        if (fare is null) return await WaitForInputAsync(token).ConfigureAwait(false);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TaxiPurchaseReadTimeout);
        try
        {
            return await WaitForInputAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return Reject("input_verification_timeout");
        }

        async Task<bool> WaitForInputAsync(CancellationToken waitToken)
        {
            while (true)
            {
                if (stillSafe is not null && !await stillSafe(waitToken).ConfigureAwait(false)) return Reject("unsafe_to_interact");
                if (await TryOnceAsync(waitToken).ConfigureAwait(false) is { } result) return result;
                await Task.Delay(TaxiMap.RetryDelayMs, waitToken).ConfigureAwait(false);
            }
        }

        async Task<bool?> TryOnceAsync(CancellationToken readToken)
        {
            await _gate.WaitAsync(readToken).ConfigureAwait(false);
            try
            {
                var player = CapturePublication(TaxiClickTarget, readToken);
                if (SessionChanged()) return Reject("session_changed");
                if (player?.Value is not { } actor) return null;
                if (actor.Session != expected) return Reject("session_changed");
                if (actor is not { Alive: true, OnTaxi: false }) return Reject("actor_not_ready");
                if (!actor.AtStation(from)) return Reject("station_out_of_range");

                var wallet = fare.HasValue ? CapturePublication(Wallet, readToken)?.Value : null;
                if (SessionChanged() || fare is { } cost && wallet is not null &&
                    (wallet.Session != expected || wallet.Copper < cost))
                    return Reject("wallet_or_session_changed");
                var window = CapturePublication(TaxiMap, readToken);
                if (SessionChanged()) return Reject("session_changed");
                if (window is null || window.Stamp.Generation != player.Stamp.Generation) return null;
                var ui = window.Value;
                if (ui.Blocked) return Reject("window_blocked");
                if (ui.Session != expected) return Reject("session_changed");
                if (!verify(ui)) return Reject("action_rejected");
                if (fare.HasValue && wallet is null) return null;
                readToken.ThrowIfCancellationRequested();
                await dispatch(token).ConfigureAwait(false);
                return true;
            }
            finally { _gate.Release(); }
        }

        bool SessionChanged() => _sessionObserved && _session != expected;
        bool Reject(string reason)
        {
            rejected?.Invoke(reason);
            return false;
        }
    }
}
