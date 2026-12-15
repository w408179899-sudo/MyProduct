using Wow.Core.Hunting;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    public async Task<bool?> TryReadBrokenEquipmentForRecoveryAsync(HuntWorld expected, CancellationToken token)
    {
        var equipment = await snapshots.TryReadRecoveryEquipmentAsync(expected.Session, token).ConfigureAwait(false);
        return equipment?.Session == expected.Session ? equipment.Broken : null;
    }

    public async Task<HuntSpiritHealer?> TryReadSpiritHealerAsync(HuntWorld expected, CancellationToken token)
    {
        var healer = await snapshots.TryReadSpiritHealerAsync(expected.Session, token).ConfigureAwait(false);
        return healer?.Session == expected.Session ? healer.Healer : null;
    }

    public async Task<bool> TryInteractWithSpiritHealerAsync(HuntWorld expected, HuntSpiritHealer healer, CancellationToken token)
    {
        if (!healer.InReach(expected) || !healer.IsInteractionTarget) return false;
        await ReleaseCameraAsync().ConfigureAwait(false);
        return await snapshots.TryInteractSpiritHealerAsync(expected, healer, async cancellation =>
        {
            await input.PressKeyAsync(HuntWorld.InteractionKey, Tap, cancellation).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
    }

    public async Task<SpiritHealerProgress> TryAdvanceSpiritHealerAsync(HuntWorld expected, HuntSpiritHealer healer,
        SpiritHealerProgress previous, CancellationToken token)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        if (!healer.InReach(expected) || previous == SpiritHealerProgress.ResurrectionRequested) return SpiritHealerProgress.None;
        var ui = await snapshots.TryReadSpiritHealerUiAsync(expected.Session, token).ConfigureAwait(false);
        if (ui?.Session != expected.Session) return SpiritHealerProgress.None;
        if (ui.SpiritHealer is not null &&
            await ClickResurrectionPopupAsync(expected, HuntInput.ConfirmSpiritHealer, token, healer).ConfigureAwait(false))
            return SpiritHealerProgress.ResurrectionRequested;
        if (previous != SpiritHealerProgress.WarningAccepted && ui.SpiritHealerWarning is not null &&
            await ClickResurrectionPopupAsync(expected, HuntInput.AcceptSpiritHealerWarning, token, healer).ConfigureAwait(false))
            return SpiritHealerProgress.WarningAccepted;
        if (previous == SpiritHealerProgress.None && ui.SpiritHealerOption is not null &&
            await ClickResurrectionPopupAsync(expected, HuntInput.SelectSpiritHealerOption, token, healer).ConfigureAwait(false))
            return SpiritHealerProgress.OptionSelected;
        return SpiritHealerProgress.None;
    }
}
