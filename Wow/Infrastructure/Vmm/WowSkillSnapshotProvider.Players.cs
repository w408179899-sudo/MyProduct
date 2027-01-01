using System.Collections.Immutable;
using System.Numerics;
using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed class ScanDevice(Action<Action> execute)
{
    // Even the optimistic whole-table pass must yield between bounded reads.
    internal Func<ulong, uint, uint, byte[]?> Bounded(Func<ulong, uint, uint, byte[]?> read) =>
        (address, size, flags) =>
        {
            const uint block = 64 * 1024;
            if (size <= block) return Read(() => read(address, size, flags));
            var bytes = new byte[size];
            for (uint offset = 0; offset < size; offset += block)
            {
                var length = Math.Min(block, size - offset);
                var part = Read(() => read(address + offset, length, flags));
                if (part is null || part.Length != length)
                    throw new WowDmaShortReadException("怪物扫描分块读取不完整。", address + offset,
                        (int)length, flags != 0 ? part?.Length : null, flags == 0 ? part?.Length : null);
                part.CopyTo(bytes, (int)offset);
            }
            return bytes;
        };

    internal T Read<T>(Func<T> read)
    {
        T result = default!;
        execute(() => result = read());
        return result;
    }
}

internal sealed record NearbyPlayers(SkillGameSession Session, ImmutableDictionary<Guid, float> Distances)
{
    internal ImmutableDictionary<Guid, HuntRoutePoint> Positions { get; init; } = ImmutableDictionary<Guid, HuntRoutePoint>.Empty;
    internal bool Within(int yards) => Distances.Any(pair => pair.Key != Session.Player && pair.Value <= yards);
}

internal interface IWowPlayerSource
{
    SkillObservation<NearbyPlayers> ObservePlayers(SkillGameSession session, CancellationToken token);

    // Prepared under the device lease. The returned scan owns its traversal state and
    // must use access for every device read. In-memory sources have no device.
    Func<SkillObservation<NearbyPlayers>> PreparePlayerScan(SkillGameSession session, CancellationToken token,
        Func<Func<byte[]>, byte[]> access) => () => ObservePlayers(session, token);
}

internal sealed partial class WowSkillReader : IWowPlayerSource
{
    public SkillObservation<NearbyPlayers> ObservePlayers(SkillGameSession session, CancellationToken token) =>
        _units.ReadPlayers(session, token);

    public Func<SkillObservation<NearbyPlayers>> PreparePlayerScan(SkillGameSession session, CancellationToken token,
        Func<Func<byte[]>, byte[]> access)
    {
        var memory = _memory;
        // Resolve the instruction while the provider still holds the device lease.
        var managerRva = memory.Layout.World.ObjectManagerRva;
        var units = new WowSkillUnits(new WowSkillMemory(session.Module, memory.Layout,
            (address, length) => access(() => memory.Read(address, length)),
            (address, length) => access(() => memory.ReadUncached(address, length))));
        return () => units.ReadPlayers(session, token, managerRva);
    }
}

