using System.Collections.Immutable;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record ItemDurability(Guid Id, uint Current, uint Maximum);
internal readonly record struct UnreadBagItem(Guid Id, uint? EntryId, int Bag, string? BagName, int Slot, IOException Error);
internal sealed record RepairInventory(ItemDurability[] Items)
{
    private const uint RepairThresholdPercent = 15;

    // Only equipped items with durability are observed here. Ignore durability
    // values so damage and repairs do not look like a gear change.
    internal string? Signature
    {
        get
        {
            if (Items.Length is 0 or > 32) return null;
            Span<byte> ids = stackalloc byte[16 * Items.Length];
            for (int i = 0; i < Items.Length; ++i)
                if (Items[i].Id == Guid.Empty || !Items[i].Id.TryWriteBytes(ids[(i * 16)..])) return null;
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ids))[..16];
        }
    }

    internal IEnumerable<ItemDurability> Damaged => Items.Where(item => item.Current < item.Maximum);
    internal bool BelowRepairThreshold => Items.Any(item => (ulong)item.Current * 100 < (ulong)item.Maximum * RepairThresholdPercent);
    internal bool HasBrokenItem => Items.Any(item => item is { Current: 0, Maximum: > 0 });
}

internal sealed partial class WowSkillUnits
{
    private const uint ItemObjectTableOffset = 0x1A0;
    private const int ItemObjectRowSize = 32;
    private QuiverContainers? _quiverContainers;
    private UnitRef? _rangedItem;
    private EquippedRangedWeapon? _rangedKind;
    private sealed record QuiverContainers(SkillGameSession Session, ulong Manager, byte[] EquippedBags, bool ForGun, int Mask);

    private MonsterObjectSlots ReadItemObjectSlots(ulong address, int count, CancellationToken token) =>
        MonsterObjectSlots.Read(count * ItemObjectRowSize, ItemObjectRowSize,
            (offset, size) => memory.Read(address + (uint)offset, size), token, address);

    private static void CheckMissingItemRow(MonsterObjectSlots entries, ulong address)
    {
        if (entries.ReadIssue("item_object_table_rows", address) is { } issue)
            throw new MonsterSlotReadException("物品对象表读取不完整，未能定位所需物品。", issue);
    }

    internal MerchantWallet ReadWallet(SkillGameSession session, uint offset, Func<ulong, int, byte[]> readCurrent,
        CancellationToken token)
    {
        var managerAddress = session.Module + memory.Layout.World.ObjectManagerRva;
        var manager = Pointer(readCurrent(managerAddress, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var copper = ReadUInt64LittleEndian(readCurrent(player.Object + offset, 8));
        var identity = readCurrent(player.Object + 8, 24);
        Require(new Guid(identity.AsSpan(8)) == session.Player && (ReadUInt64LittleEndian(identity) & ~1UL) == player.Entity &&
            Pointer(readCurrent(managerAddress, 8)) == manager, "读取铜币时角色对象已变化。");
        return new(session, copper);
    }

    internal (BagInventory Inventory, QuiverArrowStock Arrows, ImmutableHashSet<Guid> UnobservedDetails,
        ImmutableHashSet<Guid> UnobservedPrices) ReadInventory(
        SkillGameSession session, WowInventoryLayout layout, bool arrowsOnly, CancellationToken token,
        List<UnreadBagItem>? unread = null)
    {
        var result = ReadCarriedItems(session, layout, arrowsOnly ? InventoryRead.Quiver : InventoryRead.Bags, token,
            unread: unread);
        return (result.Inventory, result.Arrows, result.UnobservedDetails, result.UnobservedPrices);
    }

    internal RepairInventory ReadRepairInventory(SkillGameSession session, WowInventoryLayout layout, CancellationToken token) =>
        ReadCarriedItems(session, layout, InventoryRead.Durability, token).Durability;

    internal RepairInventory ReadRepairResult(SkillGameSession session, WowInventoryLayout layout, IReadOnlySet<Guid> damaged,
        CancellationToken token) => ReadCarriedItems(session, layout, InventoryRead.Durability, token, damaged: damaged).Durability;

    internal CarriedItemState ReadCarriedItemState(SkillGameSession session, WowInventoryLayout layout, Guid item,
        CancellationToken token)
    {
        var result = ReadCarriedItems(session, layout, InventoryRead.Bags, token, transactionItem: item);
        return new(session, item, result.Inventory.Items.SingleOrDefault());
    }

    internal EquipmentInventory ReadEquipmentInventory(SkillGameSession session, WowInventoryLayout layout,
        CancellationToken token)
    {
        var items = ReadCarriedItems(session, layout, InventoryRead.Equipment, token);
        return new(session, null, true, items.Candidates, items.Equipped);
    }

    internal InventoryAccess ReadInventoryAccess(SkillGameSession session, WowHuntLayout hunt,
        WowUnitLevelLayout? levels, WowPetCombatLayout combat, CancellationToken token)
    {
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var classId = levels is null ? (byte)0 : memory.Read(player.Object + ManaLayout.ClassOffset, 1)[0];
        var level = levels?.Observe(player.Object, memory.Read);
        var life = Life(player, hunt);
        var inCombat = life == HuntLife.Alive &&
            ((ReadUInt32LittleEndian(memory.Read(player.Object + combat.CombatFlagsOffset, 4)) & combat.InCombatMask) != 0 ||
                ReadLocalPets(session, manager, combat, token, out _).Any(pet => pet.InCombat));
        var casting = ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.CastSpellOffset, 4)) != 0 ||
            ReadUInt32LittleEndian(memory.Read(player.Object + memory.Layout.ChannelSpellOffset, 4)) != 0;
        var target = new Guid(memory.Relative(memory.Layout.SelectedTarget, 16));
        Require(Valid(player) && Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "Inventory access player changed during capture.");
        return new(session, classId, level, life, inCombat, casting, target);
    }

