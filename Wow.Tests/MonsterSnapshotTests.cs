using Wow.Core.Accounts;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class MonsterSnapshotTests
{
    internal static void TargetContinuityTreatsInactiveEntityAsUnverified()
    {
        var readMonster = typeof(WowMonsterProbe.Capture).GetMethod("ReadMonster",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var read = readMonster.CreateDelegate<ReadMonsterForTest>();
        var memory = new WowMonsterProbe.MonsterMemory((_, length, _) => length == 1 ? [1] : throw new IOException());
        try
        {
            read(memory, 0, 0x10000, new byte[16], Guid.NewGuid(), 0, null!, null!, null!, true, null, null, null, out _, out _);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("实体暂时不活跃时须保留为读取未核实，不能生成删除记录。");
    }

    internal delegate NearbyMonster? ReadMonsterForTest(WowMonsterProbe.MonsterMemory memory, ulong module, ulong entity,
        ReadOnlySpan<byte> guid, Guid id, ulong guidHigh, WowMonsterLayout layout, WowMonsterPlayerFaction actor,
        WowMonsterFactionTable factions, bool hunting, WowUnitLevelLayout? levels, WowPetCombatLayout? petCombat,
        WowMonsterRankLayout? rankLayout, out bool targetObserved, out string? factionIssue);

    internal static async Task LifecycleAsync()
    {
        var process = new RouteProcess(101, 0x140000000);
        var session = new MonsterSession(process, 11, 22, Guid.NewGuid(), 1);
        var otherMap = session with { Map = 2 };
        var first = new NearbyMonster(Guid.NewGuid(), 1, "甲怪");
        var second = new NearbyMonster(Guid.NewGuid(), 2, "乙怪");
        var changed = first with { Name = "新名字" };
        var inputs = new Queue<MonsterCapture>(
        [
            new(null),
            new(process, session, [], false),
            new(process, session, [new(first.Id, first), new(second.Id, second)], true),
            new(process, session, [new(first.Id, changed)]),
            new(process, session),
            new(process, session, [new(first.Id, null)]),
            new(process, Owner: otherMap.Game),
            new(process, otherMap, [], true)
        ]);
        var provider = new MonsterSnapshotProvider(_ => inputs.Dequeue());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        Check((await provider.ReadAsync(token)).ToHashSet().SetEquals([first, second]));
        Check((await provider.ReadAsync(token)).ToHashSet().SetEquals([changed, second]));
        Check((await provider.ReadAsync(token)).ToHashSet().SetEquals([changed, second]));
        Check((await provider.ReadAsync(token)).SequenceEqual([second]));
        Check((await provider.ReadAsync(token)).Length == 0 && inputs.Count == 0);
    }

    internal static async Task PartialFieldsAndSlotBlocksAsync()
    {
        const int size = 4096;
        var data = new byte[3 * size];
        data[1] = 27;
        data[2 * size + 1] = 82;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        var slots = MonsterObjectSlots.Read(data.Length, 32, (offset, length) =>
            length > size ? [] : offset == size ? new byte[128] : data.AsSpan(offset, length).ToArray(), token);
        Check(!slots.Complete && slots.At(0)[1] == 27 && slots.At(size).IsEmpty && slots.At(2 * size)[1] == 82);
        Check(slots.ReadIssue("capture", 0x10000) is { Pass: "capture", IncompleteBlocks: 1, ByteOffset: size,
            RequestedBytes: size, ReturnedBytes: 128, Address: 0x11000 });
        var verified = MonsterObjectSlots.Read(data.Length, 32, (offset, length) => data.AsSpan(offset, length).ToArray(), token);
        Check(verified.Complete && verified.ReadIssue("verify") is null && !verified.Matches(slots));

        var process = new RouteProcess(101, 0x140000000);
        var session = new MonsterSession(process, 11, 22, Guid.NewGuid(), 1);
        var row = new NearbyMonster(Guid.NewGuid(), 20, "已确认", new(1, 2, 3), Aggressive: true,
            Target: Guid.NewGuid(), Level: 15);
        var partial = row with { Position = new(4, 5, 6), Aggressive = false, Target = Guid.Empty, Level = null };
        var samples = new Queue<MonsterCapture>([
            new(process, session, [new(row.Id, row)], true),
            new(process, session, [new(row.Id, partial, TargetObserved: false, FactionObserved: false)]),
            new(process, session, [new(row.Id, partial with { EntryId = 21 }, TargetObserved: false)]),
            new(null),
            new(process, session with { World = 44 }, [], true)]);
        var provider = new MonsterSnapshotProvider(_ => samples.Dequeue());
        Check((await provider.ReadAsync(token)).Single() == row);
        Check((await provider.ReadAsync(token)).Single() == row with { Position = partial.Position });
        Check((await provider.ReadAsync(token)).Length == 0);
        Check((await provider.ReadAsync(token)).Length == 0 && samples.Count == 0);
    }

    internal static void SignatureLayout()
    {
        const ulong module = 0x140000000;
        var header = new byte[0x1000];
        "MZ"u8.CopyTo(header);
        WriteInt32LittleEndian(header.AsSpan(0x3C), 0x100);
        "PE\0\0"u8.CopyTo(header.AsSpan(0x100));
        WriteUInt32LittleEndian(header.AsSpan(0x108), 0x6B176C11);
        WriteUInt32LittleEndian(header.AsSpan(0x150), 0x8799000);
        var readMap = new Dictionary<ulong, byte[]> { [module] = header };
        foreach (var signature in WowClientOffsets.Current.CodeSignatures)
        {
            var entry = signature.Pattern.Split(' ').Select(part => part == "??" ? (byte)0 : Convert.ToByte(part, 16)).ToArray();
            var address = module + signature.MatchRva;
            if (!readMap.TryGetValue(address, out var existing) || entry.Length > existing.Length)
                readMap[address] = entry;
        }
        readMap[module + 0x1F70F8B] = Convert.FromHexString("4C8968D84C8BEA488B15EF1218064C8970D0E8EE810000488D5590");
        readMap[module + 0x2EAB8B9] = Convert.FromHexString("8B4A08488D15CD8F24020FB64624850C820F8495000000");
        readMap[module + 0x2EAD045] = Convert.FromHexString("488B80301E0000B9FFFFFF7F483BC1440FB6C6400FB6D70F4EC8E88CFDFFFF");
        var layout = WowMonsterLayout.Resolve(module, Read);
        Check(layout is { ObjectManagerRva: 0x80F2288, TypeTableRva: 0x50F4890, HealthOffset: 0x1E28,
            MaxHealthOffset: 0x1E30, DeathFlagsOffset: 0x1E60, DeadMask: 0x2000, NpcFlagsOffset: 0x1D04 });
        readMap[module + 0x1F70F8B][0] ^= 1;
        Expect<InvalidDataException>();
        WriteUInt32LittleEndian(header.AsSpan(0x108), 0x6B063011);
        WriteUInt32LittleEndian(header.AsSpan(0x150), 0x889B000);
        Expect<InvalidOperationException>();

        byte[] Read(ulong address, int count)
        {
            var bytes = readMap[address];
            Check(bytes.Length >= count);
            return bytes[..count];
        }

        void Expect<T>() where T : Exception
        {
            try { WowMonsterLayout.Resolve(module, Read); }
            catch (T) { return; }
            throw new InvalidOperationException($"预期异常 {typeof(T).Name}。");
        }
    }

    internal static void FactionAndAttackFlags() => CheckFactionData(missingTailPage: false);

    internal static void ReputationOnlyReadsRequestedFaction() => WithFactionData((module, read) =>
    {
        const ulong rows = 0x101600, ids = 0x101700;
        var reads = 0;
        byte[] Read(ulong address, int count)
        {
            if (address >= rows && address < rows + 140)
            {
                Check(address == rows + 3 * 20 + 8 && count == 1);
                reads++;
            }
            var bytes = read(address, count);
            if (address == ids) bytes[4] = bytes[0]; // Duplicate unrelated faction 2.
            return bytes;
        }
        var reputation = new WowMonsterReputation(module, Read);
        Check(reputation.IsAtWar(21) == false && reputation.IsAtWar(21) == false && reads == 1);
        reputation.Confirm();
        Reject(2, Read, "重复");
        Reject(21, (address, count) => address == rows + 3 * 20 + 8 ? [0xFE] : Read(address, count), "无效");
        void Reject(uint faction, Func<ulong, int, byte[]> source, string reason)
        {
            try { new WowMonsterReputation(module, source).IsAtWar(faction); }
            catch (InvalidDataException ex) when (ex.Message.Contains(reason)) { return; }
            throw new Exception("不能猜测目标阵营的交战状态。");
        }
    });

    internal static void FactionIndexPageRecovery() => CheckFactionData(missingTailPage: true);

    internal static void FactionTemplateStorageChangesOnlyInRuntimeFields() =>
        CheckFactionData(missingTailPage: false, changingStorage: true);

    internal static void FactionIndexPageRecoveryWithChangingStorage() =>
        CheckFactionData(missingTailPage: true, changingStorage: true);

    internal static void WithFactionData(Action<ulong, Func<ulong, int, byte[]>> test) =>
        CheckFactionData(missingTailPage: false, test: test);

    private static void CheckFactionData(bool missingTailPage, bool changingStorage = false,
        Action<ulong, Func<ulong, int, byte[]>>? test = null)
    {
        const ulong module = 0x140000000;
        const ulong table = module + 0x7E52B40;
        const ulong faction = module + 0x7E52910;
        const ulong reputation = module + 0x810BAC0;
        const ulong metadata = 0x100100;
        const ulong name = 0x100200;
        const ulong fields = 0x100300;
        const ulong scalarPallets = 0x100400;
        const ulong memberPallets = 0x100500;
        const ulong storage = 0x100600;
        const ulong records = 0x100800;
        var ids = missingTailPage ? 0x110964UL : 0x100900UL;
        const int readableIndexBytes = 1692;
        var indexPrefixReads = 0;
        var indexTailReads = 0;
        uint storageReads = 0;
        var tailUnavailable = missingTailPage;
        const ulong friendMasks = 0x100A00;
        const ulong enemyMembers = 0x100B00;
        const ulong friendMembers = 0x100C00;
        const ulong factionMetadata = 0x101000;
        const ulong factionName = 0x101100;
        const ulong factionFields = 0x101200;
        const ulong factionStorage = 0x101500;
        const ulong factionRecords = 0x101600;
        const ulong factionIds = 0x101700;
        var memory = new Dictionary<ulong, byte[]>();
        var header = Add(table, 0x168);
        WriteUInt64LittleEndian(header[8..], metadata);
        WriteUInt64LittleEndian(header[0x10..], fields);
        WriteUInt64LittleEndian(header[0x18..], 7);
        WriteUInt64LittleEndian(header[0x28..], scalarPallets);
        WriteUInt64LittleEndian(header[0x40..], memberPallets);
        WriteUInt64LittleEndian(header[0x160..], storage);
        WriteUInt64LittleEndian(Add(metadata, 8), name);
        "FactionTemplate\0"u8.CopyTo(Add(name, 16));
        WriteUInt64LittleEndian(Add(scalarPallets, 96)[72..], friendMasks);
        var masks = Add(friendMasks, 16);
        masks[4] = 4;
        masks[8] = 2;
        masks[12] = 1;
        var pallets = Add(memberPallets, 56);
        WriteUInt64LittleEndian(pallets[40..], enemyMembers);
        WriteUInt64LittleEndian(pallets[48..], friendMembers);
        WriteUInt32LittleEndian(Add(enemyMembers, 64)[32..], 2);
        WriteUInt32LittleEndian(Add(friendMembers, 64)[32..], 2);

        var schema = Add(fields, 7 * 24);
        int[] offsets = [0, 12, 27, 31, 35, 39, 46];
        int[] widths = [12, 15, 4, 4, 4, 7, 8];
        int[] compression = [1, 5, 1, 3, 1, 4, 4];
        for (var column = 0; column < offsets.Length; column++)
        {
            var field = schema[(column * 24)..];
            WriteInt32LittleEndian(field[4..], column < 5 ? 16 : 64);
            WriteInt32LittleEndian(field[8..], compression[column]);
            WriteInt32LittleEndian(field[12..], offsets[column]);
            WriteInt32LittleEndian(field[16..], widths[column]);
            WriteInt32LittleEndian(field[20..], column < 5 ? 0 : 8);
        }

        (ushort Id, int[] Values)[] templates =
        [
            (2, [2, 0, 5, 1, 10, 0, 0]),       // The player.
            (35, [31, 0, 0, 3, 0, 0, 0]),     // Friendly through the target's group relation.
            (14, [14, 0, 8, 2, 1, 0, 0]),     // Hostile creature.
            (189, [7, 0, 0, 2, 0, 0, 0]),     // Attackable neutral creature.
            (120, [21, 0, 0, 2, 0, 0, 0]),    // Reputation faction.
            (303, [303, 0, 0, 0, 0, 0, 1]),   // Explicit friendship.
            (304, [304, 0, 0, 3, 0, 1, 0]),   // Explicit hostility takes precedence.
        ];
        var store = Add(storage, 0xC0);
        WriteUInt64LittleEndian(store[8..], records);
        WriteInt32LittleEndian(store[0x38..], 7);
        WriteUInt32LittleEndian(store[0x40..], 2);
        WriteUInt32LittleEndian(store[0x44..], missingTailPage ? 900u : 304u);
        WriteInt32LittleEndian(store[0x48..], templates.Length);
        WriteUInt64LittleEndian(store[0xB0..], ids);
        var indexCount = missingTailPage ? 454 : templates.Length;
        WriteUInt64LittleEndian(store[0xB8..], (ulong)indexCount);
        var payload = Add(records, templates.Length * 7);
        var index = Add(ids, indexCount * 4);
        for (var row = templates.Length - 1; row < indexCount - 1; row++)
        {
            WriteUInt16LittleEndian(index[(row * 4)..], (ushort)(305 + row - 2));
            WriteUInt16LittleEndian(index[(row * 4 + 2)..], ushort.MaxValue);
        }
        for (var row = 0; row < templates.Length; row++)
        {
            var (id, values) = templates[row];
            var entry = row == templates.Length - 1 ? indexCount - 1 : row;
            WriteUInt16LittleEndian(index[(entry * 4)..], (ushort)(id - 2));
            WriteUInt16LittleEndian(index[(entry * 4 + 2)..], (ushort)row);
            ulong packed = 0;
            for (var column = 0; column < values.Length; column++)
                packed |= (ulong)values[column] << offsets[column];
            for (var b = 0; b < 7; b++) payload[row * 7 + b] = (byte)(packed >> (b * 8));
        }

        Convert.FromHexString("488D0D6C954005E8D7B8B8FD4885C0741F488D4808BA02000000")
            .CopyTo(Add(module + 0x2A4939D, 26));
        var factionHeader = Add(faction, 0x168);
        WriteUInt64LittleEndian(factionHeader[8..], factionMetadata);
        WriteUInt64LittleEndian(factionHeader[0x10..], factionFields);
        WriteUInt64LittleEndian(factionHeader[0x18..], 21);
        WriteUInt64LittleEndian(factionHeader[0x160..], factionStorage);
        WriteUInt64LittleEndian(Add(factionMetadata, 8), factionName);
        "Faction\0"u8.CopyTo(Add(factionName, 8));
        var reputationField = Add(factionFields + 48, 24);
        WriteInt32LittleEndian(reputationField[8..], 5);
        WriteInt32LittleEndian(reputationField[16..], 8);
        var factionStore = Add(factionStorage, 0xC0);
        uint[] factionKeys = [2, 7, 14, 21, 31, 303, 304];
        WriteUInt64LittleEndian(factionStore[8..], factionRecords);
        WriteInt32LittleEndian(factionStore[0x38..], 20);
        WriteUInt32LittleEndian(factionStore[0x40..], 2);
        WriteUInt32LittleEndian(factionStore[0x44..], 304);
        WriteInt32LittleEndian(factionStore[0x48..], factionKeys.Length);
        WriteUInt64LittleEndian(factionStore[0xB0..], factionIds);
        WriteUInt64LittleEndian(factionStore[0xB8..], (ulong)factionKeys.Length);
        var factionRows = Add(factionRecords, factionKeys.Length * 20);
        var factionIndex = Add(factionIds, factionKeys.Length * 4);
        for (var row = 0; row < factionKeys.Length; row++)
        {
            WriteUInt16LittleEndian(factionIndex[(row * 4)..], (ushort)(factionKeys[row] - 2));
            factionIndex[row * 4 + 2] = (byte)row;
            factionIndex[row * 4 + 3] = 0x19;
            factionRows[row * 20 + 8] = factionKeys[row] == 21 ? (byte)1 : byte.MaxValue;
        }

        // Only the indexed row is readable. Loading the entire standing array would fail.
        var standing = Add(reputation, 32);
        WriteUInt32LittleEndian(standing[16..], 21);
        standing[28] = 1;
        if (test is not null)
        {
            test(module, Read);
            return;
        }
        var player = new WowMonsterPlayerFaction(2, 0, 0, new byte[32 * 8]);
        if (missingTailPage)
        {
            Check(Read(ids, 1816).Length == readableIndexBytes);
            var cachedTemplates = new WowMonsterFactionTemplates(module, Read);
            var partial = new WowMonsterFactionTable(module, Read, cachedTemplates);
            Check(partial.AllowsTarget(player, 14) && partial.IsHostileToPlayer(player, 14));
            Check(!partial.AllowsTarget(player, 35) && !partial.AllowsTarget(player, 120));
            Check(ThrowsUnavailable(partial, 304));
            partial.Confirm();
            Check(indexPrefixReads == 1 && indexTailReads == 1);

            standing[28] |= 2;
            var next = new WowMonsterFactionTable(module, Read, cachedTemplates);
            Check(next.AllowsTarget(player, 120) && ThrowsUnavailable(next, 304));
            Check(indexPrefixReads == 1 && indexTailReads == 2);

            tailUnavailable = false;
            var recovered = new WowMonsterFactionTable(module, Read, cachedTemplates);
            Check(recovered.AllowsTarget(player, 304) && recovered.IsHostileToPlayer(player, 304));
            Check(indexPrefixReads == 1 && indexTailReads == 3);
            Check(new WowMonsterFactionTable(module, Read, cachedTemplates).AllowsTarget(player, 304));
            Check(indexPrefixReads == 1 && indexTailReads == 3);

            // The DB2 storage changes while its outer header remains in place.
            WriteUInt32LittleEndian(store[0x44..], 901);
            tailUnavailable = true;
            var replaced = new WowMonsterFactionTable(module, Read, cachedTemplates);
            Check(ThrowsUnavailable(replaced, 304) && indexPrefixReads == 2 && indexTailReads == 4);
            Check(replaced.AllowsTarget(player, 14));
            return;
        }

        if (changingStorage)
        {
            var cache = new WowMonsterFactionTemplates(module, Read);
            var before = new WowMonsterFactionTable(module, Read, cache);
            Check(before.AllowsTarget(player, 14) && before.IsHostileToPlayer(player, 14));
            Check(before.AllowsTarget(player, 189) && !before.IsHostileToPlayer(player, 189));
            Check(!before.AllowsTarget(player, 35));
            before.Confirm();

            var next = new WowMonsterFactionTable(module, Read, cache);
            Check(next.AllowsTarget(player, 14) && next.IsHostileToPlayer(player, 14));
            next.Confirm();
            Check(indexPrefixReads == 1);

            const ulong replacementIds = 0x100950;
            var replacementIndex = Add(replacementIds, index.Length);
            index.CopyTo(replacementIndex);
            WriteUInt16LittleEndian(replacementIndex[(2 * 4 + 2)..], 3);
            WriteUInt64LittleEndian(store[0xB0..], replacementIds);
            try
            {
                next.Confirm();
                throw new InvalidOperationException("阵营模板索引指针变化应拦截当前快照。");
            }
            catch (InvalidDataException) { }

            var replaced = new WowMonsterFactionTable(module, Read, cache);
            Check(replaced.AllowsTarget(player, 14) && !replaced.IsHostileToPlayer(player, 14));
            replaced.Confirm();
            Check(cache.Template(14).Faction == 7);
            return;
        }

        var first = new WowMonsterFactionTable(module, Read);
        Check(!first.AllowsTarget(player, 35));
        Check(first.AllowsTarget(player, 14));
        Check(first.AllowsTarget(player, 189));
        Check(!first.AllowsTarget(player, 120));
        Check(!first.AllowsTarget(player, 303));
        Check(first.AllowsTarget(player, 304));
        Check(first.IsHostileToPlayer(player, 14) && first.IsHostileToPlayer(player, 304));
        Check(!first.IsHostileToPlayer(player, 189) && !first.IsHostileToPlayer(player, 35));
        first.Confirm();

        standing[28] |= 2;
        try
        {
            first.Confirm();
            throw new InvalidOperationException("变化中的阵营数据被错误接受。");
        }
        catch (InvalidDataException) { }

        var second = new WowMonsterFactionTable(module, Read);
        Check(second.AllowsTarget(player, 120));
        WriteUInt32LittleEndian(standing[16..], 999);
        try
        {
            _ = new WowMonsterFactionTable(module, Read).AllowsTarget(player, 120);
            throw new InvalidOperationException("声望槽位指向其他阵营时被错误接受。");
        }
        catch (InvalidDataException) { }
        WriteUInt32LittleEndian(player.Overrides, 21);
        WriteInt32LittleEndian(player.Overrides.AsSpan(4), 4);
        Check(!new WowMonsterFactionTable(module, Read).AllowsTarget(player, 120));

        Check(WowMonsterProbe.Capture.HasAttackBlock(0x100, 0, 0));
        Check(WowMonsterProbe.Capture.HasAttackBlock(0x2000000, 0, 0));
        Check(WowMonsterProbe.Capture.HasAttackBlock(0x8, 0, 0));
        Check(WowMonsterProbe.Capture.HasAttackBlock(0, 0x100, 0));
        Check(WowMonsterProbe.Capture.HasAttackBlock(0, 0, 1));
        Check(!WowMonsterProbe.Capture.HasAttackBlock(0, 0, 0x10));

        Span<byte> Add(ulong address, int count)
        {
            var bytes = new byte[count];
            memory.Add(address, bytes);
            return bytes;
        }

        byte[] Read(ulong address, int count)
        {
            if (address == ids && count == Math.Min(readableIndexBytes, indexCount * 4)) indexPrefixReads++;
            if (missingTailPage && address == ids + readableIndexBytes)
            {
                indexTailReads++;
                if (tailUnavailable) return [];
            }
            if (missingTailPage && address == ids && count == 1816 && tailUnavailable)
                count = readableIndexBytes;
            foreach (var (start, bytes) in memory)
            {
                if (address >= start && address - start + (uint)count <= (ulong)bytes.Length)
                {
                    var result = bytes.AsSpan((int)(address - start), count).ToArray();
                    if (changingStorage && address == storage && count == 0xC0)
                    {
                        storageReads++;
                        WriteUInt32LittleEndian(result.AsSpan(0x68), 0x00FFFF00 + storageReads * 257);
                        WriteUInt32LittleEndian(result.AsSpan(0x6C), 0x01FFFF00 + storageReads * 513);
                        WriteUInt32LittleEndian(result.AsSpan(0x70), 0x02FFFF00 + storageReads * 769);
                    }
                    return result;
                }
            }
            throw new IOException($"模拟阵营读取未命中 · 0x{address:X}。");
        }

        bool ThrowsUnavailable(WowMonsterFactionTable source, uint id)
        {
            try { _ = source.AllowsTarget(player, id); }
            catch (FactionTemplateUnavailableException) { return true; }
            return false;
        }
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("怪物快照没有符合读取契约。");
    }
}
