using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hardware.Dma;
using Vmmsharp;
using Wow.Core.Accounts;
using Wow.Core.Paths;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowMonsterFactionTable;
using NativeVmm = Vmmsharp.Vmm;

namespace Wow.Infrastructure.Vmm;

internal static class WowMonsterProbe
{
    internal const string Command = "--capture-nearby-monsters";

    public static int Run(string endpoint)
    {
        try
        {
            if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "vmm.dll")))
                throw new InvalidOperationException(WowRoutePositionProbe.MissingRuntime);
            using var vmm = new WowReadOnlyVmm(DmaReadEndpoint.Parse(endpoint).ToString());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var provider = new MonsterSnapshotProvider(new Capture(vmm).Observe);
            Console.WriteLine(JsonSerializer.Serialize(provider.ReadAsync(deadline.Token).GetAwaiter().GetResult()));
            return 0;
        }
        catch (OperationCanceledException) { return 2; }
        catch (Exception error) when (error is VmmException or ArgumentException or InvalidOperationException
            or DllNotFoundException or BadImageFormatException)
        {
            Console.Error.WriteLine(error switch
            {
                DllNotFoundException or BadImageFormatException => WowRoutePositionProbe.MissingRuntime,
                VmmException => "无法初始化 DMA 怪物读取，请检查设备联通。",
                _ => error.Message
            });
            return 1;
        }
    }

    internal sealed class Capture(NativeVmm vmm, bool hunting = false, bool freeHunt = false)
    {
        private const string Image = "Wow.exe";
        private const string InactiveMonsterMessage = "怪物实体尚未激活。";
        private static readonly UTF8Encoding Names = new(false, true);
        private static readonly WowOffsetSection World = WowClientOffsets.Current.FindSection("world")!;
        private static readonly WowOffsetSection Entities = WowClientOffsets.Current.FindSection("entities")!;
        private RouteProcess? _layoutProcess;
        private WowMonsterLayout? _layout;
        private WowUnitLevelLayout? _levels;
        private uint? _classOffset;
        private WowMonsterRankLayout? _rank;
        private WowPetCombatLayout? _petCombat;
        private MonsterSession? _factionScope;
        private readonly PlayerLocator _player = new();
        private WowMonsterFactionTemplates.SessionCache? _factionTemplates;
        private string? _lastIssue;

        public MonsterCapture Observe(CancellationToken token) => Observe(token, radar: false);

        internal MonsterCapture Observe(CancellationToken token, bool radar) => Prepare(token, radar, null)();

        internal sealed record SlotIndex(MonsterSession Session, ulong Pointer, IReadOnlyDictionary<Guid, int> Offsets)
        {
            internal ulong Locate(MonsterSession session, ulong pointer, int length, int stride, Guid id)
            {
                if (Session != session || Pointer != pointer || !Offsets.TryGetValue(id, out var offset) ||
                    offset < 0 || offset > length - stride || offset % stride != 0)
                    throw new InvalidDataException("候选怪物槽位已失效，等待附近快照更新。");
                return checked(pointer + (uint)offset);
            }
        }
        private volatile SlotIndex? _index;

        internal Func<MonsterCapture> Prepare(CancellationToken token, bool radar, ScanDevice? access,
            Guid candidate = default, Capture? survey = null)
        {
            var process = vmm.Process(Image);
            if (process is null || !process.IsValid) return () => new(null);
            var module = process.GetModuleBase(Image);
            if (module == 0) return () => new(null);
            var identity = new RouteProcess(process.PID, module);
            var memory = new MonsterMemory(access == null ? process.MemRead : access.Bounded(process.MemRead));
            return () => Traverse(token, radar, identity, module, memory, candidate, survey, () => access is null
                ? process.GetModuleBase(Image) : access.Read(() => process.GetModuleBase(Image)));
        }

        private MonsterCapture Traverse(CancellationToken token, bool radar, RouteProcess identity, ulong module,
            MonsterMemory memory, Guid candidate, Capture? survey, Func<ulong> currentModule)
        {
            MonsterSession? session = null;
            SkillGameSession? owner = null;
            string? issue = null;
            MonsterSlotReadIssue? slotReadIssue = null;
            try
            {
                if (_layoutProcess != identity)
                {
                    _layout = WowMonsterLayout.Resolve(module, (address, length) => memory.Read(address, length));
                    _classOffset = null;
                    _levels = null;
                    if (freeHunt)
                        _levels = WowUnitLevelLayout.Resolve((rva, length) => memory.Read(module + rva, length));
                    if (hunting)
                        _petCombat = WowPetCombatLayout.Resolve((rva, length) => memory.Read(module + rva, length));
                    _rank = null;
                    _layoutProcess = identity;
                    Console.Error.WriteLine($"怪物特征码校验通过 · 对象管理器 RVA 0x{_layout.ObjectManagerRva:X} · 类型表 RVA 0x{_layout.TypeTableRva:X}。");
                }
                if (radar)
                {
                    try { _levels ??= WowUnitLevelLayout.Resolve((rva, length) => memory.Read(module + rva, length)); }
                    catch (Exception error) when (IsReadIssue(error)) { }
                    try { _classOffset ??= WowPlayerManaLayout.Resolve((rva, length) => memory.Read(module + rva, length)).ClassOffset; }
                    catch (Exception error) when (IsReadIssue(error)) { }
                }
                if (hunting && _rank is null)
                {
                    try { _rank = WowMonsterRankLayout.Resolve((rva, length) => memory.Read(module + rva, length)); }
                    catch (Exception error) when (IsReadIssue(error)) { issue ??= error.Message; }
                }
                var layout = _layout!;
                var initial = ReadSession(memory, identity, layout, ref owner);
                session = initial;
                var actor = _player.ReadPlayerFaction(memory, initial);
                byte[] ReadFaction(ulong address, int length) => memory.Read(address, length, fresh: true);
                if (_factionScope != initial)
                {
                    _factionScope = initial;
                    _factionTemplates = new(module);
                }
                var factions = new WowMonsterFactionTable(module, ReadFaction, _factionTemplates!.Open(ReadFaction));
                var table = initial.Manager + Offset(Entities, "OrdinaryUnitTableOffset");
                var header = memory.Read(table, 16);
                var capacity = ReadUInt64LittleEndian(header.AsSpan((int)Offset(World, "ObjectTableCapacityOffset")));
                Require(capacity <= 524288, "怪物对象表容量超出范围。");
                var bytesPerSlot = (int)Offset(World, "ObjectTableSlotStride");
                var slotsPointer = ReadUInt64LittleEndian(header.AsSpan((int)Offset(World, "ObjectTableEntriesPointerOffset")));
                var length = checked((int)capacity * bytesPerSlot);
                if (length != 0) Pointer(slotsPointer);
                // A slot offset is only a hint. Re-read identity, unit, actor and slot before publishing.
                if (candidate != Guid.Empty)
                {
                    var indexHint = survey?._index ?? throw new InvalidDataException("尚无候选怪物槽位。");
                    slotsPointer = indexHint.Locate(initial, slotsPointer, length, bytesPerSlot, candidate);
                    length = bytesPerSlot;
                }
                var slots = MonsterObjectSlots.Read(length, bytesPerSlot, (offset, size) =>
                    memory.Read(slotsPointer + (uint)offset, size, fresh: candidate != Guid.Empty), token);
                // Coverage is independent of optional per-unit fields (rank, level, faction).
                var traversalVerified = slots.Complete;
                var revivalCoverage = hunting && slots.Complete;
                slotReadIssue = slots.ReadIssue("capture", slotsPointer);
                if (slotReadIssue is not null) issue ??= "怪物对象表部分槽位未读完整。";
                var inactiveFlags = new List<(Guid Id, ulong Address)>();
                var results = new Dictionary<Guid, (int Index, MonsterObservation Observation)>();
                var seen = new HashSet<Guid>();
                HashSet<Guid>? duplicates = null;
                for (var index = 0; index < length; index += bytesPerSlot)
                {
                    token.ThrowIfCancellationRequested();
                    var slot = slots.At(index);
                    if (slot.IsEmpty) continue;
                    var guidOffset = (int)Offset(World, "ObjectTableSlotGuidOffset");
                    var id = new Guid(slot.Slice(guidOffset, 16));
                    if (id == Guid.Empty || candidate != Guid.Empty && id != candidate) continue;
                    var high = ReadUInt64LittleEndian(slot[(guidOffset + 8)..]);
                    var kind = high >> (int)Offset(World, "GuidTypeShift");
                    if (kind != Offset(Entities, "OrdinaryUnitGuidType8") && kind != Offset(Entities, "OrdinaryUnitGuidType10"))
                        continue;
                    if (!seen.Add(id))
                    {
                        (duplicates ??= []).Add(id);
                        results.Remove(id);
                        traversalVerified = false;
                        revivalCoverage = false;
                        issue ??= "怪物对象表出现重复 GUID。";
                        continue;
                    }
                    ulong entity = 0;
                    try
                    {
                        entity = Pointer(ReadUInt64LittleEndian(slot[(int)Offset(World, "ObjectTableSlotEntityPointerOffset")..]));
                        var monster = ReadMonster(memory, module, entity, slot.Slice(guidOffset, 16), id, high, layout,
                            actor.Faction, factions, hunting, freeHunt || radar ? _levels : null, _petCombat, _rank, out var targetObserved, out var factionIssue);
                        revivalCoverage &= targetObserved && factionIssue is null;
                        issue ??= factionIssue;
                        if (freeHunt && _levels is not null && monster is { Level: null })
                            issue ??= "怪物等级数据未通过校验。";
                        if (!targetObserved) issue ??= "怪物当前目标未通过校验。";
                        if (hunting && monster is { Rank: null }) issue ??= "怪物分类未通过校验。";
                        results.Add(id, (index, new(id, monster, targetObserved, FactionObserved: factionIssue is null)));
                    }
                    catch (InvalidDataException error) when (entity != 0 && error.Message == InactiveMonsterMessage)
                    {
                        issue ??= error.Message;
                        inactiveFlags.Add((id, entity + Offset(Entities, "EntityInactiveOffset")));
                    }
                    catch (Exception error) when (IsReadIssue(error))
                    {
                        traversalVerified = false;
                        revivalCoverage = false;
                        issue ??= error.Message;
                    }
                }
                RadarPlayer[]? markers = null;
                HashSet<Guid>? unread = null;
                if (radar)
                {
                    unread = [];
                    try { markers = ReadRadarPlayers(memory, initial, actor, factions, unread, token); }
                    catch (Exception error) when (IsReadIssue(error)) { /* Player markers are optional. */ }
                }
                var confirmed = ReadSession(memory, identity, layout, ref owner);
                if (confirmed != initial || currentModule() != module)
                    return new(identity, confirmed, Invalidated: true);
                Require(memory.Read(table, 16, fresh: true).AsSpan().SequenceEqual(header), "怪物对象表在读取期间变化。");
                var confirmedSlots = MonsterObjectSlots.Read(length, bytesPerSlot, (offset, size) =>
                    memory.Read(slotsPointer + (uint)offset, size, fresh: true), token);
                slotReadIssue ??= confirmedSlots.ReadIssue("verify", slotsPointer);
                var stableRoster = slots.Complete && confirmedSlots.Complete && slots.Matches(confirmedSlots);
                if (!stableRoster)
                {
                    traversalVerified = false;
                    revivalCoverage = false;
                    issue ??= slotReadIssue is null ? "怪物部分槽位在读取期间变化。" : "怪物对象表部分槽位未读完整。";
                }
                // A bad detail read cannot invalidate absence from two matching full tables.
                if (stableRoster)
                    foreach (var (id, address) in inactiveFlags)
                    {
                        if (!ConfirmInactive(memory, address)) traversalVerified = false;
                        else if (duplicates?.Contains(id) != true) seen.Remove(id);
                    }
                revivalCoverage &= traversalVerified;
                var actorNow = WowMonsterPlayerFaction.Read(actor.Object, ReadFaction);
                Require(ReadPointer(memory, actor.Slot, aligned: false, fresh: true) == actor.Object &&
                    new Guid(memory.Read(actor.Object + Offset(World, "ObjectGuidOffset"), 16, fresh: true)) == initial.Actor &&
                    actorNow.Matches(actor.Faction), "角色阵营状态在读取期间变化。");
                factions.Confirm();
                var observed = results.Values.Where(result =>
                    slots.At(result.Index).SequenceEqual(confirmedSlots.At(result.Index)))
                    .Select(result => result.Observation).ToArray();
                if (candidate == Guid.Empty && hunting)
                    _index = new(initial, slotsPointer, observed.Where(row => row.Value != null)
                        .ToDictionary(row => row.Id, row => results[row.Id].Index));
                Report(issue);
                return new(identity, initial, observed, Complete: issue is null, Issue: issue, Owner: owner,
                    RevivalCoverageComplete: revivalCoverage, SlotReadIssue: slotReadIssue, TraversalVerified: traversalVerified,
                    RadarPlayers: markers, UnreadPlayers: unread?.ToArray(),
                    VerifiedRoster: stableRoster && candidate == Guid.Empty && issue != null ? seen : null);
            }
            catch (MonsterWorldUnavailableException) { return new(identity, Invalidated: true); }
            catch (Exception error) when (IsReadIssue(error))
            {
                Report(error.Message);
                return new(identity, session, Issue: error.Message, Owner: owner, SlotReadIssue: slotReadIssue);
            }
        }

        private sealed class MonsterWorldUnavailableException : Exception { }

        private static bool ConfirmInactive(MonsterMemory memory, ulong address)
        {
            try { return memory.Read(address, 1, fresh: true)[0] != 0; }
            catch (Exception error) when (IsReadIssue(error)) { return false; }
        }

        private static MonsterSession ReadSession(MonsterMemory memory, RouteProcess identity, WowMonsterLayout layout,
            ref SkillGameSession? owner)
        {
            var worldAddress = identity.ModuleBase + Offset(World, "WorldPointerRva");
            var worldValue = ReadUInt64LittleEndian(memory.Read(worldAddress, 8, fresh: true));
            if (worldValue == 0) throw new MonsterWorldUnavailableException();
            var world = Pointer(worldValue);
            var guidOffset = Offset(World, "LocalPlayerGuidOffset");
            var mapDelta = (int)(Offset(World, "MapIdOffset") - guidOffset);
            var player = memory.Read(world + guidOffset, mapDelta + sizeof(uint), fresh: true);
            var guid = new Guid(player.AsSpan(0, 16));
            if (guid == Guid.Empty) throw new MonsterWorldUnavailableException();
            Require(ReadUInt64LittleEndian(player.AsSpan(8)) >> (int)Offset(World, "GuidTypeShift") == Offset(World, "PlayerGuidType"),
                "正在等待当前角色进入游戏世界。");
            Require(ReadPointer(memory, worldAddress, fresh: true) == world, "怪物快照所属的游戏世界已变化。");
            var map = ReadUInt32LittleEndian(player.AsSpan(mapDelta));
            owner = new(identity.Pid, identity.ModuleBase, world, guid, map);
            var manager = ReadPointer(memory, identity.ModuleBase + layout.ObjectManagerRva, fresh: true);
            return new(identity, world, manager, guid, map);
        }

        private static NearbyMonster? ReadMonster(MonsterMemory memory, ulong module, ulong entity, ReadOnlySpan<byte> guid,
            Guid id, ulong guidHigh, WowMonsterLayout layout, WowMonsterPlayerFaction actor,
            WowMonsterFactionTable factions, bool hunting, WowUnitLevelLayout? levels, WowPetCombatLayout? petCombat,
            WowMonsterRankLayout? rankLayout,
            out bool targetObserved, out string? factionIssue)
        {
            targetObserved = true;
            factionIssue = null;
            Require(memory.Read(entity + Offset(Entities, "EntityInactiveOffset"), 1)[0] == 0, InactiveMonsterMessage);
            var archetype = ReadPointer(memory, entity + Offset(World, "TypeTablePointerOffset"));
            var descriptor = ReadInt32LittleEndian(memory.Read(archetype + Offset(World, "ObjectPointerSlotLayoutOffset"), 4));
            Require(descriptor != -1, "怪物对象组件尚未就绪。");
            var slotAddress = ObjectSlot(memory, entity, archetype, descriptor);
            // Some Unit allocations are four-byte aligned. Confirm identity through GUID and entity backlink.
            var obj = ReadPointer(memory, slotAddress, aligned: false);
            var templateOffset = Offset(Entities, "TemplateRecordPointerOffset");
            var backlinkOffset = (int)Offset(World, "ObjectEntityTaggedPointerOffset");
            var guidOffset = (int)Offset(World, "ObjectGuidOffset");
            var objData = memory.Read(obj, (int)templateOffset + sizeof(ulong));
            Require((ReadUInt64LittleEndian(objData.AsSpan(backlinkOffset)) & ~Offset(World, "ObjectEntityPointerTagMask")) == entity
                && objData.AsSpan(guidOffset, 16).SequenceEqual(guid), "怪物对象 GUID 或回指未通过校验。");

            const int objectTypeOffset = 0x24;
            const uint ordinaryUnitMask = 0x20;
            const uint playerMask = 0x40;
            var type = objData[objectTypeOffset];
            Require(type < 14, "怪物对象类型下标超出范围。");
            var mask = ReadUInt32LittleEndian(memory.Read(module + layout.TypeTableRva + (uint)type * sizeof(uint), sizeof(uint)));
            if ((mask & (ordinaryUnitMask | playerMask)) != ordinaryUnitMask) return Confirm(null);

            var health = memory.Read(obj + layout.HealthOffset, 2 * sizeof(long));
            var hp = ReadInt64LittleEndian(health);
            var maximum = ReadInt64LittleEndian(health.AsSpan(sizeof(long)));
            Require(hp >= 0 && maximum > 0 && hp <= maximum, "怪物血量没有通过范围校验。");
            var state = memory.Read(obj + FactionTemplateOffset, 4 * sizeof(uint));
            var flags3 = ReadUInt32LittleEndian(state.AsSpan((int)(layout.DeathFlagsOffset - FactionTemplateOffset)));
            if (hp == 0 || (flags3 & layout.DeadMask) != 0 ||
                HasAttackBlock(ReadUInt32LittleEndian(state.AsSpan(4)), flags3, objData[0x94])) return Confirm(null);

            if (ReadUInt64LittleEndian(memory.Read(obj + layout.NpcFlagsOffset, sizeof(ulong))) != 0 ||
                (memory.Read(obj + 0x1ABE, 1)[0] & 0x80) != 0)
                return Confirm(null);
            var ownership = WowMonsterOwnership.Read(obj, (address, size) => memory.Read(address, size));
            var npcSummon = ownership.IsNpcSummon;
            if (!ownership.IsWild)
            {
                Require(ownership == WowMonsterOwnership.Read(obj, (address, size) => memory.Read(address, size, fresh: true)),
                    "怪物归属在读取期间变化。");
                if (!npcSummon) return Confirm(null);
            }

            var aggressive = false;
            var factionId = ReadUInt32LittleEndian(state);
            try
            {
                if (npcSummon)
                {
                    if (!factions.AllowsNpcSummon(actor, factionId)) return Confirm(null);
                    aggressive = hunting;
                }
                else
                {
                    if (!factions.AllowsTarget(actor, factionId)) return Confirm(null);
                    aggressive = hunting && factions.IsHostileToPlayer(actor, factionId);
                }
            }
            catch (FactionTemplateUnavailableException error)
            {
                // Both preview and hunt providers merge faction eligibility per unit.
                factionIssue = error.Message;
            }

            var entry = ReadUInt32LittleEndian(objData.AsSpan((int)Offset(Entities, "UnitNpcEntryOffset")));
            var fromGuid = (guidHigh >> (int)Offset(Entities, "NpcEntryGuidShift")) & Offset(Entities, "NpcEntryGuidMask");
            var template = Pointer(ReadUInt64LittleEndian(objData.AsSpan((int)templateOffset)));
            Require(entry != 0 && entry == fromGuid &&
                entry == ReadUInt32LittleEndian(memory.Read(template + Offset(Entities, "TemplateNpcEntryOffset"), sizeof(uint))),
                "怪物模板编号与 GUID 不一致。");
            if (!hunting) return Confirm(new(id, entry, Name()));

            var positionDescriptor = ReadInt32LittleEndian(memory.Read(
                archetype + Offset(World, "PositionComponentLayoutOffset"), 4));
            Require(positionDescriptor != -1, "怪物坐标组件尚未就绪。");
            var position = ObjectSlot(memory, entity, archetype, positionDescriptor);
            var bytes = memory.Read(position, 0x88);
            Require((ReadUInt32LittleEndian(bytes.AsSpan(0x20)) & 0x40) == 0,
                "怪物坐标尚未完成更新。");
            var point = WowHuntLayout.ReadPoint(bytes.AsSpan(0x7C));
            var tapped = (objData[0x94] & 0x10) != 0;
            var target = Guid.Empty;
            try
            {
                if (petCombat is not null) target = petCombat.ReadTarget(obj, (address, length) => memory.Read(address, length));
            }
            catch (Exception error) when (IsReadIssue(error)) { targetObserved = false; }
            var level = levels?.Observe(obj, (address, length) => memory.Read(address, length));
            MonsterRank? rank = null;
            try { rank = rankLayout?.Read(obj, template, (address, length) => memory.Read(address, length, fresh: true)); }
            catch (Exception error) when (IsReadIssue(error)) { }
            return Confirm(new NearbyMonster(id, entry, Name(), point, tapped, level, aggressive, target) { Rank = rank, Health = hp, MaxHealth = maximum });

            string Name() => ReadName(memory,
                ReadPointer(memory, template + Offset(Entities, "TemplateBaseNamePointerOffset"), aligned: false));

            NearbyMonster? Confirm(NearbyMonster? value)
            {
                Require(ReadPointer(memory, slotAddress, aligned: false, fresh: true) == obj &&
                    new Guid(memory.Read(obj + (uint)guidOffset, 16, fresh: true)) == id,
                    "读取期间怪物对象已变化。");
                return value;
            }
        }

        internal static bool HasAttackBlock(uint unitFlags, uint flags3, byte dynamicFlags)
        {
            // UnitCanAttack checks these target flags for the local player. PvE also excludes player-controlled units.
            const uint blocked = 0x02110182;
            const uint playerControlled = 8;
            return (unitFlags & (blocked | playerControlled)) != 0 || (flags3 & 0x100) != 0 || (dynamicFlags & 3) == 1;
        }

        internal readonly record struct PlayerTable(WowMonsterPlayerFaction Faction, ulong Object, ulong Slot,
            byte[] Header, byte[]? Rows, ulong Address);

        private RadarPlayer[]? ReadRadarPlayers(MonsterMemory memory, MonsterSession session, PlayerTable players,
            WowMonsterFactionTable factions, HashSet<Guid> unread, CancellationToken token)
        {
            var points = new Dictionary<Guid, RadarPlayer>();
            var stride = (int)Offset(World, "ObjectTableSlotStride");
            var seen = new HashSet<Guid>();
            // Only radar needs other players. A short read here must not invalidate the local actor.
            var rows = players.Rows ?? memory.Read(players.Address, checked((int)ReadUInt64LittleEndian(players.Header) * stride));
            for (var i = 0; i < rows.Length; i += stride)
            {
                token.ThrowIfCancellationRequested();
                var row = rows.AsSpan(i, stride);
                var id = new Guid(row[..16]);
                if (id == session.Actor || id == Guid.Empty ||
                    ReadUInt64LittleEndian(row[8..]) >> (int)Offset(World, "GuidTypeShift") != Offset(World, "PlayerGuidType")) continue;
                if (!seen.Add(id)) { points.Remove(id); continue; }
                try
                {
                    var entity = Pointer(ReadUInt64LittleEndian(row[(int)Offset(World, "ObjectTableSlotEntityPointerOffset")..]));
                    if (memory.Read(entity + Offset(Entities, "EntityInactiveOffset"), 1)[0] != 0) continue;
                    var archetype = ReadPointer(memory, entity + Offset(World, "TypeTablePointerOffset"));
                    var descriptor = ReadInt32LittleEndian(memory.Read(archetype + Offset(World, "ObjectPointerSlotLayoutOffset"), 4));
                    if (descriptor == -1) continue;
                    var slot = ObjectSlot(memory, entity, archetype, descriptor);
                    var obj = ReadPointer(memory, slot, aligned: false);
                    var identity = memory.Read(obj + Offset(World, "ObjectEntityTaggedPointerOffset"), 24);
                    if ((ReadUInt64LittleEndian(identity) & ~Offset(World, "ObjectEntityPointerTagMask")) != entity ||
                        new Guid(identity.AsSpan(8)) != id) continue;
                    var template = ReadUInt32LittleEndian(memory.Read(obj + FactionTemplateOffset, 4));
                    if (factions.PlayersAreEnemies(players.Faction.TemplateId, template) is not { } enemy) continue;
                    byte? classId = null;
                    if (_classOffset is { } offset)
                    {
                        try
                        {
                            var value = memory.Read(obj + offset, 1)[0];
                            if (value is >= 1 and <= 13 && memory.Read(obj + offset, 1, fresh: true)[0] == value)
                                classId = value;
                        }
                        catch (Exception error) when (IsReadIssue(error)) { }
                    }
                    var layout = ReadInt32LittleEndian(memory.Read(archetype + Offset(World, "PositionComponentLayoutOffset"), 4));
                    if (layout == -1) continue;
                    var bytes = memory.Read(ObjectSlot(memory, entity, archetype, layout), 0x88);
                    if ((ReadUInt32LittleEndian(bytes.AsSpan(0x20)) & 0x40) != 0) continue;
                    var point = WowHuntLayout.ReadPoint(bytes.AsSpan(0x7C));
                    if (ReadPointer(memory, slot, aligned: false, fresh: true) == obj &&
                        new Guid(memory.Read(obj + Offset(World, "ObjectGuidOffset"), 16, fresh: true)) == id &&
                        ReadUInt32LittleEndian(memory.Read(obj + FactionTemplateOffset, 4, fresh: true)) == template &&
                        row.SequenceEqual(memory.Read(players.Address + (uint)i, stride, fresh: true)))
                        points[id] = new(id, point, enemy, classId);
                }
                catch (Exception error) when (IsReadIssue(error))
                {
                    unread.Add(id);
                }
            }
            return memory.Read(session.Manager + Offset(World, "PlayerTableOffset"), 16, fresh: true)
                .AsSpan().SequenceEqual(players.Header) ? points.Values.ToArray() : null;
        }

        internal sealed class PlayerLocator
        {
            private (MonsterSession Session, ulong Address, ulong Capacity, int Offset)? _hint;

            internal PlayerTable ReadPlayerFaction(MonsterMemory memory, MonsterSession session)
            {
                var previous = _hint;
                _hint = null;
                var table = session.Manager + Offset(World, "PlayerTableOffset");
                var header = memory.Read(table, 16, fresh: true);
                var capacity = ReadUInt64LittleEndian(header);
                Require(capacity is > 0 and <= 524288, "角色对象表容量超出范围。");
                var rowsAddress = Pointer(ReadUInt64LittleEndian(header.AsSpan(8)));
                var stride = (int)Offset(World, "ObjectTableSlotStride");
                // Only the row offset survives a capture. Resolve the entity and faction again every time.
                if (previous is { } hint && hint.Session == session && hint.Address == rowsAddress && hint.Capacity == capacity)
                {
                    var row = memory.Read(rowsAddress + (uint)hint.Offset, stride, fresh: true);
                    if (new Guid(row.AsSpan(0, 16)) == session.Actor)
                    {
                        var current = ResolvePlayer(memory, session, table, header, rowsAddress, hint.Offset, row, null);
                        _hint = hint;
                        return current;
                    }
                }
                var rows = memory.Read(rowsAddress, checked((int)capacity * stride), fresh: true);
                var match = -1;
                for (var offset = 0; offset < rows.Length; offset += stride)
                {
                    if (new Guid(rows.AsSpan(offset, 16)) != session.Actor) continue;
                    Require(match == -1, "角色对象表出现重复 GUID。");
                    match = offset;
                }
                Require(match >= 0, "角色对象表尚未包含当前角色。");
                var actor = ResolvePlayer(memory, session, table, header, rowsAddress, match, rows.AsSpan(match, stride), rows);
                _hint = (session, rowsAddress, capacity, match);
                return actor;
            }
        }

        private static PlayerTable ResolvePlayer(MonsterMemory memory, MonsterSession session, ulong table,
            byte[] header, ulong rowsAddress, int match, ReadOnlySpan<byte> row, byte[]? rows)
        {
            var entity = Pointer(ReadUInt64LittleEndian(row[(int)Offset(World, "ObjectTableSlotEntityPointerOffset")..]));
            var archetype = ReadPointer(memory, entity + Offset(World, "TypeTablePointerOffset"));
            var descriptor = ReadInt32LittleEndian(memory.Read(archetype + Offset(World, "ObjectPointerSlotLayoutOffset"), 4));
            Require(descriptor != -1, "角色对象组件尚未初始化。");
            var slot = ObjectSlot(memory, entity, archetype, descriptor);
            var obj = ReadPointer(memory, slot, aligned: false);
            var faction = WowMonsterPlayerFaction.Read(obj, (address, size) => memory.Read(address, size));
            var identity = memory.Read(obj + Offset(World, "ObjectEntityTaggedPointerOffset"), 24, fresh: true);
            Require((ReadUInt64LittleEndian(identity) & ~Offset(World, "ObjectEntityPointerTagMask")) == entity &&
                new Guid(identity.AsSpan(8, 16)) == session.Actor &&
                memory.Read(table, 16, fresh: true).AsSpan().SequenceEqual(header) &&
                memory.Read(rowsAddress + (uint)match, row.Length, fresh: true).AsSpan().SequenceEqual(row), "角色对象身份已变化。");
            return new(faction, obj, slot, header, rows, rowsAddress);
        }

        private static ulong ObjectSlot(MonsterMemory memory, ulong entity, ulong archetype, int descriptor)
        {
            if (descriptor >= 0)
            {
                Require(descriptor < 0x100000, "怪物对象组件偏移超出范围。");
                return entity + (uint)descriptor;
            }
            const uint entityIndexOffset = 0x10;
            const uint indirectTableOffset = 0x448;
            var index = ReadUInt32LittleEndian(memory.Read(entity + entityIndexOffset, sizeof(uint)));
            var component = (uint)descriptor & 0x7FFFFFFF;
            Require(index < 0x100000 && component < 0x1000, "怪物间接组件索引超出范围。");
            var table = ReadPointer(memory, archetype + indirectTableOffset);
            var row = ReadPointer(memory, table + (ulong)index * 0x30 + 0x18);
            return row + (ulong)component * 0x10;
        }

        private static string ReadName(MonsterMemory memory, ulong pointer)
        {
            const int maxLength = 128;
            var firstLength = (int)Math.Min(maxLength, 0x1000 - (pointer & 0xFFF));
            var bytes = memory.Read(pointer, firstLength);
            if (Array.IndexOf(bytes, (byte)0) < 0 && firstLength < maxLength)
                bytes = [.. bytes, .. memory.Read(pointer + (uint)firstLength, maxLength - firstLength)];
            var end = Array.IndexOf(bytes, (byte)0);
            Require(end > 0, "怪物名称为空或超过读取长度。");
            var name = Names.GetString(bytes, 0, end).Trim();
            Require(name.Length != 0 && !name.Any(char.IsControl), "怪物名称没有通过校验。");
            return name;
        }

        private void Report(string? issue)
        {
            if (issue is not null && issue != _lastIssue) Console.Error.WriteLine(issue);
            _lastIssue = issue;
        }

        private static bool IsReadIssue(Exception error) => error is IOException or InvalidDataException or VmmException
            or DecoderFallbackException;

        private static ulong Offset(WowOffsetSection section, string name) => section.RequireObserved(name).Value;

        private static ulong ReadPointer(MonsterMemory memory, ulong address, bool aligned = true, bool fresh = false) =>
            Pointer(ReadUInt64LittleEndian(memory.Read(address, sizeof(ulong), fresh)), aligned);

        private static ulong Pointer(ulong address, bool aligned = true) =>
            address is >= 0x10000 and < 0x800000000000 && (!aligned || (address & 7) == 0)
                ? address : throw new InvalidDataException("怪物指针链包含无效地址。");

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidDataException(message);
        }
    }

    internal sealed class MonsterMemory(Func<ulong, uint, uint, byte[]?> read)
    {
        internal byte[] Read(ulong address, int size, bool fresh = false, [CallerMemberName] string operation = "")
        {
            var data = read(address, (uint)size, fresh ? NativeVmm.FLAG_NOCACHE : 0);
            if (data?.Length == size) return data;
            var count = data?.Length ?? 0;
            throw new WowDmaShortReadException($"DMA 怪物读取不完整（{operation}，{count}/{size} 字节）。",
                address, size, fresh ? count : null, fresh ? null : count, operation);
        }
    }
}
