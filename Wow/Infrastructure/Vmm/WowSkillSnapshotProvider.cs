using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using Wow.Application.Hunting;
using Wow.Application.Paths;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Core.Input;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Paths;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct WowSnapshotStamp(string Channel, Guid Partition, Guid Generation, long Version)
{
    internal bool IsAfter(WowSnapshotStamp previous) => Channel == previous.Channel && Partition == previous.Partition &&
        Generation == previous.Generation && Version > previous.Version;
}

internal sealed record PublishedWowSnapshot<T>(WowSnapshotStamp Stamp, T Value) where T : class;
internal readonly record struct WalkingCastCheck(CameraFeedbackBoundary Boundary, double Tolerance);
internal readonly record struct CameraFeedbackBoundary(WowSnapshotStamp Stamp, DateTimeOffset CapturedAt)
{
    // Pose and camera share the provider's monotonically increasing publication version.
    internal bool ConfirmedBy(WowSnapshotStamp stamp, RouteCamera camera) =>
        stamp.Generation == Stamp.Generation && stamp.Version > Stamp.Version && camera.CapturedAt > CapturedAt;
}

internal sealed record SkillObservation<T>(T Value, bool Complete) where T : class
{
    internal Guid[]? UnreadPlayers { get; init; }
    internal RadarPlayer[]? RadarPlayers { get; init; }
    internal bool PlayerCombatObserved { get; init; } = true;
    public ImmutableArray<Guid> Removed { get; init; } = [];
    internal ImmutableHashSet<Guid> UnobservedMonsterFactions { get; init; } = [];
    internal ImmutableHashSet<Guid> UnobservedMonsterTargets { get; init; } = [];
    internal ImmutableHashSet<Guid> UnobservedBagDetails { get; init; } = [];
    internal ImmutableHashSet<Guid> UnobservedBagPrices { get; init; } = [];
    internal ImmutableArray<UnreadBagItem> UnreadBagItems { get; init; } = [];
    internal ImmutableHashSet<(int Slot, bool PetBar)> UnobservedSkillKeys { get; init; } = [];
    internal ImmutableHashSet<string> ConfirmedSkillKeys { get; init; } = [];
    internal string? StartupKeyIssue { get; init; }
    internal WowDmaShortReadException? StartupKeyFailure { get; init; }
    internal bool SpecialActionBar { get; init; }
    internal bool SelectKeyObserved { get; init; } = true;
    internal string? Issue { get; init; }
    internal MonsterSlotReadIssue? SlotReadIssue { get; init; }
    internal IReadOnlyList<(uint SpellId, Exception Error)>? RangedSkillReadFailures { get; init; }
    internal TaxiButtonScan? TaxiButtons { get; init; }
    internal GossipButtonScan? TaxiGossip { get; init; }
    internal TaxiFrameRead? TaxiFrame { get; init; }
    internal MerchantSlotSample? MerchantSlots { get; init; }
    internal int RequiredCareActionCount { get; init; }
    internal bool TraversalVerified { get; init; }
    internal IReadOnlySet<Guid>? VerifiedRoster { get; init; }
    internal bool RevivalCoverageVerified { get; init; }
    internal TargetReadings? TargetReadings { get; init; }
    internal bool AttackMissed { get; init; }
    internal CombatActionReadings? CombatActions { get; init; }
    internal CareActionReadings? CareActions { get; init; }
    internal StatusActionReadings? StatusActions { get; init; }
    internal SpiritHealerReadings? SpiritHealers { get; init; }
    internal ImmutableDictionary<uint, string>? SkillNames { get; init; }
    internal CareRule[]? RequestedCareRules { get; init; }
    internal Guid? SelectedLivingTarget { get; init; }
    public bool PlayerBookComplete { get; init; } = true;
}

internal readonly record struct SkillSessionReadIssue(string Reason, uint? ProcessId = null, ulong? Module = null)
{
    internal bool IsUnconfirmed => Reason is "process_invalid" or "module_missing" or "identity_read_changed";
}

internal interface IWowSkillObservationSource
{
    SkillGameSession? GetSession();
    SkillGameSession? GetSession(out SkillSessionReadIssue? issue)
    {
        issue = null;
        return GetSession();
    }
    void PrepareSession(SkillGameSession session) { }
    void ResetSession() { }
    SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token);
    SkillObservation<SkillCatalog> ObserveStartupCatalog(SkillGameSession session, CancellationToken token) => ObserveCatalog(session, token);
    bool UsesPetBindings => false;
    bool NeedsCombatBindings => false;
    AccountSkillSettings? RogueSkills => null;
    void AcceptStartupBindings(PublishedWowSnapshot<StartupBindingSnapshot> publication) { }
    void AcceptCombatActionFacts(PublishedWowSnapshot<CombatActionReadings> publication) { }
    void AcceptSkillNames(PublishedWowSnapshot<SkillNamesSnapshot> publication) { }
    SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token);
    SkillObservation<SkillCombatFrame> ObserveCombatInput(SkillGameSession session, uint spellId, CancellationToken token) =>
        ObserveCombat(session, token);
    SkillObservation<SkillCombatFrame> ObserveCombatInput(SkillGameSession session, uint spellId, bool opening, CancellationToken token) =>
        ObserveCombatInput(session, spellId, token);
}

internal interface IWowCleanupNpcObservationSource
{
    SkillObservation<SelectedCleanupNpc> ObserveCleanupNpc(SkillGameSession session, CancellationToken token);
}

internal interface IWowInventoryObservationSource
{
    SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token);
    SkillObservation<BagInventory> ObserveAuctionInventory(SkillGameSession session, CancellationToken token) =>
        ObserveBagInventory(session, token);
    SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token);
}

internal interface IWowMaintenanceSuppliesSource
{
    SkillObservation<BagRoom> ObserveBagRoom(SkillGameSession session, CancellationToken token)
    {
        var sample = ObserveMaintenanceSupplies(session, SupplyParts.Bags, token).Value;
        if (sample.Session != session || sample.BagSpace is not { Slots: > 0 } space)
            throw new IOException("未核实背包容量。");
        return new(new(session, space.FreeSlots > 0), true);
    }
    SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session, CancellationToken token);
    SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session,
        SupplyParts parts, CancellationToken token) => ObserveMaintenanceSupplies(session, token);
}

internal interface IWowWalletObservationSource
{
    SkillObservation<MerchantWallet> ObserveWallet(SkillGameSession session, CancellationToken token);
}

internal interface IWowCarriedArrowObservationSource
{
    SkillObservation<EquippedRangedWeapon> ObserveRangedWeapon(SkillGameSession session, CancellationToken token);
    SkillObservation<CombatAmmoState> ObserveCombatAmmo(SkillGameSession session, CancellationToken token);
    SkillObservation<CarriedArrowStock> ObserveCarriedArrows(SkillGameSession session, CancellationToken token);
}

