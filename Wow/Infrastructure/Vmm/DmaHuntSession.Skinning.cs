using Wow.Application.Input;
using Wow.Core.Hunting;
using Wow.Core.Input;
using Wow.Core.Paths;
using Wow.Infrastructure.Paths;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale
{
    internal static async Task<bool> BuyKnifeAsync(MerchantSellUi opened, WowSkillSnapshotProvider snapshots,
        IKeyboardInput input, PointMouseMovementMode mode, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token)
    {
        var shop = await snapshots.ReadKnifeShopAsync(token).ConfigureAwait(false);
        if (shop is null || shop.Session != opened.Session || shop.Merchant != opened.Merchant ||
            shop.Controls?.ArrowOffers.FirstOrDefault(o => o.EntryId == 7005) is not { } offer) return false;
        var (ui, button) = await FindArrowButtonAsync(shop, offer, snapshots, input, mode, token).ConfigureAwait(false);
        if (ui is null || button is null) return false;
        await MoveToMerchantControlAsync(ui, button.Bounds, snapshots, input, mode, token).ConfigureAwait(false);
        await CheckTradingAsync(keepTrading, token).ConfigureAwait(false);
        return await snapshots.PurchaseKnifeAsync(ui, button,
            ct => ClickAsync(input, InputMouseButton.Right, ct), token).ConfigureAwait(false);
    }
}

internal sealed partial class DmaHuntSession
{
    public Task<SkinningTraining?> CheckSkinningAsync(HuntWorld frame, CancellationToken token) =>
        snapshots.CheckSkinningAsync(frame, token);

    public Task<bool> BuyKnifeAsync(HuntWorld frame, Func<CancellationToken, Task<bool>> keepTrading, CancellationToken token) =>
        _maintenanceWindow is { } opened && opened.Session == frame.Session
            ? DmaMerchantSale.BuyKnifeAsync(opened, snapshots, input, pointMouseMovement, keepTrading, token)
            : Task.FromResult(false);

    internal string? CampDirectoryFile { get; init; }

    public async Task<CleanupNpcBinding?> FindTrainerAsync(HuntWorld frame, CancellationToken token)
    {
        var survey = await snapshots.ReadCampNpcsAsync(token).ConfigureAwait(false);
        if (survey.Session != frame.Session) return null;
        var map = frame.Session.Map;
        var origin = frame.Position.Point;
        var nearby = survey.Npcs.Where(n => n.Services.HasFlag(CampNpcServices.Skinning)).ToArray();
        var found = SkinningTraining.Nearest(nearby, map, origin);
        if (CampDirectoryFile is not { } file) return found;
        try
        {
            var directory = new RadarNpcDatabase(file, logger);
            if (found != null)
            {
                if (!File.Exists(RadarNpcCollector.PassiveOff(file)))
                    directory.Save(nearby, DateTimeOffset.UtcNow, recordBlocks: false);
                return found;
            }
            // A past observation is a route hint only. TrainAsync requires a live friendly match on arrival.
            var local = directory.Load(map).Where(n => PathRecordingBuffer.Distance(origin, n.Position) <= 400);
            return SkinningTraining.Nearest(local, map, origin);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            logger?.Warn("hunt.skinning.directory", new Dictionary<string, object?> { ["reason"] = ex.Message });
            return found;
        }
    }

    public async Task<bool> TrainAsync(HuntWorld frame, CleanupNpcBinding trainer, CancellationToken token)
    {
        var session = frame.Session;
        var survey = await snapshots.ReadCampNpcsAsync(token).ConfigureAwait(false);
        var npc = survey.Npcs.FirstOrDefault(n => n.EntryId == trainer.EntryId && n.Services.HasFlag(CampNpcServices.Skinning)
            && PathRecordingBuffer.Distance(n.Position, frame.Position.Point) <= MerchantInteraction.Reach);
        if (npc is null || survey.Session != session) return false;
        await ReleaseCameraAsync().ConfigureAwait(false);
        var initial = await snapshots.ReadTrainerAsync(session, token).ConfigureAwait(false);
        if (initial is null || initial.Blocked) return false;
        if (!initial.Open && await FaceAsync(frame, npc.Position, (world, _) =>
            Task.FromResult(world.Session == session && world.Life == HuntLife.Alive), token, true).ConfigureAwait(false)
            != HuntMove.Arrived) return false;
        var selected = false;
        var interacted = false;
        var chose = false;
        async Task Press(string key, CancellationToken ct) =>
            await input.PressKeyAsync(key, Tap, ct).ConfigureAwait(false);
        Task Click(CancellationToken ct) => ClickServiceAsync(ct);
        for (var step = 0; step < 16; step++)
        {
            var ui = await snapshots.ReadTrainerAsync(session, token).ConfigureAwait(false);
            if (ui is null || ui.Blocked || ui.Title != null && ui.Title != npc.Name) return false;
            if (!ui.Open)
            {
                if (!interacted) interacted = await snapshots.TrainerActionAsync(ui, npc, default, Press, Click, token).ConfigureAwait(false);
            }
            else if (!ui.Gossip.IsEmpty && !chose || ui.Apprentice && (!ui.Accept.IsEmpty || !ui.Train.IsEmpty || !selected))
            {
                var target = !ui.Accept.IsEmpty ? ui.Accept : !ui.Gossip.IsEmpty ? ui.Gossip : ui.Train.IsEmpty ? ui.Row : ui.Train;
                var timeout = TimeSpan.FromSeconds(5);
                var mover = new FeedbackMouseMover(input, async ct =>
                {
                    var current = await snapshots.ReadTrainerAsync(session, ct).ConfigureAwait(false);
                    return current != null && current == (ui with { Cursor = current.Cursor })
                        ? current.Cursor : throw new IOException("训练窗口发生变化");
                }, confirmationTimeout: timeout, movementMode: pointMouseMovement, logger: logger, context: "skinning");
                await mover.MoveIntoAsync(target, timeout, token).ConfigureAwait(false);
                var ok = await snapshots.TrainerActionAsync(ui, npc, target, Press, Click, token).ConfigureAwait(false);
                if (!ok && target == ui.Train && await snapshots.ReadTrainerAsync(session, token).ConfigureAwait(false)
                    is { Accept.IsEmpty: false }) continue;
                if (target == ui.Accept || target == ui.Train || !ok)
                {
                    await CloseAsync().ConfigureAwait(false);
                    return ok;
                }
                if (target == ui.Row) selected = true;
                else chose = true;
            }
            await Task.Delay(350, token).ConfigureAwait(false);
        }
        await CloseAsync().ConfigureAwait(false);
        return false;

        async Task CloseAsync()
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (await snapshots.ReadTrainerAsync(session, token).ConfigureAwait(false) is not { Open: true } ui ||
                    !ui.Accept.IsEmpty) return;
                if (await snapshots.TrainerActionAsync(ui, npc, default, Press, Click, token, close: true).ConfigureAwait(false))
                    return;
                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }
    }
}
