using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    private MerchantSellUi? _maintenanceWindow;

    public Task<HuntMaintenanceSupplies> ReadSuppliesAsync(CancellationToken token, bool requireCurrent = false) =>
        snapshots.ReadMaintenanceSuppliesAsync(token, forHunt: true, requireCurrent: requireCurrent);

    public Task<CarriedArrowStock> ReadCarriedArrowsAsync(CancellationToken token) => snapshots.ReadCarriedArrowsAsync(token);

    public Task<MerchantWallet?> ReadCurrentWalletAsync(CancellationToken token) => snapshots.ReadCurrentWalletAsync(token);

    public Task<bool> TryOpenMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token) =>
        TryOpenMerchantAsync(expected, npc, retrySelection: false, token);

    internal async Task<MerchantSellUi> OpenManualMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token)
    {
        if (await TryOpenMerchantAsync(expected, npc, retrySelection: true, token).ConfigureAwait(false) &&
            _maintenanceWindow is { } opened)
            return opened;
        throw new InvalidOperationException("未能打开已绑定的清包商人，请在游戏中核对目标和交互按键。");
    }

    private async Task<bool> TryOpenMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, bool retrySelection, CancellationToken token)
    {
        await ReleaseCameraAsync().ConfigureAwait(false);
        var ui = await snapshots.ReadMerchantAsync(token, readSlots: false, forHunt: true).ConfigureAwait(false);
        if (ui.Session != expected.Session || ui.Session.Map != npc.MapId || ui.BlockingPopup ||
            ui.Held != MerchantCursorItem.Empty) return false;
        if (ui.Merchant != Guid.Empty)
        {
            if (ui.EntryId != npc.EntryId) return false;
            _maintenanceWindow = ui;
            return true;
        }

        var opened = await TryInteractAsync().ConfigureAwait(false);
        if (opened is null && retrySelection && npc.Position is { } point &&
            await FaceAsync(expected, point, (world, _) =>
                Task.FromResult(PathRecordingBuffer.Distance(world.Position.Point, point) <= MerchantInteraction.Reach), token)
                .ConfigureAwait(false) == HuntMove.Arrived)
            opened = await TryInteractAsync().ConfigureAwait(false);
        if (opened is null) return false;
        var confirmed = await WaitForMerchantAsync(expected,
            current => current.Merchant == opened && current.EntryId == npc.EntryId, token).ConfigureAwait(false);
        if (confirmed is null) return false;
        _maintenanceWindow = confirmed;
        return true;

        Task<Guid?> TryInteractAsync() => snapshots.TryMerchantInteractionAsync(expected, npc,
            async (key, cancellation) => (await input.PressKeyAsync(key, Tap, cancellation).ConfigureAwait(false)).Success, token);
    }

    public async Task<MerchantSaleResult> ServiceMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, MaintenanceSettings settings,
        MerchantServices services, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token)
    {
        if (_maintenanceWindow is not { } opened || opened.Session != expected.Session || opened.EntryId != npc.EntryId)
            throw new InvalidOperationException("没有可验证的整备商人窗口。");
        await ReleaseCameraAsync().ConfigureAwait(false);
        return await DmaMerchantSale.SellAsync(settings with { CleanupNpc = npc }, snapshots, input,
            logger ?? NoOpAppLogger.Instance, token, services, opened, keepTrading,
            limitStarterStock: CarriedArrowStock.HasStarterLimit(expected.PlayerLevel)).ConfigureAwait(false);
    }

    public async Task<bool> TryCloseMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token, bool allowInput = true)
    {
        await ReleaseCameraAsync().ConfigureAwait(false);
        var ui = await snapshots.ReadMerchantAsync(token, readSlots: false, forHunt: true).ConfigureAwait(false);
        if (ui.Session != expected.Session || ui.BlockingPopup || ui.Held != MerchantCursorItem.Empty) return false;
        if (ui.Merchant == Guid.Empty)
        {
            _maintenanceWindow = null;
            return true;
        }
        if (!allowInput || _maintenanceWindow is not { } opened || !WowSkillSnapshotProvider.SameMerchant(opened, ui) || ui.EntryId != npc.EntryId)
            return false;
        if (!await snapshots.TryCloseMerchantWindowAsync(expected, opened,
            async cancellation => (await input.PressKeyAsync("Escape", Tap, cancellation).ConfigureAwait(false)).Success, token)
            .ConfigureAwait(false)) return false;
        if (await WaitForMerchantAsync(expected, current => current.Merchant == Guid.Empty, token).ConfigureAwait(false) is null)
            return false;
        _maintenanceWindow = null;
        return true;
    }

    private async Task<MerchantSellUi?> WaitForMerchantAsync(HuntWorld expected, Func<MerchantSellUi, bool> finished,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            while (true)
            {
                var ui = await snapshots.ReadMerchantAsync(deadline.Token, readSlots: false, forHunt: true).ConfigureAwait(false);
                if (ui.Session != expected.Session || ui.BlockingPopup) return null;
                if (finished(ui)) return ui;
                await Task.Delay(80, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return null;
        }
    }
}
