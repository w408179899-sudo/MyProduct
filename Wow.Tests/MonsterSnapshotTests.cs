using Wow.Core.Accounts;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class MonsterSnapshotTests
{
    internal static void PlayerLocationCache()
    {
        var locator = new WowMonsterProbe.Capture.PlayerLocator();
        var session = new MonsterSession(new(1, 0x10000), 0x20000, 0x30000, Guid.NewGuid(), 1);
        var rows = new byte[32768];
        var header = new byte[16];
        WriteUInt64LittleEndian(header, 1024);
        WriteUInt64LittleEndian(header.AsSpan(8), 0x40000);
        var pageReads = 0;
        var shortTable = false;
        var shortSlot = false;
        uint template = 10;
        void Move(int index)
        {
            Array.Clear(rows);
            session.Actor.TryWriteBytes(rows.AsSpan(index * 32));
            WriteUInt64LittleEndian(rows.AsSpan(index * 32 + 24), 0x50000);
        }
        var memory = new WowMonsterProbe.MonsterMemory((address, length, _) =>
        {
            if (address == 0x30060) return header.ToArray();
            if (address >= 0x40000 && address < 0x48000 && length > 32)
            {
                Check(length <= 4096);
                pageReads++;
                return shortTable ? [] : rows.AsSpan((int)(address - 0x40000), (int)length).ToArray();
            }
            if (address >= 0x40000 && address < 0x48000 && length == 32)
                return shortSlot ? [] : rows.AsSpan((int)(address - 0x40000), 32).ToArray();
            if (address == 0x50008) return BitConverter.GetBytes(0x60000UL);
            if (address == 0x60034) return BitConverter.GetBytes(0x80);
            if (address == 0x50080) return BitConverter.GetBytes(0x70000UL);
            var data = new byte[length];
            if (address == 0x70008)
            {
                WriteUInt64LittleEndian(data, 0x50000);
                session.Actor.TryWriteBytes(data.AsSpan(8));
            }
            else if (address == 0x70000 + WowMonsterFactionTable.FactionTemplateOffset)
                WriteUInt32LittleEndian(data, template);
            else Check(address is 0x726D8 or 0x75EB0);
            return data;
        });
        Move(5);
        Check(locator.ReadPlayerFaction(memory, session).Faction.TemplateId == 10 && pageReads == 1);
        template = 20;
        shortTable = true;
        Check(locator.ReadPlayerFaction(memory, session).Faction.TemplateId == 20 && pageReads == 1);
        shortSlot = true;
        try { locator.ReadPlayerFaction(memory, session); Check(false); }
        catch (WowDmaShortReadException) { }
        shortSlot = shortTable = false;
        var before = pageReads;
        Check(locator.ReadPlayerFaction(memory, session).Object == 0x70000 && pageReads == before + 1);
        Move(21);
        locator.ReadPlayerFaction(memory, session);
        Check(pageReads == before + 2);
        session = session with { Map = 2 };
        locator.ReadPlayerFaction(memory, session);
        Check(pageReads == before + 3);
        session = session with { Actor = Guid.NewGuid() };
        Move(21);
        locator.ReadPlayerFaction(memory, session);
        Check(pageReads == before + 4);
    }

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
            new(process, session, [new(first.Id, first)], TraversalVerified: true),
            new(process, session, [new(second.Id, second)], VerifiedRoster: new HashSet<Guid> { second.Id }),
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
        Check((await provider.ReadAsync(token)).SequenceEqual([first]));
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
        WriteUInt32LittleEndian(header.AsSpan(0x108), 0x6B29E40E);
        WriteUInt32LittleEndian(header.AsSpan(0x150), 0x8943000);
        var readMap = new Dictionary<ulong, byte[]> { [module] = header };
        foreach (var signature in WowClientOffsets.Current.CodeSignatures)
        {
            var entry = signature.Pattern.Split(' ').Select(part => part == "??" ? (byte)0 : Convert.ToByte(part, 16)).ToArray();
            var address = module + signature.MatchRva;
            if (!readMap.TryGetValue(address, out var existing) || entry.Length > existing.Length)
                readMap[address] = entry;
        }
        readMap[module + 0x2083ADB] = Convert.FromHexString("4C8968D84C8BEA488B159F8621064C8970D0E8AE830000488D5590");
        readMap[module + 0x2FD6309] = Convert.FromHexString("8B4A08488D157DB424020FB64624850C820F8495000000");
        readMap[module + 0x2FD7A95] = Convert.FromHexString("488B80301E0000B9FFFFFF7F483BC1440FB6C6400FB6D70F4EC8E88CFDFFFF");
        var allowTarget = false;
        var targetReads = 0;
        var fields = WowSkillSignatures.Resolve(module, (address, length) =>
        {
            if (address == module || address == module + 0x2083ADB) return Read(address, length);
            if (address != module + 0x2FACE71) throw new InvalidOperationException("不应读取无关的怪物或技能特征码。");
            targetReads++;
            if (!allowTarget) throw new IOException("target unavailable");
            return Convert.FromHexString("0F1005000000000F2903EB0041B9E3000000");
        });
        Check(fields.World.ObjectManagerRva == 0x829C188 && targetReads == 0);
        try { _ = fields.SelectedTarget; Check(false); }
        catch (IOException) { }
        allowTarget = true;
        Check(fields.SelectedTarget == 0x2FACE78 && fields.SelectedTarget == 0x2FACE78 && targetReads == 2);
        var layout = WowMonsterLayout.Resolve(module, Read);
        Check(layout is { ObjectManagerRva: 0x829C188, TypeTableRva: 0x5221790, HealthOffset: 0x1E28,
            MaxHealthOffset: 0x1E30, DeathFlagsOffset: 0x1E60, DeadMask: 0x2000, NpcFlagsOffset: 0x1D04 });
        readMap[module + 0x2083ADB][0] ^= 1;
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

    internal static void FactionIndexCorruptTailRecovery() => WithFactionData((module, read) =>
    {
        // 71427: the first 403 entries fit on one page. The remaining 51 returned all
        // 204 bytes but contained a conflicting mapping, out-of-range IDs and zeroes.
        const ulong ids = 0x1109B4, tail = 0x111000;
        int prefixReads = 0, tailReads = 0;
        byte[] Read(ulong address, int size)
        {
            if (address == 0x100600)
            {
                var storage = read(address, size);
                WriteUInt32LittleEndian(storage.AsSpan(0x40), 1);
                WriteUInt32LittleEndian(storage.AsSpan(0x44), 3682);
                WriteUInt64LittleEndian(storage.AsSpan(0xB0), ids);
                WriteUInt64LittleEndian(storage.AsSpan(0xB8), 454);
                return storage;
            }
            // The shared fixture uses the other faction. Match the human player's group mask here.
            if (address == 0x100800 && size == 7) return BitConverter.GetBytes(1UL | (3UL << 27))[..7];
            if (address == 0x100800 + 3 * 7 && size == 7) return BitConverter.GetBytes(7UL)[..7];
            if (address != ids && address != tail) return read(address, size);
            var bytes = new byte[size];
            for (var i = 0; i < size; i += 4)
                WriteUInt32LittleEndian(bytes.AsSpan(i), 0xFFFF0000u + (uint)((address - ids + (uint)i) / 4 + 1000));
            if (address == ids)
            {
                Check(size == 1612);
                prefixReads++;
                WriteUInt32LittleEndian(bytes.AsSpan(317 * 4), 0); // Player template 1, row 0.
                WriteUInt32LittleEndian(bytes.AsSpan(342 * 4), (3u << 16) | 6); // Template 7, neutral.
                WriteUInt32LittleEndian(bytes.AsSpan(344 * 4), (1u << 16) | 34); // Friendly.
                return bytes;
            }
            Check(size == 204);
            if (++tailReads == 1)
            {
                Array.Clear(bytes);
                WriteUInt32LittleEndian(bytes, 6);
                WriteUInt32LittleEndian(bytes.AsSpan(4), 40690);
                return bytes;
            }
            WriteUInt32LittleEndian(bytes, (2u << 16) | 13); // Hostile template 14.
            if (tailReads == 2) WriteUInt32LittleEndian(bytes.AsSpan(4), 13); // Duplicate within this page.
            if (tailReads == 4) WriteUInt32LittleEndian(bytes.AsSpan(4), 6); // Only conflicts across pages.
            return bytes;
        }

        var cache = new WowMonsterFactionTemplates(module, Read);
        var player = new WowMonsterPlayerFaction(1, 0, 0, new byte[256]);
        for (var i = 1; i <= 4; i++)
        {
            var table = new WowMonsterFactionTable(module, Read, cache);
            Check(table.AllowsTarget(player, 7) && !table.IsHostileToPlayer(player, 7));
            Check(!table.AllowsTarget(player, 35));
            if (i < 3)
            {
                try { _ = table.AllowsTarget(player, 14); throw new Exception("未核实的索引页不能提供模板。"); }
                catch (FactionTemplateUnavailableException) { }
            }
            else Check(table.AllowsTarget(player, 14) && table.IsHostileToPlayer(player, 14));
            table.Confirm();
            Check(prefixReads == 1 && tailReads == Math.Min(i, 3));
        }
        var ambiguous = new WowMonsterFactionTable(module, Read);
        try { _ = ambiguous.AllowsTarget(player, 7); }
        catch (FactionTemplateUnavailableException error) when (error.Message.Contains("重复")) { return; }
        throw new InvalidOperationException("两页各自有效但模板编号冲突时不能任选一条。");
    });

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
        const ulong table = module + 0x7FFCA40;
        const ulong faction = module + 0x7FFC810;
        const ulong reputation = module + 0x82B59C0;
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

        Convert.FromHexString("488D0D9CDC4805E807CEA6FD4885C0741F488D4808BA02000000")
            .CopyTo(Add(module + 0x2B6EB6D, 26));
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
            var cache = new WowMonsterFactionTemplates.SessionCache(module);
            var expired = false;
            byte[] FirstRead(ulong address, int length) => expired
                ? throw new InvalidOperationException("第二轮扫描复用了第一轮的设备读取。")
                : Read(address, length);
            var before = new WowMonsterFactionTable(module, FirstRead, cache.Open(FirstRead));
            Check(before.AllowsTarget(player, 14) && before.IsHostileToPlayer(player, 14));
            Check(before.AllowsTarget(player, 189) && !before.IsHostileToPlayer(player, 189));
            Check(!before.AllowsTarget(player, 35));
            before.Confirm();

            expired = true;
            var next = new WowMonsterFactionTable(module, Read, cache.Open(Read));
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

            var refreshed = cache.Open(Read);
            var replaced = new WowMonsterFactionTable(module, Read, refreshed);
            Check(replaced.AllowsTarget(player, 14) && !replaced.IsHostileToPlayer(player, 14));
            replaced.Confirm();
            Check(refreshed.Template(14).Faction == 7);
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
