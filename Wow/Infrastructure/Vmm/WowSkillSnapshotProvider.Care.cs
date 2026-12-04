using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<HuntCareSnapshot> Care = new("hunt.care",
        (source, session, _, token) => ((IWowHuntCareObservationSource)source).ObserveCare(session, token), MergeCare);

    internal Task<HuntCareSnapshot> ReadCareAsync(CancellationToken token, bool forHunt = false) =>
        forHunt ? ReadForHuntAsync(Care, token) : ReadAsync(Care, token);

    internal static bool HasCareVitals(HuntCareSnapshot snapshot) =>
        HasData(snapshot.Player) && (snapshot.Pet is null || HasData(snapshot.Pet));

    private static bool HasData(CareUnit unit) => unit is { Health: not null, Mana: not null, Auras: not null };

    internal Task<bool> TryCareActionAsync(HuntCareSnapshot expected, CareRule rule, CancellationToken token)
    {
        var key = expected.ReadyKey(rule);
        return key is null ? Task.FromResult(false) : TryCareInputAsync(expected, key, now =>
            now.Recipient(rule)?.Id == expected.Recipient(rule)?.Id && now.ReadyKey(rule) == key, token);
    }

    internal Task<bool> TryCarePostureAsync(HuntCareSnapshot expected, CareRestSettings rest, bool sit, CancellationToken token) =>
        TryCareInputAsync(expected, rest.ToggleKey,
            now => sit ? now.ShouldSit(rest) && (now.NeedsPlayerRest(rest) || now.Pet?.Id == expected.Pet?.Id) : !now.Casting,
            token);

    private async Task<bool> TryCareInputAsync(HuntCareSnapshot expected, string key, Func<HuntCareSnapshot, bool> canDispatch,
        CancellationToken token)
    {
        if (keyboard is null || !KmBoxNetKeyboardInput.SupportsKey(key)) return false;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var observed = Capture(Care, token, attempt => canDispatch(attempt.Value));
            if (observed is null || observed.Session != expected.Session || observed.Life != HuntLife.Alive ||
                !canDispatch(observed))
                return false;
            token.ThrowIfCancellationRequested();
            var result = await keyboard.PressKeyAsync(key, TimeSpan.FromMilliseconds(45), token).ConfigureAwait(false);
            if (!result.Success) logger.Warn("hunt.care.input_unacknowledged");
            return true;
        }
        finally { _gate.Release(); }
    }

    private static HuntCareSnapshot MergeCare(SkillObservation<HuntCareSnapshot> observation, HuntCareSnapshot prior)
    {
        var now = observation.Value;
        if (now.Life != HuntLife.Alive || prior.Life != HuntLife.Alive) return now;
        return now with
        {
            Player = MergeUnit(now.Player, prior.Player),
            Pet = now.Pet is { } pet ? MergeUnit(pet, prior.Pet) : null,
            ReadyKeys = prior.ReadyKeys.SetItems(now.ReadyKeys)
        };

        static CareUnit MergeUnit(CareUnit now, CareUnit? prior) => prior?.Id == now.Id
            ? now with { Health = now.Health ?? prior.Health, Mana = now.Mana ?? prior.Mana, Auras = now.Auras ?? prior.Auras }
            : now;
    }
}
