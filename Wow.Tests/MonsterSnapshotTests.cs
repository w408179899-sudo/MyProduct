using Wow.Core.Accounts;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class MonsterSnapshotTests
{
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
            new(null),
            new(process, session, [new(first.Id, null)]),
            new(process, otherMap),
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

    internal static void SignatureLayout()
    {
        const ulong module = 0x140000000;
        var header = new byte[0x1000];
        "MZ"u8.CopyTo(header);
        WriteInt32LittleEndian(header.AsSpan(0x3C), 0x100);
        "PE\0\0"u8.CopyTo(header.AsSpan(0x100));
        WriteUInt32LittleEndian(header.AsSpan(0x108), 0x6B063011);
        WriteUInt32LittleEndian(header.AsSpan(0x150), 0x889B000);
        var readMap = new Dictionary<ulong, byte[]> { [module] = header };
        foreach (var signature in WowClientOffsets.Current.CodeSignatures)
        {
            var entry = signature.Pattern.Split(' ').Select(part => part == "??" ? (byte)0 : Convert.ToByte(part, 16)).ToArray();
            var address = module + signature.MatchRva;
            if (!readMap.TryGetValue(address, out var existing) || entry.Length > existing.Length)
                readMap[address] = entry;
        }
        WriteInt32LittleEndian(readMap[module + 0x20883AB].AsSpan(10), 0x81F4188 - 0x20883AB - 14);
        WriteInt32LittleEndian(readMap[module + 0x2FDF149].AsSpan(6), 0x522A660 - 0x2FDF149 - 10);
        var layout = WowMonsterLayout.Resolve(module, Read);
        Check(layout is { ObjectManagerRva: 0x81F4188, TypeTableRva: 0x522A660, HealthOffset: 0x1E28,
            MaxHealthOffset: 0x1E30, DeathFlagsOffset: 0x1E60, DeadMask: 0x2000, NpcFlagsOffset: 0x1D04 });
        readMap[module + 0x20883AB][0] ^= 1;
        Expect<InvalidDataException>();
        header[0x108] ^= 1;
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

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("怪物快照没有符合读取契约。");
    }
}
