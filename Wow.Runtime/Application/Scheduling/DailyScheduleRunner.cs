using System.Text.Json;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Config;

namespace Wow.Application.Scheduling;

/// <summary>Dispatches one job's schedule and persists occurrence and manual-pause state.</summary>
public sealed class DailyScheduleRunner
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1);
    private readonly object _activeSync = new();
    private readonly string _stateFile;
    private readonly Func<DailyScheduleDecision, CancellationToken, Task> _dispatch;
    private readonly TimeProvider _time;
    private readonly TimeSpan _retryDelay;
    private readonly IAppLogger _logger;
    private readonly string? _executionScope;
    private SavedSchedule? _saved;
    private DateTimeOffset _observedAt;
    private DateTimeOffset _retryAt;
    private volatile DailyScheduleDecision? _retryDecision;
    private int _manualRequests;
    private DailyScheduleDecision? _pendingRestart;
    private ActiveDispatch? _active;

    public bool HasPendingWork
    {
        get { lock (_activeSync) return _active is not null || _retryDecision is not null; }
    }

    public DailyScheduleRunner(string stateFile, Func<DailyScheduleDecision, CancellationToken, Task> dispatch,
        IAppLogger logger, TimeProvider? timeProvider = null, TimeSpan? retryDelay = null, string? executionScope = null)
    {
        _stateFile = Path.GetFullPath(stateFile);
        _dispatch = dispatch;
        _logger = logger;
        _executionScope = executionScope;
        _time = timeProvider ?? TimeProvider.System;
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThan(_retryDelay, TimeSpan.Zero);
        _observedAt = _time.GetUtcNow();
    }

    public async Task TickAsync(DailyScheduleSettings settings, CancellationToken token = default)
    {
        var current = settings.Normalize();
        var signature = Signature(current);
        var now = _time.GetUtcNow();
        var window = current.HasWindows ? DailySchedule.Current(current, now) : null;
        var outsideWindow = window is { Action: not DailyScheduleAction.Start };
        CancelActive(active => signature != active.Signature || window is not null &&
            (active.Action == DailyScheduleAction.Restart ? outsideWindow : active.Action != window.Action));
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false)) return;
        try
        {
            await ApplySettingsAsync(current, signature, now, token).ConfigureAwait(false);
            var observed = _observedAt;
            _observedAt = now;
            var due = DailySchedule.Decide(current, _saved!.State, observed, now);
            if (due?.Action == DailyScheduleAction.Restart) _pendingRestart = due;
            if (outsideWindow || window is not null && _pendingRestart?.Occurrence < window.Occurrence)
                _pendingRestart = null;
            var paused = _saved.State.ManualResumeAt is { } until && until > now;
            var decision = current.Enabled && !paused ? _pendingRestart ?? due : null;
            if (decision is null)
            {
                _retryDecision = null;
                return;
            }
            if (decision == _retryDecision && now < _retryAt) return;
            await DispatchAsync(current, signature, decision, now, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task SetManualPauseAsync(DailyScheduleSettings settings, bool pause, CancellationToken token = default)
    {
        var current = settings.Normalize();
        // A tick may hold the gate while loading settings, before it publishes its cancellation source.
        Interlocked.Increment(ref _manualRequests);
        try
        {
            CancelActive(_ => true);
            await _gate.WaitAsync(token).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref _manualRequests); }
        try
        {
            var now = _time.GetUtcNow();
            await ApplySettingsAsync(current, Signature(current), now, token).ConfigureAwait(false);
            var state = Copy(_saved!.State);
            state.ManualResumeAt = pause ? DailySchedule.NextResume(current, now) : null;
            if (pause && state.LastOnlineStart == DateTimeOffset.MinValue) state.LastOnlineStart = null;
            try { await SaveAsync(_saved.Signature, state, token).ConfigureAwait(false); }
            catch (Exception error) when (pause && error is IOException or UnauthorizedAccessException)
            {
                _saved = _saved with { State = state };
                _logger.Error("schedule.pause_save_failed", error);
            }
            _pendingRestart = null;
            _retryAt = default;
            _retryDecision = null;
        }
        finally { _gate.Release(); }
    }

    private string Signature(DailyScheduleSettings settings)
    {
        var value = JsonSerializer.Serialize(settings, Json);
        return _executionScope is null ? value : value + "\n" + _executionScope;
    }

    private async Task DispatchAsync(DailyScheduleSettings settings, string signature, DailyScheduleDecision decision,
        DateTimeOffset now, CancellationToken token)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var active = new ActiveDispatch(signature, decision.Action, cancellation);
        lock (_activeSync)
        {
            if (Volatile.Read(ref _manualRequests) != 0) return;
            _active = active;
        }
        try
        {
            var state = Copy(_saved!.State);
            DailySchedule.Record(state, decision);
            state.OfflineRestUntil = settings.OnlineRest && settings.OfflineRest && decision.Action == DailyScheduleAction.Exit
                ? DailySchedule.NextResume(settings, now) : null;
            // Record a fixed occurrence before dispatch so a new process cannot replay it after a crash.
            if (decision.Action == DailyScheduleAction.Restart)
                await SaveAsync(signature, state, cancellation.Token).ConfigureAwait(false);
            await _dispatch(decision, cancellation.Token).ConfigureAwait(false);
            _pendingRestart = null;
            cancellation.Token.ThrowIfCancellationRequested();
            if (decision.Action == DailyScheduleAction.Restart && settings.HasWindows)
                state.LastOnlineStart = DailySchedule.Window(settings, now).Boundary;
            await SaveAsync(signature, state, cancellation.Token).ConfigureAwait(false);
            _retryAt = default;
            _retryDecision = null;
            _logger.Info("schedule.completed", new Dictionary<string, object?>
                { ["action"] = decision.Action.ToString(), ["due"] = decision.Occurrence });
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error)
        {
            _retryAt = _time.GetUtcNow() + _retryDelay;
            _retryDecision = decision;
            _logger.Warn("schedule.retry", new Dictionary<string, object?>
                { ["action"] = decision.Action.ToString(), ["due"] = decision.Occurrence, ["error"] = error.Message });
        }
        finally
        {
            Task cancelTask;
            lock (_activeSync)
            {
                cancelTask = active.CancellationTask;
                _active = null;
            }
            try { await cancelTask.ConfigureAwait(false); }
            catch (Exception error) { _logger.Error("schedule.cancel_failed", error); }
        }
    }

    private void CancelActive(Func<ActiveDispatch, bool> shouldCancel)
    {
        lock (_activeSync)
        {
            if (_active is { } active && shouldCancel(active) && !active.Cancellation.IsCancellationRequested)
                active.CancellationTask = active.Cancellation.CancelAsync();
        }
    }

    private async Task ApplySettingsAsync(DailyScheduleSettings settings, string signature, DateTimeOffset now,
        CancellationToken token)
    {
        _saved ??= await LoadAsync(token).ConfigureAwait(false);
        if (_saved?.Signature == signature) return;
        var state = Copy(_saved?.State);
        state.LastOnlineStart = state.LastOfflineStart = state.OfflineRestUntil = null;
        state.ManualResumeAt = state.ManualResumeAt > now ? DailySchedule.NextResume(settings, now) : null;
        if (_saved is null && !settings.Enabled)
            _saved = new SavedSchedule(1, signature, state);
        else
            await SaveAsync(signature, state, token).ConfigureAwait(false);
        _pendingRestart = null;
        _retryAt = default;
        _retryDecision = null;
        _observedAt = now;
    }

    private async Task<SavedSchedule?> LoadAsync(CancellationToken token)
    {
        try
        {
            await using var stream = AtomicJsonFile.OpenRead(_stateFile);
            var saved = await JsonSerializer.DeserializeAsync<SavedSchedule>(stream, Json, token).ConfigureAwait(false);
            return saved is { Version: 1, State: not null, Signature.Length: > 0 } ? saved
                : throw new InvalidDataException("后台任务计划状态格式无效。");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException error) { throw new InvalidDataException("后台任务计划状态无法解析。", error); }
    }

    private async Task SaveAsync(string signature, DailyScheduleState state, CancellationToken token)
    {
        var saved = new SavedSchedule(1, signature, state);
        await AtomicJsonFile.WriteAsync(_stateFile, saved, Json, token).ConfigureAwait(false);
        _saved = saved;
    }

    private static DailyScheduleState Copy(DailyScheduleState? state) => new()
    {
        LastOnlineStart = state?.LastOnlineStart,
        LastOfflineStart = state?.LastOfflineStart,
        OfflineRestUntil = state?.OfflineRestUntil,
        LastRestart = state?.LastRestart,
        ManualResumeAt = state?.ManualResumeAt
    };

    private sealed record SavedSchedule(int Version, string Signature, DailyScheduleState State);
    private sealed record ActiveDispatch(string Signature, DailyScheduleAction Action, CancellationTokenSource Cancellation)
    {
        public Task CancellationTask { get; set; } = Task.CompletedTask;
    }
}