    internal BagExpansionInventory ReadBagExpansionContents(SkillGameSession session, WowInventoryLayout layout,
        CancellationToken token) => ReadCarriedItems(session, layout, InventoryRead.BagExpansion, token).Expansion!;

    internal EquippedRangedWeapon ReadRangedWeapon(SkillGameSession session, WowInventoryLayout layout, CancellationToken token)
    {
        const int slot = (int)HunterGearSlot.Ranged - 1;
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var player = Resolve(ref _player, manager, 0x60, session.Player, token);
        var header = memory.Read(player.Object + 0x9460, 16);
        Require(ReadInt32LittleEndian(header) > slot, "远程装备槽超出范围。");
        var address = Pointer(header.AsSpan(8)) + slot * 16;
        var id = new Guid(memory.Read(address, 16));
        EquippedRangedWeapon weapon = new(session, 0, 0, 0);
        if (id != Guid.Empty)
        {
            var item = Resolve(ref _rangedItem, manager, ItemObjectTableOffset, id, token);
            var type = memory.Read(item.Object + 0x24, 1)[0];
            Require(type < 14 && (ReadUInt32LittleEndian(memory.Relative(memory.Layout.World.TypeTableRva + type * 4U, 4)) & 2) != 0,
                "远程装备对象类型不匹配。");
            var entry = ReadUInt32LittleEndian(memory.Read(item.Object + 0x90, 4));
            Require(entry != 0, "远程装备编号无效。");
            // Item class is fixed per entry. Always recheck the equipped instance, even when its kind is known.
            if (_rangedKind is { } known && known.Session == session && known.EntryId == entry)
                weapon = known;
            else
            {
                var catalog = new WowInventoryCatalog(memory, layout);
                var kind = catalog.Kind(entry);
                catalog.Validate();
                weapon = new(session, entry, kind.Class, kind.Subclass);
            }
            Require(Valid(item) && ReadUInt32LittleEndian(memory.Read(item.Object + 0x90, 4)) == entry, "远程装备实例已变化。");
        }
        Require(new Guid(memory.ReadUncached(address, 16)) == id &&
            memory.ReadUncached(player.Object + 0x9460, 16).AsSpan().SequenceEqual(header) &&
            Valid(player) && Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager, "远程装备槽已变化。");
        _rangedKind = weapon;
        return weapon;
    }

