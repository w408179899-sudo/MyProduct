using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;
using Wow.Infrastructure.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaHuntSession
{
    private MerchantSellUi? _maintenanceWindow;
    private AuctionWindowUi? _auctionWindow;

    public async Task<MaintenanceDirectory?> ReadDirectoryAsync(HuntWorld frame, CancellationToken token)
    {
        var survey = await snapshots.ReadCampNpcsAsync(token).ConfigureAwait(false);
        if (survey.Session != frame.Session || frame.Position.MapId != frame.Session.Map) return null;
        return RadarNpcDatabase.MaintenanceSites(CampDirectoryFile, logger, frame.Session.Map, survey.Npcs);
    }

    public bool HasPendingTrade => snapshots.HasPendingTrade();

    public Task<bool> ReconcileTradeOnceAsync(HuntWorld expected, CancellationToken token) =>
        snapshots.ReconcileTradeAsync(expected.Session, token, wait: false);

    internal async Task ReconcileTradeOnStartAsync(Func<CancellationToken, Task> releaseInput, CancellationToken token)
    {
        if (await snapshots.PublishedTradeSessionAsync(token).ConfigureAwait(false) is { } session)
        {
            if (!await snapshots.ReconcileTradeAsync(session, token, wait: false).ConfigureAwait(false))
                logger?.Warn("maintenance.trade.deferred");
            return;
        }
        var missedWorld = false;
        while (true)
        {
            try
            {
                HuntWorld? world = null;
                await RunStepAsync(async ct => { world = (await snapshots.ReadHuntWorldPublicationAsync(ct).ConfigureAwait(false)).Value; }, token)
                    .ConfigureAwait(false);
                if (!await ReconcileTradeOnceAsync(world!, token).ConfigureAwait(false))
                    logger?.Warn("maintenance.trade.deferred");
                return;
            }
            catch (HuntSnapshotTimeoutException error)
            {
                await releaseInput(token).ConfigureAwait(false);
                if (missedWorld && error.MissingInitialWorldObjects && !snapshots.HasPendingTrade()) throw;
                missedWorld = error.MissingInitialWorldObjects;
            }
            await Task.Delay(500, token).ConfigureAwait(false);
        }
    }

    public Task<bool?> TryHasFreeSlotAsync(SkillGameSession session, CancellationToken token) =>
        snapshots.TryHasFreeSlotAsync(session, token);

    public string? LastEquipmentSignature { get; private set; }

    public async Task<bool> NeedsEquipmentRepairAsync(HuntWorld expected, CancellationToken token)
    {
        var equipment = await snapshots.ReadHuntEquipmentDurabilityAsync(token).ConfigureAwait(false);
        if (equipment.Session != expected.Session) throw new IOException("核对装备耐久时角色会话已变化。");
        LastEquipmentSignature = equipment.EquipmentSignature;
        return equipment.NeedsRepair;
    }

    public Task<HuntMaintenanceSupplies> ReadSuppliesAsync(CancellationToken token) =>
        snapshots.ReadMaintenanceSuppliesAsync(token, forHunt: true);

    public Task<HuntMaintenanceCheck> ReadMaintenanceCheckAsync(CancellationToken token) =>
        snapshots.ReadMaintenanceCheckAsync(token);

    public Task<QuiverArrowStock?> ReadRefillQuiverAsync(SkillGameSession expected, CancellationToken token) =>
        snapshots.ReadRefillQuiverAsync(expected, token);

    public Task<CarriedArrowStock> ReadCarriedArrowsAsync(CancellationToken token) => snapshots.ReadCarriedArrowsAsync(token);

    public Task<EquippedRangedWeapon> ReadRangedWeaponAsync(CancellationToken token) => snapshots.ReadRangedWeaponAsync(token);

    public Task<CombatAmmoState> ReadCombatAmmoAsync(CancellationToken token) => snapshots.ReadCombatAmmoAsync(token);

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
        await ClosePanelAsync(token).ConfigureAwait(false);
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

        var city = npc == StormwindMaintenance.Merchant || npc == OrgrimmarMaintenance.Merchant ||
            npc == IronforgeMaintenance.Gun || npc == IronforgeMaintenance.Bow;
        if (city && npc.Position is { } merchant &&
            await FaceAsync(expected, merchant, (world, _) =>
                Task.FromResult(PathRecordingBuffer.Distance(world.Position.Point, merchant) <= MerchantInteraction.Reach),
                token, true).ConfigureAwait(false) != HuntMove.Arrived) return false;
        var selected = false;
        var opened = await TryInteractAsync().ConfigureAwait(false);
        if (opened is null && selected && (retrySelection || city))
        {
            await Task.Delay(InputTiming.MerchantSelection(), token).ConfigureAwait(false);
            if (!await snapshots.PrepareServiceRetryAsync(UiRemedy.Merchant, expected.Session, token)
                .ConfigureAwait(false)) return false;
            opened = await TryInteractAsync().ConfigureAwait(false);
        }
        if (opened is null && retrySelection && !selected && !city && npc.Position is { } point &&
            await FaceAsync(expected, point, (world, _) =>
                Task.FromResult(PathRecordingBuffer.Distance(world.Position.Point, point) <= MerchantInteraction.Reach), token)
                .ConfigureAwait(false) == HuntMove.Arrived)
            opened = await TryInteractAsync().ConfigureAwait(false);
        if (opened is null) return false;
        var confirmed = await WaitForMerchantAsync(expected,
            current => current.Merchant == opened && current.EntryId == npc.EntryId, token).ConfigureAwait(false);
        if (confirmed is null && snapshots.SupportsVendorDialog &&
            await ChooseGoodsAsync(expected, npc, opened.Value, token).ConfigureAwait(false))
        {
            confirmed = await WaitForMerchantAsync(expected,
                current => current.Merchant == opened && current.EntryId == npc.EntryId, token).ConfigureAwait(false);
        }
        if (confirmed is null && await TryInteractAsync(opened).ConfigureAwait(false) == opened)
            confirmed = await WaitForMerchantAsync(expected,
                current => current.Merchant == opened && current.EntryId == npc.EntryId, token).ConfigureAwait(false);
        if (confirmed is null) return false;
        _maintenanceWindow = confirmed;
        return true;

        Task<Guid?> TryInteractAsync(Guid? retryTarget = null) => snapshots.TryMerchantInteractionAsync(expected, npc,
            async (key, cancellation) =>
            {
                if (key != HuntWorld.InteractionKey)
                {
                    if (selected) return false;
                    selected = true;
                }
                return (await input.PressKeyAsync(key, Tap, cancellation).ConfigureAwait(false)).Success;
            }, token, retryTarget);
    }

    public async Task<MerchantSaleResult> ServiceMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, MaintenanceSettings settings,
        MerchantServices services, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        if (_maintenanceWindow is not { } opened || opened.Session != expected.Session || opened.EntryId != npc.EntryId)
            throw new InvalidOperationException("没有可验证的整备商人窗口。");
        await ReleaseCameraAsync().ConfigureAwait(false);
        return await DmaMerchantSale.SellAsync(settings with { CleanupNpc = npc }, snapshots, input,
            logger ?? NoOpAppLogger.Instance, token, services, opened, keepTrading,
            limitStarterStock: CarriedArrowStock.HasStarterLimit(expected.PlayerLevel), pointMouseMovement: pointMouseMovement,
            reportActivity: reportActivity)
            .ConfigureAwait(false);
    }

    public Task<bool> TryCloseMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, CancellationToken token, bool allowInput = true) =>
        TryCloseMerchantAsync(expected, npc, _maintenanceWindow, token, allowInput);

    public Task<BagInventory?> ReadQualityListingAsync(SkillGameSession session, CancellationToken token) =>
        snapshots.ReadListingInventoryAsync(session, token, includeQuality: true);

    public Task<BagInventory?> ReadListingInventoryAsync(SkillGameSession session, CancellationToken token) =>
        snapshots.ReadListingInventoryAsync(session, token);

    public BagFilterSettings CurrentAuctionRules(BagFilterSettings filter) => snapshots.CurrentRules(filter);

    public async Task<AuctionListingResult> ServiceAuctionAsync(HuntWorld expected, CleanupNpcBinding npc,
        BagFilterSettings filter, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        _auctionWindow = null;
        await DmaMerchantSale.FaceAuctioneerAsync(npc, expected, this, token).ConfigureAwait(false);
        filter = snapshots.CurrentRules(filter);
        if (!filter.HasAuctionRules) return new AuctionListingResult(0, 0, 0) { WindowClosed = true };
        if (!await keepTrading(token).ConfigureAwait(false))
            return new(0, 0, 0, Failure: "角色状态变化，未打开拍卖行。");

        var result = await new DmaAuctionListing(snapshots, input, logger, pointMouseMovement, this)
            .ListAsync(expected, npc, filter, token, keepTrading, opened => _auctionWindow = opened).ConfigureAwait(false);
        if (result.WindowClosed == true) _auctionWindow = null;
        return result;
    }

    internal async Task<HuntWorld?> ReloadAuctionAsync(HuntWorld arrived, CleanupNpcBinding npc, bool opening,
        CancellationToken token)
    {
        if (input is not ITextInput || npc.Position is not { } position || snapshots.HasPendingTrade()) return null;
        var restored = await snapshots.RecoverAuctionWindowAsync(arrived.Session, position, opening,
            (verify, cancel) => ReloadGameUiAsync(verify, cancel), token).ConfigureAwait(false);
        if (restored is not { Window.IsEmpty: true, Blocked: false } || snapshots.HasPendingTrade()) return null;
        var current = await ReadServiceWorldAsync(token).ConfigureAwait(false);
        if (current.Session != arrived.Session || current.Target is { Defending: true, Health: > 0 }) return null;
        await DmaMerchantSale.FaceAuctioneerAsync(npc, current, this, token).ConfigureAwait(false);
        return current;
    }

    public bool HasRegisteredAuction(HuntWorld expected) =>
        snapshots.RegisteredItem(expected.Session) is not null && !snapshots.HasPendingTrade();

    public async Task<bool> TryConfirmPendingAuctionAsync(HuntWorld expected, CancellationToken token) =>
        await snapshots.ConfirmPendingAuctionAsync(expected.Session, token, wait: false).ConfigureAwait(false) is not null;

    public async Task<bool> TryCloseAuctionAsync(HuntWorld expected, bool allowInput, CancellationToken token)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        if (snapshots.PendingAuctionItem(expected.Session) is not null &&
            (!allowInput || !await TryConfirmPendingAuctionAsync(expected, token).ConfigureAwait(false))) return false;
        var current = await snapshots.ReadAuctionWindowAsync(expected.Session, token).ConfigureAwait(false);
        if (current is null || current.Blocked) return false;

        if (allowInput && _auctionWindow is null && !current.Window.IsEmpty) _auctionWindow = current;
        var closed = current.Window.IsEmpty || allowInput && _auctionWindow is { } opened && opened.Session == expected.Session &&
            await new DmaAuctionListing(snapshots, input, logger, pointMouseMovement)
                .TryCloseAsync(opened, token).ConfigureAwait(false);
        if (closed) _auctionWindow = null;
        return closed;
    }

    internal Task<bool> TryCloseManualMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, MerchantSellUi opened, CancellationToken token) =>
        TryCloseMerchantAsync(expected, npc, opened, token, allowInput: true);

    private async Task<bool> TryCloseMerchantAsync(HuntWorld expected, CleanupNpcBinding npc, MerchantSellUi? opened,
        CancellationToken token, bool allowInput)
    {
        await ClosePanelAsync(token).ConfigureAwait(false);
        await ReleaseCameraAsync().ConfigureAwait(false);
        var ui = await snapshots.ReadMerchantAsync(token, readSlots: false, forHunt: true).ConfigureAwait(false);
        if (ui.Session != expected.Session || ui.BlockingPopup || ui.Held != MerchantCursorItem.Empty) return false;
        if (ui.Merchant == Guid.Empty)
        {
            _maintenanceWindow = null;
            return true;
        }
        if (opened is null && ui.EntryId == npc.EntryId) opened = ui;
        if (!allowInput || opened is null || !WowSkillSnapshotProvider.SameMerchant(opened, ui) || ui.EntryId != npc.EntryId)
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
