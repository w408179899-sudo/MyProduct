using Wow.Application.Input;
using Wow.Core.Paths;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record VendorDialog(SkillGameSession Session, CursorSnapshot Cursor, RecoveryButton? Goods);

internal sealed partial class WowRecoveryUi
{
    internal VendorDialog ReadVendorDialog(SkillGameSession session, CancellationToken token)
    {
        var (_, globals, viewport) = ReadViewport();
        if (ShownDialogs(globals).Length > 0 || HasManagedPanel(globals, "TradeFrame", "MailFrame", "MerchantFrame"))
            return new(session, viewport.Cursor, null);
        var gossip = ReadGossipButton(globals, viewport, (option, _) =>
        {
            if (NumberField(option, "icon") != 132060 || NumberField(option, "status") != 0) return false;
            if (NumberField(option, "gossipOptionID") == 95329) return true;
            var name = Get(option, "name");
            return name.Kind == String && Text(name) is "我想要看看你卖的货物。" or "我想看看你卖的货物。" or "Let me browse your goods.";
        }, token);
        return new(session, viewport.Cursor, gossip.Button);
    }
}

internal interface IVendorDialogSource
{
    SkillObservation<VendorDialog> ObserveVendorDialog(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillReader : IVendorDialogSource
{
    public SkillObservation<VendorDialog> ObserveVendorDialog(SkillGameSession session, CancellationToken token) =>
        new((_recoveryUi ??= new(_memory)).ReadVendorDialog(session, token), true);
}

internal sealed partial class WowSkillSnapshotProvider
{
    internal bool SupportsVendorDialog => reader is IVendorDialogSource;
    private static readonly Channel<VendorDialog> GoodsDialog = new("maintenance.vendor_dialog",
        (source, session, _, token) => ((IVendorDialogSource)source).ObserveVendorDialog(session, token));

    internal Task<VendorDialog> ReadVendorDialogAsync(CancellationToken token) => ReadAsync(GoodsDialog, token);

    internal async Task<bool> TryChooseGoodsAsync(HuntWorld expected, CleanupNpcBinding npc, Guid merchant,
        RecoveryButton goods, Func<CancellationToken, Task> click, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var target = CaptureComplete(MerchantInteractionTarget, token);
            if (target is null || target.Session != expected.Session || target.Target != merchant ||
                !target.CanInteractWith(npc)) return false;
            var ui = CaptureComplete(GoodsDialog, token);
            if (ui is null || ui.Session != expected.Session || ui.Goods != goods ||
                !goods.Bounds.Contains(ui.Cursor.Position)) return false;
            await click(token).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }
}

internal sealed partial class DmaHuntSession
{
    private async Task<bool> ChooseGoodsAsync(HuntWorld expected, CleanupNpcBinding npc, Guid merchant, CancellationToken token)
    {
        var dialog = await snapshots.ReadVendorDialogAsync(token).ConfigureAwait(false);
        if (dialog.Session != expected.Session || dialog.Goods is not { } goods) return false;
        var timeout = TimeSpan.FromSeconds(6);
        var mover = new FeedbackMouseMover(input, async cancel =>
        {
            var ui = await snapshots.ReadVendorDialogAsync(cancel).ConfigureAwait(false);
            return ui.Session == expected.Session && ui.Goods == goods ? ui.Cursor : throw new IOException("商人对话已改变。");
        }, confirmationTimeout: timeout, movementMode: pointMouseMovement, logger: logger, context: "vendor");
        await mover.MoveIntoAsync(goods.Bounds, timeout, token).ConfigureAwait(false);
        if (!await snapshots.TryChooseGoodsAsync(expected, npc, merchant, goods, ct => ClickServiceAsync(ct), token)
            .ConfigureAwait(false)) return false;
        logger?.Info("maintenance.vendor.goods_selected");
        return true;
    }
}
