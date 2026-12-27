using System.Collections.Immutable;
using System.Numerics;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record NearbyPlayers(SkillGameSession Session, ImmutableDictionary<Guid, float> Distances)
{
    internal ImmutableDictionary<Guid, HuntRoutePoint> Positions { get; init; } = ImmutableDictionary<Guid, HuntRoutePoint>.Empty;
    internal bool Within(int yards) => Distances.Any(pair => pair.Key != Session.Player && pair.Value <= yards);
}

internal interface IWowPlayerSource
{
    SkillObservation<NearbyPlayers> ObservePlayers(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader : IWowPlayerSource
{
    public SkillObservation<NearbyPlayers> ObservePlayers(SkillGameSession session, CancellationToken token) =>
        _units.ReadPlayers(session, token);
}

internal sealed partial class WowSkillUnits
{
    internal SkillObservation<NearbyPlayers> ReadPlayers(SkillGameSession session, CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var origin = Position(player);
        var header = memory.ReadUncached(manager + 0x60, 16);
        var count = BoundedCount(ReadUInt64LittleEndian(header), 524288);
        var address = Pointer(header.AsSpan(8));
        var rows = memory.ReadUncached(address, count * 32);
        var result = ImmutableDictionary.CreateBuilder<Guid, float>();
        var positions = ImmutableDictionary.CreateBuilder<Guid, HuntRoutePoint>();
        var seen = new HashSet<Guid>();
        var complete = true;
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
            memory.ReadUncached(manager + 0x60, 16).AsSpan().SequenceEqual(header), "玩家表已变化。");
        return new(new(session, result.ToImmutable()) { Positions = positions.ToImmutable() }, complete);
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
