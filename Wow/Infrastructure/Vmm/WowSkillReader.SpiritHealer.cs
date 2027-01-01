using Wow.Core.Hunting;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record RecoveryEquipmentObservation(SkillGameSession Session, bool Broken, bool NeedsRepair,
    string? EquipmentSignature = null);
internal sealed record SpiritHealerObservation(SkillGameSession Session, HuntSpiritHealer? Healer);
internal interface IWowEquippedDurabilitySource
{
    SkillObservation<RecoveryEquipmentObservation> ObserveRecoveryEquipment(SkillGameSession session, CancellationToken token);
}

internal interface IWowSpiritHealerObservationSource : IWowEquippedDurabilitySource
{
    SkillObservation<SpiritHealerObservation> ObserveSpiritHealer(SkillGameSession session, CancellationToken token);
    SkillObservation<HuntRecoveryUi> ObserveSpiritHealerUi(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader : IWowSpiritHealerObservationSource
{
    private WowInventoryLayout? _equippedOnlyLayout;
    private WowInventoryLayout EquippedDurabilityLayout() =>
        _equippedOnlyLayout ??= new WowInventoryLayout(0, 0, 0).WithDurability(_memory.Relative);

    public SkillObservation<RecoveryEquipmentObservation> ObserveRecoveryEquipment(SkillGameSession session, CancellationToken token)
    {
        var layout = EquippedDurabilityLayout();
        var equipment = _units.ReadEquippedDurability(session, layout, token);
        return new(new(session, equipment.HasBrokenItem, equipment.BelowRepairThreshold, equipment.Signature), true);
    }

    public SkillObservation<SpiritHealerObservation> ObserveSpiritHealer(SkillGameSession session, CancellationToken token)
    {
        var hunt = HuntLayout(session);
        var soft = SoftInteract;
        return new(new(session, null), true)
        {
            SpiritHealers = _units.ReadSpiritHealers(session, hunt, soft, token)
        };
    }

    public SkillObservation<HuntRecoveryUi> ObserveSpiritHealerUi(SkillGameSession session, CancellationToken token) =>
        new((_recoveryUi ??= new(_memory)).Read(session, token, includeGossip: true), true);
}
