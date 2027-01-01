using System.Numerics;
using Wow.Core.Hunting;
using Wow.Core.Paths;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowSkillUnits(WowSkillMemory memory)
{
    private static readonly WowOffsetSection Entities = WowClientOffsets.Current.FindSection("entities")!;
    private readonly LocalPlayerSlot _localSlot = new();
    private UnitRef? _player;
    // 71542, docs/game-data/client-71542.md. Only the full observed zero permits a start.
    internal uint ReadAttackMode(SkillGameSession session)
    {
        var player = _player ?? throw new InvalidDataException("Missing attack owner");
        var mode = ReadUInt32LittleEndian(memory.Read(player.Object + 0x250C, 4));
        Require(player.Guid == session.Player && Valid(player), "Attack owner changed");
        return mode;
    }

    private (SkillGameSession,Guid)? _effectSource;
    private uint _effectTick;
    private UnitRef? _target;
    private UnitRef? _lootCorpse;
    private WowMonsterFactionTemplates? _summonFactions;

    internal (TargetReadings Target, uint Casting, uint CastStart, uint CastEnd, uint Channel, uint ChannelStart,
        uint ChannelEnd, float Distance, float Reach, RogueState? Rogue, CareResource? PlayerHealth,
        CareResource? EnemyHealth, CombatPower? Power, CombatEffects? Effects, byte[] InitialSelector) Read(
        SkillGameSession session, CancellationToken token, bool contest = true, WowHuntLayout? hunt = null,
        WowPetCombatLayout? petCombat = null, uint? rogueClock = null, uint[]? sliceIds = null, uint? detailTick = null, bool sampleEffects = false, bool watchTargetCast = false, bool verifyEffects = false, bool watchFacing = false)
    {
        var selector = memory.Relative(memory.Layout.SelectedTarget, 20);
        var target = new Guid(selector.AsSpan(0, 16));
        var type = ReadUInt64LittleEndian(selector.AsSpan(8)) >> 58;
        var group = ReadUInt32LittleEndian(selector.AsSpan(16));
        if (group == 4 || target == Guid.Empty || type is not (8 or 10))
        {
            _target = null;
            return (TargetReadings.Empty(contest), 0, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, null, selector);
        }

        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var unit = Resolve(ref _target, manager, 0x88, target, token);
        var hp = Health(unit.Object, rogueClock.HasValue);
        var hit = hp.Alive;
        var playerHealth = Health(player.Object);
        var life = playerHealth.Alive && (hunt is null || !IsGhost(player.Object, hunt));
        var flagsOffset = hunt?.DynamicFlagsOffset ?? 0x24u;
        Require(flagsOffset < 0x98, "战斗单位动态标志偏移无效。");
        var first = Math.Min(0x24u, flagsOffset);
        var end = Math.Max(0x94u, flagsOffset + 1);
        var tag = memory.Read(unit.Object + first, (int)(end - first));
        var entry = ReadUInt32LittleEndian(tag.AsSpan((int)(0x90 - first)));
        var kind = tag[0x24 - first];
        Require(kind < 14 && entry != 0 && entry == ((ReadUInt64LittleEndian(selector.AsSpan(8)) >> 6) & 0x7FFFFF),
            "选中怪物身份未通过校验。");
        var typeMask = ReadUInt32LittleEndian(memory.Relative(memory.Layout.World.TypeTableRva + (uint)kind * 4, 4));
        var npc = memory.UInt64(unit.Object + memory.Layout.World.NpcFlagsOffset);
        var attackable = (typeMask & 0x60) == 0x20 && npc == 0 && hit && life &&
            (hunt is null || CanAttack(unit.Object, hunt)) && AllowsCombatOwnership(player.Object, unit.Object);
        var claimed = hunt is not null && (tag[flagsOffset - first] & hunt.TapDeniedMask) != 0;
        var pets = attackable && claimed && petCombat is not null
            ? ReadLocalPets(session, manager, petCombat, token, out _, out _, out _) : [];
        var targetOfTarget = attackable && claimed && petCombat is not null
            ? petCombat.ReadTarget(unit.Object, memory.Read) : Guid.Empty;
        var casting = ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.CastSpellOffset, 4));
        var castTimes = casting == 0 ? new byte[8] : memory.Read(player.Object + 0x418, 8);
        var channel = ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.ChannelSpellOffset, 4));
        var channelTimes = channel == 0 ? new byte[8] : memory.Read(player.Object + 0x430, 8);
        // Refresh both positions together when checking rear-only actions. An
        // unavailable facing sample must not prevent other attacks.
        var self=attackable ? Position(player,watchFacing) : default;
        var enemy=attackable ? Position(unit,watchFacing) : default;
        var distance = Vector3.Distance(self,enemy);
        float? aspect=null;
        var effectsDue = attackable && detailTick is { } sampleTick &&
            (verifyEffects || sampleEffects && (_effectSource != (session, target) || unchecked(sampleTick - _effectTick) >= 1500));
        CombatAura[]? playerEffects = null;
        RogueState? rogue = null;
        if (attackable && rogueClock is { } tick && ManaLayout.ReadRogue(player.Object, memory) is { } power)
        {
            var details = effectsDue && detailTick == tick ? new List<CombatAura>() : null;
            var buffs = ReadCareAuras(player.Object, tick, true, details, out var available);
            if (available) playerEffects = Finish(details!);
            var active = sliceIds is { Length: > 0 } && buffs.Overlaps(sliceIds);
            var targetCast = watchTargetCast ? Observe<uint?>(() =>
            {
                var spell = ReadUInt32LittleEndian(memory.Read(unit.Object + memory.Layout.CastSpellOffset, 4));
                return spell != 0 ? spell : ReadUInt32LittleEndian(memory.Read(unit.Object + memory.Layout.ChannelSpellOffset, 4));
            }, null) : 0u;
            rogue = new(power.Energy, power.Maximum, power.Points, hp.Current, hp.Maximum, active)
            {
                TargetCast = targetCast,
                Stealthed = buffs.Any(Wow.Core.Accounts.AccountAutomationSettings.IsStealth)
            };
        }
        CombatPower? resource=null;
        CombatEffects? effects=null;
        if (attackable && detailTick is { } clock)
        {
            if (rogue is null)
                resource=Observe<CombatPower?>(()=>ManaLayout.ActivePower(player.Object,memory),null);
            if (effectsDue)
            {
                _effectSource=(session,target);
                _effectTick=clock;
                // An oversized shared sample is unknown. Do not scan the same pool again.
                var selfEffects = rogue is not null && rogueClock == clock ? playerEffects : Sample(player.Object);
                effects = new(clock, selfEffects, Sample(unit.Object));
                CombatAura[]? Sample(ulong obj) => Observe<CombatAura[]?>(() =>
                {
                    var list=new List<CombatAura>();
                    ReadCareAuras(obj, clock, false, list, out _);
                    return Finish(list);
                },null);
            }
        }
        static CombatAura[]? Finish(List<CombatAura> list) => list.Count > 64 ? null : list.Distinct().ToArray();

        var reach = attackable ? CombatReach(player.Object) + CombatReach(unit.Object) : 0;
        if (watchFacing && attackable && distance is >0 and <=5)
            aspect=Observe<float?>(() =>
            {
                var descriptor=ReadInt32LittleEndian(memory.Read(unit.Archetype+0x30,4));
                var component=Component(unit.Entity,unit.Archetype,descriptor);
                return RelativeBearing(memory.ReadUncached(component+0x10,0x78),self,enemy);
            },null);
        Require(Valid(player) && Valid(unit) &&
            memory.Relative(memory.Layout.SelectedTarget, selector.Length).AsSpan().SequenceEqual(selector) &&
            Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "监测期间锁定目标发生变化。");
        return (new(target, attackable, claimed, contest, targetOfTarget, pets) {TargetAspect=aspect}, casting,
            ReadUInt32LittleEndian(castTimes), ReadUInt32LittleEndian(castTimes.AsSpan(4)),
            channel, ReadUInt32LittleEndian(channelTimes), ReadUInt32LittleEndian(channelTimes.AsSpan(4)), distance, reach, rogue,
            new CareResource(playerHealth.Current, playerHealth.Maximum),new CareResource(hp.Current,hp.Maximum),
            resource, effects, selector);
    }

    internal SkillObservation<HuntWorld> ReadHunt(SkillGameSession session, WowHuntLayout layout,
        bool contest, CancellationToken token, WowUnitLevelLayout? levels = null, WowPetCombatLayout? petCombat = null,
        bool checkPetSummon = false, bool readTargetLevel = true, WowTaxiLayout? taxi = null,
        bool readPlayerCombat = false)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var ghost = IsGhost(player.Object, layout);
        var health = ghost ? default : Health(player.Object);
        var life = ghost ? HuntLife.Ghost : health.Alive ? HuntLife.Alive : HuntLife.Dead;
        var hasActivePet = false;
        PetVitals? observedPets = null;
        var pets = life == HuntLife.Alive && petCombat is not null
            ? ReadLocalPets(session, manager, petCombat, token, out hasActivePet, out observedPets, out _) : [];
        var playerLevel = life == HuntLife.Alive ? levels?.Observe(player.Object, memory.Read) : null;
        var readPetRecovery = checkPetSummon && !hasActivePet && life == HuntLife.Alive;
        var busy = readPetRecovery &&
            (ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.CastSpellOffset, 4)) != 0 ||
             ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.ChannelSpellOffset, 4)) != 0);
        var selector = life == HuntLife.Alive ? memory.Relative(memory.Layout.SelectedTarget, 20) : null;
        var target = new HuntTarget(Guid.Empty, 0, false, false);
        var targetReadings = TargetReadings.Empty(contest);
        var nameObserved = true;
        var id = selector is null ? Guid.Empty : new Guid(selector.AsSpan(0, 16));
        var guidHigh = selector is null ? 0UL : ReadUInt64LittleEndian(selector.AsSpan(8));
        var type = guidHigh >> 58;
        if (selector is not null && type is (8 or 10) && ReadUInt32LittleEndian(selector.AsSpan(16)) != 4 &&
            Find(ref _target, manager, 0x88, id, token) is { } unit)
        {
            var hp = Health(unit.Object);
            var flags = memory.Read(unit.Object + layout.DynamicFlagsOffset, 1)[0];
            var kind = memory.Read(unit.Object + 0x24, 1)[0];
            Require(kind < 14, "挂机目标类型下标无效。");
            var mask = ReadUInt32LittleEndian(memory.Relative(memory.Layout.World.TypeTableRva + (uint)kind * 4, 4));
            var npc = memory.UInt64(unit.Object + memory.Layout.World.NpcFlagsOffset);
            var attackable = (mask & 0x60) == 0x20 && npc == 0 && CanAttack(unit.Object, layout) &&
                AllowsCombatOwnership(player.Object, unit.Object);
            var targetOfTarget = hp.Alive && attackable && petCombat is not null
                ? petCombat.ReadTarget(unit.Object, memory.Read) : Guid.Empty;
            targetReadings = new(id, attackable && hp.Alive, (flags & layout.TapDeniedMask) != 0, contest,
                targetOfTarget, pets);
            var lootable = hp.Current == 0 && HasLoot(flags, layout);
            target = new(id, hp.Alive ? hp.Current : 0, attackable, lootable,
                attackable || lootable ? ToPoint(Position(unit)) : null,
                readTargetLevel && attackable && hp.Alive ? levels?.Observe(unit.Object, memory.Read) : null)
                { MaximumHealth = hp.Maximum };
            if (attackable && hp.Alive && pets.Any(pet => pet.Target == id))
            {
                try { target = target with { Name = ReadMonsterName(unit.Object, guidHigh) }; }
                catch (Exception error) when (IsReadIssue(error)) { nameObserved = false; }
            }
            Require(Valid(unit), "挂机目标对象已变化。");
        }
        var now = DateTimeOffset.UtcNow;
        bool? inCombat = null;
        var needCombat = readPlayerCombat && life == HuntLife.Alive;
        if (needCombat && petCombat is not null)
        {
            try
            {
                var flags = ReadUInt32LittleEndian(memory.ReadUncached(player.Object + petCombat.CombatFlagsOffset, 4));
                inCombat = (flags & petCombat.InCombatMask) != 0;
            }
            catch (Exception error) when (IsReadIssue(error)) { }
        }
        var result = new HuntWorld(session, new(session.Map, ToPoint(Position(player)), now),
            life, target, life == HuntLife.Ghost ? layout.ReadCorpse(memory.Relative) : null,
            playerLevel)
        {
            LocalPets = pets, HasActivePet = hasActivePet, ObservedPets = observedPets, PlayerCastingOrChanneling = busy,
            PlayerHealth = ghost ? null : new CareResource(health.Current, health.Maximum),
            PlayerMana = readPetRecovery && !busy ? ObservePlayerMana(player.Object) : null,
            OnTaxi = ReadTaxiFlag(player, taxi), PlayerInCombat = inCombat
        };
        Require(Valid(player) && (selector is null || memory.Relative(memory.Layout.SelectedTarget, selector.Length).AsSpan().SequenceEqual(selector))
            && Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager, "挂机角色或锁定目标发生变化。");
        var combatObserved = !needCombat || inCombat.HasValue;
        return new(result, nameObserved && combatObserved)
        {
            TargetReadings = targetReadings, PlayerCombatObserved = combatObserved,
            Issue = combatObserved ? null : "未能核实人物战斗标记。"
        };
    }

    internal SkillObservation<HuntEngagement> ReadEngagement(SkillGameSession session, Guid id, WowHuntLayout hunt,
        CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var life = Life(player, hunt);
        var selector = memory.Relative(memory.Layout.SelectedTarget, 20);
        var unit = Find(ref _lootCorpse, manager, 0x88, id, token);
        var health = unit is null ? default : Health(unit.Object);
        var result = new HuntEngagement(session, id, new Guid(selector.AsSpan(0, 16)), health.Alive,
            unit is not null && health.Current == 0 ? ToPoint(Position(unit)) : null);
        Require(Valid(player) && (unit is null || Valid(unit)) && Life(player, hunt) == life &&
            memory.Relative(memory.Layout.SelectedTarget, selector.Length).AsSpan().SequenceEqual(selector) &&
            Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "丢锁核实期间角色或目标发生变化。");
        return new(result, true);
    }

    private HuntLootCorpse? ReadCorpse(UnitRef? unit, long currentHealth, WowHuntLayout hunt, WowCorpseLayout loot)
    {
        HuntLootCorpse? corpse = null;
        if (unit is not null && currentHealth == 0)
        {
            var flags = memory.Read(unit.Object + loot.DynamicFlags, 1)[0];
            var skin = (flags & (hunt.TapDeniedMask | loot.SkinReadyFlag)) == loot.SkinReadyFlag &&
                (ReadUInt32LittleEndian(memory.Read(unit.Object + loot.UnitFlags, 4)) & loot.SkinFlag) != 0 &&
                (ReadUInt32LittleEndian(memory.Read(unit.Object + loot.UnitFlags3, 4)) & loot.SkinBlockedFlag) == 0;
            corpse = new(ToPoint(Position(unit)), HasLoot(flags, hunt), skin);
            Require(memory.Read(unit.Object + loot.DynamicFlags, 1)[0] == flags,
                "拾取目标在读取期间变化。");
        }
        return corpse;
    }

    internal SkillObservation<HuntCorpseApproach> ReadCorpseApproach(SkillGameSession session, Guid id,
        WowHuntLayout hunt, WowCorpseLayout loot, CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var life = Life(player, hunt);
        var selector = memory.Relative(memory.Layout.SelectedTarget, 20);
        var selected = new Guid(selector.AsSpan(0, 16));
        var unit = Find(ref _lootCorpse, manager, 0x88, id, token);
        var corpse = unit is null ? null : ReadCorpse(unit, Health(unit.Object).Current, hunt, loot);
        var position = new RoutePosition(session.Map, ToPoint(Position(player)), DateTimeOffset.UtcNow);
        Require(Valid(player) && (unit is null || Valid(unit)) && Life(player, hunt) == life &&
            memory.Relative(memory.Layout.SelectedTarget, selector.Length).AsSpan().SequenceEqual(selector) &&
            Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "接近尸体期间角色或目标发生变化。");
        return new(new(session, position, life, id, selected, corpse), true);
    }

    internal SkillObservation<HuntLoot> ReadLoot(SkillGameSession session, Guid id, WowHuntLayout hunt, WowLootLayout loot,
        CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var life = Life(player, hunt);
        var selector = memory.Relative(memory.Layout.SelectedTarget, 20);
        var selected = new Guid(selector.AsSpan(0, 16));
        var soft = memory.Relative(loot.SoftInteract, 16);
        var softId = new Guid(soft);
        var cast = SpellAt(memory.Layout.CastSpellOffset);
        var channel = SpellAt(memory.Layout.ChannelSpellOffset);
        var unit = Find(ref _lootCorpse, manager, 0x88, id, token);
        var health = unit is null ? default : Health(unit.Object);
        var corpse = ReadCorpse(unit, health.Current, hunt, loot.Corpse);
        var position = new RoutePosition(session.Map, ToPoint(Position(player)), DateTimeOffset.UtcNow);
        var checkRemaining = corpse is not null && cast == 0 && channel == 0 && life == HuntLife.Alive &&
            (selected == Guid.Empty || selected == id) &&
            PathRecordingBuffer.Distance(position.Point, corpse.Position) <= (double)HuntLoot.Reach;
        var (windowOpen, ownSource, remaining) = loot.ReadWindow(memory, id, checkRemaining);
        LootPossessionLimit? limit = null;
        if (remaining != 0)
        {
            limit = ReadLootLimit(session, remaining, token);
            if (limit != null)
                Require(loot.ReadWindow(memory, id).Remaining == remaining, "拾取窗口在核对持有上限期间变化。");
            position = new(session.Map, ToPoint(Position(player)), DateTimeOffset.UtcNow);
        }
        Require(Valid(player) && (unit is null || Valid(unit)) && Life(player, hunt) == life &&
            memory.Relative(memory.Layout.SelectedTarget, selector.Length).AsSpan().SequenceEqual(selector) &&
            memory.Relative(loot.SoftInteract, soft.Length).AsSpan().SequenceEqual(soft) &&
            Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager &&
            SpellAt(memory.Layout.CastSpellOffset) == cast && SpellAt(memory.Layout.ChannelSpellOffset) == channel,
            "拾取角色、目标或读条在读取期间变化。");
        var result = new HuntLoot(session, position, life, id, selected, softId, corpse, windowOpen, ownSource,
            cast != 0 || channel != 0, IsSkinning(cast) || IsSkinning(channel)) { TargetAlive = health.Alive, Limit = limit };
        return new(result, true);

        uint SpellAt(uint offset) => ReadUInt32LittleEndian(memory.Read(player.Object + offset, 4));
        static bool IsSkinning(uint spell) => spell is 8613 or 1240952;
    }

    private static bool HasLoot(byte flags, WowHuntLayout hunt) =>
        (flags & (hunt.TapDeniedMask | hunt.LootableMask)) == hunt.LootableMask;

    private string ReadMonsterName(ulong unit, ulong guidHigh)
    {
        var entry = ReadUInt32LittleEndian(memory.Read(unit + Offset("UnitNpcEntryOffset"), sizeof(uint)));
        var template = Pointer(memory.Read(unit + Offset("TemplateRecordPointerOffset"), sizeof(ulong)));
        var guidEntry = (guidHigh >> (int)Offset("NpcEntryGuidShift")) & Offset("NpcEntryGuidMask");
        Require(entry != 0 && entry == guidEntry &&
            entry == ReadUInt32LittleEndian(memory.Read(template + Offset("TemplateNpcEntryOffset"), sizeof(uint))),
            "锁定怪物模板编号与 GUID 不一致。");
        var namePointer = Pointer(memory.Read(template + Offset("TemplateBaseNamePointerOffset"), sizeof(ulong)));
        var name = memory.String(namePointer, 128).Trim();
        Require(name.Length != 0 && !name.Any(char.IsControl), "锁定怪物名称没有通过校验。");
        return name;

        static ulong Offset(string field) => Entities.RequireObserved(field).Value;
    }

    internal HuntLife ReadPlayerLife(SkillGameSession session, WowHuntLayout layout, CancellationToken token)
    {
        var managerAddress = memory.Layout.World.ObjectManagerRva;
        var manager = Pointer(memory.Relative(managerAddress, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var life = Life(player, layout);
        Require(Valid(player) && Pointer(memory.Relative(managerAddress, 8)) == manager, "读取角色生死期间对象已变化。");
        return life;
    }

    private HuntLife Life(UnitRef player, WowHuntLayout hunt) => IsGhost(player.Object, hunt)
        ? HuntLife.Ghost : Health(player.Object).Alive ? HuntLife.Alive : HuntLife.Dead;

    private static Wow.Core.Accounts.HuntRoutePoint ToPoint(Vector3 point) =>
        new((decimal)point.X, (decimal)point.Y, (decimal)point.Z);

    private bool IsGhost(ulong obj, WowHuntLayout layout) =>
        (memory.Read(obj + layout.GhostOffset, 1)[0] & layout.GhostMask) != 0;

    private bool CanAttack(ulong obj, WowHuntLayout layout)
    {
        const uint blocked = 0x02000102; // NotSelectable, ImmuneToPc, NonAttackable.
        var unitFlags = ReadUInt32LittleEndian(memory.Read(obj + layout.CombatFlagsOffset, 4));
        return (unitFlags & blocked) == 0;
    }

    private bool AllowsCombatOwnership(ulong player, ulong unit)
    {
        var ownership = WowMonsterOwnership.Read(unit, memory.ReadUncached);
        if (!ownership.IsNpcSummon) return ownership.IsWild;

        var address = unit + WowMonsterFactionTable.FactionTemplateOffset;
        var state = memory.ReadUncached(address, 4 * sizeof(uint));
        var dynamicFlags = memory.ReadUncached(unit + 0x94, 1)[0];
        var flags3 = ReadUInt32LittleEndian(state.AsSpan(12));
        var layout = memory.Layout.World;
        if ((flags3 & layout.DeadMask) != 0 ||
            WowMonsterProbe.Capture.HasAttackBlock(ReadUInt32LittleEndian(state.AsSpan(4)), flags3, dynamicFlags)) return false;

        var actor = WowMonsterPlayerFaction.Read(player, memory.ReadUncached);
        var module = memory.ModuleAddress(0);
        var factions = new WowMonsterFactionTable(module, memory.ReadUncached,
            _summonFactions ??= new(module, memory.ReadUncached));
        var allowed = factions.AllowsNpcSummon(actor, ReadUInt32LittleEndian(state));
        factions.Confirm();
        Require(actor.Matches(WowMonsterPlayerFaction.Read(player, memory.ReadUncached)) &&
            state.AsSpan().SequenceEqual(memory.ReadUncached(address, state.Length)) &&
            memory.ReadUncached(unit + 0x94, 1)[0] == dynamicFlags &&
            WowMonsterOwnership.Read(unit, memory.ReadUncached) == ownership,
            "发键目标的召唤物归属或阵营在读取期间变化。");
        return allowed && ReadInt64LittleEndian(memory.ReadUncached(unit + layout.HealthOffset, sizeof(long))) > 0 &&
            ReadUInt64LittleEndian(memory.ReadUncached(unit + layout.NpcFlagsOffset, sizeof(ulong))) == 0;
    }

    private UnitRef Resolve(ref UnitRef? cached, ulong manager, uint tableOffset, Guid guid, CancellationToken token)
        => Find(ref cached, manager, tableOffset, guid, token)
            ?? throw new InvalidDataException("锁定单位尚未进入场景对象表。");

    private UnitRef? Find(ref UnitRef? cached, ulong manager, uint tableOffset, Guid guid, CancellationToken token)
    {
        if (tableOffset == 0x60)
        {
            var playerTable = manager + tableOffset;
            var playerHeader = memory.ReadUncached(playerTable, 16);
            var capacity = BoundedCount(ReadUInt64LittleEndian(playerHeader), 524288);
            var playerRows = Pointer(playerHeader.AsSpan(8));
            var local = _localSlot.Locate(playerTable, playerRows, capacity, guid, memory.ReadUncached, token);
            var entity = Pointer(local.Row.AsSpan(24));
            var player = cached is { } known && known.Manager == manager && known.Guid == guid &&
                known.Entity == entity && Valid(known) ? known : null;
            if (player == null)
            {
                player = ResolveEntity(manager, guid, entity);
                Require(Valid(player), "角色对象身份已变化。");
            }
            Require(memory.ReadUncached(playerTable, 16).AsSpan().SequenceEqual(playerHeader) &&
                memory.ReadUncached(local.Address, 32).AsSpan().SequenceEqual(local.Row), "角色槽位已变化。");
            return cached = player;
        }
        if (cached is { } previous && previous.Manager == manager && previous.Guid == guid && Valid(previous))
            return previous;
        cached = null;
        var table = manager + tableOffset;
        var header = memory.Read(table, 16);
        var count = BoundedCount(ReadUInt64LittleEndian(header), 524288);
        Require(count > 0, "场景对象表尚未初始化。");
        var rows = Pointer(header.AsSpan(8));
        var match = new ObjectRowLookup(memory, rows, count, tableOffset == ItemObjectTableOffset, token).Find(guid);
        if (match is not { } found)
        {
            Require(memory.Read(table, 16).AsSpan().SequenceEqual(header), "场景对象表在读取期间变化。");
            return null;
        }
        var unit = ResolveEntity(manager, guid, found.Row.Span);
        Require(Valid(unit) && memory.Read(table, 16).AsSpan().SequenceEqual(header) &&
            memory.Read(found.Address, 32).AsSpan().SequenceEqual(found.Row.Span),
            "锁定单位对象身份已变化。");
        cached = unit;
        return unit;
    }

    private UnitRef ResolveEntity(ulong manager, Guid guid, ReadOnlySpan<byte> row) =>
        ResolveEntity(manager, guid, Pointer(row[24..]));

    private UnitRef ResolveEntity(ulong manager, Guid guid, ulong entity)
    {
        var archetype = Pointer(memory.Read(entity + 8, 8));
        var descriptor = ReadInt32LittleEndian(memory.Read(archetype + 0x34, 4));
        var address = Component(entity, archetype, descriptor);
        var obj = Pointer(memory.Read(address, 8));
        return new(manager, guid, entity, archetype, address, obj);
    }

    private bool Valid(UnitRef unit)
    {
        var header = memory.Read(unit.Object + 8, 24);
        return (ReadUInt64LittleEndian(header) & ~1UL) == unit.Entity &&
            new Guid(header.AsSpan(8, 16)) == unit.Guid && memory.UInt64(unit.Slot) == unit.Object &&
            memory.UInt64(unit.Entity + 8) == unit.Archetype;
    }

    internal static float? RelativeBearing(ReadOnlySpan<byte> pose, Vector3 player, Vector3 target)
    {
        // Relative to Position+0x10. Only use ordinary, unattached transforms.
        if (pose.Length!=0x78 || (ReadUInt64LittleEndian(pose)&~1UL)!=0 || ReadUInt64LittleEndian(pose[8..])!=0 ||
            (ReadUInt32LittleEndian(pose[0x10..]) & 0x141)!=0) return null;
        static Vector3 Point(ReadOnlySpan<byte> p) =>
            new(ReadSingleLittleEndian(p),ReadSingleLittleEndian(p[4..]),ReadSingleLittleEndian(p[8..]));
        var local=Point(pose[0x28..]);
        var world=Point(pose[0x6c..]);
        var yaw=ReadSingleLittleEndian(pose[0x38..]);
        if (!(Vector3.DistanceSquared(local,world)<.0001f) || world!=target ||
            !float.IsFinite(yaw) || MathF.Abs(yaw)>MathF.Tau+.001f) return null;
        var delta=player-world;
        var length=MathF.Sqrt(delta.X*delta.X+delta.Y*delta.Y);
        if (!float.IsFinite(length) || length<.25f) return null;
        var dot=(delta.X*MathF.Cos(yaw)+delta.Y*MathF.Sin(yaw))/length;
        return MathF.Acos(Math.Clamp(dot,-1,1))*(180f/MathF.PI);
    }

    private Vector3 Position(UnitRef unit, bool uncached = false)
    {
        var descriptor = ReadInt32LittleEndian(memory.Read(unit.Archetype + 0x30, 4));
        var position = Component(unit.Entity, unit.Archetype, descriptor);
        var coordinates = uncached ? memory.ReadUncached(position + 0x7C, 12) : memory.Read(position + 0x7C, 12);
        Require((ReadUInt32LittleEndian(memory.Read(position + 0x20, 4)) & 0x40) == 0, "战斗坐标尚未更新。");
        var value = new Vector3(ReadSingleLittleEndian(coordinates), ReadSingleLittleEndian(coordinates.AsSpan(4)),
            ReadSingleLittleEndian(coordinates.AsSpan(8)));
        Require(float.IsFinite(value.LengthSquared()) && value.LengthSquared() < 1e12f, "战斗坐标无效。");
        return value;
    }

    private (long Current, long Maximum, bool Alive) Health(ulong obj, bool uncached = false)
    {
        var layout = memory.Layout.World;
        var data = Read(obj + layout.HealthOffset, 16);
        var hp = ReadInt64LittleEndian(data);
        var max = ReadInt64LittleEndian(data.AsSpan(8));
        Require(hp >= 0 && max > 0 && hp <= max, "战斗单位血量无效。");
        if (hp == 0) return (hp, max, false);
        var dead = ReadUInt32LittleEndian(Read(obj + layout.DeathFlagsOffset, 4));
        return (hp, max, (dead & layout.DeadMask) == 0);

        byte[] Read(ulong address, int length) =>
            uncached ? memory.ReadUncached(address, length) : memory.Read(address, length);
    }

    private float CombatReach(ulong obj)
    {
        var value = ReadSingleLittleEndian(memory.Read(obj + 0x1E74, 4));
        Require(float.IsFinite(value) && value is >= 0 and <= 100, "战斗碰撞半径无效。");
        return value;
    }

    private ulong Component(ulong entity, ulong archetype, int descriptor)
    {
        if (descriptor is >= 0 and < 0x100000) return entity + (uint)descriptor;
        Require(descriptor < -1, "战斗单位组件偏移无效。");
        var component = (uint)descriptor & 0x7FFFFFFF;
        var index = ReadUInt32LittleEndian(memory.Read(entity + 0x10, 4));
        Require(index < 0x100000 && component < 0x1000, "战斗单位间接组件索引无效。");
        var table = Pointer(memory.Read(archetype + 0x448, 8));
        var row = Pointer(memory.Read(table + index * 0x30UL + 0x18, 8));
        return row + component * 0x10UL;
    }

    private sealed record UnitRef(ulong Manager, Guid Guid, ulong Entity, ulong Archetype, ulong Slot, ulong Object);
}
