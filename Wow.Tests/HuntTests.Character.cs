using System.Text;
using Wow.Core.Accounts;
using Wow.Core.Diagnostics;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static partial class HuntTests
{
    internal static void CharacterNameCacheLayoutAndIdentity()
    {
        var instructions = new Dictionary<uint, byte[]>
        {
            [0x2777875] = Convert.FromHexString("488D531048897C24204C8D0D0B4CFDFF41B80D000000E8508FD9FF"),
            [0x27778EF] = Convert.FromHexString("488D4311E966010000"),
            [0x2510816] = Convert.FromHexString("41B001488D0DA08B8D03E88BECF3FD"),
            [0x44F4C3] = Convert.FromHexString("488D71284C8BC2488BDA488D542420488BCEE866BBF2FF488B4424204885C00F95C24885C0741DF680E00100000174144883C018"),
            [0x37B07A] = Convert.FromHexString("48BECD8C55EDD7AF51FF48897C241848BF53EC851AFEB9CEC4"),
            [0x37B0F1] = Convert.FromHexString("4803C8488D43FF4823C8498B04CA498D14CA488BCA4885C0741C0F1F4400004C3B580875064C3B4010740B488BC8488B00")
        };
        var layout = WowCharacterNameLayout.Resolve((rva, size) => instructions[rva].AsSpan(0, size).ToArray());
        Check(layout == new WowCharacterNameLayout(0x5DE93E8, 0x1E0, 0x29, 1), "按 71542 的调用和相对位移解析名字缓存。");
        const ulong buckets = 0x10000, other = 0x20000, player = 0x30000;
        var header = new byte[16];
        WriteUInt64LittleEndian(header, 8);
        WriteUInt64LittleEndian(header.AsSpan(8), buckets);
        var first = new byte[8];
        WriteUInt64LittleEndian(first, other);
        var otherEntry = new byte[24];
        WriteUInt64LittleEndian(otherEntry, player);
        Guid.NewGuid().TryWriteBytes(otherEntry.AsSpan(8));
        var playerEntry = new byte[24];
        Scope.Player.TryWriteBytes(playerEntry.AsSpan(8));
        var active = new byte[] { 1 };
        var text = new byte[49];
        Encoding.UTF8.GetBytes("测试角色").CopyTo(text, 0);

        Check(layout.Read(Scope.Player, Header, Read) == "测试角色", "哈希碰撞时只取完全相同 GUID 的已生效角色名。");
        active[0] = 0;
        Expect<InvalidDataException>(() => layout.Read(Scope.Player, Header, Read));
        active[0] = 1;
        text.AsSpan().Fill((byte)'a');
        Expect<InvalidDataException>(() => layout.Read(Scope.Player, Header, Read));
        instructions[0x2777875][0] = 0x90;
        Expect<InvalidDataException>(() => WowCharacterNameLayout.Resolve((rva, size) => instructions[rva].AsSpan(0, size).ToArray()));

        byte[] Header(uint rva, int length) => rva == layout.Table && length == header.Length
            ? header : throw new InvalidDataException();
        byte[] Read(ulong address, int length) => address switch
        {
            buckets when length == 8 => first,
            other when length == 24 => otherEntry,
            player when length == 24 => playerEntry,
            player + 0x1E0 when length == 1 => active,
            player + 0x29 when length == 49 => text,
            _ => throw new InvalidDataException("错误的哈希桶或角色字段。")
        };

        static void Expect<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new InvalidOperationException("应拒绝不完整的名字缓存。");
        }
    }

    internal static async Task AccountWalletSnapshotAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = deadline.Token;
        var identity = new CharacterIdentity(Scope, "甲", 46, 3);
        var requests = new List<CharacterIdentity?>();
        var reads = 0;
        ulong? copper = 1234567;
        var reader = new FakeReader
        {
            CharacterRequested = requests.Add,
            CharacterRead = () => new(identity, true),
            TaxiWalletRead = session =>
            {
                reads++;
                return copper is { } value ? new(session, value) : throw new IOException("模拟短读");
            }
        };
        var clock = new Clock();
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, clock: clock);
        IWorkerSnapshotSource worker = provider;
        Check(await provider.ReadCharacterAsync(token) == identity && reads == 0, "独立角色资料读取不附加钱包读取。");
        Check((await worker.ReadCharacterAsync(token)).WalletCopper == copper && reads == 1, "账号首次刷新立即发布余额。");
        requests.Clear();
        copper = 42;
        identity = identity with { Level = 47 };
        clock.Advance(59999);
        Check(await worker.ReadCharacterAsync(token) == (identity with { Level = 46, WalletCopper = 1234567 }) &&
            reads == 1 && requests.Count == 0, "一分钟内角色资料与钱包不重复读取。");
        clock.Advance(1);
        Check(await worker.ReadCharacterAsync(token) == (identity with { WalletCopper = 42 }) && reads == 2 &&
            requests is [{ Name: "甲", ClassId: 3 }], "满一分钟更新等级与余额，复用已发布的姓名和职业。");
        copper = null;
        clock.Advance(60000);
        Check((await worker.ReadCharacterAsync(token)).WalletCopper == 42 && reads == 3, "同会话短读保留已发布余额。");
        clock.Advance(2000);
        Check((await worker.ReadCharacterAsync(token)).WalletCopper == 42 && reads == 3, "短读后不随每轮状态刷新重试。");
        reader.Scope = Scope with { Player = Guid.NewGuid() };
        identity = new(reader.Scope, "乙", 11, 3);
        Check(await worker.ReadCharacterAsync(token) == identity && reads == 4 && requests[^1] is null,
            "换角立即重新采集姓名和职业，未发布不沿用旧余额。");
        copper = 0;
        clock.Advance(60000);
        Check((await worker.ReadCharacterAsync(token)).WalletCopper == 0 && reads == 5, "真实零余额更新。");
    }

    internal static async Task AccountCharacterPartialReadAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var token = deadline.Token;
        var clock = new Clock();
        var identity = new CharacterIdentity(Scope, "甲", 46);
        var requests = new List<CharacterIdentity?>();
        var reader = new FakeReader
        {
            CharacterRequested = requests.Add,
            CharacterRead = () => new(identity, identity.ClassId.HasValue && identity.Level.HasValue)
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance, clock: clock);
        IWorkerSnapshotSource worker = provider;
        Check((await worker.ReadCharacterAsync(token)).ClassId is null, "职业未读到时不编造默认值。");
        clock.Advance(60000);
        identity = identity with { Level = null, ClassId = 3 };
        Check(await worker.ReadCharacterAsync(token) is { ClassId: 3, Level: 46 } &&
            requests[^1] is { Name: "甲", ClassId: null }, "补齐职业并保留原等级和姓名。");
        clock.Advance(60000);
        identity = identity with { Level = 47 };
        Check(await worker.ReadCharacterAsync(token) is { ClassId: 3, Level: 47 } &&
            requests[^1] is { Name: "甲", ClassId: 3 }, "已发布的职业和姓名传给采集器复用。");
        identity = identity with { Level = 48 };
        Check(await provider.ReadCharacterInSessionAsync(Scope, token) == identity && requests[^1] is null,
            "登录退出核验不受账号列表的轮询间隔影响。");
    }

    internal static async Task DeviceCharacterNameOnlyAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var attempts = 0;
        var prepares = 0;
        var sessions = 0;
        var next = Scope with { Player = Guid.NewGuid() };
        var reader = new FakeReader
        {
            PrepareRead = () => { prepares++; throw new IOException("技能和怪物数据不可用"); },
            SessionRead = () => ++sessions == 1 ? Scope : next,
            DeviceNameRead = () => ++attempts switch
            {
                1 => new(new(Scope, "旧角色"), true),
                2 => throw new IOException("名字短读"),
                3 => new(new(next, " "), true),
                _ => new(new(next, "新角色"), true)
            }
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        var identity = await provider.ReadDeviceCharacterNameAsync(deadline.Token);
        Check(prepares == 0 && attempts == 4 && identity == new CharacterIdentity(next, "新角色"),
            "设备测试不依赖技能及怪物初始化，换角、短读和空名均不得发布。");
    }

    internal static async Task CharacterSnapshotUsesOnlyCurrentSessionAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var reads = 0;
        var first = new CharacterIdentity(Scope, "第一个角色", 24, 3);
        var available = first;
        var reader = new FakeReader
        {
            CharacterRead = () => ++reads == 1 ? throw new IOException("首读短读") :
                new(available, available.Level.HasValue && available.ClassId.HasValue)
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        Check(await provider.ReadCharacterAsync(deadline.Token) == first && reads == 2, "首次短读在提供层等待正式角色名。");
        available = first with { Level = 25, ClassId = null };
        var leveled = first with { Level = 25 };
        Check(await provider.ReadCharacterAsync(deadline.Token) == leveled, "升级时仍保留同一角色上次核实的职业。");
        reader.Fail = true;
        Check(await provider.ReadCharacterAsync(deadline.Token) == leveled, "同会话暂时读不到仍返回已发布的角色资料。");
        var next = Scope with { Player = Guid.NewGuid() };
        reader.Scope = next;
        var pending = provider.ReadCharacterAsync(deadline.Token);
        Check(!pending.IsCompleted, "切换角色后不会返回旧会话名字。");
        available = new(next, "新角色");
        reader.Fail = false;
        Check(await pending == available, "换角时单独发布新角色名字，旧角色的等级和职业不继承。");
    }
}