    internal CarriedArrowStock ReadCarriedArrows(SkillGameSession session, WowInventoryLayout layout, CancellationToken token)
    {
        var result = ReadCarriedItems(session, layout, InventoryRead.CarriedArrows, token);
        return new(session, result.Arrows, result.BackpackArrows);
    }

    internal HuntMaintenanceSupplies ReadMaintenanceSupplies(SkillGameSession session, WowInventoryLayout layout, CancellationToken token)
    {
        var result = ReadCarriedItems(session, layout, InventoryRead.Supplies, token);
        return new(session, result.BagSlots, result.FreeBagSlots, result.Arrows,
            result.Durability.BelowRepairThreshold, result.Durability.HasBrokenItem)
            { EquipmentSignature = result.Durability.Signature };
    }

    internal MaintenanceSupplyFields ReadMaintenanceCheck(SkillGameSession session, WowInventoryLayout layout, CancellationToken token)
    {
        var result = ReadCarriedItems(session, layout, InventoryRead.MaintenanceCheck, token);
        return new(session, new(result.BagSlots, result.FreeBagSlots), null,
            result.Durability.BelowRepairThreshold, result.Durability.HasBrokenItem, result.Durability.Signature);
    }

    internal BagInventory ReadAuctionInventory(SkillGameSession session, WowInventoryLayout layout, CancellationToken token) =>
        ReadCarriedItems(session, layout, InventoryRead.Listing, token).Inventory;

    internal RepairInventory ReadEquippedDurability(SkillGameSession session, WowInventoryLayout layout, CancellationToken token) =>
        ReadCarriedItems(session, layout, InventoryRead.EquippedDurability, token).Durability;

    internal MaintenanceBagSpace ReadMaintenanceBagSpace(SkillGameSession session, WowInventoryLayout layout, CancellationToken token)
    {
        var result = ReadCarriedItems(session, layout, InventoryRead.BagSpace, token);
        return new(result.BagSlots, result.FreeBagSlots);
    }

    private WowInventoryLayout? _lootInventoryLayout;

    internal bool CarriesEntry(SkillGameSession session, uint entry, CancellationToken token)
    {
        var layout = _lootInventoryLayout ??= WowInventoryLayout.Resolve(memory.Relative, lootCountOnly: true);
        return ReadCarriedItems(session, layout, InventoryRead.LootCount, token, lootEntry: entry).Inventory.Items.Length > 0;
    }

    private LootPossessionLimit? ReadLootLimit(SkillGameSession session, uint entry, CancellationToken token)
    {
        var layout = _lootInventoryLayout ??= WowInventoryLayout.Resolve(memory.Relative, lootCountOnly: true);
        var catalog = new WowInventoryCatalog(memory, layout);
        var maximum = catalog.PossessionLimit(entry);
        if (maximum <= 0) return null;
        var bags = ReadCarriedItems(session, layout, InventoryRead.LootCount, token, lootEntry: entry);
        Require(catalog.PossessionLimit(entry) == maximum, "物品持有上限在读取期间变化。");
        catalog.Validate();
        return new(entry, bags.Inventory.Items.Sum(item => (long)item.Quantity), maximum);
    }

    private enum InventoryRead { Bags, Listing, Quiver, CarriedArrows, Durability, EquippedDurability, Supplies, MaintenanceCheck, BagSpace, Equipment, BagExpansion, LootCount }

