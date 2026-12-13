using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Core.Hunting;

internal sealed record HuntSpiritHealer(SkillGameSession Session, Guid Id, uint EntryId, string Name, HuntRoutePoint Position,
    bool IsInteractionTarget = false)
{
    internal const double InteractReach = 4.5;

    internal bool InReach(HuntWorld world) => world.Life == HuntLife.Ghost && world.Session == Session &&
        PathRecordingBuffer.Distance(world.Position.Point, Position) <= InteractReach;
}

internal enum SpiritHealerProgress { None, OptionSelected, WarningAccepted, ResurrectionRequested }

internal interface ISpiritHealerRecoverySession
{
    Task<bool?> TryReadBrokenEquipmentForRecoveryAsync(HuntWorld expected, CancellationToken token);
    Task<HuntSpiritHealer?> TryReadSpiritHealerAsync(HuntWorld expected, CancellationToken token);
    Task<bool> TryInteractWithSpiritHealerAsync(HuntWorld expected, HuntSpiritHealer healer, CancellationToken token);
    Task<SpiritHealerProgress> TryAdvanceSpiritHealerAsync(HuntWorld expected, HuntSpiritHealer healer,
        SpiritHealerProgress previous, CancellationToken token);
}
