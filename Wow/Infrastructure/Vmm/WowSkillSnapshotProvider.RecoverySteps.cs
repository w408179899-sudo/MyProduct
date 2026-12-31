using Wow.Application.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static Channel<WakePanel> WakeChannel(UiRemedy remedy) => new("recovery." + remedy,
        (source, session, _, token) => ((IWowWakeSource)source).ObserveWakePanel(session, remedy, token));
    private static readonly Channel<WakePanel> WakeBags = WakeChannel(UiRemedy.Bags);
    private static readonly Channel<WakePanel> WakeMap = WakeChannel(UiRemedy.Map);
    private static readonly Channel<WakePanel> WakeCharacter = WakeChannel(UiRemedy.Character);
    private static readonly Channel<WakePanel> WakeSpells = WakeChannel(UiRemedy.Spells);

    private sealed class Blockage(Guid generation, string frame, string step, long now)
    {
        internal readonly Guid Generation = generation;
        internal readonly string Frame = frame, Step = step;
        internal readonly long Start = now;
        internal long Last = now;
        internal long? Refreshed;
        internal int Count;
        internal bool Attempted;
    }

    private readonly Dictionary<string, Blockage> _blockages = [];
    private readonly Dictionary<UiRemedy, long> _lastRemedy = [];
    private int _recovering;

    private readonly Dictionary<string, (ulong Address, long Start, long Last)> _cacheFailures = [];
    private long? _lastCacheRefresh;
    private long? _lastStartupPageCheck;

    // Called under the provider gate after rechecking the session. Never replay input
    // or clear a publication. The next ordinary capture must pass all checks again.
    private void TrackCacheRecovery<T>(Channel<T> channel, string stage, Exception error) where T : class
    {
        if (reader is not IWowWakeSource source || _uiReloadInProgress || HasPendingTrade()) return;
        ulong address;
        if (error is WowDmaShortReadException dma && dma.Data["panelFrame"] is null &&
            (stage == "prepare_session" || ReferenceEquals(channel, World) || ReferenceEquals(channel, StartupCatalog)))
            address = dma.Address;
        else if ((ReferenceEquals(channel, PricedDiscardList) || ReferenceEquals(channel, DiscardList)) &&
                 error.Data["inventoryObjectTypeAddress"] is ulong itemAddress)
            address = itemAddress;
        else return;

        var now = _accountClock.GetTimestamp();
        if (!_cacheFailures.TryGetValue(channel.Name, out var fault) || fault.Address != address ||
            _accountClock.GetElapsedTime(fault.Last, now) > WaitGap)
        {
            _cacheFailures[channel.Name] = (address, now, now);
            return;
        }
        _cacheFailures[channel.Name] = (address, fault.Start, now);
        if (_accountClock.GetElapsedTime(fault.Start, now) < CommonRecovery.Trigger ||
            _lastCacheRefresh is { } last && _accountClock.GetElapsedTime(last, now) < CommonRecovery.Passive) return;
        _lastCacheRefresh = now;
        string? pageType = null;
        // Cross-page failures don't identify which page was missing.
        if (ReferenceEquals(channel, StartupCatalog) && GetPublication(StartupCatalog) is null &&
            error is WowDmaShortReadException read && read.RequestedBytes <= 4096 - (int)(address & 0xfff) &&
            (_lastStartupPageCheck is not { } lastCheck || _accountClock.GetElapsedTime(lastCheck, now) >= CommonRecovery.Cooldown))
        {
            _lastStartupPageCheck = now;
            try { pageType = source.DescribeReadPage(address); }
            catch (Exception ex) when (WowSkillMemory.IsReadIssue(ex) || ex is InvalidOperationException or ArgumentException)
            { pageType = "unknown"; }
        }
        bool refreshed;
        try { refreshed = source.RefreshUiCaches(); }
        catch (Exception ex) when (WowSkillMemory.IsReadIssue(ex) || ex is InvalidOperationException)
        { refreshed = false; }
        logger.Warn("skill.snapshot.cache_refresh", new Dictionary<string, object?>
        {
            ["channel"] = channel.Name, ["readStage"] = stage, ["processId"] = _session?.ProcessId,
            ["readAddress"] = $"0x{address:X}", ["success"] = refreshed, ["pageType"] = pageType
        });
    }

    private void CompleteBlockage(string channel)
    {
        if (!_blockages.Remove(channel, out var fault) || fault.Refreshed is null) return;
        logger.Info("recovery.ui.readable", new Dictionary<string, object?>
        {
            ["channel"] = channel, ["panelFrame"] = fault.Frame, ["panelStep"] = fault.Step,
            ["processId"] = _session?.ProcessId, ["failureCount"] = fault.Count,
            ["elapsedMs"] = _accountClock.GetElapsedTime(fault.Start).TotalMilliseconds
        });
    }

    private void TrackBlockage<T>(Channel<T> channel, Exception error, SkillGameSession session, string action) where T : class
    {
        if (_waitScope.Value is not { Press: not null } scope || reader is not IWowWakeSource source ||
            reader is not IWowHuntReloadSource or not IWowUiReloadObservationSource ||
            _uiReloadInProgress || HasPendingTrade() || channel.Partitioned ||
            channel.Name.StartsWith("recovery.", StringComparison.Ordinal) ||
            ReferenceEquals(channel, UiReload) || ReferenceEquals(channel, ReloadSafety)) return;
        while (error.InnerException is { } cause && error is not WowDmaShortReadException) error = cause;
        if (error is not WowDmaShortReadException || error.Data["panelFrame"] is not string frame ||
            error.Data["panelStep"] is not string step) return;
        var now = _accountClock.GetTimestamp();
        if (!_blockages.TryGetValue(channel.Name, out var fault) || fault.Frame != frame || fault.Step != step ||
            _accountClock.GetElapsedTime(fault.Last, now) > WaitGap)
            _blockages[channel.Name] = fault = new(_publicationGeneration, frame, step, now);
        fault.Last = now;
        fault.Count++;
        if (fault.Count < 2 || _accountClock.GetElapsedTime(fault.Start, now) < CommonRecovery.Trigger) return;
        var remedy = ReferenceEquals(channel, MailboxWindow) ? UiRemedy.Mailbox :
            ReferenceEquals(channel, TaxiMap) ? UiRemedy.Taxi :
            channel.Name.StartsWith("maintenance.auction", StringComparison.Ordinal) ? UiRemedy.Auction :
            ReferenceEquals(channel, MerchantCursor) ? UiRemedy.Merchant : CommonRecovery.Strategy(frame, step);
        if (fault.Refreshed is null)
        {
            fault.Refreshed = now;
            try { Report(source.RefreshUiCaches() ? "refresh" : "refresh_failed"); }
            catch (Exception ex) when (WowSkillMemory.IsReadIssue(ex) || ex is InvalidOperationException)
            { Report("refresh_failed"); }
            return;
        }
        if (fault.Attempted || _accountClock.GetElapsedTime(fault.Refreshed.Value, now) < CommonRecovery.Passive) return;

        // Service windows own the target identity, arrival checks and any submitted transaction.
        // Never synthesize an F press from a failed visibility read.
        if (remedy is UiRemedy.Mailbox or UiRemedy.Taxi or UiRemedy.Auction)
        {
            fault.Attempted = true;
            Report("service_owned");
            return;
        }
        if (channel.Action is not null || channel.Observe is null) return;
        scope.Common = ct => RecoverBlockageAsync(channel, session, fault, remedy, scope, Report, ct);

        void Report(string stage) => logger.Info("recovery.ui", new Dictionary<string, object?>
        {
            ["channel"] = channel.Name, ["action"] = action, ["panelFrame"] = frame, ["panelStep"] = step, ["strategy"] = remedy.ToString(),
            ["stage"] = stage, ["failureCount"] = fault.Count, ["processId"] = session.ProcessId,
            ["elapsedMs"] = _accountClock.GetElapsedTime(fault.Start).TotalMilliseconds
        });
    }

    private bool SafeUiRecovery(SkillGameSession session, Guid generation, CancellationToken token) =>
        _session == session && _publicationGeneration == generation && !HasPendingTrade() &&
        Capture(ReloadSafety, token, requireComplete: true) is { Safe: true } safety && safety.Session == session &&
        Capture(UiReload, token, requireComplete: true) is { Blocked: false, ChatEditor: 0 } ui &&
        ui.Session == session && _session == session && _publicationGeneration == generation && !HasPendingTrade();

    // A service may retry only its OPEN step. Its existing adapter still verifies the actual
    // target and distance immediately before interaction, and owns the post-input boundary.
    internal async Task<bool> PrepareServiceRetryAsync(UiRemedy service, SkillGameSession expected,
        CancellationToken token)
    {
        var channel = service switch
        {
            UiRemedy.Merchant => MerchantCursor.Name, UiRemedy.Mailbox => MailboxWindow.Name,
            UiRemedy.Auction => AuctionWindow.Name, UiRemedy.Taxi => TaxiMap.Name,
            _ => throw new ArgumentOutOfRangeException(nameof(service))
        };
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (HasPendingTrade() || _uiReloadInProgress || _sessionObserved && _session != expected) return false;
            if (!_blockages.TryGetValue(channel, out var fault) || _accountClock.GetElapsedTime(fault.Last) > WaitGap) return true;
            if (!SafeUiRecovery(expected, fault.Generation, token)) return false;
            var ready = service switch
            {
                UiRemedy.Mailbox => Capture(MailboxWindow, token, requireComplete: true) is
                    { Open: false, Blocked: false, Collecting: false, Loading: false },
                UiRemedy.Merchant => Capture(MerchantCursor, token, requireComplete: true) is
                    { BlockingPopup: false, Held: MerchantCursorItem.Empty } merchant && merchant.Merchant == Guid.Empty,
                // These services already check the current window in the same retry, before F.
                _ => true
            };
            logger.Info("recovery.service_retry", new Dictionary<string, object?>
            {
                ["strategy"] = service.ToString(), ["channel"] = channel, ["panelFrame"] = fault.Frame,
                ["processId"] = expected.ProcessId, ["ready"] = ready
            });
            return ready && !HasPendingTrade() && _session == expected && _publicationGeneration == fault.Generation;
        }
        finally { _gate.Release(); }
    }

    private async Task RecoverBlockageAsync<T>(Channel<T> channel, SkillGameSession session, Blockage fault,
        UiRemedy remedy, WaitScope scope, Action<string> report, CancellationToken token) where T : class
    {
        if (Interlocked.CompareExchange(ref _recovering, 1, 0) != 0) return;
        var claimed = false;
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!Current() || fault.Attempted || _uiReloadInProgress || _panelCloseBoundary is not null ||
                    _lastRemedy.TryGetValue(remedy, out var last) && _accountClock.GetElapsedTime(last) < CommonRecovery.Cooldown)
                    return;
                if (CapturePublication(channel, token, requireComplete: true) != null || !Current()) return;
                if (!Safe(token)) { report("unsafe"); return; }
                _uiReloadInProgress = claimed = true;
                scope.Progress?.SetUiRecovery(true);
            }
            finally { _gate.Release(); }

            var target = remedy switch
            {
                UiRemedy.Bags => WakeBags, UiRemedy.Map => WakeMap, UiRemedy.Character => WakeCharacter,
                UiRemedy.Spells => WakeSpells, _ => null
            };
            if (target != null)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(CommonRecovery.Confirmation);
                try
                {
                    if (await WakeAsync(target, limit.Token).ConfigureAwait(false)) return;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && limit.IsCancellationRequested)
                { report("confirmation_timeout"); }
            }
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (!Current() || !Safe(token)) return;
                fault.Attempted = true;
                _lastRemedy[remedy] = _accountClock.GetTimestamp();
                _uiReloadInProgress = claimed = false;
            }
            finally { _gate.Release(); }
            report("reload");
            var result = await ReloadBlockedChannelAsync(channel, session, scope, fault, token)
                .ConfigureAwait(false);
            report(result is null ? "reload_unconfirmed" : "restored");
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is IOException or InvalidOperationException or TimeoutException)
        { report("recovery_failed"); }
        finally
        {
            if (claimed) _uiReloadInProgress = false;
            scope.Progress?.SetUiRecovery(false);
            Volatile.Write(ref _recovering, 0);
        }

        bool Current() => _session == session && _publicationGeneration == fault.Generation && !HasPendingTrade() &&
            _blockages.GetValueOrDefault(channel.Name) == fault;

        bool Safe(CancellationToken ct) => Current() && SafeUiRecovery(session, fault.Generation, ct);

        async Task<bool> WakeAsync(Channel<WakePanel> target, CancellationToken ct)
        {
            var start = _accountClock.GetTimestamp();
            WowSnapshotStamp? sent = null;
            string? binding = null;
            bool closing = false;
            while (true)
            {
                if (_accountClock.GetElapsedTime(start) >= CommonRecovery.Confirmation)
                {
                    report("confirmation_timeout");
                    return false;
                }
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!Current()) { report("invalidated"); return true; }
                    if (!Safe(ct)) { report("interrupted"); return true; }
                    var next = CapturePublication(target, ct, requireComplete: true);
                    if (next is not null && Current() && (sent is null || next.Stamp.IsAfter(sent.Value)))
                    {
                        var ui = next.Value;
                        if (!ui.Safe || ui.Session != session || binding != null && ui.Key != binding)
                        { report("panel_unsafe"); return true; }
                        if (ui.Key is null) { report("binding_missing"); return false; }
                        if (ui.Open == false)
                        {
                            var restored = CapturePublication(channel, ct, requireComplete: true);
                            if (restored != null && restored.Stamp.Generation == fault.Generation)
                            { report("restored"); return true; }
                            if (sent is null) return false;
                        }
                        if (sent is null && ui.Open is null || !closing && ui.Open == true)
                        {
                            if (!Safe(ct)) { report("unsafe"); return true; }
                            closing = ui.Open == true;
                            binding = ui.Key;
                            sent = next.Stamp;
                            fault.Attempted = true;
                            _lastRemedy[remedy] = _accountClock.GetTimestamp();
                            report(closing ? "close" : "toggle");
                            if (!await scope.Press!(binding, ct).ConfigureAwait(false)) report("ack_missing");
                        }
                    }
                }
                finally { _gate.Release(); }
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }
}