internal sealed partial class WowSkillUnits
{
    internal SkillObservation<NearbyPlayers> ReadPlayers(SkillGameSession session, CancellationToken token, uint? managerRva = null)
    {
        var manager = Pointer(memory.Relative(managerRva ?? memory.Layout.World.ObjectManagerRva, 8));
        var header = memory.ReadUncached(manager + 0x60, 16);
        var count = BoundedCount(ReadUInt64LittleEndian(header), 524288);
        var address = Pointer(header.AsSpan(8));
        var rows = new byte[count * 32];
        var local = -1;
        Exception? failure = null;
        MonsterSlotReadIssue? issue = null;
        for (var index = 0; index < count;)
        {
            token.ThrowIfCancellationRequested();
            var offset = index * 32;
            var start = address + (uint)offset;
            var batch = TablePages.Batch(start, count - index, 32);
            index += batch;
            var length = batch * 32;
            try { memory.ReadUncached(start, length).CopyTo(rows, offset); }
            catch (Exception error) when (IsReadIssue(error))
            {
                failure ??= error;
                var dma = error as WowDmaShortReadException;
                issue = issue == null ? new("player_table_rows", 1, offset, length,
                    dma?.FreshBytes ?? dma?.CachedBytes, start) : issue with { IncompleteBlocks = issue.IncompleteBlocks + 1 };
                continue;
            }
            for (var slot = offset; slot < offset + length; slot += 32)
            {
                if (new Guid(rows.AsSpan(slot, 16)) != session.Player) continue;
                Require(local < 0, "玩家表出现重复的本地角色。");
                local = slot;
            }
        }
        if (local < 0 && failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        Require(local >= 0, "玩家表未包含本地角色。");
        var player = ResolveEntity(manager, session.Player, rows.AsSpan(local, 32));
        Require(Valid(player), "本地角色身份已变化。");
        var origin = Position(player);
        var result = ImmutableDictionary.CreateBuilder<Guid, float>();
        var positions = ImmutableDictionary.CreateBuilder<Guid, HuntRoutePoint>();
        var seen = new HashSet<Guid>();
        var complete = issue == null;
        var inactive = Entities.RequireObserved("EntityInactiveOffset").Value;
        for (var i = 0; i < rows.Length; i += 32)
        {
            token.ThrowIfCancellationRequested();
            var row = rows.AsSpan(i, 32);
            if (ReadUInt64LittleEndian(row[8..]) >> 58 != 2) continue;
            var id = new Guid(row[..16]);
            Require(seen.Add(id), "玩家表身份重复。");
            if (id == session.Player) continue;
            try
            {
                var entity = Pointer(row[24..]);
                if (memory.ReadUncached(entity + inactive, 1)[0] != 0) continue;
                var unit = ResolveEntity(manager, id, entity);
                var point = Position(unit);
                Require(Valid(unit) && new Guid(memory.ReadUncached(unit.Object + 16, 16)) == id &&
                    memory.ReadUncached(entity + inactive, 1)[0] == 0 &&
                    row.SequenceEqual(memory.ReadUncached(address + (uint)i, 32)), "玩家位置对应的身份已变化。");
                positions.Add(id, ToPoint(point));
                result.Add(id, Vector3.Distance(origin, point));
            }
            catch (Exception error) when (IsReadIssue(error)) { complete = false; }
        }
        Require(seen.Contains(session.Player) && Valid(player) &&
            rows.AsSpan(local, 32).SequenceEqual(memory.ReadUncached(address + (uint)local, 32)) &&
            memory.ReadUncached(manager + 0x60, 16).AsSpan().SequenceEqual(header), "玩家表已变化。");
        return new(new(session, result.ToImmutable()) { Positions = positions.ToImmutable() }, complete)
        { Issue = failure?.Message, SlotReadIssue = issue };
    }
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<NearbyPlayers> Players = new("world.players",
        (source, session, _, token) => ((IWowPlayerSource)source).ObservePlayers(session, token),
        (current, prior) => current.Value with {
            Distances = prior.Distances.SetItems(current.Value.Distances),
            Positions = prior.Positions.SetItems(current.Value.Positions)
        });

    internal Task<NearbyPlayers> ReadPlayersAsync(CancellationToken token) => ReadAsync(Players, token);

    private sealed record PlayerPublication(PublishedWowSnapshot<NearbyPlayers> Publication, long PublishedAt);
    private PlayerPublication? _lastPlayers;
    private readonly Dictionary<object, TaskCompletionSource> _activeScans = new();
    private readonly AsyncLocal<bool> _movementPlayerRefresh = new();
    private sealed class ScanInvalidatedException : Exception;

    // The channel lease spans the entire scan. Only individual native reads and
    // publication need the device. A logout recheck still owns it end to end.
    private SkillObservation<T>? Scan<T>(Channel<T> channel, SkillGameSession session, CancellationToken token,
        Func<ScanDevice, Func<SkillObservation<T>>> prepare) where T : class
    {
        if (_activeScans.ContainsKey(channel)) return null;
        var generation = _publicationGeneration;
        var previous = GetPublication(channel);
        var trace = _deviceRead;
        var deferPlayers = ReferenceEquals(channel, Players) && _movementPlayerRefresh.Value;
        var collect = prepare(new ScanDevice(Access));
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeScans.Add(channel, done);
        _deviceRead = null;
        _gate.Release();
        SkillObservation<T> result;
        try { result = collect(); }
        catch (ScanInvalidatedException) { return null; }
        finally
        {
            // Restore the outer lease even on cancellation or a failed native read.
            _gate.Wait();
            _deviceRead = trace;
            _activeScans.Remove(channel);
            done.TrySetResult();
        }
        return Current() ? result : null;

        bool Current() => generation == _publicationGeneration && _session == session &&
            ReferenceEquals(previous, GetPublication(channel));

        void Access(Action read)
        {
            _gate.Wait(token);
            // Yield once per background roster, outside the device lease. Limit the
            // delay so repeated surveys cannot starve player updates.
            if (deferPlayers && _activeScans.TryGetValue(Nearby, out var survey))
            {
                deferPlayers = false;
                _gate.Release();
                survey.Task.Wait(TimeSpan.FromMilliseconds(500), token);
                _gate.Wait(token);
            }
            try
            {
                _deviceRead = trace;
                token.ThrowIfCancellationRequested();
                if (!Current()) throw new ScanInvalidatedException();
                read();
            }
            finally
            {
                _deviceRead = null;
                _gate.Release();
            }
        }
    }

    internal async Task RefreshMovementPlayersAsync(SkillGameSession session, CancellationToken token)
    {
        // Background refreshes must not count against the hunt step's foreground wait budget.
        _waitScope.Value = null;
        _movementPlayerRefresh.Value = true;
        while (true)
        {
            await Task.Delay(300, token).ConfigureAwait(false);
            var latest = Volatile.Read(ref _lastPlayers);
            if (latest?.Publication.Value.Session == session && System.Diagnostics.Stopwatch.GetElapsedTime(latest.PublishedAt).TotalMilliseconds < 500)
                continue;
            // An already running survey should finish before starting the player read budget.
            await _gate.WaitAsync(token).ConfigureAwait(false);
            Task? active;
            try { active = _activeScans.GetValueOrDefault(Nearby)?.Task; }
            finally { _gate.Release(); }
            if (active != null) await active.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (await ReadPublishedAsync(Players, token, expectedSession: session, forHunt: true)
                        .ConfigureAwait(false) is null) return;
            }
            catch (HuntSnapshotTimeoutException error) when (error.Channel == Players.Name)
            {
                token.ThrowIfCancellationRequested();
                // Retain the last published roster until the next successful refresh.
            }
        }
    }

