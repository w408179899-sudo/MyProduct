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
    IReadOnlyList<StatusSkill>? statusSkills = null)
    : IWowSkillObservationSource, IWowHuntObservationSource, IWowCleanupNpcObservationSource, IWowInventoryObservationSource, IWowMaintenanceSuppliesSource,
        IWowMerchantObservationSource, IWowMerchantInteractionSource, IWowHuntCareObservationSource, IWowCharacterObservationSource,
        IWowWalletObservationSource, IWowCarriedArrowObservationSource, IWowEquipmentObservationSource, IWowBagExpansionObservationSource,
        IWowStatusObservationSource
{
    private const int SlotCount = 408;
    private const int PetSlots = 18;
    private const int ActionBytes = SlotCount * 8;
    private static readonly uint WorldPointer = (uint)WowClientOffsets.Current.FindSection("world")!
        .RequireObserved("WorldPointerRva").Value;
    private uint[] _configured = [];
    private WowCombatBindings _combatBindings = new();
    private HashSet<uint> _hunterMelee = [];
    private VmmProcess? _process;
    private SkillGameSession? _session;
    private WowSkillMemory _memory = null!;
    private WowActionBindings _bindings = null!;
    private WowSkillBook _book = null!;
    private WowSkillUnits _units = null!;
    private WowSkillRanges _ranges = null!;
    private WowHuntLayout? _combatLifeLayout;
    private readonly Dictionary<uint, uint> _cooldownCategories = [];

    internal void ConfigureCombatSkills(AccountAutomationSettings automation)
    {
        var settings = automation.Skills.ForAttack();
        _hunterMelee = automation.UsesHunterMelee ? settings.Melee.Select(skill => skill.SpellId).ToHashSet() : [];
        var ids = automation.UsesHunterMelee ? settings.HunterRangedSpellIds().Concat(_hunterMelee) :
            settings.Priority.Concat(settings.Opening).Select(skill => skill.SpellId);
        _configured = ids.Distinct().ToArray();
        _combatBindings.Configure(_configured);
    }

    public bool NeedsCombatBindings => _combatBindings.NeedsCatalog;
    public void AcceptStartupBindings(PublishedWowSnapshot<StartupBindingSnapshot> publication) =>
        _combatBindings.Accept(publication);

    public SkillGameSession? GetSession() => GetSession(out _);

    public SkillGameSession? GetSession(out SkillSessionReadIssue? issue)
    {
        issue = null;
        vmm.RefreshReadCache();
        var process = vmm.Process("Wow.exe");
        if (process is null) return Reset(out issue, "process_missing");
        if (!process.IsValid) return Reset(out issue, "process_invalid", process.PID);
        var module = process.GetModuleBase("Wow.exe");
        if (module == 0) return Reset(out issue, "module_missing", process.PID);
        if (_session is { } previous)
        {
            if (previous.ProcessId != process.PID) return Reset(out issue, "process_changed", process.PID, module);
            if (previous.Module != module) return Reset(out issue, "module_changed", process.PID, module);
        }
        _process = process;
        var world = ReadUInt64LittleEndian(ReadUncached(module + WorldPointer, 8, "session.world_pointer"));
        if (world == 0) return Reset(out issue, "world_pointer_zero", process.PID, module);
        Require(IsPointer(world), "当前技能会话世界指针无效。");
        var actor = ReadUncached(world + 0x10, 20, "session.player_identity");
        var guid = new Guid(actor.AsSpan(0, 16));
        if (guid == Guid.Empty) return Reset(out issue, "player_guid_empty", process.PID, module);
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
            _memory = new(session.Module, layout, Read);
            _bindings = new(_memory);
            _combatBindings = new();
            _combatBindings.Configure(_configured);
            _book = new(_memory);
            _units = new(_memory);
            _statusMemory = null;
            _statusUnits = null;
            _statusBindings = null;
            _ranges = new(_memory);
            _inventoryLayout = null;
            _durabilityLayout = null;
            _walletCopperOffset = null;
            _recoveryUi = null;
            _taxiLayout = null;
            _nextTaxiLayoutCheck = default;
            _equipmentMemory = null;
            _characterName = null;
            _combatLifeLayout = null;
            _cooldownCategories.Clear();
            _session = session;
        }
    }

    public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) =>
        ObserveCatalog(token, includePet: true);

    public SkillObservation<SkillCatalog> ObserveStartupCatalog(SkillGameSession session, CancellationToken token) =>
        ObserveCatalog(token, includePet: false);

    private SkillObservation<SkillCatalog> ObserveCatalog(CancellationToken token, bool includePet)
    {
        var layout = _memory.Layout;
        var page = ReadPage();
        if (page.Special && !includePet) return new(new(page.Page, [], []), false) { SpecialActionBar = true };
        var raw = _memory.Relative(layout.ActionSlots, ActionBytes);
        var pet = includePet ? _memory.Relative(layout.ActivePets, 16) : [];
        var hasPet = includePet && ReadUInt64LittleEndian(pet.AsSpan(8)) > 0;
        var petRows = hasPet ? _memory.Relative(layout.PetSlots, PetSlots * 4) : [];
        var slots = ImmutableArray.CreateBuilder<SkillBarEntry>();
        var confirmedCommands = new Dictionary<string, string?>(StringComparer.Ordinal);
        var incompleteKeys = ImmutableHashSet.CreateBuilder<(int Slot, bool PetBar)>();
        _bindings.RefreshReverseHints(token, force: true);
        for (var i = 0; i < SlotCount; i++)
        {
            var value = ReadUInt64LittleEndian(raw.AsSpan(i * 8));
            if (value == 0) continue;
            var (kind, id) = DecodeAction(value);
            Add(i + 1, petBar: false, kind, id);
        }
        for (var i = 0; i < petRows.Length / 4; i++)
        {
            var value = ReadUInt32LittleEndian(petRows.AsSpan(i * 4));
            if (value == 0 || value == 0x0B000000) continue;
            var (kind, id) = DecodePetAction(value);
            Add(i + 1, petBar: true, kind, id);
        }

        ImmutableArray<LearnedSkill> learned;
        bool playerBookComplete;
        string? bookIssue = null;
        try { (learned, playerBookComplete) = _book.Read(token, includePet); }
        catch (Exception error) when (!includePet && IsReadIssue(error))
        {
            learned = [];
            playerBookComplete = false;
            bookIssue = error.Message;
        }
        Require(ReadPage() == page &&
            _memory.Relative(layout.ActionSlots, raw.Length).AsSpan().SequenceEqual(raw) &&
            (!includePet || _memory.Relative(layout.ActivePets, 16).AsSpan().SequenceEqual(pet)) &&
            (!hasPet || _memory.Relative(layout.PetSlots, petRows.Length).AsSpan().SequenceEqual(petRows)),
            "技能快捷栏在读取期间变化。");
        return new(new(page.Page, learned, slots.ToImmutable()), incompleteKeys.Count == 0 && playerBookComplete)
        {
            SpecialActionBar = page.Special,
            PlayerBookComplete = playerBookComplete,
            Issue = bookIssue,
            UnobservedSkillKeys = incompleteKeys.ToImmutable(),
            ConfirmedSkillKeys = confirmedCommands.Keys.Select(key =>
                    WowActionBindings.TryNormalize(key, out var normalized) ? normalized : key)
                .Concat(_bindings.ConfirmedNonButtonKeys)
                .ToImmutableHashSet(StringComparer.Ordinal)
        };

        void Add(int slot, bool petBar, SkillBarActionKind kind, uint id)
        {
            var (keys, complete) = _bindings.ObserveKeys(slot, page.Special ? -1 : page.Page, petBar, token, confirmedCommands);
            if (!complete) incompleteKeys.Add((slot, petBar));
            slots.Add(new(slot, petBar, kind, id, keys));
        }
    }

    public SkillObservation<SelectedCleanupNpc> ObserveCleanupNpc(SkillGameSession session, CancellationToken token) =>
        new(_units.ReadCleanupNpc(session, token), true);

    public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token)
    {
        var layout = _memory.Layout;
        var now = ReadUInt32LittleEndian(_memory.Relative(layout.GameClock, 4));
        var selector = _memory.Relative(layout.SelectedTarget, 20);
        var units = _units.Read(session, token, contest, _huntSession == session ? _hunt : null,
            _huntSession == session ? _petCombat : null);
        var cooldowns = ReadCooldowns(token);
        var global = cooldowns.Any(row => row.GlobalCategory != 0 &&
            SkillCooldown.IsActive(now, row.GlobalStart, row.GlobalDuration));
        var keys = ImmutableDictionary.CreateBuilder<uint, string?>();
        var meleeReadiness = _hunterMelee.Count != 0 && units.CanFight && units.Distance <= HunterCombatDistance.ReturnToRanged
            ? ImmutableDictionary.CreateBuilder<uint, SkillReadiness>() : null;
        var complete = true;
        var approachRange = 0f;
        var rangedReadiness = units.CanFight && _configured.Length != 0
            ? ImmutableDictionary.CreateBuilder<uint, RangedSkillStatus>() : null;
        List<(uint SpellId, Exception Error)>? rangedReadFailures = null;

        if (units.CanFight && _configured.Length != 0 && (!limitHuntSkillReach || units.Distance < HuntWorld.SkillReach))
        {
            var page = ReadPage();
            if (_combatBindings.PageBlock(page.Page, page.Special) is { } pageReason)
            {
                if (meleeReadiness is not null)
                    foreach (var id in _hunterMelee) meleeReadiness[id] = pageReason;
                RecordRangedReadiness(pageReason);
            }
            else
            {
                var requirements = _memory.Relative(layout.ActionRequirements, SlotCount);
                var resources = _memory.Relative(layout.ActionResources, SlotCount);
                foreach (var id in _configured)
                {
                    token.ThrowIfCancellationRequested();
                    var melee = _hunterMelee.Contains(id);
                    var readiness = melee ? meleeReadiness : null;
                    try
                    {
                        if (_hunterMelee.Count != 0 && !HunterCombatDistance.AllowsInput(melee, units.Distance))
                        {
                            keys[id] = null;
                            RecordReadiness(id, melee, melee ? SkillReadiness.OutsideMeleeReach : SkillReadiness.OutsideSkillRange);
                            continue;
                        }
                        var category = CooldownCategory(id);
                        var blockingCooldown = cooldowns.FirstOrDefault(row => row.Blocks(now, id, category));
                        if (blockingCooldown != default)
                        {
                            keys[id] = null;
                            RecordReadiness(id, melee, SkillReadiness.Cooldown, blockingCooldown);
                            continue;
                        }
                        var (key, bindingReadiness, action) = _combatBindings.Resolve(id, requirements, resources);
                        var range = key is not null ? _ranges.Read(id) : null;
                        var inRange = range?.Contains(units.Distance, units.Reach) == true;
                        if (!melee)
                            approachRange = Math.Max(approachRange, range?.ApproachRange(units.Distance, units.Reach) ?? 0);
                        keys[id] = inRange ? key : null;
                        RecordReadiness(id, melee, key is null ? bindingReadiness : range is null ? SkillReadiness.RangeUnavailable :
                            inRange ? SkillReadiness.Ready : SkillReadiness.OutsideSkillRange, action: action);
                    }
                    catch (Exception error) when (IsReadIssue(error))
                    {
                        complete = false;
                        if (readiness is not null) readiness[id] = SkillReadiness.ReadIncomplete;
                        if (!melee) (rangedReadFailures ??= []).Add((id, error));
                    }
                }
                Require(ReadPage() == page, "战斗动作页在读取期间变化。");
            }
        }
        else if (units.CanFight)
            RecordRangedReadiness(SkillReadiness.OutsideSkillRange);

        Require(_memory.Relative(layout.SelectedTarget, selector.Length).AsSpan().SequenceEqual(selector), "锁定目标在技能读取期间变化。");
        var frame = new SkillCombatFrame(session, units.Target, units.CanFight, now, units.Casting, units.CastStart, units.Channel,
            units.CastEnd, units.ChannelStart, units.ChannelEnd, global, cooldowns, keys.ToImmutable(),
            approachRange > 0 ? approachRange : null)
        {
            MeleeReadiness = meleeReadiness?.ToImmutable() ?? ImmutableDictionary<uint, SkillReadiness>.Empty,
            MeleeDistance = _hunterMelee.Count != 0 && units.CanFight ? units.Distance : null,
            RangedReadiness = rangedReadiness?.ToImmutable() ?? ImmutableDictionary<uint, RangedSkillStatus>.Empty,
            PlayerLife = observeCombatLife ? ReadCombatLife(session, token) : null
        };
        return new(frame, complete) { RangedSkillReadFailures = rangedReadFailures };

        void RecordRangedReadiness(SkillReadiness reason)
        {
            foreach (var id in _configured)
                if (!_hunterMelee.Contains(id)) RecordReadiness(id, false, reason);
        }

        void RecordReadiness(uint id, bool melee, SkillReadiness reason, SkillCooldown? blockingCooldown = null,
            SkillActionState? action = null)
        {
            if (melee && meleeReadiness is not null) meleeReadiness[id] = reason;
            if (!melee && rangedReadiness is not null) rangedReadiness[id] = new(reason, units.Distance, blockingCooldown, action);
        }
    }

    private HuntLife? ReadCombatLife(SkillGameSession session, CancellationToken token)
    {
        try { return _units.ReadPlayerLife(session, _combatLifeLayout ??= WowHuntLayout.Resolve(_memory.Relative), token); }
        catch (Exception error) when (IsReadIssue(error)) { return null; }
    }

    // The 71346 SpellCategories table confirms these Arcane Shot ranks share cooldown 1173.
    // A different spell can start the shared cooldown before we observe an Arcane Shot row.
    private uint CooldownCategory(uint spell) =>
        _cooldownCategories.GetValueOrDefault(spell, spell is 3044 or >= 14281 and <= 14287 ? 1173u : 0u);

    private (string? Key, SkillReadiness Readiness, SkillActionState? Action) FindKey(uint id, int page,
        byte[] actions, byte[] requirements, byte[] resources, CancellationToken token,
        SkillBarActionKind kind = SkillBarActionKind.Spell)
    {
        var unresolved = false;
        var readiness = SkillReadiness.ActionMissing;
        SkillActionState? action = null;
        // Use the active main bar before a duplicate on a side bar.
        foreach (var slot in WowActionBindings.PlayerButtonSlots(page))
        {
            var entry = slot - 1;
            if (DecodeAction(ReadUInt64LittleEndian(actions.AsSpan(entry * 8))) != (kind, id)) continue;
            var observed = new SkillActionState(slot, requirements[entry], resources[entry]);
            if (observed.Requirements == 0)
            {
                if (readiness == SkillReadiness.ActionMissing)
                    (readiness, action) = (SkillReadiness.ActionRequirements, observed);
                continue;
            }
            if (observed.Resources != 0)
            {
                if (readiness is not (SkillReadiness.NoBinding or SkillReadiness.InsufficientResources))
                    (readiness, action) = (SkillReadiness.InsufficientResources, observed);
                continue;
            }
            var (keys, complete) = _bindings.ObserveKeys(slot, page, pet: false, token);
            if (keys.Length > 0) return (keys[0], SkillReadiness.Ready, observed);
            if (readiness != SkillReadiness.NoBinding) (readiness, action) = (SkillReadiness.NoBinding, observed);
            unresolved |= !complete;
        }
        Require(!unresolved, "当前技能的实际键位无法完整读取。");
        return (null, readiness, action);
    }

    private ImmutableArray<SkillCooldown> ReadCooldowns(CancellationToken token, WowSkillMemory? source = null)
    {
        var memory = source ?? _memory;
        // The player SpellHistory is independent from the pet (+0xB8) and the charges head (+0x40).
        var head = ReadUInt64LittleEndian(memory.Relative(memory.Layout.History + 0x10, 8));
        var pointer = head;
        var output = ImmutableArray.CreateBuilder<SkillCooldown>();
        HashSet<ulong> seen = [];
        while (pointer != 0 && (pointer & 1) == 0)
        {
            token.ThrowIfCancellationRequested();
            Require(seen.Add(pointer) && seen.Count <= 4096, "技能冷却记录链无效。");
            var node = memory.Read(pointer, 0x40);
            var spell = ReadUInt32LittleEndian(node.AsSpan(0x10));
            var category = ReadUInt32LittleEndian(node.AsSpan(0x24));
            if (spell != 0 && category != 0 && U32(0x14) == 0) _cooldownCategories[spell] = category;
            output.Add(new(spell, U32(0x1C), U32(0x20), category, U32(0x28), U32(0x2C),
                U32(0x38), U32(0x34), U32(0x3C), node[0x30] != 0, U32(0x14)));
            pointer = ReadUInt64LittleEndian(node.AsSpan(8));
            uint U32(int offset) => ReadUInt32LittleEndian(node.AsSpan(offset));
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
        var bonus = ReadInt32LittleEndian(memory.Relative(layout.BonusPage, 4));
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
        _session = null;
        return null;
    }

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
