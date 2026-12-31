using Wow.Core.Accounts;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Diagnostics;
using Wow.Core.Skills;

namespace Wow.Application.Hunting;

internal sealed partial class HuntController
{
    internal sealed record TripCheckpoint(HuntRoutePoint Resume, MerchantStop[] Stops, CleanupNpcBinding? Auctioneer,
        MaintenancePhase Phase, bool BagsFull = false, bool LowDurability = false, bool RefillArrows = false,
        int StopIndex = 0, int Waypoint = 0, bool MailboxVisited = false, bool UsedTaxi = false,
        bool RetryingArrows = false, bool ArrowStockLimitReached = false, bool RepairUnavailable = false,
        bool StoppedEarly = false, bool ReopenAfterClose = false, bool DeferSupplies = false,
        bool RetryAuction = false, bool CanCloseAuction = false, bool OpenAbandoned = false,
        bool Stormwind = false, bool AtReturnStation = false, string? FixedCity = null, uint ReturnStation = 0,
        bool ReturnTaxi = false);

    internal sealed record Checkpoint(Guid Player, uint Map, HuntMode Mode, TripCheckpoint? Trip,
        TaxiTravel.Flight? Flight = null, HuntRoutePoint? Home = null, uint HomeMap = 0, bool ReturnAfterFight = false,
        bool FreeStarted = false,
        HuntState? Recovery = null, bool HearthstoneTried = false,
        RoutePosition? HearthstoneResume = null, HearthstoneAttempt? Hearthstone = null, int AreaIndex = 0, HuntArea? Area = null,
        bool FromStartingPosition = false, HearthstoneWork? PendingMaintenance = null);

    private Checkpoint? _saved;
    private bool _restored;

    internal static void ResumeAfterOnlineRest(IWorkflowStore? store, SkillGameSession session, IAppLogger logger)
    {
        // The work phase has drained. Persist the new departure before a worker restart can restore idle travel.
        if (store is null) return;
        Checkpoint? saved;
        try { saved = store.Read<Checkpoint>("hunt"); }
        catch (InvalidDataException) { return; } // RestoreWorkflow handles invalid checkpoints.
        if (saved is null || saved.Player != session.Player || saved.Map != session.Map) return;
        var restart = saved.FreeStarted && (saved.Mode == HuntMode.Free || saved.Area is not null);
        if (!restart && saved.Flight is null) return;
        // A confirmed hearthstone arrival supersedes the old flight, but not the outstanding trip.
        store.Save("hunt", saved with { FreeStarted = !restart && saved.FreeStarted, Flight = null });
        logger.Info("hunt.free.restart_after_rest");
    }

    private void SaveWorkflow()
    {
        if (workflows is null || !_restored || _scope is not { } scope) return;
        var trip = _maintenanceTrip;
        var snapshot = trip is null ? null : new TripCheckpoint(trip.Resume, trip.Stops, trip.Auctioneer, trip.Phase,
            trip.BagsFull, trip.LowDurability, trip.RefillArrows, trip.StopIndex, trip.Waypoint, trip.MailboxVisited,
            trip.UsedTaxi, trip.RetryingArrows, trip.ArrowStockLimitReached, trip.RepairUnavailable, trip.StoppedEarly,
            trip.ReopenAfterClose, trip.DeferSupplies, trip.RetryAuction, trip.CanCloseAuction, trip.OpenAbandoned,
            trip.City?.Key == "Stormwind", trip.AtReturnStation, trip.City?.Key, trip.ReturnStation, trip.ReturnTaxi);
        var state = new Checkpoint(scope.Player, scope.Map, settings.Mode, snapshot, _pointTaxi?.Snapshot, _home,
            _homeMap, _returnAfterFight, _freeStarted, _recoveryState,
            _hearthstoneTried, _hearthstoneResume, _hearthstoneAttempt, _areaIndex, _area, UseStartingPosition, _hearthstoneWork);
        if (_saved == state) return;
        workflows.Save("hunt", state);
        _saved = state;
    }

