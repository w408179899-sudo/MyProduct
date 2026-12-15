using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record SpiritHealerReadings(HuntRoutePoint Position, Guid SoftTarget, Guid Selected,
    IReadOnlyList<HuntSpiritHealer> Candidates);

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<RecoveryEquipmentObservation> RecoveryEquipment = new("hunt.recovery_equipment",
        (source, session, _, token) => ((IWowSpiritHealerObservationSource)source).ObserveRecoveryEquipment(session, token));
    private static readonly Channel<SpiritHealerObservation> SpiritHealer = new("hunt.spirit_healer",
        (source, session, _, token) => ((IWowSpiritHealerObservationSource)source).ObserveSpiritHealer(session, token));
    private static readonly Channel<SpiritHealerReadings> SpiritHealerFacts = new("hunt.spirit_healer_candidates", null);
    private static readonly Channel<HuntRecoveryUi> SpiritHealerUi = new("hunt.spirit_healer_ui",
        (source, session, _, token) => ((IWowSpiritHealerObservationSource)source).ObserveSpiritHealerUi(session, token));

    private static HuntSpiritHealer? SelectSpiritHealer(PublishedWowSnapshot<SpiritHealerReadings> publication)
    {
        var facts = publication.Value;
        var selected = facts.Candidates.FirstOrDefault(candidate => candidate.Id == facts.SoftTarget) ??
            facts.Candidates.FirstOrDefault(candidate => candidate.Id == facts.Selected) ??
            facts.Candidates.Reverse().MinBy(candidate => PathRecordingBuffer.Distance(facts.Position, candidate.Position));
        var interact = facts.SoftTarget != Guid.Empty ? facts.SoftTarget : facts.Selected;
        return selected is { } healer ? healer with { IsInteractionTarget = healer.Id == interact } : null;
    }

    internal Task<RecoveryEquipmentObservation?> TryReadRecoveryEquipmentAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(RecoveryEquipment, session, token);

    internal Task<RecoveryEquipmentObservation> ReadHuntEquipmentDurabilityAsync(CancellationToken token) =>
        ReadForHuntAsync(RecoveryEquipment, token);

    internal Task<SpiritHealerObservation?> TryReadSpiritHealerAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(SpiritHealer, session, token);

    internal Task<HuntRecoveryUi?> TryReadSpiritHealerUiAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(SpiritHealerUi, session, token);

    internal async Task<bool> TryInteractSpiritHealerAsync(HuntWorld expected, HuntSpiritHealer healer,
        Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Capture(World, token) is not { } world || world.Session != expected.Session ||
                !TryVerifySpiritHealer(world, healer, token, out var current) || !current.IsInteractionTarget ||
                Capture(SpiritHealerUi, token) is not { GossipOpen: false, PopupOpen: false } ui ||
                ui.Session != expected.Session) return false;
            await dispatch(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    private bool TryVerifySpiritHealer(HuntWorld world, HuntSpiritHealer expected, CancellationToken token,
        out HuntSpiritHealer verified)
    {
        verified = null!;
        if (!expected.InReach(world) || Capture(SpiritHealer, token)?.Healer is not { } current ||
            current.Id != expected.Id || current.EntryId != expected.EntryId || !current.InReach(world)) return false;
        verified = current;
        return true;
    }
}