internal sealed partial class WowSkillSnapshotProvider(IWowSkillObservationSource reader, IAppLogger logger,
    IKeyboardInput? keyboard = null, SkillCatalog? initialCatalog = null, Action<SkillGameSession, HuntLife>? observePlayerLife = null,
    Action<CampNpc>? observeMerchant = null, TimeProvider? clock = null, int petLevelLimit = 0, bool useStartupStealth = false)
    : ISkillCombatSession, IWorkerSnapshotSource, IDisposable
{
    internal IAppLogger MotionLogger => logger;
#if WOW_LOCAL_AUCTION
    internal static WowSkillSnapshotProvider CreateForScan(WowReadOnlyVmm device, Wow.Core.Diagnostics.IAppLogger log) =>
        new(new WowSkillReader(device) { PanelLogger = log, CheckInbox = true }, log);
#endif

    internal static WowSkillSnapshotProvider Create(WowReadOnlyVmm device, IAppLogger log) =>
        new(new WowSkillReader(device) { PanelLogger = log }, log);

    // Private tokens form the sealed catalog. Each provider owns a single device and account session.
    private static readonly Channel<SkillCatalog> Catalog = new("catalog", (source, session, _, token) => source.ObserveCatalog(session, token), MergeCatalog);
    private static readonly Channel<SkillCatalog> StartupCatalog = new("catalog.startup",
        (source, session, _, token) => source.ObserveStartupCatalog(session, token), MergeCatalog);
    private static readonly Channel<StartupBindingSnapshot> StartupBindings = new("combat.startup_bindings", null);
    private static readonly Channel<CharacterIdentity> DeviceCharacterName = new("device.character_name",
        (source, session, _, token) => ((IWowCharacterObservationSource)source).ObserveDeviceCharacterName(session, token));
    private static readonly Channel<CharacterIdentity> Character = new("character",
        (source, session, _, token) => ((IWowCharacterObservationSource)source).ObserveCharacter(session, token),
        (now, prior) => now.Value with { Level = now.Value.Level ?? prior.Level, ClassId = now.Value.ClassId ?? prior.ClassId });
    private static readonly Channel<CharacterIdentity> AccountCharacter = Character with { Name = "account.character" };
    private static readonly Channel<CharacterIdentity> RecoveryCharacter = Character with
    {
        Name = "hunt.recovery_character",
        Observe = (source, session, _, token) =>
            ((IWowCharacterObservationSource)source).ObserveCharacter(session, token, freshLookup: true)
    };
    private static readonly Channel<SkillCombatFrame> Combat = new("combat", (source, session, _, token) => source.ObserveCombat(session, token), MergeCombat);
    private static readonly Channel<HuntWorld> ServiceWorld = new("hunt.service_world",
        (source, session, _, token) => ((IWowHuntObservationSource)source).ObserveServiceWorld(session, token));
    internal async Task<PublishedWowSnapshot<HuntWorld>> ReadServiceWorldPublicationAsync(CancellationToken token) =>
        (await ReadPublishedAsync(ServiceWorld, token, forHunt: true, requireFresh: true).ConfigureAwait(false))!;

    private static readonly Channel<HuntWorld> World = new("hunt.world",
        (source, session, _, token) => ((IWowHuntObservationSource)source).ObserveHuntWorld(session, token), MergeWorld);
    private static readonly Channel<HuntCorpseApproach> CorpseApproach = new("hunt.corpse_approach",
        (source, session, id, token) => ((IWowHuntObservationSource)source).ObserveCorpseApproach(session, id, token),
        Partitioned: true);
    private static readonly Channel<HuntEngagement> Engagement = new("hunt.engagement",
        (source, session, id, token) => ((IWowHuntObservationSource)source).ObserveEngagement(session, id, token),
        Partitioned: true);
    private static readonly Channel<HuntLoot> Loot = new("hunt.loot",
        (source, session, id, token) => ((IWowHuntObservationSource)source).ObserveHuntLoot(session, id, token),
        Partitioned: true);
    private static readonly Channel<HuntMonsters> Candidate = new("hunt.candidate",
        (source, session, id, token) => ((IWowHuntObservationSource)source).ObserveCandidate(session, id, token),
        MergeMonsters, Partitioned: true);
    private static readonly Channel<HuntMonsters> Nearby = new("hunt.monsters",
        (source, session, _, token) => ((IWowHuntObservationSource)source).ObserveHuntMonsters(session, token),
        MergeMonsters, RetryDelayMs: 25);
    private static readonly Channel<HuntPoseObservation> Pose = new("hunt.pose",
        (source, session, _, token) => ((IWowHuntObservationSource)source).ObserveHuntPose(session, token), MergePose);
    private static readonly Channel<HuntCameraObservation> TurnCamera = new("hunt.camera",
        (source, session, _, token) => ((IWowHuntObservationSource)source).ObserveHuntCamera(session, token));
    private static readonly Channel<HuntRecoveryUi> RecoveryUi = new("hunt.recovery_ui",
        (source, session, _, token) => ((IWowHuntObservationSource)source).ObserveRecoveryUi(session, token));
    private static readonly Channel<RoutePosition> Position = new("position",
        (source, session, _, token) => ((IWowPositionObservationSource)source).ObservePosition(session, token));
    private static readonly Channel<SelectedCleanupNpc> CleanupNpc = new("cleanup.selected_npc",
        (source, session, _, token) => ((IWowCleanupNpcObservationSource)source).ObserveCleanupNpc(session, token));
    private static readonly Channel<BagInventory> Inventory = new("inventory.bags",
        (source, session, _, token) => ((IWowInventoryObservationSource)source).ObserveBagInventory(session, token), MergeInventory);
    private static readonly Channel<QuiverArrowStock> QuiverArrows = new("inventory.quiver_arrows",
        (source, session, _, token) => ((IWowInventoryObservationSource)source).ObserveQuiverArrowStock(session, token));
    private static readonly Channel<MerchantWallet> Wallet = new("inventory.wallet",
        (source, session, _, token) => ((IWowWalletObservationSource)source).ObserveWallet(session, token));
    private static readonly Channel<EquippedRangedWeapon> RangedWeapon = new("inventory.ranged_weapon",
        (source, session, _, token) => ((IWowCarriedArrowObservationSource)source).ObserveRangedWeapon(session, token));
    private static readonly Channel<CombatAmmoState> CombatAmmo = new("inventory.combat_ammo",
        (source, session, _, token) => ((IWowCarriedArrowObservationSource)source).ObserveCombatAmmo(session, token));
    private static readonly Channel<CarriedArrowStock> CarriedArrows = new("inventory.carried_arrows",
        (source, session, _, token) => ((IWowCarriedArrowObservationSource)source).ObserveCarriedArrows(session, token));
    private static readonly Channel<MaintenanceSupplyFields> MaintenanceSupplies = new("inventory.maintenance_supplies",
        (source, session, _, token) => ((IWowMaintenanceSuppliesSource)source).ObserveMaintenanceSupplies(session, token),
        (now, prior) =>
        {
            var value = now.Value;
            var durability = value.DurabilityObserved ? value : prior;
            return new(value.Session, value.BagSpace ?? prior.BagSpace, value.Arrows ?? prior.Arrows,
                durability.NeedsRepair, durability.HasBrokenEquipment, durability.EquipmentSignature);
        });
    private static readonly Channel<BagRoom> BagRoomProbe = new("inventory.bag_room",
        (source, session, _, token) => ((IWowMaintenanceSuppliesSource)source).ObserveBagRoom(session, token));
    internal async Task<bool?> TryHasFreeSlotAsync(SkillGameSession session, CancellationToken token) =>
        (await TryOptionalBagScanAsync(BagRoomProbe, session, token).ConfigureAwait(false))?.Value.HasFreeSlot;

    private static readonly Channel<MaintenanceSupplyFields> MaintenanceCheck = new("inventory.maintenance_check",
        (source, session, _, token) => ((IWowMaintenanceSuppliesSource)source).ObserveMaintenanceSupplies(session, SupplyParts.Check, token));
    private readonly Dictionary<(object Channel, Guid Partition), object> _published = [];
    private readonly Dictionary<(object Channel, Guid Partition), object> _pending = [];
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastHuntRead = new();
    private sealed class HuntStep
    {
        // A plan made from a retained survey cannot start a walk or camera turn on this tick.
        internal volatile bool HoldMovement;
        internal long SurveyVersion;
    }
    private readonly AsyncLocal<HuntStep?> _huntStep = new();
    private bool InHuntStep => _huntStep.Value is not null;
    internal bool CanStartMovement => _huntStep.Value?.HoldMovement != true;
    private readonly AsyncLocal<bool> _automation = new();

    // Keep concurrent account-list and radar requests outside the automation caller's context.
    internal IDisposable BeginAutomation()
    {
        var previous = _automation.Value;
        _automation.Value = true;
        return new AutomationScope(_automation, previous);
    }

    private sealed class AutomationScope(AsyncLocal<bool> active, bool previous) : IDisposable
    {
        public void Dispose() => active.Value = previous;
    }
    private sealed class PublicationWait(string channel, Guid partition, WowSnapshotStamp? submitted = null)
    {
        internal readonly ReadTrace Trace = new(channel, partition, submitted);
        internal SkillGameSession? Session;
        internal bool EligibleForRestart;
        internal HuntWait? Fault;
    }

    private readonly SemaphoreSlim _huntOperations = new(1, 1);

    internal async Task RunHuntStepAsync(Func<CancellationToken, Task> step, CancellationToken token,
        Func<Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>>? dispatch = null,
        Action? restart = null, Func<string, CancellationToken, Task<bool>>? press = null,
        HuntProgressMonitor? progress = null)
    {
        if (_huntStep.Value is not null)
        {
            await step(token).ConfigureAwait(false);
            return;
        }
        await _huntOperations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await RunScopedStepAsync(step, token, dispatch is null ? null : new WaitScope(dispatch, restart, press, progress))
                .ConfigureAwait(false);
        }
        finally { _huntOperations.Release(); }
    }

    private async Task RunScopedStepAsync(Func<CancellationToken, Task> step, CancellationToken token, WaitScope? scope)
    {
        var previous = _huntStep.Value;
        var outer = _waitScope.Value;
        _huntStep.Value = new();
        _waitScope.Value = scope;
        try { await step(token).ConfigureAwait(false); }
        catch (HuntSnapshotTimeoutException)
        {
            if ((scope?.Common ?? scope?.Recover) is { } retry && !token.IsCancellationRequested)
                await retry(token).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _huntStep.Value = previous;
            _waitScope.Value = outer;
        }
        // Exit the operation and release its input locks before attempting recovery.
        if ((scope?.Common ?? scope?.Recover) is { } recover && !token.IsCancellationRequested)
            await recover(token).ConfigureAwait(false);
    }

    internal TimeSpan HuntReadTimeout { get; init; } = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RadarPositionReuse = TimeSpan.FromMilliseconds(180);

    private int _petStartupAttempts;
    private bool _startupCatalogBlocked;
    private StartupBindingSnapshot? _partialPetBindings;
    private PetRecoveryKeys? _petKeys;
    private bool _stealthInitialized;
    private string? _startupStealth;

    // Pet recovery never adds spells to the combat polling list. Only an unresolved
    // slot gets one extra startup attempt. Absence or an unbound slot is definitive.
    private bool AcceptPetBindings(StartupBindingSnapshot bindings)
    {
        if (_petKeys.HasValue) return true;
        var keys = bindings.PetKeys;
        if (_partialPetBindings is { } first)
        {
            var prior = first.PetKeys;
            keys = first.MainPage == bindings.MainPage
                ? new(first.Unresolved.Contains(StartupBindingSnapshot.CallPet) ? keys.Summon : prior.Summon,
                    first.Unresolved.Contains(StartupBindingSnapshot.RevivePet) ? keys.Revive : prior.Revive)
                : prior;
            _partialPetBindings = null;
        }
        else if (reader.UsesPetBindings && _petStartupAttempts == 1 &&
            (bindings.Unresolved.Contains(StartupBindingSnapshot.CallPet) ||
             bindings.Unresolved.Contains(StartupBindingSnapshot.RevivePet)))
        {
            _partialPetBindings = bindings;
            return false;
        }
        _petKeys = keys;
        if (reader.UsesPetBindings)
            logger.Info("hunt.pet.startup_bindings", new Dictionary<string, object?>
            {
                ["summonKey"] = keys.Summon ?? "unavailable", ["reviveKey"] = keys.Revive ?? "unavailable",
                ["mainPage"] = bindings.MainPage
            });
        return true;
    }

    private float _meleeReach = (float)HunterCombatDistance.DefaultMeleeReach;

    internal async Task ConfigureAutomationAsync(AccountAutomationSettings automation, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ((WowSkillReader)reader).ConfigureAutomation(automation);
            _meleeReach = (float)HunterCombatDistance.NormalizeReach(automation.MeleeReach);
            petLevelLimit = automation.EffectivePetLevelLimit;
            useStartupStealth = automation.Skills.Rogue.Enabled || automation.PlayerStrategy == NearbyPlayerStrategy.RogueStealth;
        }
        finally { _gate.Release(); }
    }

    private readonly SemaphoreSlim _gate = new(1);
    private SkillCatalog? _initialCatalog = initialCatalog;
    private SkillGameSession? _session;
    private bool _sessionObserved;
    private Guid _publicationGeneration = Guid.NewGuid();
    private long _publicationVersion;
    private long _lastCombatBindingsAttempt;
    private RadarPositionPublication? _radarPosition;
    private sealed record SurveyPublication(PublishedWowSnapshot<HuntMonsters> Publication,long At, bool Verified);
    private SurveyPublication? _lastSurvey;
    private sealed record CarePublication(PublishedWowSnapshot<HuntCareSnapshot> Publication,long At);
    private CarePublication? _lastCare;

    internal (HuntCareSnapshot? Snapshot,int AgeMs) CareFor(PublishedWowSnapshot<HuntWorld> world)
    {
        var cached = Volatile.Read(ref _lastCare);
        if (cached == null || cached.Publication.Stamp.Generation != world.Stamp.Generation ||
            cached.Publication.Stamp.Version >= world.Stamp.Version ||
            cached.Publication.Value.Session != world.Value.Session) return (null,-1);
        var ms = Stopwatch.GetElapsedTime(cached.At).TotalMilliseconds;
        return ms is >= 0 and <= 1000 ? (cached.Publication.Value,(int)ms) : (null,-1);
    }

    internal (PublishedWowSnapshot<HuntMonsters> Publication, long At)? DepartureSurvey(
        SkillGameSession session, Guid generation, long worldVersion)
    {
        var last = Volatile.Read(ref _lastSurvey);
        if (last is not { Verified: true } || last.Publication.Value.Session != session ||
            last.Publication.Stamp.Generation != generation || last.Publication.Stamp.Version >= worldVersion ||
            Stopwatch.GetElapsedTime(last.At) >= HuntController.MovingScanInterval) return null;
        return (last.Publication, last.At);
    }

    internal (HuntMonsters? Survey, int AgeMs) SurveyFor(PublishedWowSnapshot<HuntWorld> world)
    {
        var last = Volatile.Read(ref _lastSurvey);
        if (last == null || last.Publication.Stamp.Generation != world.Stamp.Generation ||
            last.Publication.Stamp.Version >= world.Stamp.Version || last.Publication.Value.Session != world.Value.Session)
            return (null,-1);
        var ms = Stopwatch.GetElapsedTime(last.At).TotalMilliseconds;
        return ms is >= 0 and <= 1500 ? (last.Publication.Value,(int)ms) : (null,-1);
    }
    private volatile bool _sessionAvailable;
    private Guid _lootPartition;
    private readonly Dictionary<(string Channel, string Stage, uint? SpellId), (long At, string Reason, string? Operation)> _readWarnings = [];
    private readonly Dictionary<(bool Melee, uint SpellId), ((SkillGameSession Session, Guid Target, SkillReadiness Reason) Decision, long At)>
        _lastSkillInputBlocks = [];

    public Task<SkillCatalog> ReadCatalogAsync(CancellationToken token) => ReadAsync(Catalog, token);
    internal Task<SkillCatalog> ReadStartupCatalogAsync(CancellationToken token) => ReadAsync(StartupCatalog, token);
    internal async Task ResetGameSessionAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            reader.ResetSession();
            ChangeSession(null);
        }
        finally { _gate.Release(); }
    }

    internal Task<CharacterIdentity> ReadDeviceCharacterNameAsync(CancellationToken token) => ReadAsync(DeviceCharacterName, token);
    public Task<CharacterIdentity> ReadCharacterAsync(CancellationToken token) => ReadAsync(Character, token);

    private readonly TimeProvider _accountClock = clock ?? TimeProvider.System;
    private static readonly TimeSpan AccountRefreshInterval = TimeSpan.FromMinutes(1);
    private long? _lastAccountLevelAttempt;
    private long? _lastAccountWalletAttempt;

    async Task<CharacterIdentity> IWorkerSnapshotSource.ReadCharacterAsync(CancellationToken token)
    {
        while (true)
        {
            var character = (await ReadPublishedAsync(AccountCharacter, token).ConfigureAwait(false))!;
            var account = await ReadOnceAsync<CharacterIdentity?>(Wallet, Guid.Empty, () =>
            {
                if (character.Stamp.Generation != _publicationGeneration) return null;
                // Throttle only display reads, including failed attempts. Trades still verify their own balance.
                var now = _accountClock.GetTimestamp();
                if (_lastAccountWalletAttempt is not { } last || _accountClock.GetElapsedTime(last, now) >= AccountRefreshInterval)
                {
                    _lastAccountWalletAttempt = now;
                    CapturePublication(Wallet, token);
                    if (character.Stamp.Generation != _publicationGeneration) return null;
                }
                return character.Value with { WalletCopper = GetPublication(Wallet)?.Value.Copper };
            }, token).ConfigureAwait(false);
            if (account is not null) return account;
        }
    }

    internal Task<CharacterIdentity?> ReadCharacterNameInSessionAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(DeviceCharacterName, session, token);

    internal Task<CharacterIdentity?> ReadCharacterInSessionAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(Character, session, token);
    public Task<SkillCombatFrame> ReadAsync(CancellationToken token) => ReadAsync(Combat, token);
    internal Task<SkillCombatFrame> ReadHuntCombatAsync(CancellationToken token) => ReadForHuntAsync(Combat, token);
    internal async Task<PublishedWowSnapshot<SkillCombatFrame>> ReadHuntCombatPublicationAsync(CancellationToken token) =>
        (await ReadForHuntPublicationAsync(Combat, token, Guid.Empty).ConfigureAwait(false))!;
    internal Task<HuntWorld> ReadWorldAsync(CancellationToken token, bool forHunt = false) =>
        forHunt ? ReadForHuntAsync(World, token) : ReadAsync(World, token);
    internal async Task<PublishedWowSnapshot<HuntWorld>> ReadHuntWorldPublicationAsync(CancellationToken token,
        bool includePlayers = false, (SkillGameSession? Session, Guid Generation)? movement = null, bool reuseRecentPlayers = false)
    {
        while (true)
        {
            var world = (await ReadPublishedAsync(World, token, forHunt: true,
                requireFresh: movement.HasValue).ConfigureAwait(false))!;
            if (!includePlayers || world.Value.Life != HuntLife.Alive || world.Value.OnTaxi == true) return world;
            // The previous actor must be stopped before doing any optional work on the new actor.
            if (movement is { } active && (active.Session != world.Value.Session ||
                active.Generation != Guid.Empty && active.Generation != world.Stamp.Generation)) return world;
            var recent = Volatile.Read(ref _lastPlayers);
            var players = movement.HasValue || reuseRecentPlayers && recent is not null &&
                Stopwatch.GetElapsedTime(recent.PublishedAt).TotalMilliseconds <= 500 ? recent?.Publication : null;
            if (players?.Stamp.Generation != world.Stamp.Generation)
                players = await ReadPublishedAsync(Players, token, expectedSession: world.Value.Session,
                    forHunt: true).ConfigureAwait(false);
            if (players?.Stamp.Generation == world.Stamp.Generation)
                return world with { Value = world.Value with { OtherPlayers = players.Value.Positions } };
            token.ThrowIfCancellationRequested();
        }
    }
    internal Task<HuntRecoveryUi> ReadRecoveryUiAsync(CancellationToken token, bool forHunt = false) =>
        forHunt ? ReadForHuntAsync(RecoveryUi, token) : ReadAsync(RecoveryUi, token);
    internal Task<HuntRecoveryUi?> ReadRecoveryUiInSessionAsync(SkillGameSession session, CancellationToken token) =>
        ReadInSessionAsync(RecoveryUi, session, token);
    public async Task<HuntMonsters> ReadMonstersAsync(CancellationToken token) =>
        (await ReadMonsterPublicationAsync(token).ConfigureAwait(false)).Value;
    internal async Task<PublishedWowSnapshot<HuntMonsters>> ReadMonsterPublicationAsync(CancellationToken token) =>
        (await ReadPublishedAsync(Nearby, token).ConfigureAwait(false))!;
    internal async Task<HuntMonsters> ReadHuntMonstersAsync(CancellationToken token) =>
        (await ReadHuntMonsterPublicationAsync(token).ConfigureAwait(false)).Value;
    internal async Task<PublishedWowSnapshot<HuntMonsters>> ReadHuntMonsterPublicationAsync(CancellationToken token, bool sharePlan = false) =>
        (await ReadForHuntPublicationAsync(Nearby, token, Guid.Empty, minimumSampleMs: sharePlan && InHuntStep ? 150 : 0).ConfigureAwait(false))!;
    internal async Task<HuntMonsters?> ReadMonstersInSessionAsync(SkillGameSession session, CancellationToken token) =>
        (await ReadPublishedAsync(Nearby, token, expectedSession: session, forHunt: InHuntStep || _automation.Value)
            .ConfigureAwait(false))?.Value;
    internal Task<PublishedWowSnapshot<HuntMonsters>?> ReadTravelSurveyAsync(SkillGameSession session, CancellationToken token) =>
        ReadPublishedAsync(Nearby, token, expectedSession: session, forHunt: true, requireFresh: true);
    public Task<SelectedCleanupNpc> ReadCleanupNpcAsync(CancellationToken token) => ReadAsync(CleanupNpc, token);
    public Task<BagInventory> ReadBagInventoryAsync(CancellationToken token) => ReadAsync(Inventory, token);
    public Task<QuiverArrowStock> ReadQuiverArrowStockAsync(CancellationToken token) => ReadAsync(QuiverArrows, token);
    internal Task<CarriedArrowStock> ReadCarriedArrowsAsync(CancellationToken token) =>
        ReadForHuntAsync(CarriedArrows, token);
    internal Task<EquippedRangedWeapon> ReadRangedWeaponAsync(CancellationToken token) =>
        ReadForHuntAsync(RangedWeapon, token, minimumSampleMs: 500);
    internal Task<CombatAmmoState> ReadCombatAmmoAsync(CancellationToken token) =>
        ReadForHuntAsync(CombatAmmo, token, minimumSampleMs: 500);
    internal async Task<HuntMaintenanceCheck> ReadMaintenanceCheckAsync(CancellationToken token) =>
        (await ReadPublishedAsync(MaintenanceCheck, token, forHunt: true, action: SupplyAction(SupplyParts.Check))
            .ConfigureAwait(false))!.Value.Check!;
    internal async Task<QuiverArrowStock?> ReadRefillQuiverAsync(SkillGameSession expected, CancellationToken token) =>
        (await ReadPublishedAsync(QuiverArrows, token, expectedSession: expected, forHunt: true,
            action: new((_, sample) => sample.Complete ? sample : null))
            .ConfigureAwait(false))?.Value;
    internal async Task<HuntMaintenanceSupplies> ReadMaintenanceSuppliesAsync(CancellationToken token, bool forHunt = false)
    {
        var action = InHuntStep || _automation.Value ? SupplyAction() : null;
        var publication = await ReadPublishedAsync(MaintenanceSupplies, token, forHunt: forHunt, action: action)
            .ConfigureAwait(false);
        return publication!.Value.Snapshot!;
    }
    public Task<RoutePosition> ReadPositionAsync(CancellationToken token) => ReadAsync(Position, token);
    public async Task<RoutePosition?> TryReadRadarPositionAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Volatile.Write(ref _radarRequestedUntil, Environment.TickCount64 + 1500);
        if (CurrentRadarPosition() is { } current) return WithActiveRadarRoute(current);
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false))
            return WithActiveRadarRoute(Volatile.Read(ref _radarPosition));
        try
        {
            var position = CurrentRadarPosition();
            if (position is null)
            {
                Capture(Position, token);
                position = Volatile.Read(ref _radarPosition);
            }
            return WithActiveRadarRoute(position);
        }
        finally { _gate.Release(); }

        RadarPositionPublication? CurrentRadarPosition()
        {
            var published = Volatile.Read(ref _radarPosition);
            return published is not null && DateTimeOffset.UtcNow - published.Position.CapturedAt <= RadarPositionReuse
                ? published : null;
        }
    }
    internal async Task<HuntCorpseApproach?> ReadCorpseApproachAsync(SkillGameSession session, Guid id, CancellationToken token)
    {
        if (id == Guid.Empty) throw new ArgumentException(nameof(id));
        return (await ReadPublishedAsync(CorpseApproach, token, partition: id, expectedSession: session,
            forHunt: true, requireFresh: true).ConfigureAwait(false))?.Value;
    }

    internal async Task<HuntEngagement?> ReadEngagementAsync(SkillGameSession session, Guid id, CancellationToken token)
    {
        if (id == Guid.Empty) throw new ArgumentException(nameof(id));
        return (await ReadPublishedAsync(Engagement, token, partition: id, expectedSession: session,
            forHunt: true, requireFresh: true).ConfigureAwait(false))?.Value;
    }

    internal Task<HuntLoot> ReadLootAsync(Guid id, CancellationToken token, bool forHunt = false)
    {
        if (id == Guid.Empty) throw new ArgumentException("拾取目标 GUID 不能为空。", nameof(id));
        return forHunt ? ReadForHuntAsync(Loot, token, id) : ReadAsync(Loot, token, id);
    }

    internal async Task<HuntLoot?> ReadLootAfterAsync(Guid id, WowSnapshotStamp submitted, CancellationToken token)
    {
        var current = await ReadForHuntPublicationAsync(Loot, token, id, after: submitted).ConfigureAwait(false);
        LogLootFeedback(submitted, current);
        return current?.Value;
    }
    internal async Task<(SkillGameSession Session, RouteFollowPose Pose)> ReadPoseAsync(CancellationToken token, bool forHunt = false)
    {
        var value = await (forHunt ? ReadForHuntAsync(Pose, token) : ReadAsync(Pose, token)).ConfigureAwait(false);
        return (value.Session, ToRoutePose(value));
    }

    internal async Task<(RouteCamera Camera, WowSnapshotStamp Stamp)?> ReadHuntCameraAsync(
        SkillGameSession session, CameraFeedbackBoundary prior, int timeoutMs, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeoutMs);
        try
        {
            while (true)
            {
                var next = await ReadPublishedAsync(TurnCamera, deadline.Token, expectedSession: session,
                    forHunt: true).ConfigureAwait(false);
                if (next is null || next.Stamp.Generation != prior.Stamp.Generation) return null;
                if (prior.ConfirmedBy(next.Stamp, next.Value.Camera)) return (next.Value.Camera, next.Stamp);
                await Task.Delay(TurnCamera.RetryDelayMs, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested) { return null; }
        catch (HuntSnapshotTimeoutException) when (!token.IsCancellationRequested) { return null; }
    }

    internal async Task<(SkillGameSession Session, RouteFollowPose Pose, WowSnapshotStamp Stamp)?> ReadHuntPosePublicationAsync(
        CameraFeedbackBoundary? retryAfter, int timeoutMs, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (retryAfter.HasValue) deadline.CancelAfter(timeoutMs);
        try
        {
            while (true)
            {
                var publication = (await ReadPublishedAsync(Pose, deadline.Token, forHunt: true,
                    action: MovementPose).ConfigureAwait(false))!;
                var pose = ToRoutePose(publication.Value);
                // Position alone cannot acknowledge a camera drag.
                if (retryAfter is not { } prior || publication.Stamp.Generation != prior.Stamp.Generation ||
                    prior.ConfirmedBy(publication.Stamp, pose.Camera))
                    return (publication.Value.Session, pose, publication.Stamp);
                await Task.Delay(Pose.RetryDelayMs, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested) { return null; }
        catch (HuntSnapshotTimeoutException) when (retryAfter.HasValue && !token.IsCancellationRequested) { return null; }
    }

    private static RouteFollowPose ToRoutePose(HuntPoseObservation value)
    {
        var fields = value.Fields;
        return new(fields.Position, fields.Camera!, fields.IsDead!.Value);
    }

    private async Task<T> ReadForHuntAsync<T>(Channel<T> channel, CancellationToken token, Guid partition = default,
        int minimumSampleMs = 0) where T : class =>
        (await ReadForHuntPublicationAsync(channel, token, partition, minimumSampleMs: minimumSampleMs).ConfigureAwait(false))!.Value;

    private Task<PublishedWowSnapshot<T>?> ReadForHuntPublicationAsync<T>(Channel<T> channel, CancellationToken token,
        Guid partition, WowSnapshotStamp? after = null, int minimumSampleMs = 0) where T : class =>
        ReadPublishedAsync(channel, token, partition, after, minimumSampleMs: minimumSampleMs, forHunt: true);

    // Only a background scan may yield on timeout. Keep cancellation and submission checks intact.
    private async Task<PublishedWowSnapshot<T>?> TryScanInventoryAsync<T>(Channel<T> channel,
        SkillGameSession session, CancellationToken token, WowSnapshotStamp? after = null) where T : class
    {
        try { return await ReadPublishedAsync(channel, token, after: after, expectedSession: session).ConfigureAwait(false); }
        catch (HuntSnapshotTimeoutException error) when (error.Channel == channel.Name)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    private async Task<PublishedWowSnapshot<T>?> ReadPublishedAsync<T>(Channel<T> channel, CancellationToken token,
        Guid partition = default, WowSnapshotStamp? after = null, SkillGameSession? expectedSession = null,
        int minimumSampleMs = 0, bool forHunt = false, ActionRead<T>? action = null,
        bool requireFresh = false) where T : class
    {
        action ??= channel.Action;
        // Submitted actions keep their confirmation protocol. Taxi already owns its UI recovery.
        var budgeted = InHuntStep && after is null && channel.UiReloadFailure is null && !HasActiveTrade();
        if (!forHunt && !budgeted)
        {
            var trace = new ReadTrace(channel.Name, partition, after);
            return await RunCaptureAsync(() => WaitForPublicationAsync(channel, token, partition, after,
                expectedSession, minimumSampleMs, null, action, trace, requireFresh), token, trace, false).ConfigureAwait(false);
        }
        var wait = new PublicationWait(channel.Name, partition, after);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HuntReadTimeout);
        var stop = deadline.Token;
        var pending = Task.Run(() => WaitForPublicationAsync(channel, stop, partition, after,
            expectedSession, minimumSampleMs, wait, action, wait.Trace, requireFresh), stop);
        try
        {
            var result = await AwaitCaptureAsync(pending, stop).ConfigureAwait(false);
            if (wait.Trace.ElapsedMs >= 500)
            {
                var fields = wait.Trace.Fields();
                fields["publishedVersion"] = result?.Stamp.Version;
                fields["sessionGeneration"] = result?.Stamp.Generation;
                fields["submittedVersion"] = after?.Version;
                logger.Info("skill.snapshot.slow_read", fields);
            }
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            LogWaitEnd(wait, token);
            var cold = (wait.Fault is null || _accountClock.GetElapsedTime(wait.Fault.Start) >= HuntProgressMonitor.RestartDelay) &&
                pending.IsCompleted && wait.Session is not null && after is null && !_uiReloadInProgress &&
                (ReferenceEquals(channel, World) || ReferenceEquals(channel, Nearby)) &&
                !_lastHuntRead.ContainsKey(channel.Name) && wait.EligibleForRestart &&
                !HasActiveTrade();
            if (!cold && pending.IsCompleted && wait.Fault is { } fault && _waitScope.Value is { } scope &&
                fault.Due(_accountClock.GetElapsedTime(fault.Start)))
                scope.Recover = ct => RecoverWaitAsync(channel, action, fault, scope, ct);
            throw new HuntSnapshotTimeoutException(channel.Name, partition, cold) { ReadId = wait.Trace.Id };
        }
    }

    private async Task<T> ReadAsync<T>(Channel<T> channel, CancellationToken token, Guid partition = default) where T : class =>
        (await ReadPublishedAsync(channel, token, partition).ConfigureAwait(false))!.Value;

    private async Task<T?> ReadInSessionAsync<T>(Channel<T> channel, SkillGameSession session, CancellationToken token) where T : class =>
        (await ReadPublishedAsync(channel, token, expectedSession: session).ConfigureAwait(false))?.Value;

    private async Task<PublishedWowSnapshot<T>?> WaitForPublicationAsync<T>(Channel<T> channel, CancellationToken token,
        Guid partition, WowSnapshotStamp? after, SkillGameSession? expectedSession, int minimumSampleMs, PublicationWait? wait,
        ActionRead<T>? action, ReadTrace trace, bool requireFresh)
        where T : class
    {
        using var request = action is null ? null : new ActionRequest<T>(action, _accountClock, channel.Name, partition, logger, trace.Id);
        var retryDelay = channel.RetryDelayMs;
        var retryGeneration = Guid.Empty;
        while (true)
        {
            var pending = await EnterReadAsync(channel, partition, trace, token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (ReferenceEquals(channel, Loot) && partition != _lootPartition)
                {
                    _published.Remove((Loot, _lootPartition));
                    _lootPartition = partition;
                }
                if (!requireFresh && request is null && minimumSampleMs > 0 && after is null && (expectedSession is null || _session == expectedSession) &&
                    GetPublication(channel, partition) is { } sampled &&
                    (ReferenceEquals(channel, Nearby)
                        ? _huntStep.Value?.SurveyVersion == sampled.Stamp.Version &&
                          _lastSurvey is { Verified: true } recent && recent.Publication.Stamp == sampled.Stamp &&
                          Stopwatch.GetElapsedTime(recent.At).TotalMilliseconds < minimumSampleMs
                        : _lastHuntRead.TryGetValue(channel.Name, out var sampledAt) &&
                          (DateTimeOffset.UtcNow - sampledAt).TotalMilliseconds < minimumSampleMs) &&
                    VerifySampleSession(channel.Name, sampled.Stamp, token))
                    return sampled;
                // The gate serializes capture and publication. Even when callers keep the original
                // input stamp, each feedback poll must advance past the start of this attempt.
                var before = _publicationVersion;
                var planning = !requireFresh && InHuntStep && ReferenceEquals(channel, Nearby) && expectedSession is null &&
                    after is null && request is null;
                var observation = planning || !requireFresh && request is null && after is null && AllowsRetainedObservation(channel);
                var current = CaptureAndPublish(channel, token, partition, false, null, out _, request,
                    allowBagOmissions: ReferenceEquals(channel, Inventory) && observation && expectedSession is null,
                    allowScanYield: true);
                if (ReferenceEquals(channel, StartupCatalog) && retryGeneration != _publicationGeneration)
                {
                    retryGeneration = _publicationGeneration;
                    retryDelay = channel.RetryDelayMs;
                }
                token.ThrowIfCancellationRequested();
                if (after is { } submitted && submitted.Generation != _publicationGeneration) return null;
                if (expectedSession is { } expected && _sessionObserved && _session != expected) return null;
                if (current is not null && (observation || current.Stamp.Version > before) &&
                    (after is null || current.Stamp.IsAfter(after.Value)))
                {
                    if (ReferenceEquals(channel, Nearby) && _huntStep.Value is { } step)
                        step.SurveyVersion = current.Stamp.Version;
                    _huntWaits.Remove((channel, partition));
                    _lastHuntRead[channel.Name] = DateTimeOffset.UtcNow;
                    if (request is not null) request.Published = current.Stamp;
                    return current;
                }
                if (after is null && GetPublication(channel, partition) is { } cached)
                {
                    if (cached is PublishedWowSnapshot<TaxiWindow> taxi) LogRetainedTaxiMap(taxi);
                    if (planning)
                    {
                        // Recheck identity even if capture failed before it could observe the session.
                        if (VerifySampleSession(channel.Name, cached.Stamp, token))
                        {
                            _huntStep.Value!.SurveyVersion = 0;
                            _huntStep.Value.HoldMovement = true;
                            return cached;
                        }
                    }
                    else if (observation) return cached;
                }
                if (wait is not null)
                {
                    wait.Session = _session;
                    if (_waitScope.Value is not null && after is null && channel.UiReloadFailure is null &&
                        _session is { } active && active.Player != Guid.Empty && !_uiReloadInProgress && !HasPendingTrade())
                        wait.Fault = TrackWait(channel, partition, active);
                    wait.EligibleForRestart = GetPublication(World)?.Value is not
                        ({ OnTaxi: true } or { PlayerCastingOrChanneling: true });
                }
            }
            finally
            {
                // The scan owns its unique partition. Clean it up before releasing the
                // device so cancellation never needs to acquire the device a second time.
                if (ReferenceEquals(channel, CampNpcs) || ReferenceEquals(channel, Engagement) ||
                    ReferenceEquals(channel, CorpseApproach))
                    _published.Remove((channel, partition));
                ExitRead(channel, partition, pending, trace, token);
            }
            trace.ChangeStage("retry");
            await Task.Delay(retryDelay, token).ConfigureAwait(false);
            if (ReferenceEquals(channel, StartupCatalog)) retryDelay = Math.Min(1000, retryDelay * 2);
        }
    }

    private bool VerifySampleSession(string channel, WowSnapshotStamp stamp, CancellationToken token)
    {
        try
        {
            return ObserveSession(channel, "sample_session", token) is not null &&
                stamp.Generation == _publicationGeneration;
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
        {
            LogReadIssue(channel, "sample_session", error.Message, error);
            return false;
        }
    }

    // New channels default to fresh reads. Display and static bindings have their own cadence.
    private bool AllowsRetainedObservation(object channel)
    {
        bool Is(object candidate) => ReferenceEquals(channel, candidate);
        if (Is(SelectionTracking) || Is(Players) || Is(AccountCharacter) || Is(StartupCatalog) || Is(Catalog)) return true;
        if (_automation.Value || InHuntStep) return false;
        return Is(World) || Is(Combat) || Is(Nearby) || Is(Loot) || Is(RecoveryUi) || Is(Position) ||
            Is(Status) || Is(Care) || Is(MaintenanceSupplies) || Is(Inventory) || Is(QuiverArrows) ||
            Is(RangedWeapon) || Is(CarriedArrows) || Is(Character) || Is(CleanupNpc) || Is(SpiritHealer);
    }

    private readonly InputCadence _skillSwitch = new(InputTiming.SkillSwitch);
    private (SkillGameSession Session, Guid Target, uint Spell)? _lastSkillPress;

    // Hold the provider gate only for the decision and the final fresh publication, never during the gap.
    private async Task EnterSkillInputAsync(SkillGameSession session, Guid target, uint spell, CancellationToken token)
    {
        while (true)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            var delay = _skillSwitch.Remaining;
            if (delay == TimeSpan.Zero || _lastSkillPress is not { } last || last.Session != session ||
                last.Spell == spell || (last.Target != Guid.Empty && target != Guid.Empty && last.Target != target) ||
                (GetPublication(World)?.Value is { Target.Defending: true } world && world.Session == session))
                return;
            _gate.Release();
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
    }

    private void MarkSkillPress(SkillGameSession session, Guid target, uint spell)
    {
        _lastSkillPress = (session, target, spell);
        _skillSwitch.MarkPress();
    }

    public TimeSpan LastCastInputDuration { get; private set; }

    public Task<SkillCombatFrame?> TryCastAsync(SkillCombatFrame expected, uint spellId, CancellationToken token,
        bool opening = false, bool melee = false, CombatPreferences style = default,
        Func<SkillCombatFrame, bool>? confirmCast = null) =>
        TryCastWithFeedbackAsync(expected, spellId, onAcknowledged: null, token, opening, melee, style, confirmCast);

    internal async Task<SkillCombatFrame?> TryCastWithFeedbackAsync(SkillCombatFrame expected, uint spellId,
        Action<PublishedWowSnapshot<SkillCombatFrame>>? onAcknowledged, CancellationToken token, bool opening = false,
        bool melee = false, CombatPreferences style = default, Func<SkillCombatFrame, bool>? confirmCast = null,
        WalkingCastCheck? walking = null)
    {
        if (keyboard is null) throw new InvalidOperationException("技能预览会话无法发键。");
        PublishedWowSnapshot<RoutePosition>? throwStart = null;
        if (spellId == 2764)
        {
            if (reader is not IWowPositionObservationSource) return null;
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                throwStart = CapturePublication(Position, token, requireComplete: true);
                if (throwStart is null || _session != expected.Session || throwStart.Value.MapId != expected.Session.Map)
                    return null;
            }
            finally { _gate.Release(); }
            // Let movement settle without holding the snapshot gate or blocking other readers.
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        await EnterSkillInputAsync(expected.Session, expected.Target, spellId, token).ConfigureAwait(false);
        try
        {
            if (throwStart is not null &&
                (CaptureAfter(Position, throwStart.Stamp, token) is not { } stopped ||
                 _session != expected.Session || stopped.MapId != throwStart.Value.MapId ||
                 PathRecordingBuffer.Distance(throwStart.Value.Point, stopped.Point) > .05))
                return null;
            var publication = CaptureInputPublication(Combat, token, new(SpellId: spellId, OpeningSkill: opening), out var fields);
            var observed = publication?.Value;
            // Preserve late feedback even when it makes the action unavailable. A veto cannot
            // authorize a missing key or bypass the provider's normal input checks below.
            if (confirmCast is not null && (observed is null || observed.Session != expected.Session ||
                observed.Target != expected.Target || !confirmCast(observed)))
                return null;
            if ((spellId==53 || reader.RogueSkills is { } kit && kit.Priority.Concat(kit.Opening)
                    .Any(s=>s.SpellId==spellId && RoguePlanner.Identify(s)==RogueAction.Backstab)) &&
                (!expected.CanBackstab || observed?.CanBackstab!=true))
            {
                logger.Info("skill.rogue.backstab_recheck",new Dictionary<string,object?>
                    {["spellId"]=spellId,["before"]=expected.TargetAspect,["after"]=observed?.TargetAspect});
                return null;
            }
            var lostRange = expected.ShotRanges.ContainsKey(spellId) &&
                observed?.ShotRanges.GetValueOrDefault(spellId, HunterRange.Pending) is null or HunterRange.Pending;
            if (style.Advice is { UtilityTrial: true } trial &&
                (opening || melee || !fields.Complete || !fields.SkillKey || observed is null ||
                 spellId != trial.SpellId || reader.RogueSkills is not { Enabled: true } plan ||
                 plan.SelectionMode == SkillSelectionMode.Manual || !plan.Discovered.Contains(spellId) ||
                 RoguePlanner.Choose(observed, plan.Priority, plan.Rogue, style).Preference != "utility_trial"))
                return null;
            if (style.Advice is { Sequence: true } &&
                (opening || melee || !fields.Complete || !fields.SkillKey || observed is null ||
                 reader.RogueSkills is not { } configured ||
                 !RoguePlanner.RecheckSequence(expected, observed, configured, style, spellId)))
            {
                logger.Info("skill.rogue.sequence_recheck", new Dictionary<string, object?>
                {
                    ["spellId"] = spellId, ["tick"] = expected.GameTick, ["observedTick"] = observed?.GameTick,
                    ["complete"] = fields.Complete, ["distance"] = observed?.TargetDistance
                });
                return null;
            }
            if (style.Advice is { SpellId: not 2764 } && expected.PlayerHealth.HasValue &&
                (observed?.PlayerHealth is not { Maximum: > 0 } fresh || fresh.Below(75))) return null;
            if (style.Advice is { SpellId: 2764 } finish &&
                (!opening || melee || spellId != finish.SpellId || !style.Enabled || style.Opener <= 0 ||
                 observed?.Session != finish.Session || observed.Target != finish.Target || observed.BlockedByClaim ||
                 !observed.CanFight || observed.Rogue is not { Health: > 0 } rogue ||
                 observed.OpeningSkills?.GetValueOrDefault(spellId) is not { Reason: SkillReadiness.Ready, Key: not null } ||
                 unchecked(observed.GameTick - expected.GameTick) > 1200 ||
                 expected.TargetDistance is not { } before || observed.TargetDistance is not { } after ||
                 !float.IsFinite(before) || !float.IsFinite(after) || before <= expected.MeleeReach ||
                 after <= observed.MeleeReach || after < before - .75f ||
                 rogue.Health != finish.State.Health || rogue.MaximumHealth != finish.State.MaximumHealth ||
                 (finish.GapThrow
                     ? !fields.Complete || finish.Tick == 0 || unchecked(expected.GameTick - finish.Tick) > 1200 ||
                       unchecked(observed.GameTick - finish.Tick) > 1200 || expected.Rogue != finish.State ||
                       rogue != finish.State || !RoguePlanner.CanThrowAcrossGap(expected) ||
                       !RoguePlanner.CanThrowAcrossGap(observed) ||
                       reader.RogueSkills is not { Enabled: true, Rogue.Enabled: true,
                           OpeningEnabled: true, Opening: [{ SpellId: 2764 }] }
                     : rogue.Health > rogue.MaximumHealth / 3) ||
                 observed.PlayerHealth is not { Maximum: > 0 } health || health.Below(75)))
            {
                logger.Info("skill.rogue.throw_recheck", new Dictionary<string, object?> { ["spellId"] = spellId });
                return null;
            }
            if (expected.Rogue is { } prior && (observed?.Rogue is not { } current ||
                current.Points != prior.Points || current.Energy < prior.Energy ||
                current.SliceActive != prior.SliceActive || current.Maximum != prior.Maximum ||
                (reader.RogueSkills is { } skills
                    ? !opening && RoguePlanner.Choose(observed, skills.Priority, skills.Rogue, style).SpellId != spellId
                    : current.Health != prior.Health)))
            {
                logger.Info("skill.rogue.recheck", new Dictionary<string, object?>
                {
                    ["spellId"] = spellId, ["targetId"] = expected.Target, ["points"] = observed?.Rogue?.Points,
                    ["energy"] = observed?.Rogue?.Energy, ["health"] = observed?.Rogue?.Health
                });
                return null;
            }
            if (lostRange || !fields.SkillKey || observed is null || observed.Session != expected.Session || observed.Target != expected.Target ||
                CastKey(observed, spellId, opening, melee) is not { } key || key != CastKey(expected, spellId, opening, melee))
            {
                LogSkillInputBlock(expected, observed, spellId, lostRange || observed is not null && !fields.Complete && !fields.SkillKey, opening, melee);
                return null;
            }
            if (walking is { } check && !ConfirmWalkingCast(observed, check, token)) return null;
            token.ThrowIfCancellationRequested();
            MarkSkillPress(observed.Session, observed.Target, spellId);
            var startedInput = Stopwatch.GetTimestamp();
            var input = await keyboard.PressKeyAsync(key, InputTiming.Combat(), token).ConfigureAwait(false);
            LastCastInputDuration = Stopwatch.GetElapsedTime(startedInput);
            if (input.Success) onAcknowledged?.Invoke(publication!);
            else
                logger.Warn("skill.input.unacknowledged", new Dictionary<string, object?>
                {
                    ["spellId"] = spellId, ["targetId"] = observed.Target, ["key"] = key, ["gameTick"] = observed.GameTick
                });
            return observed;
        }
        finally { _gate.Release(); }
    }

    // Under the input lease, after pacing and the skill recheck. Never authorize
    // a moving cast with the direction that preceded the last mouse movement.
    private bool ConfirmWalkingCast(SkillCombatFrame expected, WalkingCastCheck check, CancellationToken token)
    {
        if (check.Boundary.Stamp.Generation != _publicationGeneration ||
            CapturePublication(World, token, requireComplete: true)?.Value is not
                { Life: HuntLife.Alive, PlayerCastingOrChanneling: false, OnTaxi: not true } current ||
            current.Session != expected.Session || current.Target.Id != expected.Target ||
            current.Target is not { Position: { } point, Health: > 0, Eligible: true, BlockedByClaim: false } ||
            CapturePublication(TurnCamera, token, requireComplete: true) is not { } angle ||
            angle.Value.Session != expected.Session || !check.Boundary.ConfirmedBy(angle.Stamp, angle.Value.Camera))
            return false;
        var origin = current.Position.Point;
        var bearing = Math.Atan2((double)(point.Y - origin.Y), (double)(point.X - origin.X)) * 180 / Math.PI;
        return Math.Abs(RouteFollower.ShortestYaw(bearing - angle.Value.Camera.Yaw)) <= check.Tolerance;
    }

    private static string? CastKey(SkillCombatFrame frame, uint spellId, bool opening, bool melee)
    {
        if (spellId == MeleeStart.Spell && frame.Attack is not null) return frame.MeleeStartKey;
        if (opening) return frame.OpeningKey(spellId);
        return frame.IsMeleeReady(spellId) == melee ? frame.ReadyKey(spellId) : null;
    }

    private void LogSkillInputBlock(SkillCombatFrame expected, SkillCombatFrame? fresh, uint spellId, bool incompleteKey,
        bool opening, bool melee)
    {
        var reason = fresh switch
        {
            null => SkillReadiness.SnapshotUnavailable,
            _ when fresh.Session != expected.Session => SkillReadiness.SessionChanged,
            _ when fresh.Target != expected.Target => SkillReadiness.TargetChanged,
            { BusyReason: { } busy } => busy,
            _ when !melee && incompleteKey => SkillReadiness.ReadIncomplete,
            _ when opening && fresh.OpeningKey(spellId) is null => fresh.OpeningSkills?.GetValueOrDefault(spellId).Reason ??
                SkillReadiness.NotReady,
            _ when opening => SkillReadiness.BindingChanged,
            _ when CastKey(fresh, spellId, opening, melee) is null => melee ? fresh.MeleeUnavailableReason(spellId) :
                fresh.RangedUnavailableReason(spellId),
            _ => SkillReadiness.BindingChanged
        };
        var key = (melee, spellId);
        var blocked = (expected.Session, expected.Target, reason);
        var now = Environment.TickCount64;
        if (_lastSkillInputBlocks.TryGetValue(key, out var last) && last.Decision == blocked && now - last.At < 5000) return;
        _lastSkillInputBlocks[key] = (blocked, now);
        var status = fresh?.RangedStatus(spellId);
        var fields = new Dictionary<string, object?>
        {
            ["targetId"] = expected.Target, ["spellId"] = spellId, ["reason"] = reason.ToString(),
            ["distance"] = melee || opening ? fresh?.MeleeDistance ?? status?.Distance : status?.Distance
        };
        if (spellId == MeleeStart.Spell)
        {
            fields["attackMode"] = fresh?.Attack?.Mode;
            fields["expectedHunterRange"] = expected.HunterRange?.ToString();
            fields["expectedKey"] = expected.MeleeStartKey;
            fields["currentKey"] = fresh?.Attack?.Key;
            fields["canFight"] = fresh?.CanFight;
            fields["blockedByClaim"] = fresh?.BlockedByClaim;
            fields["hunterRange"] = fresh?.HunterRange?.ToString();
        }
        if (!melee)
        {
            fields["expectedKey"] = opening ? expected.OpeningKey(spellId) : expected.ReadyKey(spellId);
            fields["observedKey"] = opening ? fresh?.OpeningKey(spellId) : fresh?.Keys.GetValueOrDefault(spellId);
            if (opening) fields["opening"] = true;
            fields["observedTargetId"] = fresh?.Target;
            if (fresh?.ShotRanges.TryGetValue(spellId, out var shot) == true) fields["shotRange"] = shot.ToString();
            fields["gameTick"] = fresh?.GameTick;
            if (reason == SkillReadiness.Cooldown && status?.BlockingCooldown is { } cooldown)
                fields["blockingCooldown"] = cooldown;
            if (status?.Action is { } action)
            {
                fields["actionSlot"] = action.Slot;
                fields["actionRequirements"] = action.Requirements;
                fields["actionResources"] = action.Resources;
            }
        }
        logger.Info(melee ? "skill.melee.input_blocked" : "skill.ranged.input_blocked", fields);
    }

    internal Task<MonsterView?> ReadMonsterViewAsync(SkillGameSession session, CancellationToken token) =>
        ReadHuntSampleAsync(Pose, ct =>
        {
            if (Capture(Pose, ct, requireComplete: true) is not
                { Fields: { IsDead: false, Camera.Projection: { } projection } } pose || pose.Session != session)
                return null;
            var pointer = Capture(GearPointer, ct, requireComplete: true);
            return pointer?.Session == session ? new MonsterView(projection, pointer.Cursor.Bounds) : null;
        }, token);

    internal async Task<bool> TryHuntInputAsync(HuntWorld expected, Func<HuntWorld, CancellationToken, Task<bool>> dispatch,
        CancellationToken token, Func<HuntWorld, bool>? canDispatch = null, HuntInput? action = null,
        bool verifyPetLevel = false, bool verifyPetMana = false, Guid selection = default, decimal? selectionReach = null,
        Action<PublishedWowSnapshot<HuntWorld>>? onDispatched = null, bool requireAttacker = false,
        Func<HuntWorld, MonsterAim, CancellationToken, Task<bool>>? aim = null, Action? onSelectionOutOfRange = null,
        ShotGuard? tabShotGuard = null, Action<HuntSelectionVeto>? onSelectionBlocked = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            NearbyMonster? candidate = null;
            if (selection != Guid.Empty)
            {
                var roster = CaptureCandidate(selection, token, out var verification);
                candidate = roster?.Value.Units.FirstOrDefault(unit => unit.Id == selection);
                var candidateBlock = roster?.Value switch
                {
                    null when _session is not null && _session != expected.Session => "session_changed",
                    null => "candidate_snapshot_unverified",
                    { Session: var scope } when scope != expected.Session => "session_changed",
                    _ when candidate is null => "candidate_missing",
                    _ when !verification.Monster => "candidate_fields_unverified",
                    _ => null
                };
                if (candidateBlock is not null) return RejectCandidate(candidateBlock, roster?.Value, candidate);
            }
            var publication = CaptureInputPublication(World, token, default, out var fields);
            var observed = publication?.Value;
            var worldBlock = observed switch
            {
                null when _session is not null && _session != expected.Session => "session_changed",
                null => "world_snapshot_unverified",
                { Session: var scope } when scope != expected.Session => "session_changed",
                { Life: var life } when life != expected.Life => "life_changed",
                _ when verifyPetLevel && !fields.PlayerLevel => "pet_level_unverified",
                _ when verifyPetLevel && observed.PlayerLevel <= petLevelLimit => "pet_level_limited",
                _ when verifyPetMana && !fields.PlayerMana => "pet_mana_unverified",
                _ when requireAttacker && (candidate is null || !observed.IsDefenseTarget(candidate)) => "candidate_no_longer_attacking",
                _ when selectionReach is { } reach && (candidate?.Position is not { } destination ||
                    PathRecordingBuffer.Distance(observed.Position.Point, destination) > (double)reach) => "candidate_outside_acquire_range",
                _ when canDispatch?.Invoke(observed) == false => "guard_rejected",
                _ => null
            };
            if (worldBlock == "candidate_outside_acquire_range") onSelectionOutOfRange?.Invoke();
            if (worldBlock is "candidate_outside_acquire_range" or "candidate_no_longer_attacking")
                return RejectCandidate(worldBlock);
            if (worldBlock is not null) return RejectInput(worldBlock);
            token.ThrowIfCancellationRequested();
            bool dispatched;
            if (aim is not null || action == HuntInput.SelectEnemyTab)
            {
                var panels = CaptureInputPublication(Panels, token,
                    new(PanelAction: aim is null ? "tab_select" : "mouse_select"), out var panelFields)?.Value;
                if (panels?.Session != expected.Session || !panelFields.Complete) return RejectInput("panels_unavailable");
                if (panels.Bags) return RejectInput("bags_open");
                if (panels.Map || panels.OtherOpen || panels.Blocked) return RejectInput("panel_open");
            }
            if (aim is not null)
            {
                if (candidate?.Position is not { } point) return RejectCandidate("candidate_missing");
                if (Capture(Pose, token, requireComplete: true) is not
                    { Fields: { IsDead: false, Camera.Projection: { } projection } } pose ||
                    pose.Session != expected.Session) return RejectInput("projection_unavailable");
                if (Capture(RecoveryUi, token, requireComplete: true) is not
                    { PopupOpen: false, GossipOpen: false } ui || ui.Session != expected.Session)
                    return RejectInput("cursor_blocked");
                // Camera and UI collection can take longer than a moving target needs
                // to leave the original projection. Revalidate its position last.
                var latestRoster = CaptureCandidate(selection, token, out var latestFields);
                var latestCandidate = latestRoster?.Value.Units.FirstOrDefault(unit => unit.Id == selection);
                if (latestRoster?.Value.Session != expected.Session || !latestFields.Monster ||
                    latestCandidate?.Position is not { } latestPoint)
                    return RejectCandidate("candidate_fields_unverified", latestRoster?.Value, latestCandidate);
                if (requireAttacker && !observed!.IsDefenseTarget(latestCandidate))
                    return RejectCandidate("candidate_no_longer_attacking");
                if (selectionReach is { } latestReach &&
                    PathRecordingBuffer.Distance(observed!.Position.Point, latestPoint) > (double)latestReach)
                {
                    onSelectionOutOfRange?.Invoke();
                    return RejectCandidate("candidate_outside_acquire_range");
                }
                token.ThrowIfCancellationRequested();
                dispatched = await aim(observed!, new(latestPoint, projection, ui.Cursor), token).ConfigureAwait(false);
            }
            else
            {
                if (tabShotGuard is not null && (candidate?.Position is not { } target ||
                    !tabShotGuard(observed!, null, target, token))) return RejectCandidate("shot_obstructed");
                dispatched = await dispatch(observed!, token).ConfigureAwait(false);
            }
            if (dispatched) onDispatched?.Invoke(publication!);
            return dispatched;
        }
        finally { _gate.Release(); }

        bool RejectCandidate(string reason, HuntMonsters? published = null, NearbyMonster? unit = null)
        {
            // A failed device reply is ambiguous. Signal only a candidate veto
            // before either selection dispatch callback could run.
            if (reason != "session_changed" && selection != Guid.Empty &&
                action is HuntInput.SelectEnemy or HuntInput.SelectEnemyTab) onSelectionBlocked?.Invoke(new(
                    reason == "candidate_fields_unverified" && published?.Session == expected.Session &&
                    published.CarriedUnits.Contains(selection) ? unit : null));
            return RejectInput(reason);
        }

        bool RejectInput(string reason)
        {
            if (action is HuntInput.SelectEnemy or HuntInput.SelectEnemyTab)
                LogSelectionInput(expected, selection, "preflight", "blocked", reason: reason, mouse: aim is not null);
            return false;
        }
    }

    internal void LogSelectionInput(HuntWorld expected, Guid candidate, string stage, string result, string? reason = null,
        string? error = null, string? inputDevice = null, double? elapsedMs = null, bool mouse = false, string? aimTrace = null)
    {
        const string name = "hunt.select.input";
        var fields = new Dictionary<string, object?>
        {
            ["processId"] = expected.Session.ProcessId, ["mapId"] = expected.Session.Map,
            ["targetId"] = candidate, ["selectedId"] = expected.Target.Id, ["key"] = mouse ? "MouseLeft" : HuntWorld.SelectEnemyKey,
            ["stage"] = stage, ["result"] = result, ["reason"] = reason,
            ["inputDevice"] = inputDevice, ["error"] = error, ["elapsedMs"] = elapsedMs
        };
        if (aimTrace is { Length: > 0 }) fields["aimTrace"] = aimTrace;
        if (result is "acknowledged" or "confirmed") logger.Info(name, fields);
        else logger.Warn(name, fields);
    }

    internal async Task<bool> TryLootInputAsync(HuntLoot expected, HuntLootAction action,
        Func<HuntLoot, WowSnapshotStamp, LootInputTrace, CancellationToken, Task<bool>> dispatch,
        CancellationToken token)
    {
        var trace = new LootInputTrace();
        PublishedWowSnapshot<HuntLoot>? observed = null;
        var entered = false;
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            if (expected.Id != _lootPartition) return trace.Block("partition_changed");
            observed = CapturePublication(Loot, token, partition: expected.Id, requireComplete: true);
            if (observed is null) return trace.Block("preflight_incomplete");
            var current = observed.Value;
            if (current.Life != HuntLife.Alive) return trace.Block("player_not_alive");
            if (current.Session != expected.Session) return trace.Block("session_changed");
            token.ThrowIfCancellationRequested();
            return await dispatch(current, observed.Stamp, trace, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            trace.Interruption = error;
            throw;
        }
        finally
        {
            if (entered) _gate.Release();
            LogLootInput(expected, action, observed, trace, entered);
        }
    }

    internal async Task<bool> TryRecoveryClickAsync(HuntWorld expected, HuntInput action, RecoveryButton target,
        Func<HuntWorld, CancellationToken, Task<bool>> dispatch, CancellationToken token, HuntSpiritHealer? healer = null,
        MonsterAvoidanceSettings? monsterAvoidance = null)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var survey = action == HuntInput.ReclaimCorpse && monsterAvoidance?.ReviveAvoidance != false
                ? CaptureRevivalSurvey(token) : null;
            var world = Capture(World, token);
            if (world is null || world.Session != expected.Session || world.Life != expected.Life) return false;
            if (action == HuntInput.ReclaimCorpse && !HuntReviveArea.CanLand(world, survey,
                monsterAvoidance ?? MonsterAvoidanceSettings.Default)) return false;
            var healerAction = action is HuntInput.ConfirmSpiritHealer or HuntInput.AcceptSpiritHealerWarning or HuntInput.SelectSpiritHealerOption;
            if (healerAction && (healer is null || !TryVerifySpiritHealer(world, healer, token, out _)))
                return false;
            var ui = Capture(healerAction ? SpiritHealerUi : RecoveryUi, token);
            if (ui is null || ui.Session != expected.Session || ui.Button(action) != target ||
                !target.Bounds.Contains(ui.Cursor.Position)) return false;
            return await dispatch(world, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private T? Capture<T>(Channel<T> channel, CancellationToken token, bool requireComplete = false, Guid partition = default)
        where T : class =>
        CapturePublication(channel, token, partition, requireComplete)?.Value;

    private PublishedWowSnapshot<T>? CapturePublication<T>(Channel<T> channel, CancellationToken token,
        Guid partition = default, bool requireComplete = false) where T : class =>
        CaptureAndPublish(channel, token, partition, requireComplete, input: null, out _);

    private PublishedWowSnapshot<HuntMonsters>? CaptureCandidate(Guid id, CancellationToken token, out InputFields fields)
    {
        try { return CaptureInputPublication(Candidate, token, new(MonsterId: id), out fields, id); }
        finally { _published.Remove((Candidate, id)); }
    }

    private PublishedWowSnapshot<T>? CaptureInputPublication<T>(Channel<T> channel, CancellationToken token,
        InputSubject subject, out InputFields fields, Guid partition = default) where T : class =>
        CaptureAndPublish(channel, token, partition, requireComplete: false, subject, out fields);

    private PublishedWowSnapshot<T>? CaptureAndPublish<T>(Channel<T> channel, CancellationToken token,
        Guid partition, bool requireComplete, InputSubject? input, out InputFields inputFields,
        ActionRequest<T>? request = null, bool allowBagOmissions = false, bool allowScanYield = false) where T : class
    {
        inputFields = default;
        token.ThrowIfCancellationRequested();
        // Direct input and revival checks own the device through dispatch. Do not
        // re-enter the same mutable scanner while a background traversal is active.
        if (ReferenceEquals(channel, Nearby) && _activeScans.ContainsKey(channel)) return null;
        if (ReferenceEquals(channel,Care) || ReferenceEquals(channel,CareFeedback) || ReferenceEquals(channel,ScopedCare))
            Volatile.Write(ref _lastCare,null);
        if (channel.Partitioned != (partition != Guid.Empty))
            throw new ArgumentException($"快照分区与通道 {channel.Name} 不一致。", nameof(partition));
        var stage = "session";
        try
        {
            var session = ObserveSession(channel.Name, stage, token);
            if (ReferenceEquals(channel, Catalog) && _initialCatalog is { } recoveredCatalog)
            {
                _initialCatalog = null;
                if (session is not null && recoveredCatalog.Session == session && GetPublication(Catalog) is null)
                    Publish(Catalog, Guid.Empty, recoveredCatalog);
            }
            if (session is not { } scope) return null;
            request?.Round.Begin(_publicationGeneration, GetPublication(channel, partition)?.Stamp.Version);
            // Validate the session before reusing display fields. Login and exit use the independent Character channel.
            if (ReferenceEquals(channel, AccountCharacter))
            {
                var now = _accountClock.GetTimestamp();
                if (_lastAccountLevelAttempt is { } last && _accountClock.GetElapsedTime(last, now) < AccountRefreshInterval &&
                    GetPublication(channel) is { } cached) return cached;
                _lastAccountLevelAttempt = now;
            }
            if (ReferenceEquals(channel, StartupCatalog) && !reader.NeedsCombatBindings &&
                GetPublication(channel) is { } startup) return startup;
            var radarSurvey = input is null && ReferenceEquals(channel, Nearby) && RadarSurveyDue;
            SkillObservation<T> observed;
            try
            {
                stage = "prepare_session";
                if (!ReferenceEquals(channel, DeviceCharacterName)) reader.PrepareSession(scope);
                stage = "observe";
                if (ReferenceEquals(channel, StartupCatalog)) _petStartupAttempts++;
                // A map or character change can start a new session inside the running hunt.
                if (ReferenceEquals(channel, World) && input is null &&
                    ((reader.UsesPetBindings && _petKeys is null && _petStartupAttempts < 2) ||
                     (useStartupStealth && !_stealthInitialized && _petStartupAttempts == 0)))
                {
                    var generation = _publicationGeneration;
                    CapturePublication(StartupCatalog, token);
                    if (_publicationGeneration != generation) return null;
                }
                if (ReferenceEquals(channel, Combat) && input is null && reader.NeedsCombatBindings &&
                    Environment.TickCount64 - _lastCombatBindingsAttempt >= 1000)
                {
                    var generation = _publicationGeneration;
                    CapturePublication(StartupCatalog, token);
                    if (_publicationGeneration != generation) return null;
                    _lastCombatBindingsAttempt = Environment.TickCount64;
                }
                if (request?.Plan.Observe is { } observe)
                    observed = observe(request.Round, scope, token);
                else if (ReferenceEquals(channel, Panels) && input is not null)
                    observed = (SkillObservation<T>)(object)((IWowPanelSource)reader).ObserveSelectionPanels(scope, token);
                else if (ReferenceEquals(channel, MovementPanels) && input is { AllowOptionalPanelVisibility: true })
                    observed = (SkillObservation<T>)(object)((IWowPanelSource)reader).ObserveMovementPanels(scope, token,
                        error => LogReadIssue(channel.Name, "optional_panel_visibility", error.Message, error));
                else if (ReferenceEquals(channel, RepairResult))
                {
                    if (_pendingRepair is not { } repair || repair.Trace.Stamp.Partition != partition ||
                        repair.Trace.Stamp.Generation != _publicationGeneration) return null;
                    observed = (SkillObservation<T>)(object)((IWowTransactionObservationSource)reader).ObserveRepairResult(scope, repair.Ids, token);
                }
                else if (ReferenceEquals(channel, AccountCharacter) && GetPublication(AccountCharacter) is { } known)
                    observed = (SkillObservation<T>)(object)((IWowCharacterObservationSource)reader)
                        .ObserveCharacter(scope, token, known.Value);
                else if (ReferenceEquals(channel, Players) && input is null)
                {
                    if (Scan(Players, scope, token, access => ((IWowPlayerSource)reader)
                        .PreparePlayerScan(scope, token, access.Read)) is not { } roster) return null;
                    observed = (SkillObservation<T>)(object)roster;
                }
                else if (allowScanYield && ReferenceEquals(channel, Nearby) && input is null)
                {
                    if (Scan(Nearby, scope, token, access => ((IWowHuntObservationSource)reader)
                        .PrepareMonsterScan(scope, token, radarSurvey, access)) is not { } scanned) return null;
                    observed = (SkillObservation<T>)(object)scanned;
                }
                else if (radarSurvey)
                    observed = (SkillObservation<T>)(object)((IWowHuntObservationSource)reader).ObserveRadarMonsters(scope, token);
                else if (reader is IWowInventoryAccessSource &&
                    (ReferenceEquals(channel, EquipmentItems) || ReferenceEquals(channel, BagExpansion)))
                {
                    var access = CapturePublication(ReferenceEquals(channel, EquipmentItems) ? InventoryAccessFacts : BagAccessFacts, token);
                    if (access?.Value.Session != scope) return null;
                    observed = ObserveInventoryWithAccess(channel, access, token);
                }
                else if (ReferenceEquals(channel, Combat) && input is { SpellId: var spellId })
                    observed = (SkillObservation<T>)(object)reader.ObserveCombatInput(scope, spellId, input.Value.OpeningSkill, token);
                else if (ReferenceEquals(channel, Care) && input is { CareAction: { } heal })
                    observed = (SkillObservation<T>)(object)((IWowHuntCareObservationSource)reader).ObserveCareInput(scope, heal, token);
                else observed = (channel.Observe ?? throw new InvalidOperationException($"通道 {channel.Name} 仅接收派生快照。"))(
                    reader, scope, partition, token);
            }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
            {
                LogReadIssue(channel.Name, stage, error.Message, error,
                    transactionPartition: ReferenceEquals(channel, TransactionItem) || ReferenceEquals(channel, RepairResult) ? partition : null);
                var stageBeforeVerification = stage;
                stage = "verify_session";
                token.ThrowIfCancellationRequested();
                if (ObserveSession(channel.Name, stage, token) == scope)
                {
                    if (ReferenceEquals(channel, MovementPanels) && input is { AllowOptionalPanelVisibility: true })
                    {
                        inputFields = new() { OptionalPanelUnavailable = true };
                        return null;
                    }
                    TrackCacheRecovery(channel, stageBeforeVerification, error);
                    TrackUiReadFailure(channel, error);
                    if (!ReferenceEquals(channel, Panels) || input?.PanelAction != null)
                        TrackBlockage(channel, error, scope, input?.PanelAction ?? channel.Name);
                }
                return null;
            }
            stage = "verify_session";
            token.ThrowIfCancellationRequested();
            var current = ObserveSession(channel.Name, stage, token);
            if (current != scope)
            {
                if (current is { } next)
                    LogReadIssue(channel.Name, stage, "采集期间角色会话已切换。",
                        sessionIssue: new("session_changed", next.ProcessId, next.Module), previousSession: scope);
                return null;
            }
            token.ThrowIfCancellationRequested();
            var value = observed.Value;
            if (!MatchesScope(value, scope, partition)) return null;
            if (!observed.Complete && ReferenceEquals(channel, MovementPanels) && input is { AllowOptionalPanelVisibility: true })
            {
                inputFields = new() { OptionalPanelUnavailable = true };
                return null;
            }
            if (observed is SkillObservation<BagInventory> { UnreadBagItems.IsEmpty: false } bag)
            {
                var gap = bag.UnreadBagItems[0];
                LogReadIssue(channel.Name, "item",
                    $"背包物品短读 {bag.UnreadBagItems.Length} 格，首格 {gap.Bag}/{gap.Slot}。", gap.Error);
                if (!allowBagOmissions || bag.Value.Items.Length == 0 || GetPublication(channel, partition) is null)
                    return null;
            }
            if (ReferenceEquals(channel, Nearby) && observed is SkillObservation<HuntMonsters> survey &&
                (survey.Complete || survey.RevivalCoverageVerified))
            {
                var threats = survey.Complete ? survey.Value : MergeMonsters(survey, new(scope, []));
                Publish(RevivalSurvey, Guid.Empty, new(scope, threats.Units, threats.Contacts));
            }
            observed = ProjectReadings(observed, scope);
            if ((ReferenceEquals(channel, Care) || ReferenceEquals(channel, ScopedCare)) && input is null && reader is IWowCareActionSource { CareRules.Count: > 0 } actions &&
                observed is SkillObservation<HuntCareSnapshot> vitals)
            {
                var careReady = CompleteCareActions(vitals, actions, scope, token);
                if (careReady is null) return null;
                observed = (SkillObservation<T>)(object)careReady;
            }
            if (request is not null)
            {
                request.Round.CheckExpiry();
                var assembled = request.Plan.Assemble(request.Round, observed);
                if (assembled is not { Complete: true } || !MatchesScope(assembled.Value, scope, partition)) return null;
                token.ThrowIfCancellationRequested();
                observed = assembled;
            }
            value = observed.Value;
            if (value is MaintenanceSupplyFields { BagSpace: null, Arrows: null, DurabilityObserved: false })
                return null;
            if (ReferenceEquals(channel, StartupCatalog) && observed is SkillObservation<SkillCatalog> bindingCatalog)
            {
                void BlockStartup(string step, string reason, StartupBindingSnapshot? keys = null)
                {
                    _startupCatalogBlocked = true;
                    var failure = step is "startup_keys" or "startup_pet" ? bindingCatalog.StartupKeyFailure : null;
                    LogReadIssue(channel.Name, step, reason, failure, startup: (bindingCatalog, keys));
                    if (failure != null) TrackCacheRecovery(channel, step, failure);
                }
                if (bindingCatalog.SpecialActionBar)
                {
                    BlockStartup("startup_page", "特殊动作条正在显示。");
                    return null;
                }
                var bindings = StartupBindingSnapshot.Confirm(bindingCatalog.Value, bindingCatalog.UnobservedSkillKeys);
                var publishedBindings = Publish(StartupBindings, Guid.Empty, bindings);
                reader.AcceptStartupBindings(publishedBindings);
                if (!AcceptPetBindings(publishedBindings.Value))
                {
                    BlockStartup("startup_pet", "等待召唤或复活宠物键位复核。", bindings);
                    return null;
                }
                if (!bindingCatalog.Complete && (!bindingCatalog.PlayerBookComplete || bindingCatalog.UnobservedSkillKeys.IsEmpty ||
                    !publishedBindings.Value.Confirmed.Values.Any(slots => slots.Any(slot => !slot.Keys.IsDefaultOrEmpty))))
                {
                    if (!bindingCatalog.PlayerBookComplete)
                        BlockStartup("startup_book", bindingCatalog.Issue ?? "已学技能簿读取不完整。", bindings);
                    else
                        BlockStartup("startup_keys", bindingCatalog.Issue ?? bindingCatalog.StartupKeyIssue ??
                            "技能目录不完整，未满足部分发布条件。", bindings);
                    return null;
                }
                // Freeze even an unbound result. A later settings switch can reuse the same startup catalog.
                if (!_stealthInitialized)
                {
                    _startupStealth = publishedBindings.Value.StealthKey();
                    _stealthInitialized = true;
                }
                value = (T)(object)(bindingCatalog.Value with { StartupRanks = publishedBindings.Value.ResolveRankCandidates(bindingCatalog.Value.Learned) });
                observed = observed with { Value = value };
            }
            var key = (channel, partition);
            var previous = GetPublication(channel, partition)?.Value;
            if (!observed.Complete && ReferenceEquals(channel, Candidate) &&
                GetPublication(Nearby)?.Value.Units.FirstOrDefault(unit => unit.Id == partition) is { } priorCandidate)
                previous = (T)(object)new HuntMonsters(scope, [priorCandidate]);
            if (!observed.Complete)
            {
                if (observed.Issue is { } issue) LogReadIssue(channel.Name, "observe", issue, slots: observed.SlotReadIssue);
                if (value is SkillCombatFrame combat && observed.RangedSkillReadFailures is { } failures)
                    foreach (var (spellId, error) in failures)
                        LogReadIssue(channel.Name, "observe", error.Message, error,
                            combatSkill: (spellId, combat.Target, combat.GameTick));
                if (channel.Merge is not { } merge) return null;
                if (!observed.PlayerCombatObserved && previous is not HuntWorld { PlayerInCombat: not null }) return null;
                if (observed is SkillObservation<NearbyPlayers> partial && partial.Value.Distances.Count == 0) return null;
                // Inactive entities can leave an issue even when both table passes and
                // all inactive flags agree. A verified empty survey advances movement
                // on every scan, without carrying forward monsters that are gone.
                if (observed is SkillObservation<HuntMonsters>
                    { TraversalVerified: true, RevivalCoverageVerified: true, Value.Units.Count: 0 })
                    value = observed.Value;
                else if (previous is not null && observed is SkillObservation<HuntMonsters> empty &&
                    !empty.TraversalVerified && empty.VerifiedRoster is null && empty.Value.Units.Count == 0 && empty.Removed.IsEmpty) return null;
                else if (previous is not null)
                    value = merge(observed, previous);
                else if ((!ReferenceEquals(channel, Inventory) || allowBagOmissions) &&
                    _pending.TryGetValue(key, out var pending))
                    value = merge(observed, (T)pending);
                else if (observed is SkillObservation<HuntMonsters> monsters)
                {
                    if (!monsters.TraversalVerified && !monsters.RevivalCoverageVerified) return null;
                    var first = MergeMonsters(monsters, new(scope, []));
                    if (first.Units.Count == 0 && first.Contacts.Count == 0 && !monsters.RevivalCoverageVerified) return null;
                    value = (T)(object)first;
                }
                else if (value is HuntWorld { Life: HuntLife.Alive, PlayerLevel: null } ||
                    value is SkillCatalog { Learned.IsEmpty: true, Slots.IsEmpty: true } &&
                    !observed.PlayerBookComplete)
                    return null;
            }
            // Only the ordinary bag view can accumulate a cold inventory. Inputs and sale preparation
            // must establish their own evidence and cannot consume a pending display sample.
            if (allowBagOmissions && previous is null && value is BagInventory firstBag &&
                firstBag.Items.Any(item => string.IsNullOrWhiteSpace(item.Name)))
            {
                _pending[key] = value;
                return null;
            }
            if (value is HuntPoseObservation { Fields.Camera: null } or HuntPoseObservation { Fields.IsDead: null } ||
                value is MaintenanceSupplyFields supplies && (ReferenceEquals(channel, MaintenanceCheck)
                    ? supplies.Check is null : supplies.Snapshot is null) ||
                request is null && value is HuntCareSnapshot { Life: HuntLife.Alive } care && !HasCareVitals(care))
            {
                _pending[key] = value;
                return null;
            }
            if (!observed.SelectKeyObserved)
            {
                LogReadIssue(channel.Name, "input_bindings", "本次未能核实友方选择键位。");
                if (value is MerchantInteraction target && previous is MerchantInteraction prior)
                    value = (T)(object)(target with { SelectFriendlyKey = prior.SelectFriendlyKey });
            }
            if (value is HuntMonsters nearby && nearby.Incomplete != !observed.Complete)
                value = (T)(object)(nearby with { Incomplete = !observed.Complete });
            if (value is HuntWorld world)
            {
                var peaceful = observed.PlayerCombatObserved && world.PlayerInCombat == false &&
                    world.Life == HuntLife.Alive && !world.Target.Defending &&
                    (!world.HasActivePet || world.LocalPets.Count > 0) &&
                    !world.LocalPets.Any(p => p.InCombat);
                if (world.PeaceConfirmed != peaceful) world = world with { PeaceConfirmed = peaceful };
                var previousWorld = previous as HuntWorld;
                if (world.CanSummonPet && world.PlayerMana is null && previousWorld is { CanSummonPet: true, PlayerMana: { } mana })
                    world = world with { PlayerMana = mana };
                if (useStartupStealth) world = world with { StealthKey = _startupStealth };
                var keys = _petKeys ?? _partialPetBindings?.PetKeys ?? default;
                value = (T)(object)(world.PetKeys == keys ? world : world with { PetKeys = keys });
                var combat = world.LocalPets.Where(pet => pet.InCombat).ToArray();
                if (!combat.SequenceEqual(previousWorld?.LocalPets.Where(pet => pet.InCombat) ?? []))
                    logger.Info("hunt.pet.combat", new Dictionary<string, object?>
                    {
                        ["petCount"] = combat.Length,
                        ["petTargets"] = string.Join(",", combat.Select(pet => pet.Target)),
                        ["playerLevel"] = world.PlayerLevel
                    });
            }
            if (value is SkillCatalog catalog) value = (T)(object)(catalog with { Session = scope });
            _pending.Remove(key);
            var publication = Publish(channel, partition, value);
            if (publication is PublishedWowSnapshot<CombatAmmoState> ammoPublished)
            {
                // The equipped slot was verified in this same sample. Never project presence into a quantity.
                Publish(RangedWeapon, Guid.Empty, ammoPublished.Value.Weapon);
                _lastHuntRead[RangedWeapon.Name] = DateTimeOffset.UtcNow;
            }
            else if (value is CarriedArrowStock or QuiverArrowStock ||
                value is EquippedRangedWeapon weapon && GetPublication(CombatAmmo)?.Value.Weapon != weapon)
                _published.Remove((CombatAmmo, Guid.Empty));
            if (ReferenceEquals(channel, Nearby) && publication is PublishedWowSnapshot<HuntMonsters> monstersPublished)
                Volatile.Write(ref _lastSurvey, new(monstersPublished, Stopwatch.GetTimestamp(),
                    observed.Complete || observed is SkillObservation<HuntMonsters>
                        { TraversalVerified: true, RevivalCoverageVerified: true, Value.Units.Count: 0 }));
            if (publication is PublishedWowSnapshot<NearbyPlayers> publishedPlayers)
                Volatile.Write(ref _lastPlayers, new(publishedPlayers, Stopwatch.GetTimestamp()));
            if (publication is PublishedWowSnapshot<HuntCareSnapshot> carePublication)
            {
                var ordinary = ReferenceEquals(channel, Care) && request is null &&
                    (observed.CareActions is not null || reader is IWowCareActionSource { CareRules.Count: > 0 });
                var verifiedSkills = ReferenceEquals(channel, ScopedCare) && observed.CareActions is not null &&
                    carePublication.Value.HealthSkillReadiness.Count > 0;
                Volatile.Write(ref _lastCare, observed.Complete && input is null && (ordinary || verifiedSkills)
                    ? new CarePublication(carePublication, Stopwatch.GetTimestamp()) : null);
            }
            if (ReferenceEquals(channel, StartupCatalog) && publication.Value is SkillCatalog ready &&
                (_startupCatalogBlocked || previous is null))
            {
                logger.Info("skill.startup.catalog_ready", new Dictionary<string, object?>
                {
                    ["processId"] = scope.ProcessId, ["attempt"] = _petStartupAttempts,
                    ["recovered"] = _startupCatalogBlocked, ["complete"] = observed.Complete,
                    ["mainPage"] = ready.MainPage, ["actionBarOnly"] = ready.ActionBarOnly,
                    [ready.ActionBarOnly ? "barSpellCount" : "learnedCount"] = ready.Learned.Length,
                    ["boundSpellCount"] = ready.StartupRanks.BoundSpells.Count,
                    ["boundSpellIds"] = string.Join(",", ready.StartupRanks.BoundSpells.Order()),
                    ["incompleteKeySlots"] = string.Join(",", observed.UnobservedSkillKeys.Select(k => k.Slot).Order()),
                    ["keyIssue"] = observed.StartupKeyIssue,
                    ["readAddress"] = observed.StartupKeyFailure is { } failure ? $"0x{failure.Address:X}" : null,
                    ["requestedBytes"] = observed.StartupKeyFailure?.RequestedBytes,
                    ["freshBytes"] = observed.StartupKeyFailure?.FreshBytes,
                    ["cachedBytes"] = observed.StartupKeyFailure?.CachedBytes
                });
                _startupCatalogBlocked = false;
            }
            if (_cacheFailures.Count != 0) _cacheFailures.Remove(channel.Name);
            if (observed.Complete && _blockages.Count != 0) CompleteBlockage(channel.Name);
            if (radarSurvey && publication is PublishedWowSnapshot<HuntMonsters> surveyPublication)
            {
                var markers = Publish(RadarMarkers, Guid.Empty, new RadarUnits(DateTimeOffset.UtcNow,
                    surveyPublication.Value.Units.Where(m => m.Position.HasValue).ToArray(),
                    MergeRadarPlayers(scope, observed.RadarPlayers, observed.UnreadPlayers)));
                CacheRadarUnits(scope, markers);
            }
            if (observeMerchant is not null && publication.Value is MerchantInteraction
                { Alive: true, Npc: { Position: { } location } npc } merchant && merchant.Target != Guid.Empty && npc.MapId == scope.Map)
            {
                var services = (npc.SellsGoods ? CampNpcServices.Vendor : 0) |
                    (npc.CanRepair ? CampNpcServices.Repair : 0) | (npc.CanAuction ? CampNpcServices.Auction : 0);
                observeMerchant(new(merchant.Target, npc.EntryId, npc.Name, npc.MapId, location, services));
            }
            if (channel.UiReloadFailure is not null) _uiReadFailures.Remove(channel.Name);
            if (publication is PublishedWowSnapshot<TaxiWindow> taxi)
                LogPublishedTaxiWindow(taxi, observed.TaxiButtons, observed.TaxiGossip, observed.TaxiFrame);
            if (publication is PublishedWowSnapshot<MailboxWindow> mail) LogPublishedMailbox(mail);
            var radarPosition = publication.Value switch
            {
                HuntWorld frame => frame.Position,
                HuntPoseObservation pose => pose.Fields.Position,
                RoutePosition position => position,
                _ => null
            };
            if (radarPosition is not null)
                Volatile.Write(ref _radarPosition, new(scope, publication.Stamp.Generation, radarPosition));
            if (publication.Value is HuntWorld publishedWorld)
                observePlayerLife?.Invoke(scope, publishedWorld.Life);
            else if (publication.Value is SkillCombatFrame { PlayerLife: { } life })
                observePlayerLife?.Invoke(scope, life);
            if (input is { } subject) inputFields = VerifyInputFields(observed, subject);
            return requireComplete && !observed.Complete ? null : publication;
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
        {
            LogReadIssue(channel.Name, stage, error.Message, error,
                previousSession: stage is "session" or "verify_session" ? _session : null);
            return null;
        }
    }

    private PublishedWowSnapshot<T>? GetPublication<T>(Channel<T> channel, Guid partition = default) where T : class =>
        _published.GetValueOrDefault((channel, partition)) as PublishedWowSnapshot<T>;

    // Record the channel's confirmation boundary under the same gate as the input dispatch.
    private WowSnapshotStamp PublicationBoundary<T>(Channel<T> channel, Guid partition = default) where T : class =>
        new(channel.Name, partition, _publicationGeneration, _publicationVersion);

    private PublishedWowSnapshot<T> Publish<T>(Channel<T> channel, Guid partition, T value) where T : class
    {
        _publicationVersion++;
        if (value is HuntMonsters survey)
            value=(T)(object)(survey with { Publication=_publicationVersion });
        var publication = new PublishedWowSnapshot<T>(PublicationBoundary(channel, partition), value);
        _published[(channel, partition)] = publication;
        return publication;
    }

    private T? CaptureAfter<T>(Channel<T> channel, WowSnapshotStamp after, CancellationToken token, bool requireComplete = true)
        where T : class
    {
        var current = CapturePublication(channel, token, requireComplete: requireComplete);
        return current is not null && current.Stamp.IsAfter(after) ? current.Value : null;
    }

    private static bool MatchesScope<T>(T value, SkillGameSession session, Guid partition) where T : class => value switch
    {
        SelectionTrackingFrame tracking => tracking.Session == session && tracking.Candidate == partition,
        MerchantWallet wallet => wallet.Session == session,
        EquippedRangedWeapon weapon => weapon.Session == session,
        CombatAmmoState ammo => ammo.Session == session && ammo.Weapon.IsGun == (ammo.HasArrows is null),
        CarriedArrowStock arrows => arrows.Session == session,
        SkillCatalog catalog => catalog.Session is null || catalog.Session == session,
        CharacterIdentity character => character.Session == session && !string.IsNullOrWhiteSpace(character.Name),
        InventoryAccess access => access.Session == session,
        SkillCombatFrame combat => combat.Session == session,
        CityBuffState buffs => buffs.Session == session,
        StatusAuraFeedback feedback => feedback.Session == session,
        StatusSkillFrame status => status.Session == session,
        NearbyPlayers players => players.Session == session,
        HuntWorld world => world.Session == session && world.Position.MapId == session.Map,
        TaxiInteraction target => target.Session == session,
        TaxiWindow window => window.Session == session,
        HuntCareSnapshot care => care.Session == session && care.Player.Id == session.Player,
        HuntMonsters monsters => monsters.Session == session,
        HuntCorpseApproach approach => approach.Session == session && approach.Id == partition &&
            approach.Position.MapId == session.Map,
        HuntEngagement engagement => engagement.Session == session && engagement.Id == partition &&
            !(engagement.TargetAlive && engagement.CorpsePosition is not null),
        HuntLoot loot => loot.Session == session && loot.Position.MapId == session.Map && loot.Id == partition,
        HuntPoseObservation pose => pose.Session == session && pose.Fields.Position.MapId == session.Map,
        HuntCameraObservation camera => camera.Session == session,
        RoutePosition position => position.MapId == session.Map,
        MapWindow window => window.Session == session,
        HuntPanels panels => panels.Session == session,
        WakePanel wake => wake.Session == session,
        HuntRecoveryUi recovery => recovery.Session == session,
        HuntReloadSafety safety => safety.Session == session,
        GameUiReloadState ui => ui.Session == session,
        RecoveryEquipmentObservation recoveryEquipment => recoveryEquipment.Session == session,
        SpiritHealerObservation spiritHealer => spiritHealer.Session == session,
        MerchantSellUi merchant => merchant.Session == session,
        CarriedItemState item => item.Session == session && item.Id == partition && (item.Item is null || item.Item.Id == partition),
        AuctionWindowUi auction => auction.Session == session,
        MailboxSurvey mailboxes => mailboxes.Session == session && mailboxes.Objects.All(box => box.Id != Guid.Empty && box.EntryId != 0),
        MailboxTarget target => target.Session == session,
        MailboxWindow mail => mail.Session == session,
        AuctionBagUi auction => auction.View.Session == session && auction.Location.Partition == partition,
        IAuctionUi auction => auction.View.Session == session,
        MerchantInteraction interaction => interaction.Session == session,
        EquipmentInventory equipment => equipment.Session == session,
        BagExpansionInventory expansion => expansion.Session == session,
        EquipmentUi equipmentUi => equipmentUi.Session == session,
        EquipmentPointer equipmentPointer => equipmentPointer.Session == session,
        HearthstoneCooldown cd => cd.Session == session,
        HearthstoneBinding binding => binding.Session == session,
        MaintenanceSupplyFields supplies => supplies.Session == session,
        SelectedCleanupNpc cleanup => cleanup.Npc is null || cleanup.Npc.MapId == session.Map,
        TrainerUi trainer => trainer.Session == session,
        CampNpcSurvey camp => camp.Session == session && camp.Npcs.All(npc => npc.IsValid && npc.MapId == session.Map),
        _ => true // Inventory and durability lack embedded session fields; capture validates their live session before and after the read.
    };

    private void LogReadIssue(string channel, string stage, string reason, Exception? error = null, MonsterSlotReadIssue? slots = null,
        SkillSessionReadIssue? sessionIssue = null, SkillGameSession? previousSession = null,
        (uint SpellId, Guid Target, uint GameTick)? combatSkill = null, Guid? transactionPartition = null,
        (SkillObservation<SkillCatalog> Catalog, StartupBindingSnapshot? Keys)? startup = null)
    {
        var trace = _deviceRead;
        var merchantRead = error as MerchantShopReadException;
        var merchantItem = (merchantRead?.InnerException ?? error) as MerchantGoodsItemReadException;
        error = merchantItem?.InnerException ?? merchantRead?.InnerException ?? error;
        var itemKind = error as WowItemKindRangeException;
        var mailRead = error as MailboxWindowReadException;
        error = mailRead?.InnerException ?? error;
        var taxiRead = error as TaxiWindowReadException;
        error = taxiRead?.InnerException ?? error;
        slots ??= (error as MonsterSlotReadException)?.Issue;
        var statusBinding = error as StatusBindingReadException;
        var shortRead = (statusBinding?.InnerException ?? error) as WowDmaShortReadException;
        trace?.RecordIssue(stage, reason, error, shortRead?.Address);
        var operation = statusBinding?.Operation ?? (shortRead is null ? slots?.Pass : shortRead.Operation ?? ReadOperation(shortRead));
        var diagnostic = statusBinding is { } bindingIssue
            ? $"{bindingIssue.Page}:{bindingIssue.Slot}:{bindingIssue.Lookup}:{operation}:{shortRead?.Address}:{bindingIssue.InnerException?.Message}"
            : sessionIssue?.Reason ?? operation;
        if (error?.Data["panelFrame"] is string frame)
            diagnostic = $"{frame}:{error.Data["panelStep"]}:{diagnostic}";
        if (mailRead is not null)
            diagnostic = $"{mailRead.Step}:{mailRead.Verifying}:{mailRead.Visible}:{shortRead?.Address}:{diagnostic}";
        if (taxiRead is not null) diagnostic = $"{taxiRead.Read.Step}:{taxiRead.Read.FrameState}:{diagnostic}";
        var merchantStep = merchantItem is not null ? "item_kind" : merchantRead?.Step;
        if (merchantStep is not null)
            diagnostic = $"{merchantStep}:{merchantRead?.MerchantEntryId}:{merchantRead?.Tab}:{merchantRead?.Page}:{merchantRead?.ButtonSlot}:" +
                $"{merchantItem?.EntryId}:{merchantItem?.Row}:{shortRead?.Address}:{diagnostic}";
        if (itemKind is not null)
            diagnostic = $"{itemKind.EntryId}:{itemKind.ItemClass}:{itemKind.ItemSubclass}:{itemKind.RecordLayout}:{diagnostic}";
        if (transactionPartition is { } partition) diagnostic = $"{partition}:{diagnostic}";
        if (shortRead is not null) diagnostic = $"{diagnostic}:{shortRead.Address}:{shortRead.RequestedBytes}";
        var key = (channel, stage, combatSkill?.SpellId ?? statusBinding?.SpellId);
        var now = Environment.TickCount64;
        const int intervalMs = 2000;
        if (_readWarnings.TryGetValue(key, out var last) && now - last.At < intervalMs &&
            last.Reason == reason && last.Operation == diagnostic) return;
        _readWarnings[key] = (now, reason, diagnostic);
        var fields = new Dictionary<string, object?>
        {
            ["channel"] = channel, ["processId"] = shortRead?.ProcessId ?? sessionIssue?.ProcessId ?? _session?.ProcessId,
            ["reason"] = reason, ["readStage"] = stage, ["readId"] = trace?.Id, ["errorType"] = error?.GetType().Name
        };
        if (transactionPartition is { } transaction)
        {
            fields["sessionGeneration"] = _publicationGeneration;
            fields["partitionId"] = transaction;
        }
        if (channel == MailboxWindow.Name)
        {
            fields["sessionGeneration"] = _publicationGeneration;
            fields["snapshotVersion"] = GetPublication(MailboxWindow)?.Stamp.Version;
            fields["mailReadStep"] = mailRead?.Step;
            fields["mailReadPass"] = mailRead is null ? null : mailRead.Verifying ? "verify" : "initial";
            fields["observedMailFrameVisible"] = mailRead?.Visible;
        }
        if (channel == TaxiMap.Name)
        {
            fields["sessionGeneration"] = _publicationGeneration;
            fields["snapshotVersion"] = GetPublication(TaxiMap)?.Stamp.Version;
            if (taxiRead is not null)
            {
                fields["taxiReadStep"] = taxiRead.Read.Step;
                fields["observedTaxiFrame"] = taxiRead.Read.FrameState;
                fields["observedTaxiBounds"] = taxiRead.Read.FrameState is null ? null : taxiRead.Read.Bounds.ToString();
                fields["invalidTaxiBounds"] = taxiRead.Read.InvalidBounds;
            }
        }
        if (channel == MerchantShop.Name)
        {
            fields["sessionGeneration"] = _publicationGeneration;
            fields["snapshotVersion"] = GetPublication(MerchantShop)?.Stamp.Version;
            if (merchantStep is not null) fields["merchantReadStep"] = merchantStep;
            if (merchantRead is { } shop)
            {
                fields["merchantEntryId"] = shop.MerchantEntryId;
                fields["merchantTab"] = shop.Tab;
                fields["merchantPage"] = shop.Page;
                fields["merchantButtonSlot"] = shop.ButtonSlot;
            }
            if (merchantItem is { } item)
            {
                fields["itemEntryId"] = item.EntryId;
                fields["merchantGoodsRow"] = item.Row;
            }
        }
        if (itemKind is { } kind)
        {
            fields["itemEntryId"] = kind.EntryId;
            fields["itemClass"] = kind.ItemClass;
            fields["itemSubclass"] = kind.ItemSubclass;
            fields["itemRecordLayout"] = kind.RecordLayout;
        }
        if (combatSkill is { } skill)
        {
            fields["spellId"] = skill.SpellId;
            fields["targetId"] = skill.Target;
            fields["gameTick"] = skill.GameTick;
        }
        if (statusBinding is { } binding)
        {
            fields["spellId"] = binding.SpellId;
            fields["actionPage"] = binding.Page;
            fields["slot"] = binding.Slot;
            fields["statusBindingLookup"] = binding.Lookup;
            if (binding.InnerException is { } cause) fields["detail"] = cause.Message;
        }
        if (sessionIssue is { } issue)
        {
            fields["sessionIssue"] = issue.Reason;
            if (issue.Module is { } module) fields["moduleBase"] = $"0x{module:X}";
        }
        if (previousSession is { } previous)
        {
            fields["previousProcessId"] = previous.ProcessId;
            fields["previousModuleBase"] = $"0x{previous.Module:X}";
        }
        if (operation is not null) fields["readOperation"] = operation;
        if (error?.Data["panelFrame"] is string panelFrame)
        {
            fields["panelFrame"] = panelFrame;
            fields["panelStep"] = error.Data["panelStep"];
        }
        if (shortRead is not null)
        {
            fields["readAddress"] = $"0x{shortRead.Address:X}";
            fields["requestedBytes"] = shortRead.RequestedBytes;
            fields["freshBytes"] = shortRead.FreshBytes;
            fields["cachedBytes"] = shortRead.CachedBytes;
        }
        if (slots is not null)
        {
            fields["slotReadPass"] = slots.Pass;
            fields["incompleteSlotBlocks"] = slots.IncompleteBlocks;
            fields["slotByteOffset"] = slots.ByteOffset;
            fields["slotRequestedBytes"] = slots.RequestedBytes;
            fields["slotReturnedBytes"] = slots.ReturnedBytes;
            if (slots.Address is { } address) fields["slotReadAddress"] = $"0x{address:X}";
        }
        if (startup is { } sample)
        {
            var catalog = sample.Catalog;
            fields["attempt"] = _petStartupAttempts;
            fields["mainPage"] = catalog.Value.MainPage;
            fields["specialActionBar"] = catalog.SpecialActionBar;
            fields["actionBarOnly"] = catalog.Value.ActionBarOnly;
            if (!catalog.Value.ActionBarOnly)
                fields["playerBookComplete"] = !catalog.SpecialActionBar && catalog.PlayerBookComplete;
            fields[catalog.Value.ActionBarOnly ? "barSpellCount" : "learnedCount"] = catalog.Value.Learned.Length;
            fields["slotCount"] = catalog.Value.Slots.Length;
            fields["incompleteKeySlots"] = string.Join(",", catalog.UnobservedSkillKeys.Select(k => k.Slot).Order());
            fields["keyIssue"] = catalog.StartupKeyIssue;
            fields["boundSpellIds"] = sample.Keys is null ? null : string.Join(",", sample.Keys.Confirmed
                .Where(pair => pair.Value.Any(slot => !slot.Keys.IsDefaultOrEmpty)).Select(pair => pair.Key).Order());
        }
        logger.Warn("skill.snapshot.read", fields);
    }

    private static string? ReadOperation(WowDmaShortReadException error)
    {
        foreach (var frame in new StackTrace(error).GetFrames())
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType is not { } owner || owner == typeof(WowSkillMemory) ||
                owner == typeof(WowSkillReader) && method.Name is "Read" or "ReadUncached") continue;
            return $"{owner.Name}.{method.Name}";
        }
        return null;
    }

    private SkillGameSession? ObserveSession(string channel, string stage, CancellationToken token)
    {
        var previous = _session;
        var session = reader.GetSession(out var issue);
        token.ThrowIfCancellationRequested();
        // A UI reload can briefly remove the world while the same account is still recovering.
        var lostProcess = issue is { Reason: "module_missing" or "process_missing" or "process_changed" or "module_changed" }
            || issue is { ProcessId: > 0 } lookup && previous?.ProcessId != lookup.ProcessId;
        if (session is not null || lostProcess || !_uiReloadInProgress && issue is not { IsUnconfirmed: true })
            ChangeSession(session);
        if (session is null)
            LogReadIssue(channel, stage, "当前没有可用的游戏角色会话。",
                sessionIssue: issue ?? new("unavailable"), previousSession: previous);
        return session;
    }

    private void ChangeSession(SkillGameSession? current)
    {
        _sessionObserved = true;
        if (_session == current) return;
        foreach (var trace in new[] { _pendingSale?.Trace, _pendingRepair?.Trace, _pendingAuction?.Trace })
        {
            if (trace is null) continue;
            var fields = trace.Fields("session_changed");
            fields["nextProcessId"] = current?.ProcessId;
            logger.Info(trace.Operation + ".confirmation_invalidated", fields);
        }
        _publicationGeneration = Guid.NewGuid();
        _panelCloseBoundary = null;
        _published.Clear();
        _lastSkillPress = null;
        _petStartupAttempts = 0;
        _startupCatalogBlocked = false;
        _partialPetBindings = null;
        _petKeys = null;
        _stealthInitialized = false;
        _startupStealth = null;
        _huntWaits.Clear();
        _blockages.Clear();
        _cacheFailures.Clear();
        _lastStartupPageCheck = null;
        _lastCacheRefresh = null;
        _lastRemedy.Clear();
        _lastAccountLevelAttempt = null;
        _lastAccountWalletAttempt = null;
        _pending.Clear();
        _pendingArrowPurchase = null;
        Volatile.Write(ref _deferredTrade, null);
        _pendingSale = null;
        _pendingRepair = null;
        _pendingAuction = null;
        _uiReadFailures.Clear();
        _readWarnings.Clear();
        _lastCombatBindingsAttempt = Environment.TickCount64 - 1000;
        Volatile.Write(ref _radarWalk, null);
        Volatile.Write(ref _radarPosition, null);
        Volatile.Write(ref _lastSurvey, null);
        Volatile.Write(ref _lastPlayers, null);
        Volatile.Write(ref _lastCare,null);
        Volatile.Write(ref _radarUnits, null);
        // Keep the last successful timestamp for diagnostics while offline. A new session
        // starts with no read history, even when reconnecting to the same character.
        if (current.HasValue) _lastHuntRead.Clear();
        // A journal read may fail. Invalidate the previous actor first and retry restoration
        // on the next observation before admitting the new session.
        _session = null;
        _sessionAvailable = false;
        if (current is { } restored && TradeStore?.Read<TradeIntent>(TradeKey(restored.Player)) is { } outstanding)
            RestorePendingTrade(restored, outstanding);
        _session = current;
        _sessionAvailable = current.HasValue;
    }

    private static SkillCatalog MergeCatalog(SkillObservation<SkillCatalog> observation, SkillCatalog prior)
    {
        var current = observation.Value;
        var old = prior.Slots.ToDictionary(slot => (slot.PetBar, slot.Slot, slot.Kind, slot.Id));
        var slots = current.Slots.Select(slot => observation.UnobservedSkillKeys.Contains((slot.Slot, slot.PetBar)) &&
            (!slot.PetBar ? current.MainPage == prior.MainPage : true) &&
            old.TryGetValue((slot.PetBar, slot.Slot, slot.Kind, slot.Id), out var previous)
                ? slot with
                {
                    Keys = slot.Keys.Concat(previous.Keys.Where(key => !observation.ConfirmedSkillKeys.Contains(key)))
                        .Distinct(StringComparer.Ordinal).ToImmutableArray()
                } : slot).ToImmutableArray();
        var learned = current.Learned;
        if (!observation.PlayerBookComplete)
            learned = learned.Concat(prior.Learned.Where(skill => !skill.Pet))
                .DistinctBy(skill => (skill.Pet, skill.SpellId)).OrderBy(skill => skill.Pet).ThenBy(skill => skill.SpellId).ToImmutableArray();
        return current with { Learned = learned, Slots = slots };
    }

    private static SkillCombatFrame MergeCombat(SkillObservation<SkillCombatFrame> observation, SkillCombatFrame prior)
    {
        var current = observation.Value;
        return current.Target == prior.Target
            ? current with
            {
                Rogue = current.Rogue is { TargetCast: null } rogue && prior.Rogue is { } old
                    ? rogue with { TargetCast = old.TargetCast } : current.Rogue,
                Attack = observation.AttackMissed ? prior.Attack : current.Attack,
                Keys = prior.Keys.SetItems(current.Keys),
                RangedReadiness = prior.RangedReadiness.SetItems(current.RangedReadiness),
                MeleeReadiness = current.MeleeDistance is { } distance && distance <= current.MeleeReach
                    ? current.MeleeReadiness.SetItems(prior.MeleeReadiness.Where(entry =>
                        HunterHawkSummon.IsSpell(entry.Key) && !current.MeleeReadiness.ContainsKey(entry.Key)))
                    : current.MeleeReadiness,
                OpeningSkills = current.OpeningSkills is { } opening && prior.OpeningSkills is { } previousOpening
                    ? previousOpening.SetItems(opening) : current.OpeningSkills
            }
            : current;
    }

    private static HuntMonsters MergeMonsters(SkillObservation<HuntMonsters> observation, HuntMonsters prior)
    {
        var units = prior.Units.ToDictionary(unit => unit.Id);
        var contacts = prior.Contacts.ToDictionary(contact => contact.Id);
        var roster = observation.VerifiedRoster;
        if (roster is null && observation.TraversalVerified)
            roster = observation.Value.Units.Select(unit => unit.Id).ToHashSet();
        if (roster != null)
        {
            foreach (var id in units.Keys.Where(id => !roster.Contains(id)).ToArray()) units.Remove(id);
            foreach (var id in contacts.Keys.Where(id => !roster.Contains(id)).ToArray()) contacts.Remove(id);
        }
        foreach (var id in observation.Removed)
        {
            units.Remove(id);
            contacts.Remove(id);
        }
        foreach (var unit in observation.Value.Units)
        {
            var previous = units.TryGetValue(unit.Id, out var old) && old.EntryId == unit.EntryId ? old : null;
            var contact = contacts.GetValueOrDefault(unit.Id);
            var factionObserved = !observation.UnobservedMonsterFactions.Contains(unit.Id);
            var target = observation.UnobservedMonsterTargets.Contains(unit.Id)
                ? previous?.Target ?? contact?.Target
                : unit.Target;
            if (MonsterSnapshotFields.Merge(unit, previous, factionObserved, target) is not { } merged)
            {
                units.Remove(unit.Id);
                if ((!factionObserved || contact is not null) && unit.Position is { } position)
                    contacts[unit.Id] = new(unit.Id, position, target);
                continue;
            }
            contacts.Remove(unit.Id);
            units[unit.Id] = merged;
        }
        // A partial publication can retain whole units that were absent from this scan.
        var carried = units.Keys.Except(observation.Value.Units.Select(u => u.Id)).ToImmutableHashSet();
        return observation.Value with
        {
            Units = units.Values.ToImmutableArray(), Contacts = contacts.Values.ToImmutableArray(), CarriedUnits = carried,
            InheritedFactions = observation.UnobservedMonsterFactions.Intersect(units.Keys),
            InheritedTargets = observation.UnobservedMonsterTargets.Intersect(units.Keys)
        };
    }

    private static HuntWorld MergeWorld(SkillObservation<HuntWorld> observation, HuntWorld prior)
    {
        var world = observation.Value;
        var target = world.Target;
        if (target.Id == prior.Target.Id && target is { Eligible: true, Health: > 0 })
            target = target with { Level = target.Level ?? prior.Target.Level, Name = target.Name ?? prior.Target.Name };
        return world with
        {
            PlayerLevel = world.PlayerLevel ?? prior.PlayerLevel, Target = target,
            PlayerInCombat = observation.PlayerCombatObserved ? world.PlayerInCombat : prior.PlayerInCombat
        };
    }

    private static BagInventory MergeInventory(SkillObservation<BagInventory> observation, BagInventory prior)
    {
        var known = prior.Items.ToDictionary(item => (item.Id, item.EntryId));
        var items = observation.Value.Items.Select(item =>
        {
            if (!known.TryGetValue((item.Id, item.EntryId), out var old)) return item;
            var detailsUnobserved = observation.UnobservedBagDetails.Contains(item.Id);
            var priceUnobserved = observation.UnobservedBagPrices.Contains(item.Id);
            return item with
            {
                Name = item.Name ?? old.Name,
                Quality = detailsUnobserved ? item.Quality ?? old.Quality : item.Quality,
                IsEquipment = item.IsEquipment ?? old.IsEquipment,
                HasNoVendorValue = priceUnobserved ? old.HasNoVendorValue : item.HasNoVendorValue,
                VendorSellPriceCopper = priceUnobserved ? old.VendorSellPriceCopper : item.VendorSellPriceCopper
            };
        }).ToList();
        if (!observation.UnreadBagItems.IsEmpty)
        {
            var byId = prior.Items.ToDictionary(item => item.Id);
            foreach (var gap in observation.UnreadBagItems)
            {
                if (!byId.TryGetValue(gap.Id, out var old) || gap.EntryId is { } entry && old.EntryId != entry) continue;
                items.Add(old with { Bag = gap.Bag, BagName = gap.BagName, Slot = gap.Slot });
            }
            return new(items.OrderBy(item => item.Bag).ThenBy(item => item.Slot).ToArray());
        }
        return new(items.ToArray());
    }

    private static HuntPoseObservation MergePose(SkillObservation<HuntPoseObservation> observation, HuntPoseObservation prior)
    {
        return observation.Value with { Fields = observation.Value.Fields.Merge(prior.Fields) };
    }

    public void Dispose()
    {
        // The connection owner disposes the VMM immediately after this provider.
        _gate.Wait();
        while (_activeScans.Values.FirstOrDefault() is { } scan)
        {
            _gate.Release();
            scan.Task.GetAwaiter().GetResult();
            _gate.Wait();
        }
        _gate.Dispose();
    }

    private interface INamedChannel { string Name { get; } }

    private sealed record Channel<T>(string Name,
        Func<IWowSkillObservationSource, SkillGameSession, Guid, CancellationToken, SkillObservation<T>>? Observe,
        Func<SkillObservation<T>, T, T>? Merge = null, int RetryDelayMs = 25, bool Partitioned = false,
        Func<Exception, (string Step, ulong Address)?>? UiReloadFailure = null,
        ActionRead<T>? Action = null) : INamedChannel where T : class;
}
