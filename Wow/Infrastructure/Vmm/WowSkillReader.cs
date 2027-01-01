using System.Collections.Immutable;
using Vmmsharp;
using Wow.Core.Accounts;
using Wow.Core.Skills;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;
using NativeVmm = Vmmsharp.Vmm;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillReader(WowReadOnlyVmm vmm, bool contest = true, bool freeHunt = false, bool checkPetSummon = false,
    bool limitHuntSkillReach = false, HuntCareSettings? care = null, bool observeCombatLife = false,
    IReadOnlyList<StatusSkill>? statusSkills = null, Action? requestReconnect = null, int attackLimit = HuntWorld.SkillReach)
    : IWowSkillObservationSource, IWowHuntObservationSource, IWowCleanupNpcObservationSource, IWowInventoryObservationSource, IWowMaintenanceSuppliesSource,
        IWowMerchantObservationSource, IWowMerchantInteractionSource, IWowAuctionObservationSource, IWowHuntCareObservationSource, IWowCharacterObservationSource,
        IWowWalletObservationSource, IWowCarriedArrowObservationSource, IWowEquipmentObservationSource, IWowBagExpansionObservationSource,
        IWowStatusObservationSource
{
    internal bool RecordCombatDetails { get; set; }
    private const int SlotCount = 408;
    private const int PetSlots = 18;
    private const int ActionBytes = SlotCount * 8;
    private static readonly uint WorldPointer = (uint)WowClientOffsets.Current.FindSection("world")!
        .RequireObserved("WorldPointerRva").Value;
    public AccountSkillSettings? RogueSkills { get; private set; }
    private uint[] _sliceIds = [];
    private bool _hunterAttack;
    private bool _watchTargetCast;
    private HashSet<uint> _rearSkills=[];
    private HashSet<uint> _chaseUtilities = [];
    private HashSet<uint> _effectUtilities = [];
    private uint[] _configured = [];
    private WowCombatBindings _combatBindings = new();
    private HashSet<uint> _hunterMelee = [];
    private HashSet<uint> _hunterRanged = [];
    private HashSet<uint> _huntOpening = [];
    private VmmProcess? _process;
    private SkillGameSession? _session;
    private WowRecoveryUi? _rangeUi;
    private WowSkillMemory _memory = null!;
    private WowActionBindings _bindings = null!;
    private WowSkillBook _book = null!;
    private WowSkillUnits _units = null!;
    private WowSkillRanges _ranges = null!;
    private WowHuntLayout? _combatLifeLayout;
    internal bool ReadPlayerCombat { get; set; }
    internal bool EnableRetreat { get; set; }

    internal void ConfigureAutomation(AccountAutomationSettings automation)
    {
        var hunt = automation.AutoHuntEnabled;
        if (freeHunt != hunt)
        {
            _huntMonsters = new(vmm, hunting: true, freeHunt: hunt);
            _candidateMonsters = new(vmm, hunting: true, freeHunt: hunt);
        }
        freeHunt = hunt;
        contest = !hunt || automation.ContestMonster;
        checkPetSummon = hunt && automation.HunterEnabled;
        ReadPlayerCombat = hunt && (automation.KeepRightMouseDown && automation.ReleaseRightInCombat ||
            EnableRetreat && automation.Mode == HuntMode.Free);
        limitHuntSkillReach = hunt;
        attackLimit = automation.AttackLimit;
        observeCombatLife = !hunt;
        _statusPlan = new(automation.ObservedStatusSkills());
        care = automation.Care;
        _careRules = care.Rules.Where(rule => rule.IsConfigured).ToArray();
        ConfigureCombatSkills(automation);
    }

    internal void ConfigureCombatSkills(AccountAutomationSettings automation)
    {
        var settings = automation.Skills.ForAttack();
        RogueSkills = settings.Enabled && settings.Rogue.Enabled && !automation.HunterEnabled ? settings : null;
        _chaseUtilities = RogueSkills?.Priority.Where(s => RoguePlanner.Identify(s) is RogueAction.Sprint or RogueAction.Escape)
            .Select(s => s.SpellId).ToHashSet() ?? [];
        _effectUtilities = RogueSkills?.Priority.Where(s => RoguePlanner.Identify(s) is RogueAction.Escape or RogueAction.Expose)
            .Select(s => s.SpellId).ToHashSet() ?? [];
        var attacks = settings.OpeningEnabled ? settings.Priority.Concat(settings.Opening) : settings.Priority;
        _rearSkills = attacks
            .Where(skill=>RoguePlanner.Identify(skill)==RogueAction.Backstab).Select(s=>s.SpellId).ToHashSet();
        _watchTargetCast = RogueSkills?.Priority.Any(s => RoguePlanner.Identify(s) is RogueAction.Kick or RogueAction.Gouge) == true;
        _sliceIds = RogueSkills?.Priority.Where(skill => RoguePlanner.Identify(skill) == RogueAction.Slice)
            .Select(skill => skill.SpellId).ToArray() ?? [];
        if (_sliceIds.Length != 0) _sliceIds = _sliceIds.Append(5171u).Append(6774u).Distinct().ToArray();
        _huntOpening = automation.AutoHuntEnabled && settings.OpeningEnabled
            ? settings.Opening.Select(skill => skill.SpellId).ToHashSet() : [];
        _hunterMelee = automation.UsesHunterMelee ? settings.Melee.Select(skill => skill.SpellId).ToHashSet() : [];
        _hunterRanged = automation.UsesHunterMelee ? settings.HunterRangedSpellIds().ToHashSet() : [];
        var ids = automation.UsesHunterMelee ? _hunterRanged.Concat(_hunterMelee) :
            attacks.Select(skill => skill.SpellId);
        _hunterAttack = automation.AutoHuntEnabled && automation.HunterEnabled;
        if (_hunterAttack) ids = ids.Append(MeleeStart.Spell);
        _configured = ids.Distinct().ToArray();
        _combatBindings.Configure(_configured, _hunterAttack || RogueSkills is not null);
    }

    public bool UsesPetBindings => checkPetSummon;
    public bool NeedsCombatBindings => _combatBindings.NeedsCatalog;
    public void AcceptStartupBindings(PublishedWowSnapshot<StartupBindingSnapshot> publication) =>
        _combatBindings.Accept(publication);
    public void AcceptCombatActionFacts(PublishedWowSnapshot<CombatActionReadings> publication) => _ranges.Accept(publication);
    public void AcceptSkillNames(PublishedWowSnapshot<SkillNamesSnapshot> publication) => _book.Accept(publication);

    public SkillGameSession? GetSession() => GetSession(out _);

    private readonly DmaReadRecovery? _identityReads = requestReconnect is null ? null : new(vmm.Diagnostics);

    public SkillGameSession? GetSession(out SkillSessionReadIssue? issue)
    {
        try
        {
            var session = ReadSession(out issue);
            _identityReads?.Reset();
            return session;
        }
        catch (WowDmaShortReadException failure)
        {
            if (_identityReads?.IdentityFailed(failure) == true) requestReconnect?.Invoke();
            throw;
        }
    }

    private SkillGameSession? ReadSession(out SkillSessionReadIssue? issue)
    {
        issue = null;
        vmm.RefreshReadCache();
        var process = vmm.Process("Wow.exe");
        if (process is null) return Reset(out issue, "process_missing");
        if (!process.IsValid)
        {
            issue = new("process_invalid", process.PID);
            return null;
        }
        var module = process.GetModuleBase("Wow.exe");
        if (module == 0)
        {
            return Reset(out issue, "module_missing", process.PID);
        }
        if (_session is { } previous)
        {
            if (previous.ProcessId != process.PID) return Reset(out issue, "process_changed", process.PID, module);
            if (previous.Module != module) return Reset(out issue, "module_changed", process.PID, module);
        }
        _process = process;
        var world = ReadUInt64LittleEndian(ReadUncached(module + WorldPointer, 8, "session.world_pointer"));
        if (world == 0)
        {
            if (ReadUInt64LittleEndian(ReadUncached(module + WorldPointer, 8, "session.verify_world_pointer")) == 0)
                return Reset(out issue, "world_pointer_zero", process.PID, module);
            issue = new("identity_read_changed", process.PID, module);
            return null;
        }
        Require(IsPointer(world), "当前技能会话世界指针无效。");
        var actor = ReadUncached(world + 0x10, 20, "session.player_identity");
        var guid = new Guid(actor.AsSpan(0, 16));
        if (guid == Guid.Empty)
        {
            if (ReadUInt64LittleEndian(ReadUncached(module + WorldPointer, 8, "session.verify_world_pointer")) == world &&
                ReadUncached(world + 0x10, 20, "session.verify_player_identity").AsSpan().SequenceEqual(actor))
                return Reset(out issue, "player_guid_empty", process.PID, module);
            issue = new("identity_read_changed", process.PID, module);
            return null;
        }
        Require(ReadUInt64LittleEndian(actor.AsSpan(8)) >> 58 == 2, "游戏角色会话的对象类型校验失败。");
        Require(ReadUInt64LittleEndian(ReadUncached(module + WorldPointer, 8, "session.verify_world_pointer")) == world,
            "采集期间游戏世界指针已变化。");
        Require(ReadUncached(world + 0x10, 20, "session.verify_player_identity").AsSpan().SequenceEqual(actor),
            "采集期间游戏角色身份或地图已变化。");
        return new SkillGameSession(process.PID, module, world, guid, ReadUInt32LittleEndian(actor.AsSpan(16)));
    }

    public void PrepareSession(SkillGameSession session)
    {
        if (_session != session)
        {
            var layout = WowSkillSignatures.Resolve(session.Module, Read);
            _memory = new(session.Module, layout, Read, ReadUncached)
            {
                UiDiagnostics = PanelLogger is null ? null : new(PanelLogger, session.ProcessId, "world",
                    address => _process!.MemVirt2Phys(address), address => ReadUncached(address, 1).Length)
            };
            _rangeUi = null;
            _bindings = new(_memory);
            _combatBindings = new();
            _combatBindings.Configure(_configured, _hunterAttack || RogueSkills is not null);
            _book = new(_memory);
            _units = new(_memory);
            _statusMemory = null;
            _statusUnits = null;
            _statusBindings = null;
            _ranges = new(_memory);
            _inventoryLayout = null;
            _spaceLayout = null;
            _bagUseLayout = null;
            _equippedOnlyLayout = null;
            _durabilityLayout = null;
            _walletCopperOffset = null;
            _recoveryUi = null;
            _taxiLayout = null;
            _nextTaxiLayoutCheck = default;
            _equipmentMemory = null;
            _characterName = null;
            _huntSession = null;
            _combatLifeLayout = null;
            _session = session;
        }
    }

    public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) =>
        ObserveCatalog(token, includePet: true);

    public SkillObservation<SkillCatalog> ObserveStartupCatalog(SkillGameSession session, CancellationToken token) =>
        ObserveCatalog(token, includePet: false);

    // Rogue stealth replaces the first twelve action buttons. Resolve their normal slots at startup.
    internal static int CatalogPage(int activePage, bool rogue, bool includePet) =>
        rogue && !includePet && activePage == 7 ? 1 : activePage;

    // Both pages use ACTIONBUTTON1..12. The visible label must match the actual displayed slot.
    internal static int DisplayedSlot(int slot, int activePage, int bindingPage) =>
        bindingPage != activePage && slot is >= 1 and <= 12 ? (activePage - 1) * 12 + slot : slot;

    // Startup resolves player spells only. Keep the full catalog for settings.
    internal static byte[] ReadStartupSlots(int page, Func<int, int, byte[]> read)
    {
        var slots = new byte[ActionBytes];
        var pages = WowActionBindings.PlayerButtonSlots(page).Select(slot => (slot - 1) / 12).Distinct().Order().ToArray();
        const int pageBytes = 12 * 8;
        for (var i = 0; i < pages.Length; i++)
        {
            var start = pages[i];
            while (i + 1 < pages.Length && pages[i + 1] == pages[i] + 1) i++;
            Require(start >= 0 && pages[i] < SlotCount / 12, "技能动作页超出范围。");
            var offset = start * pageBytes;
            read(offset, (pages[i] - start + 1) * pageBytes).CopyTo(slots, offset);
        }
        return slots;
    }

    internal static (ImmutableArray<LearnedSkill> Skills, bool Complete, ImmutableDictionary<uint, string> Names) ReadCatalogSkills(
        WowSkillBook book, ImmutableArray<SkillBarEntry> slots, bool includePet, CancellationToken token)
    {
        if (includePet) return book.Read(token);

        // Startup needs only action IDs. SpellName is independent of the learned-spell table.
        var ids = slots.Where(s => !s.PetBar && s.Kind == SkillBarActionKind.Spell && s.Id != 0)
            .Select(s => s.Id).Distinct().Order().ToArray();
        var names = book.ObserveNames(ids, token);
        return (ids.Select(id => new LearnedSkill(id, names.GetValueOrDefault(id) ?? $"技能 #{id}", false))
            .ToImmutableArray(), true, names);
    }

    private SkillObservation<SkillCatalog> ObserveCatalog(CancellationToken token, bool includePet)
    {
        var layout = _memory.Layout;
        var page = ReadPage();
        var bindingPage = CatalogPage(page.Page, RogueSkills is not null, includePet);
        if (page.Special && !includePet) return new(new(page.Page, [], []), false) { SpecialActionBar = true };
        byte[] ReadSlots() => includePet ? _memory.Relative(layout.ActionSlots, ActionBytes) :
            ReadStartupSlots(bindingPage, (offset, size) => _memory.Relative(layout.ActionSlots + (uint)offset, size));
        var raw = ReadSlots();
        var pet = includePet ? _memory.Relative(layout.ActivePets, 16) : [];
        var hasPet = includePet && ReadUInt64LittleEndian(pet.AsSpan(8)) > 0;
        var petRows = hasPet ? _memory.Relative(layout.PetSlots, PetSlots * 4) : [];
        var slots = ImmutableArray.CreateBuilder<SkillBarEntry>();
        var confirmedCommands = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? firstKeyIssue = null;
        WowDmaShortReadException? keyFailure = null;
        var incompleteKeys = ImmutableHashSet.CreateBuilder<(int Slot, bool PetBar)>();
        var hintsLoaded = false;
        for (var i = 0; i < SlotCount; i++)
        {
            var value = ReadUInt64LittleEndian(raw.AsSpan(i * 8));
            if (value == 0) continue;
            var (kind, id) = DecodeAction(value);
            if (!includePet && kind != SkillBarActionKind.Spell) continue;
            Add(i + 1, petBar: false, kind, id);
        }
        for (var i = 0; i < petRows.Length / 4; i++)
        {
            var value = ReadUInt32LittleEndian(petRows.AsSpan(i * 4));
            if (value == 0 || value == 0x0B000000) continue;
            var (kind, id) = DecodePetAction(value);
            Add(i + 1, petBar: true, kind, id);
        }

        var entries = slots.ToImmutable();
        var (learned, playerBookComplete, names) = ReadCatalogSkills(_book, entries, includePet, token);
        Require(ReadPage() == page &&
            ReadSlots().AsSpan().SequenceEqual(raw) &&
            (!includePet || _memory.Relative(layout.ActivePets, 16).AsSpan().SequenceEqual(pet)) &&
            (!hasPet || _memory.Relative(layout.PetSlots, petRows.Length).AsSpan().SequenceEqual(petRows)),
            "技能快捷栏在读取期间变化。");
        return new(new(bindingPage, learned, entries) { ActionBarOnly = !includePet }, incompleteKeys.Count == 0 && playerBookComplete)
        {
            SpecialActionBar = page.Special,
            SkillNames = names,
            PlayerBookComplete = playerBookComplete,
            StartupKeyIssue = firstKeyIssue,
            StartupKeyFailure = keyFailure,
            UnobservedSkillKeys = incompleteKeys.ToImmutable(),
            ConfirmedSkillKeys = confirmedCommands.Keys.Select(key =>
                    WowActionBindings.TryNormalize(key, out var normalized) ? normalized : key)
                .Concat(hintsLoaded ? _bindings.ConfirmedNonButtonKeys : Enumerable.Empty<string>())
                .ToImmutableHashSet(StringComparer.Ordinal)
        };

        void Add(int slot, bool petBar, SkillBarActionKind kind, uint id)
        {
            if (!hintsLoaded)
            {
                _bindings.RefreshReverseHints(token, force: true);
                hintsLoaded = true;
            }
            var displayed = DisplayedSlot(slot, page.Page, bindingPage);
            var (keys, complete) = _bindings.ObserveKeys(displayed, page.Special ? -1 : page.Page, petBar, token, confirmedCommands,
                includePet ? null : (step, error) =>
                {
                    if (firstKeyIssue != null && (keyFailure != null || error is not WowDmaShortReadException)) return;
                    firstKeyIssue = $"slot={slot} {step} {error?.Message}";
                    keyFailure = error as WowDmaShortReadException;
                });
            if (!complete) incompleteKeys.Add((slot, petBar));
            slots.Add(new(slot, petBar, kind, id, keys));
        }
    }

    public SkillObservation<SelectedCleanupNpc> ObserveCleanupNpc(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadCleanupNpc(session, token), true);

    public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) =>
        ObserveCombat(session, token, inputSpellId: null);

    public SkillObservation<SkillCombatFrame> ObserveCombatInput(SkillGameSession session, uint spellId, CancellationToken token) =>
        ObserveCombat(session, token, spellId);

    public SkillObservation<SkillCombatFrame> ObserveCombatInput(SkillGameSession session, uint spellId, bool opening, CancellationToken token) =>
        ObserveCombat(session, token, spellId, opening);

    internal static uint[] CombatScope(uint[] configured, AccountSkillSettings? rogue, uint? requested, bool opening)
    {
        if (requested is not { } id || id == MeleeStart.Spell) return configured;
        if (!configured.Contains(id)) return [];
        // RoguePlanner.Choose must be able to veto a changed priority at dispatch.
        if (opening || rogue is null) return [id];
        return configured.Where(candidate => candidate == id || rogue.Priority.Any(skill => skill.SpellId == candidate)).ToArray();
    }

    private SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token, uint? inputSpellId,
        bool openingInput = false)
    {
        var layout = _memory.Layout;
        var now = ReadUInt32LittleEndian(_memory.Relative(layout.GameClock, 4));
        var requestedSkills = CombatScope(_configured, RogueSkills, inputSpellId, openingInput);
        var verifyEffects = inputSpellId is { } requested && _effectUtilities.Contains(requested);
        var units = _units.Read(session, token, contest, _huntSession == session ? _hunt : null,
            _huntSession == session ? PetCombat() : null, RogueSkills is not null ? now : null, _sliceIds,
            verifyEffects || inputSpellId is null && (_effectUtilities.Count > 0 || RecordCombatDetails && _huntSession == session) ? now : null,
            inputSpellId is null, _watchTargetCast, verifyEffects, _rearSkills.Overlaps(requestedSkills));
        ImmutableArray<SkillCooldown> cooldowns = [];
        var page = default((int Page, bool Special));
        byte[] requirements = [], resources = [];
        MeleeStartReadings? attack = null;
        var attackMissed = false;
        var actions = ImmutableArray.CreateBuilder<CombatSpellReadings>();
        var failures = new List<(uint SpellId, Exception Error)>();
        WowSkillRanges.Sample? rangeSample = null;
        if (units.Target.Attackable && requestedSkills.Length != 0)
        {
            page = ReadPage();
            var blocked = _combatBindings.PageBlock(page.Page, page.Special) is not null || units.Rogue is { Stealthed: true };
            // Ordinary combat samples can still be confirming a previous key through the GCD.
            cooldowns = ReadBarCooldowns(_memory, token, blocked && inputSpellId.HasValue);
            if (!blocked)
            {
                requirements = new byte[SlotCount];
                resources = new byte[SlotCount];
                var ranges = ReferenceEquals(requestedSkills, _configured) ? _combatBindings.AvailabilityRanges :
                    _combatBindings.RangesFor(requestedSkills);
                foreach (var (offset, length) in ranges)
                {
                    _memory.Relative(layout.ActionRequirements + (uint)offset, length).CopyTo(requirements, offset);
                    _memory.Relative(layout.ActionResources + (uint)offset, length).CopyTo(resources, offset);
                }
            }
            foreach (var id in requestedSkills)
            {
                token.ThrowIfCancellationRequested();
                var slots = _combatBindings.Slots(id);
                if (!blocked && RogueSkills is not null && inputSpellId == id && slots is { } boundSlots)
                {
                    foreach (var slot in boundSlots)
                    {
                        if (slot.Keys.IsDefaultOrEmpty) continue;
                        var address = layout.ActionSlots + (uint)((slot.Slot - 1) * 8);
                        var action = ReadUInt64LittleEndian(_memory.Relative(address, 8));
                        Require(DecodeAction(action) == (SkillBarActionKind.Spell, id), "盗贼技能栏位已变化。");
                    }
                }
                if ((_hunterAttack || RogueSkills is not null) && id == MeleeStart.Spell)
                {
                    if (units.Distance <= MeleeStart.Reach && requirements.Length != 0 && slots is { Length: > 0 } bound)
                    {
                        try
                        {
                            attack = new(_units.ReadAttackMode(session), bound);
                        }
                        catch (Exception error) when (IsReadIssue(error))
                        {
                            attackMissed = true;
                            failures.Add((id, error));
                        }
                    }
                    continue;
                }
                var melee = _hunterMelee.Contains(id);
                var opening = _huntOpening.Contains(id);
                var alsoRanged = melee && _hunterRanged.Contains(id);
                WowSpellRange? range = null;
                var rangeVerified = true;
                bool? hotkeyInRange = null;
                var checkShot = false;
                var checkOpeningRange = RogueSkills is not null && opening;
                var hunterShot = _hunterAttack && (!melee || alsoRanged) && !HunterHawkSummon.IsSpell(id) &&
                    (inputSpellId is null or MeleeStart.Spell || inputSpellId == id);
                if (requirements.Length != 0 && slots is { } candidates &&
                    candidates.Any(slot => !slot.Keys.IsDefaultOrEmpty &&
                        (hunterShot || checkOpeningRange || requirements[slot.Slot - 1] != 0 && resources[slot.Slot - 1] == 0)))
                {
                    try
                    {
                        range = _ranges.Read(id, rangeSample ??= new(_ranges.ReadDifficulty()));
                        if (checkOpeningRange || hunterShot && range is { Maximum: > 5 } shot && (shot.Minimum > 0 || (shot.Flags & 2) != 0))
                        {
                            checkShot = hunterShot;
                            foreach (var slot in candidates)
                            {
                                if (slot.Keys.IsDefaultOrEmpty) continue;
                                var address = layout.ActionSlots + (uint)((slot.Slot - 1) * 8);
                                var action = ReadUInt64LittleEndian(_memory.Relative(address, 8));
                                Require(DecodeAction(action) == (SkillBarActionKind.Spell, id), "远程或起手技能槽位已变化。");
                                hotkeyInRange = (_rangeUi ??= new(_memory)).ReadHunterRange(slot.Slot, page.Page);
                                Require(ReadUInt64LittleEndian(_memory.Relative(address, 8)) == action, "远程技能已变化。");
                                if (hotkeyInRange.HasValue) break;
                            }
                        }
                    }
                    catch (Exception error) when (IsReadIssue(error))
                    {
                        rangeVerified = false;
                        if (!melee || alsoRanged || opening) failures.Add((id, error));
                    }
                }
                if (checkOpeningRange && !hotkeyInRange.HasValue) rangeVerified = false;
                if (hunterShot && !rangeVerified) checkShot = true;
                actions.Add(new(id, melee, slots, range, rangeVerified, opening, alsoRanged, hotkeyInRange, checkShot, checkOpeningRange)
                { ChaseUtility = _chaseUtilities.Contains(id), RequiresRear = _rearSkills.Contains(id) });
            }
            Require(ReadPage() == page, "战斗动作页在读取期间变化。");
            if (rangeSample?.Difficulty is { } before)
                Require(_ranges.ReadDifficulty() == before, "技能射程读取期间世界难度已变化。");
        }

        HawkSummonReadings? hawkSummons = null;
        if ((inputSpellId is null || HunterHawkSummon.IsSpell(inputSpellId.Value)) &&
            actions.FirstOrDefault(spell => HunterHawkSummon.IsSpell(spell.SpellId) && spell.Range is not null) is { } hawk)
        {
            try { hawkSummons = _units.ReadHawkSummons(session, token); }
            catch (Exception error) when (IsReadIssue(error)) { failures.Add((hawk.SpellId, error)); }
        }

        var selector = units.InitialSelector;
        Require(_memory.Relative(layout.SelectedTarget, selector.Length).AsSpan().SequenceEqual(selector),
            "锁定目标在技能读取期间变化。");
        var frame = new SkillCombatFrame(session, units.Target.Id, false, now, units.Casting, units.CastStart, units.Channel,
            units.CastEnd, units.ChannelStart, units.ChannelEnd, false, cooldowns, ImmutableDictionary<uint, string?>.Empty)
        {
            Rogue = units.Rogue,
            PlayerHealth = units.PlayerHealth,
            EnemyHealth = units.EnemyHealth,
            ObservedPower = units.Power,
            Effects = units.Effects,
            PlayerLife = observeCombatLife ? ReadCombatLife(session, token) : null
        };
        return new(frame, true)
        {
            AttackMissed = attackMissed,
            TargetReadings = units.Target,
            RangedSkillReadFailures = failures,
            CombatActions = new(now, cooldowns, units.Distance, units.Reach, _hunterMelee.Count != 0,
                limitHuntSkillReach, page.Page, page.Special, _combatBindings.Page, requirements, resources,
                actions.ToImmutable(), rangeSample?.Difficulty, hawkSummons, attackLimit, attack)
        };
    }

    private HuntLife? ReadCombatLife(SkillGameSession session, CancellationToken token)
    {
        try { return _units.ReadPlayerLife(session, _combatLifeLayout ??= WowHuntLayout.Resolve(_memory.Relative), token); }
        catch (Exception error) when (IsReadIssue(error)) { return null; }
    }

    // The 71346 SpellCategories table confirms these Arcane Shot ranks share cooldown 1173.
    // A different spell can start the shared cooldown before we observe an Arcane Shot row.
    private ImmutableArray<SkillCooldown> ReadCooldowns(CancellationToken token, WowSkillMemory? source = null) =>
        ReadCooldownChain(source ?? _memory, token);

    internal static ImmutableArray<SkillCooldown> ReadBarCooldowns(WowSkillMemory memory, CancellationToken token,
        bool blocked, CareAction[]? actions = null)
    {
        // A key-only consumable has no item ID to match. Skills still need the global cooldown.
        if (blocked || actions is not null && !actions.Any(a => a.Method == CareMethod.Skill || a.ActionId != 0))
            return [];
        return ReadCooldownChain(memory, token);
    }

    private static ImmutableArray<SkillCooldown> ReadCooldownChain(WowSkillMemory memory, CancellationToken token)
    {
        // The player SpellHistory is independent from the pet (+0xB8) and the charges head (+0x40).
        var head = ReadUInt64LittleEndian(memory.Relative(memory.Layout.History + 0x10, 8));
        var pointer = head;
        var output = ImmutableArray.CreateBuilder<SkillCooldown>();
        HashSet<ulong> seen = [];
        while (pointer != 0 && (pointer & 1) == 0)
        {
            token.ThrowIfCancellationRequested();
            Require(IsPointer(pointer) && seen.Add(pointer) && seen.Count <= 4096, "技能冷却记录链无效。");
            const int start = 8; // The previous link is not used during forward traversal.
            var node = memory.Read(pointer + start, 0x40 - start);
            output.Add(new(U32(0x10), U32(0x1C), U32(0x20), U32(0x24), U32(0x28), U32(0x2C),
                U32(0x38), U32(0x34), U32(0x3C), node[0x30 - start] != 0, U32(0x14)));
            pointer = ReadUInt64LittleEndian(node);
            uint U32(int offset) => ReadUInt32LittleEndian(node.AsSpan(offset - start));
        }
        Require(ReadUInt64LittleEndian(memory.Relative(memory.Layout.History + 0x10, 8)) == head,
            "技能冷却链在读取期间变化。");
        return output.ToImmutable();
    }

    private (int Page, bool Special) ReadPage(WowSkillMemory? source = null)
    {
        var memory = source ?? _memory;
        var layout = memory.Layout;
        var page = ReadInt32LittleEndian(memory.Relative(layout.MainPage, 4));
        var bonus = page == 0 ? ReadInt32LittleEndian(memory.Relative(layout.BonusPage, 4)) : -1;
        var flags = ReadUInt32LittleEndian(memory.Relative(layout.PageFlags, 4));
        Require(page is >= 0 and < 34 && bonus is >= -1 and < 34, "技能动作页编号无效。");
        if (page == 0 && bonus >= 0) page = bonus;
        return (page + 1, (flags & 7) != 0);
    }

    internal static (SkillBarActionKind Kind, uint Id) DecodeAction(ulong action) =>
        (action >> 60) switch
        {
            0 => (SkillBarActionKind.Spell, (uint)action),
            1 => DecodePetAction((uint)action),
            8 => (SkillBarActionKind.Item, (uint)action),
            _ => (SkillBarActionKind.Other, (uint)action)
        };

    private static (SkillBarActionKind Kind, uint Id) DecodePetAction(uint value) =>
        (((value >> 24) & 0x3F) == 1 ? SkillBarActionKind.PetSpell : SkillBarActionKind.PetCommand, value & 0xFFFFFF);

    private SkillGameSession? Reset(out SkillSessionReadIssue? issue, string reason, uint? processId = null, ulong? module = null)
    {
        issue = new(reason, processId, module);
        ResetSession();
        return null;
    }

    public void ResetSession() => _session = null;

    private byte[] Read(ulong address, int size)
    {
        var fresh = _process!.MemRead(address, (uint)size, NativeVmm.FLAG_NOCACHE);
        if (fresh?.Length == size) return fresh;
        var cached = _process.MemRead(address, (uint)size, 0);
        return cached?.Length == size ? cached : throw new WowDmaShortReadException(
            "DMA 未返回完整的数据。", address, size, fresh?.Length ?? 0, cached?.Length ?? 0, processId: _process.PID);
    }

    private byte[] ReadUncached(ulong address, int size) => ReadUncached(address, size, null);

    private byte[] ReadUncached(ulong address, int size, string? operation)
    {
        var data = _process!.MemRead(address, (uint)size, NativeVmm.FLAG_NOCACHE);
        return data is { Length: var count } && count == size
            ? data : throw new WowDmaShortReadException("DMA 未返回完整的游戏会话数据。", address, size,
                data?.Length ?? 0, null, operation: operation, processId: _process.PID);
    }
}