    private (BagInventory Inventory, QuiverArrowStock Arrows, ImmutableHashSet<Guid> UnobservedDetails,
        ImmutableHashSet<Guid> UnobservedPrices, RepairInventory Durability,
        int BagSlots, int FreeBagSlots, long BackpackArrows, BagGear[] Candidates, EquippedGear[] Equipped, BagExpansionInventory? Expansion)
        ReadCarriedItems(SkillGameSession session, WowInventoryLayout layout, InventoryRead kindOfRead, CancellationToken token,
            Guid transactionItem = default, IReadOnlySet<Guid>? damaged = null, uint lootEntry = 0,
            List<UnreadBagItem>? unread = null)
    {
        const int carriedBagSlots = 5;
        const int ordinaryBagEquipmentSlots = 4;
        const int guidSize = 16;
        const int backpackFirstSlot = 0x23;
        var manager = Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8));
        var checkedReads = new List<(ulong Address, byte[] Data, string? Operation)>();
        var equippedOnly = kindOfRead == InventoryRead.EquippedDurability;
        var arrowsOnly = kindOfRead == InventoryRead.Quiver;
        var ammunition = kindOfRead is InventoryRead.Quiver or InventoryRead.CarriedArrows or InventoryRead.Supplies;
        var weapon = ammunition ? ReadRangedWeapon(session, layout, token) : null;
        var forGun = weapon?.IsGun == true;
        var itemOnly = transactionItem != Guid.Empty;
        var transactionRead = itemOnly || damaged is not null;
        var lootCount = kindOfRead == InventoryRead.LootCount;
        var readCurrent = arrowsOnly || transactionRead || lootCount;
        var equipped = equippedOnly ? [] : Capture(session.Module + layout.EquippedBags, carriedBagSlots * guidSize, "equipped_bag_guids");
        HashSet<Guid>? neededRows = null;
        if (transactionRead)
        {
            neededRows = damaged is null ? [transactionItem] : new(damaged);
            for (var offset = 0; offset < equipped.Length; offset += guidSize)
            {
                var id = new Guid(equipped.AsSpan(offset, guidSize));
                if (id != Guid.Empty) neededRows.Add(id);
            }
        }
        // Reuse the classification of unchanged containers while reading the quiver contents every time.
        var knownQuivers = arrowsOnly && _quiverContainers is { } known && known.Session == session && known.Manager == manager && known.ForGun == forGun &&
            equipped.AsSpan().SequenceEqual(known.EquippedBags) ? known.Mask : (int?)null;
        var quiverMask = 0;
        var rows = new Dictionary<Guid, int>();
        var resolved = new List<UnitRef>();
        var listed = new HashSet<Guid>();
        var itemTable = Capture(manager + ItemObjectTableOffset, 16, "item_object_table_header");
        var count = BoundedCount(ReadUInt64LittleEndian(itemTable), 524288);
        var address = count == 0 ? 0 : Pointer(itemTable.AsSpan(8));
        // Bag and equipment slots supply the required GUIDs. This table only locates their objects.
        var entries = ReadItemObjectSlots(address, count, token);
        for (var i = 0; i < count * ItemObjectRowSize; i += ItemObjectRowSize)
        {
            if ((i & 0xFFF) == 0) token.ThrowIfCancellationRequested();
            var entry = entries.At(i);
            if (entry.IsEmpty || ReadUInt64LittleEndian(entry[8..]) >> 58 != 3) continue;
            var id = new Guid(entry[..guidSize]);
            if (neededRows is null || neededRows.Contains(id)) Require(rows.TryAdd(id, i), "物品对象表出现重复 GUID。");
        }

        var catalog = new WowInventoryCatalog(memory, layout);
        List<BagItem> items = [];
        List<ItemDurability> durability = [];
        List<BagGear> candidates = [];
        List<EquippedGear> worn = [];
        var equipment = kindOfRead == InventoryRead.Equipment;
        var expansion = kindOfRead == InventoryRead.BagExpansion;
        var bagCandidates = expansion ? new List<BagExpansionCandidate>() : null;
        List<BagExpansionCandidate>? openable = expansion ? [] : null;
        var equippedOrdinary = expansion ? Enumerable.Range(0, ordinaryBagEquipmentSlots)
            .Select(index => new Guid(equipped.AsSpan(index * guidSize, guidSize))).ToArray() : [];
        var arrowStacks = ImmutableArray.CreateBuilder<QuiverArrowStack>();
        var unobservedDetails = ImmutableHashSet.CreateBuilder<Guid>();
        var unobservedPrices = ImmutableHashSet.CreateBuilder<Guid>();
        long arrows = 0;
        long backpackArrows = 0;
        var quiverSlots = 0;
        var quiverFreeSlots = 0;
        var bagSlots = 0;
        var freeBagSlots = 0;
        var allArrows = kindOfRead == InventoryRead.CarriedArrows;
        var maintenance = kindOfRead is InventoryRead.Supplies or InventoryRead.MaintenanceCheck;
        var countBagSpace = maintenance || kindOfRead == InventoryRead.BagSpace;
        var repair = kindOfRead == InventoryRead.Durability;
        if (!arrowsOnly)
        {
            var player = Resolve(ref _player, manager, 0x60, session.Player, token);
            resolved.Add(player);
            var mainSlots = Capture(player.Object + 0x9460, 16, "player_slot_header");
            var totalSlots = ReadInt32LittleEndian(mainSlots);
            var slots = Pointer(mainSlots.AsSpan(8));
            if (equipment || repair || equippedOnly || itemOnly || maintenance)
            {
                const int equipmentSlots = 19;
                Require(totalSlots >= equipmentSlots, "装备槽位超出有效范围。");
                ReadSlots(slots, equipmentSlots, bag: 0, null, readDurability: !equipment && !itemOnly, readWorn: equipment,
                    canList: false);
            }
            if (!equippedOnly && !TransactionItemsLocated())
            {
                var capacity = Capture(player.Object + 0x7D04, 1, "backpack_capacity")[0];
                Require(capacity is > 0 and <= 128 && totalSlots >= backpackFirstSlot + capacity, "行囊槽位超出有效范围。");
                ReadSlots(slots + backpackFirstSlot * guidSize, capacity, bag: 0, null, readDurability: repair);
            }
        }

        for (var bag = 0; bag < equipped.Length / guidSize; bag++)
        {
            if (TransactionItemsLocated()) break;
            if (knownQuivers is { } mask && (mask & (1 << bag)) == 0) continue;
            var id = new Guid(equipped.AsSpan(bag * guidSize, guidSize));
            if (id == Guid.Empty) continue;
            var container = ReadObject(id, 0x04, bag + 1);
            if (itemOnly && id == transactionItem)
            {
                Require(listed.Add(id), "多个背包格引用了同一物品实例。");
                items.Add(new(id, ReadEntry(container, "item_entry"), null, -1, null, bag + 1, 1));
                break;
            }
            var skipKind = repair || itemOnly || lootCount;
            var entryId = skipKind ? 0 : ReadEntry(container, "container_item_id");
            var kind = skipKind ? default : catalog.Kind(entryId);
            var arrowBag = ammunition && kind == (11u, forGun ? 3u : 2u);
            if (arrowBag) quiverMask |= 1 << bag;
            if (!skipKind && !arrowBag && (arrowsOnly || kind != (1u, 0u))) continue;
            var slots = Capture(container.Object + 0xAC0, 16, transactionRead ? "container_slot_header" : "quiver_slot_header");
            var capacity = ReadInt32LittleEndian(slots);
            Require(capacity is > 0 and <= 128, "随身背包槽位数量无效。");
            ReadSlots(Pointer(slots.AsSpan(8)), capacity, bag + 1, !itemOnly && kindOfRead == InventoryRead.Bags ? catalog.Name(entryId) : null,
                arrowBag, readDurability: repair);
        }

        foreach (var (location, original, operation) in checkedReads)
        {
            token.ThrowIfCancellationRequested();
            Require(Read(location, original.Length, operation, current: true, verifying: true).AsSpan().SequenceEqual(original), "背包槽位或物品数量在读取期间变化。");
        }
        Require(resolved.All(Valid) && Pointer(memory.Relative(memory.Layout.World.ObjectManagerRva, 8)) == manager,
            "背包对象在读取期间变化。");
        catalog.Validate();
        if (weapon is not null)
            Require(ReadRangedWeapon(session, layout, token) == weapon, "读取弹药期间远程装备已变化。");
        if (arrowsOnly && knownQuivers != quiverMask)
            _quiverContainers = new(session, manager, equipped, forGun, quiverMask);
        return (new(items.ToArray()), new(arrows, quiverSlots, quiverFreeSlots) { ForGun = forGun, Stacks = arrowStacks.ToImmutable() },
            unobservedDetails.ToImmutable(), unobservedPrices.ToImmutable(), new(durability.ToArray()), bagSlots, freeBagSlots, backpackArrows,
            candidates.ToArray(), worn.ToArray(), bagCandidates is null ? null :
                new(session, true, bagSlots, equippedOrdinary, bagCandidates.ToArray())
                { OpenableItems = openable!.ToArray(), CarriedIds = listed });

        bool TransactionItemsLocated() => itemOnly && items.Count != 0 || damaged is not null && listed.Count == damaged.Count;

        byte[] Capture(ulong location, int size, string? operation = null)
        {
            token.ThrowIfCancellationRequested();
            var data = Read(location, size, operation, current: true);
            checkedReads.Add((location, data, readCurrent ? operation : null));
            return data;
        }

        byte[] Read(ulong location, int size, string? operation, bool current = false, bool verifying = false)
        {
            try { return readCurrent && current ? memory.ReadUncached(location, size) : memory.Read(location, size); }
            catch (WowDmaShortReadException error) when (readCurrent && operation is not null)
            {
                throw new WowDmaShortReadException(error.Message, error.Address, error.RequestedBytes,
                    error.FreshBytes, error.CachedBytes, verifying ? $"verify_{operation}" : operation, error.ProcessId);
            }
        }

        UnitRef ReadObject(Guid id, uint mask, int bagNumber)
        {
            if (!rows.TryGetValue(id, out var offset))
            {
                CheckMissingItemRow(entries, address);
                throw new InvalidDataException("背包槽内的对象还未发布到物品表。");
            }
            var raw = entries.At(offset);
            Require(Capture(address + (uint)offset, ItemObjectRowSize, mask == 0x04 ? "container_object_row" : "quiver_object_row").AsSpan().SequenceEqual(raw), "背包物品表条目已变化。");
            var item = ResolveEntity(manager, id, raw);
            var type = Read(item.Object + 0x24, 1, mask == 0x04 ? "container_object_type" : arrowsOnly ? "arrow_object_type" : "item_object_type")[0];
            var flags = type < 14 ? ReadUInt32LittleEndian(memory.Relative(memory.Layout.World.TypeTableRva + type * 4U, 4)) : 0;
            if ((flags & mask) == 0)
                throw new InvalidDataException($"背包物品对象类型不匹配。bag={bagNumber} type={type} flags=0x{flags:X} expected=0x{mask:X}");
            resolved.Add(item);
            return item;
        }

        uint ReadEntry(UnitRef item, string operation)
        {
            var entry = ReadUInt32LittleEndian(Capture(item.Object + 0x90, 4, operation));
            Require(entry != 0, "背包物品编号无效。");
            return entry;
        }

        void ReadSlots(ulong location, int capacity, int bag, string? bagName, bool arrowBag = false,
            bool readDurability = false, bool readWorn = false, bool canList = true)
        {
            var ordinarySpace = countBagSpace && !arrowBag && !readDurability;
            if (arrowBag) quiverSlots += capacity;
            else if (ordinarySpace || expansion) bagSlots += capacity;
            var slots = Capture(location, capacity * guidSize, transactionRead ? "carried_slot_guids" : "quiver_slot_guids");
            for (var i = 0; i < capacity; i++)
            {
                var id = new Guid(slots.AsSpan(i * guidSize, guidSize));
                if (id == Guid.Empty)
                {
                    if (arrowBag) quiverFreeSlots++;
                    else if (ordinarySpace) freeBagSlots++;
                    continue;
                }
                if (itemOnly && id != transactionItem || damaged is not null && !damaged.Contains(id)) continue;
                Require(listed.Add(id), "多个背包格引用了同一物品实例。");
                var gearSlot = (HunterGearSlot)(i + 1);
                if (readWorn && !Enum.IsDefined(gearSlot)) continue;
                if (ordinarySpace) continue;
                if (kindOfRead == InventoryRead.Bags && !itemOnly)
                {
                    ReadBagItem(id, bag, bagName, i + 1);
                    continue;
                }
                var item = ReadObject(id, 0x02, bag);
                if (readDurability)
                {
                    var values = Capture(item.Object + layout.DurabilityOffset, 8, "submitted_item_durability");
                    var current = ReadUInt32LittleEndian(values);
                    var maximum = ReadUInt32LittleEndian(values.AsSpan(4));
                    Require(current <= maximum, "物品当前耐久超过最大耐久。");
                    if (maximum != 0) durability.Add(new(id, current, maximum));
                    continue;
                }
                var entry = ReadEntry(item, itemOnly ? "item_entry" : "quiver_item_id");
                if (lootCount && entry != lootEntry) continue;
                if (itemOnly || lootCount)
                {
                    var currentQuantity = ReadUInt32LittleEndian(Capture(item.Object + 0x190, 4, "submitted_item_quantity"));
                    Require(currentQuantity > 0, "背包物品堆叠数量无效。");
                    items.Add(new(id, entry, null, canList ? bag : -1, null, i + 1, currentQuantity));
                    continue;
                }
                if (bagCandidates is not null)
                {
                    if (catalog.Kind(entry) == (1u, 0u) && catalog.Name(entry) is { } name)
                        bagCandidates.Add(new(id, entry, name, bag, i + 1));
                    else if (catalog.HasLootFlag(entry) && catalog.Name(entry) is { } title)
                        openable!.Add(new(id, entry, title, bag, i + 1));
                    continue;
                }
                if (readWorn)
                {
                    worn.Add(new(id, catalog.Name(entry), gearSlot));
                    continue;
                }
                if (equipment)
                {
                    var (itemClass, subclass) = catalog.Kind(entry);
                    if (AutoEquipRules.GetKind(itemClass, subclass) is not { } gearKind) continue;
                    var (quality, _, _) = catalog.Details(entry, item.Object, (location, size) => Capture(location, size), out var failed);
                    Require(!failed, "背包装备品质读取不完整。");
                    if (quality is { } confirmed && catalog.Name(entry) is { } equipmentName)
                        candidates.Add(new(id, equipmentName, bag, i + 1, confirmed, gearKind));
                    continue;
                }
                if ((arrowBag || allArrows) && (forGun ? entry != QuiverArrowStock.LightShot : catalog.Kind(entry) != (6u, 2u))) continue;
                var quantity = ReadUInt32LittleEndian(Capture(item.Object + 0x190, 4, "arrow_stack_quantity"));
                Require(quantity > 0, "背包物品堆叠数量无效。");
                if (arrowBag)
                {
                    Require(quantity <= QuiverArrowStock.StackSize, "箭袋堆叠超出单格容量。");
                    arrows += quantity;
                    arrowStacks.Add(new(entry, quantity) { Id = id, Bag = bag, Slot = i + 1 });
                }
                else if (allArrows) backpackArrows += quantity;
                else if (kindOfRead == InventoryRead.Listing)
                    items.Add(new(id, entry, catalog.Name(entry), bag, null, i + 1, quantity));
            }
        }

        void ReadBagItem(Guid id, int bag, string? bagName, int slot)
        {
            uint? observedEntry = null;
            try
            {
                var item = ReadObject(id, 0x02, bag);
                var entry = ReadEntry(item, "item_entry");
                observedEntry = entry;
                var quantity = ReadUInt32LittleEndian(Capture(item.Object + 0x190, 4, "item_quantity"));
                Require(quantity > 0, "背包物品堆叠数量无效。");
                var (quality, price, priceUnobserved) = catalog.Details(entry, item.Object,
                    (location, size) => Capture(location, size), out var readFailed);
                if (readFailed && quality is null) unobservedDetails.Add(id);
                if (priceUnobserved) unobservedPrices.Add(id);
                items.Add(new(id, entry, catalog.Name(entry), bag, bagName, slot, quantity)
                {
                    Quality = quality,
                    IsEquipment = quality is ItemQuality.Common or ItemQuality.Uncommon ? catalog.ObserveIsEquipment(entry) : null,
                    HasNoVendorValue = price.HasValue ? price.Value == 0 : null,
                    VendorSellPriceCopper = price
                });
            }
            catch (IOException error) when (unread is not null && error is WowDmaShortReadException or MonsterSlotReadException)
            {
                // Only the item's payload is missing. The complete slot array and object identities
                // still have to pass the same end-of-capture verification as every other read.
                unread.Add(new(id, observedEntry, bag, bagName, slot, error));
            }
        }
    }
}
