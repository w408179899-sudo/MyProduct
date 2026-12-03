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
            [0x277C605] = Convert.FromHexString("488D531048897C24204C8D0D0B4BFDFF41B80D000000E86096D9FF"),
            [0x277C67F] = Convert.FromHexString("488D4311E966010000"),
            [0x2515CB6] = Convert.FromHexString("41B001488D0D10B78203E87B70F3FD"),
            [0x44CD53] = Convert.FromHexString("488D71284C8BC2488BDA488D542420488BCEE816AEF2FF488B4424204885C00F95C24885C0741DF680E00100000174144883C018"),
            [0x377BBA] = Convert.FromHexString("48BECD8C55EDD7AF51FF48897C241848BF53EC851AFEB9CEC4"),
            [0x377C31] = Convert.FromHexString("4803C8488D43FF4823C8498B04CA498D14CA488BCA4885C0741C0F1F4400004C3B580875064C3B4010740B488BC8488B00")
        };
        var layout = WowCharacterNameLayout.Resolve((rva, size) => instructions[rva].AsSpan(0, size).ToArray());
        Check(layout == new WowCharacterNameLayout(0x5D413F8, 0x1E0, 0x29, 1), "按 71139 的调用和相对位移解析名字缓存。");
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
        instructions[0x277C605][0] = 0x90;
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

    internal static async Task CharacterSnapshotUsesOnlyCurrentSessionAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var reads = 0;
        var first = new CharacterIdentity(Scope, "第一个角色");
        var available = first;
        var reader = new FakeReader
        {
            CharacterRead = () => ++reads == 1 ? throw new IOException("首读短读") : new(available, true)
        };
        using var provider = new WowSkillSnapshotProvider(reader, NoOpAppLogger.Instance);
        Check(await provider.ReadCharacterAsync(deadline.Token) == first && reads == 2, "首次短读在提供层等待正式角色名。");
        reader.Fail = true;
        Check(await provider.ReadCharacterAsync(deadline.Token) == first, "同会话暂时读不到仍返回已发布的名字。");
        var next = Scope with { Player = Guid.NewGuid() };
        reader.Scope = next;
        var pending = provider.ReadCharacterAsync(deadline.Token);
        Check(!pending.IsCompleted, "切换角色后不会返回旧会话名字。");
        available = new(next, "新角色");
        reader.Fail = false;
        Check(await pending == available, "下一会话首次有效名字立即发布。");
    }
}