    private void RestoreWorkflow(HuntWorld frame)
    {
        if (workflows is null || _restored) return;
        Checkpoint? saved;
        try { saved = workflows.Read<Checkpoint>("hunt"); }
        catch (InvalidDataException error)
        {
            _restored = true;
            logger.Warn("hunt.workflow.discarded", new Dictionary<string, object?>
            {
                ["reason"] = "invalid_checkpoint", ["error"] = error.GetBaseException().Message
            });
            return;
        }
        _restored = true;
        if (saved is null) return;
        if (saved.Player != frame.Session.Player || saved.Map != frame.Session.Map || saved.Mode != settings.Mode)
        {
            logger.Warn("hunt.workflow.discarded", new Dictionary<string, object?> { ["reason"] = "actor_map_or_mode" });
            return;
        }

        _home = saved.Home;
        _homeMap = saved.HomeMap;
        _returnAfterFight = saved.ReturnAfterFight;
        if (Limited && saved.Area is { } area)
        {
            if (settings.Mode == HuntMode.Path && saved.AreaIndex >= 0 && saved.AreaIndex < settings.HuntAreas.Count &&
                settings.HuntAreas[saved.AreaIndex] == area)
                SetArea(frame, saved.AreaIndex);
            else if (settings.Mode == HuntMode.Stationary && settings.StationaryCenter == area.Center)
                SetArea(frame, 0);
            else if (UseStartingPosition && saved.FromStartingPosition)
            {
                _area = area with { Radius = settings.Mode == HuntMode.Path ? settings.PathRadius : settings.StationaryRadius };
                _home = area.Center.Point;
                _homeMap = area.Center.MapId;
            }
        }
        _freeStarted = saved.FreeStarted && (!Limited || _area == saved.Area && _area is not null);
        // A ghost must reacquire its current corpse. Only the return leg survives resurrection.
        _recoveryState = frame.Life == HuntLife.Alive ? saved.Recovery : null;
        _hearthstoneTried = saved.HearthstoneTried;
        _hearthstoneResume = saved.HearthstoneResume;
        _hearthstoneAttempt = saved.Hearthstone;
        if (settings.Maintenance.Enabled && saved.Trip is null && saved.PendingMaintenance is { } pending &&
            pending.FixedCity == settings.Maintenance.City?.Key)
            _hearthstoneWork = pending;
        // Continue observing submitted flights and hearthstones, but don't resume disabled service stops.
        if (settings.Maintenance.Enabled && saved.Trip is { } t &&
            (t.Phase != MaintenancePhase.CityBuff || settings.Maintenance.CityBuffEnabled &&
                settings.Maintenance.City is { } city && city.Key == t.FixedCity && city.MapId == frame.Position.MapId))
        {
            // Reacquire UI and route from this session. Never reuse an in-flight input or a cached window.
            var phase = t.Phase switch
            {
                MaintenancePhase.Trade or MaintenancePhase.Open => MaintenancePhase.Travel,
                MaintenancePhase.AuctionTrade => MaintenancePhase.AuctionTravel,
                MaintenancePhase.AuctionClose when !t.CanCloseAuction => MaintenancePhase.AuctionTravel,
                _ => t.Phase
            };
            _maintenanceTrip = new(t.Resume, t.Stops, t.BagsFull, t.LowDurability, t.RefillArrows)
            {
                Auctioneer = t.Auctioneer, Phase = phase, StopIndex = t.StopIndex, Waypoint = t.Waypoint,
                City = CityRoute.Find(t.FixedCity ?? (t.Stormwind ? "Stormwind" : null), t.Stops.FirstOrDefault()?.Npc.EntryId, t.Auctioneer),
                AtReturnStation = t.AtReturnStation, ReturnStation = t.ReturnStation, ReturnTaxi = t.ReturnTaxi,
                MailboxVisited = t.MailboxVisited, UsedTaxi = t.UsedTaxi, RetryingArrows = t.RetryingArrows,
                ArrowStockLimitReached = t.ArrowStockLimitReached, RepairUnavailable = t.RepairUnavailable,
                StoppedEarly = t.StoppedEarly, ReopenAfterClose = t.ReopenAfterClose, DeferSupplies = t.DeferSupplies,
                RetryAuction = t.RetryAuction, CanCloseAuction = t.CanCloseAuction, OpenAbandoned = t.OpenAbandoned
            };
        }
        if (saved.Flight is { } flight && taxi is not null && navigation is not null)
        {
            _pointTaxi = NewTaxiTravel();
            _pointTaxi.Restore(flight, () =>
            {
                if (_maintenanceTrip is { } trip && flight.Purpose is "maintenance" or "city_in" or "city_out")
                {
                    trip.UsedTaxi = true;
                    if (trip.Phase == MaintenancePhase.Return) trip.ReturnTaxi = true;
                }
            });
        }
        logger.Info("hunt.workflow.restored", new Dictionary<string, object?>
        {
            ["phase"] = _maintenanceTrip?.Phase.ToString(), ["flight"] = saved.Flight?.Station,
            ["freeStarted"] = _freeStarted, ["areaIndex"] = _areaIndex, ["mapId"] = saved.Map
        });
    }
}
