using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class InventoryTests
{
    internal static void ReadsSeparateBagKinds()
    {
        const ulong module = 0x10000, manager = 0x20000, player = 0x30000, normalBag = 0x44000, quiver = 0x45000;
        var bytes = new byte[0x60000];
        var ignoredReads = new HashSet<ulong>();
        var scope = new SkillGameSession(123, module, 0x18000, Guid.NewGuid(), 1);
        var layout = new WowInventoryLayout(0x2000, 0x3000, 0x4000);
        var skill = new WowSkillLayout(new(8, 0x20, 0, 0, 0, 0, 0),
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var units = new WowSkillUnits(new WowSkillMemory(module, skill, (address, count) =>
        {
            Check(!ignoredReads.Contains(address), "另一类背包的槽位不应被访问。");
            return At(address, count).ToArray();
        }));
        U64(module + 8, manager);
        U32(module + 0x24, 0x02);
        U32(module + 0x28, 0x06);
        U64(manager + 0x60, 1);
        U64(manager + 0x68, 0x21000);
        AddObject(0, scope.Player, 0x21000, player, 0, 0, 0);
        var ids = Enumerable.Range(1, 7).Select(i => new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 12])).ToArray();
        U64(manager + 0x1A0, (ulong)ids.Length);
        U64(manager + 0x1A8, 0x21200);
        AddObject(1, ids[0], 0x21200, 0x43000, 1, 2318, 12);
        AddObject(2, ids[1], 0x21220, normalBag, 2, 4496, 1);
        AddObject(3, ids[2], 0x21240, quiver, 2, 11362, 1);
        AddObject(4, ids[3], 0x21260, 0x46000, 1, 2589, 4);
        AddObject(5, ids[4], 0x21280, 0x47000, 1, 2512, 200);
        AddObject(6, ids[5], 0x212A0, 0x48000, 1, 2515, 12);
        AddObject(7, ids[6], 0x212C0, 0x49000, 1, 5123, 3);
        ids[1].TryWriteBytes(At(module + layout.EquippedBags, 16));
        ids[2].TryWriteBytes(At(module + layout.EquippedBags + 16, 16));
        At(player + 0x7D04, 1)[0] = 1;
        Slots(player + 0x9460, 0x38000, 36);
        ids[0].TryWriteBytes(At(0x38000 + 0x23 * 16, 16));
        Slots(normalBag + 0xAC0, 0x3A000, 2);
        ids[3].TryWriteBytes(At(0x3A000 + 16, 16));
        Slots(quiver + 0xAC0, 0x3B000, 3);
        for (var i = 0; i < 3; i++) ids[i + 4].TryWriteBytes(At(0x3B000 + (uint)i * 16, 16));

        Table(layout.ItemTable, "Item", 0x15000, 0x16000);
        U64(module + layout.ItemTable + 0x10, 0x17000);
        U64(module + layout.ItemTable + 0x28, 0x17100);
        U32(0x16038, 9);
        U32(0x16040, 1);
        U32(0x16044, 20000);
        U32(0x16048, 1);
        (uint Id, uint Class, byte Subclass)[] kinds = [(4496, 1, 0), (11362, 11, 2), (2512, 6, 2), (2515, 6, 2), (5123, 15, 0)];
        U64(0x160D0, 0x17200);
        U64(0x160D8, (ulong)kinds.Length);
        for (var i = 0; i < kinds.Length; i++)
        {
            var address = 0x17300UL + (uint)i * 16;
            U32(0x17200UL + (uint)i * 16, kinds[i].Id);
            U64(0x17208UL + (uint)i * 16, address);
            U32(address, kinds[i].Class);
            At(address + 4, 1)[0] = kinds[i].Subclass;
        }

        Table(layout.ItemSparseTable, "ItemSparse", 0x18000, 0x19000);
        U64(0x19080, 0x19200);
        U64(0x19088, 3);
        AddName(0, 2318, "轻皮");
        AddName(1, 2589, "亚麻布");
        AddName(2, 4496, "棕色小包");
        At(0x19300 + 0x17C, 1)[0] = (byte)ItemQuality.Common;
        At(0x19500 + 0x17C, 1)[0] = (byte)ItemQuality.Poor;
        U32(0x19300 + 0x104, 15);
        U32(0x19300 + 0x11C, 0x4000);
        U32(0x19500 + 0x11C, 0x4000);
        U64(0x46000 + 0x1C8, 0x48000 + 0x320);
        U64(0x46000 + 0x1D0, 1);
        At(0x48000 + 0x320, 1)[0] = 4;
        U32(0x48000 + 0x324, 0x02000000);

        ignoredReads.Add(quiver + 0xAC0);
        var ordinary = units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items;
        Check(ordinary.Select(item => (item.Name, item.BagName, item.Slot, item.Quantity))
            .SequenceEqual(new (string?, string?, int, uint)[] { ("轻皮", null, 1, 12), ("亚麻布", "棕色小包", 2, 4) }),
            "普通背包读行囊和棕色小包。");
        Check(ordinary.Select(item => item.Quality).SequenceEqual(new ItemQuality?[] { ItemQuality.Common, ItemQuality.Uncommon }),
            "基础品质能按物品记录读取，实例品质覆盖基础品质。");
        Check(ordinary[0].HasNoVendorValue == false && ordinary[1].HasNoVendorValue == true,
            "固定商人价为零时标记不可售；正价保持可售。");
        U64(0x46000 + 0x1D0, 0);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items[1].Quality == ItemQuality.Poor,
            "品质零是有效灰色。");
        U64(0x46000 + 0x130, 1);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items[1].Quality is null,
            "未经匹配的描述符应该保持品质未知。");
        ignoredReads.Clear();
        ignoredReads.UnionWith([player + 0x9460, normalBag + 0xAC0]);
        var stock = units.ReadInventory(scope, layout, arrowsOnly: true, default).Arrows;
        Check(stock is { Quantity: 212, SlotCount: 3, FreeSlots: 0, Capacity: 600 } &&
            stock.SpaceFor(2512) == 0 && stock.SpaceFor(2515) == 188,
            "补给读取真实箭袋格数，异种或非弓箭物品占用的格位不会算成空格。");
        At(0x3B000 + 2 * 16, 16).Clear();
        Check(units.ReadInventory(scope, layout, arrowsOnly: true, default).Arrows is { FreeSlots: 1, Quantity: 212 },
            "箭袋空格独立于弓箭数量。");

        ignoredReads.Clear();
        ignoredReads.UnionWith([0x43000 + 0x90, 0x46000 + 0x90]);
        var supplies = units.ReadMaintenanceSupplies(scope, layout, default);
        Check(supplies is { BagSlots: 3, FreeBagSlots: 1, BagsFull: false, Arrows.Quantity: 212, Arrows.FreeSlots: 1 },
            "整备读取普通背包容量和空槽、排除箭袋格数，普通物品无需读取实例细节。");
        ids[3].TryWriteBytes(At(0x3A000, 16));
        At(0x3A000 + 16, 16).Clear();
        Check(!units.ReadMaintenanceSupplies(scope, layout, default).BagsFull, "调整格位不会改变包满判定。");
        ids[6].TryWriteBytes(At(0x3A000 + 16, 16));
        Check(units.ReadMaintenanceSupplies(scope, layout, default).BagsFull, "普通背包最后一格填满即触发，箭袋仍可有空格。");
        At(0x3A000 + 16, 16).Clear();
        ignoredReads.Clear();
        At(0x38000 + 0x23 * 16, 16).Clear();
        ids[0].TryWriteBytes(At(0x38000, 16));
        U32(0x43000 + 0x1A0, 30);
        U32(0x46000 + 0x19C, 21);
        U32(0x46000 + 0x1A0, 40);
        Check(units.ReadRepairInventory(scope, layout, default).Damaged.SequenceEqual(
            [new(ids[0], 0, 30), new(ids[3], 21, 40)]), "修理快照覆盖装备和随身背包，并识别已损坏的零耐久。");

        Span<byte> At(ulong address, int count) => bytes.AsSpan(checked((int)(address - module)), count);
        void U64(ulong address, ulong value) => WriteUInt64LittleEndian(At(address, 8), value);
        void U32(ulong address, uint value) => WriteUInt32LittleEndian(At(address, 4), value);
        void Str(ulong address, string value) => System.Text.Encoding.UTF8.GetBytes(value).CopyTo(At(address, System.Text.Encoding.UTF8.GetByteCount(value)));
        void Slots(ulong address, ulong values, uint count) { U32(address, count); U64(address + 8, values); }
        void AddObject(uint index, Guid id, ulong tableRow, ulong instance, byte type, uint entry, uint quantity)
        {
            var entity = 0x24000UL + index * 0x80;
            id.TryWriteBytes(At(tableRow, 16));
            U64(tableRow + 24, entity);
            U64(entity + 8, 0x26000);
            U32(0x26034, 0x40);
            U64(entity + 0x40, instance);
            U64(instance + 8, entity);
            id.TryWriteBytes(At(instance + 0x10, 16));
            At(instance + 0x24, 1)[0] = type;
            U32(instance + 0x90, entry);
            U32(instance + 0x108, entry);
            U32(instance + 0x190, quantity);
        }
        void Table(uint rva, string name, ulong metadata, ulong storage)
        {
            U64(module + rva + 8, metadata);
            U64(metadata, metadata + 0x80);
            Str(metadata + 0x80, name);
            U64(module + rva + 0x160, storage);
        }
        void AddName(uint index, uint id, string name)
        {
            var row = 0x19300UL + index * 0x200;
            U32(0x19200UL + index * 16, id);
            U64(0x19208UL + index * 16, row);
            U64(row + 0x40, row + 0x48);
            Str(row + 0x48, name);
        }
    }

    internal static async Task SnapshotPublicationAsync()
    {
        var item = new BagItem(Guid.NewGuid(), 2318, "轻皮", 0, null, 1, 6)
            { Quality = ItemQuality.Common, HasNoVendorValue = false };
        var source = new Source(new([item]));
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        source.FailNext = true;
        var initial = await provider.ReadBagInventoryAsync(token);
        Check(initial.Items.SequenceEqual([item]), "冷启动短读后等待有效快照。");

        var changed = item with { Name = null, Slot = 4, Quantity = 9, Quality = null, HasNoVendorValue = null };
        var replacement = changed with { Id = Guid.NewGuid(), Slot = 7 };
        source.Bags = new([changed, replacement]);
        source.NamesComplete = false;
        source.UnobservedDetails = true;
        var partial = await provider.ReadBagInventoryAsync(token);
        Check(partial.Items.SequenceEqual([changed with { Name = item.Name, Quality = item.Quality, HasNoVendorValue = false }, replacement]),
            "新槽位和数量照常发布，帮助识别的字段仅按同一物品实例补齐。");
        source.FailNext = true;
        Check(ReferenceEquals(partial, await provider.ReadBagInventoryAsync(token)), "失败保留原背包快照。");
        source.UnobservedDetails = false;
        Check((await provider.ReadBagInventoryAsync(token)).Items[0].Quality is null, "确认无法解析的新描述符发布为未知。");

        Check((await provider.ReadQuiverArrowStockAsync(token)).Quantity == 200, "箭量独立发布。");
        source.Arrows = new(0);
        source.ArrowsComplete = false;
        Check((await provider.ReadQuiverArrowStockAsync(token)).Quantity == 200, "箭袋遍历不完整时保留已知总量。");
        source.ArrowsComplete = true;
        Check((await provider.ReadQuiverArrowStockAsync(token)).Quantity == 0, "已验证的零箭量直接发布。");
        var supplies = await provider.ReadMaintenanceSuppliesAsync(token);
        Check(supplies is { BagSlots: 24, FreeBagSlots: 4, Arrows.Quantity: 0 }, "整备快照正式发布包容量和合法零箭量。");
        source.FreeSlots = 0;
        source.SuppliesComplete = false;
        Check(ReferenceEquals(supplies, await provider.ReadMaintenanceSuppliesAsync(token)), "半读保留旧容量，不伪造满包。");
        source.SuppliesComplete = true;
        Check((await provider.ReadMaintenanceSuppliesAsync(token)).BagsFull, "满包实测立即发布。");

        source.Session = source.Session with { Player = Guid.NewGuid() };
        source.SuppliesComplete = false;
        using (var cold = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            var canceled = false;
            try { await provider.ReadMaintenanceSuppliesAsync(cold.Token); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "新角色半读时等待该会话的首个正式库存。");
        }
        source.Bags = new([changed]);
        Check((await provider.ReadBagInventoryAsync(token)).Items.Single().Name is null, "切换角色后不把旧角色的名称并入新会话。");
        source.NamesComplete = true;
        source.Bags = new([]);
        Check((await provider.ReadBagInventoryAsync(token)).Items.Length == 0, "完整的空背包会清除旧物品。");
    }

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private sealed class Source(BagInventory bags) : IWowSkillObservationSource, IWowInventoryObservationSource, IWowMaintenanceSuppliesSource
    {
        internal SkillGameSession Session = new(123, 0x10000, 0x20000, Guid.NewGuid(), 1);
        internal BagInventory Bags = bags;
        internal QuiverArrowStock Arrows = new(200);
        internal bool NamesComplete = true;
        internal bool UnobservedDetails;
        internal bool ArrowsComplete = true;
        internal bool SuppliesComplete = true;
        internal int FreeSlots = 4;
        internal bool FailNext;

        public SkillGameSession? GetSession() => Session;
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();

        public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("模拟背包短读。");
            }
            return new(Bags, NamesComplete && !UnobservedDetails)
            {
                UnobservedBagDetails = UnobservedDetails ? [.. Bags.Items.Select(item => item.Id)] : []
            };
        }

        public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) =>
            new(Arrows, ArrowsComplete);

        public SkillObservation<HuntMaintenanceSupplies> ObserveMaintenanceSupplies(SkillGameSession session, CancellationToken token) =>
            new(new(session, 24, FreeSlots, Arrows), SuppliesComplete);
    }
}