    internal async Task<bool> CanLogoutAsync(SkillGameSession actor, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try { return SafeUiRecovery(actor, _publicationGeneration, token); }
        finally { _gate.Release(); }
    }

    internal async Task<bool> TryLogoutAsync(SkillGameSession actor, int radius, Func<bool> authorized, CancellationToken token)
    {
        if (keyboard is not ITextInput text) return false;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var generation = _publicationGeneration;
            bool Allowed() => authorized() && _session == actor && _publicationGeneration == generation && !HasActiveTrade();
            if (!Allowed() || !SafeUiRecovery(actor, generation, token)) return false;
            var roster = CaptureInputPublication(Players, token, default, out var fields);
            if (roster?.Value is not { } players || players.Session != actor || !Allowed()) return false;
            // A different player's short read must not hide a verified nearby player.
            if (!players.Distances.Any(pair => pair.Key != actor.Player && pair.Value <= radius &&
                (fields.Complete || fields.PlayerIds?.Contains(pair.Key) == true))) return false;

            if (!(await keyboard.PressKeyAsync("Enter", InputTiming.Interaction(), token).ConfigureAwait(false)).Success) return false;
            GameUiReloadState? chat = null;
            for (var i = 0; i < 20 && Allowed(); i++)
            {
                await Task.Delay(50, token).ConfigureAwait(false);
                chat = Capture(UiReload, token, requireComplete: true);
                if (chat is { ChatEditor: not 0 }) break;
            }
            if (chat is not { Blocked: false, ChatEditor: not 0 } || chat.Session != actor || !Allowed()) return false;
            var typed = await text.TypeTextAsync("/logout", token).ConfigureAwait(false);
            if (Capture(UiReload, token, requireComplete: true) != chat || !Allowed()) return false;
            if (!typed.Success || Capture(ReloadSafety, token, requireComplete: true) is not { Safe: true })
            {
                if (Allowed()) await keyboard.PressKeyAsync("Escape", InputTiming.Interaction(), token).ConfigureAwait(false);
                return false;
            }
            if (!Allowed()) return false;
            await keyboard.PressKeyAsync("Enter", InputTiming.Interaction(), token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }
}
