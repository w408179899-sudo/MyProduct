using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed class WowActionBindings(WowSkillMemory memory)
{
    private static readonly (int Page, string Frame)[] SideBars =
        [(6, "BottomLeft"), (5, "BottomRight"), (4, "Right"), (3, "Left"), (13, "5"), (14, "6"), (15, "7")];
    private Dictionary<string, List<string>> _reverseHints = new(StringComparer.Ordinal);
    private long? _lastScan;

    internal string? GetCommandKey(string command, string defaultKey, CancellationToken token)
    {
        if (TryGet(defaultKey) is { } direct) return direct;
        foreach (var key in ReadCommandKeys(command))
            if (TryGet(key) is { } actual) return actual;
        RefreshReverseHints(token);
        if (_reverseHints.TryGetValue(command, out var hints))
            foreach (var key in hints)
                if (TryGet(key) is { } actual) return actual;
        return null;

        string? TryGet(string key) =>
            TryNormalize(key, out var normalized) && ReadEffectiveKeyCommand(key) == command ? normalized : null;
    }

    internal ImmutableArray<string> GetKeys(int slot, int mainPage, bool pet, CancellationToken token, bool effective = false)
    {
        var keys = ImmutableArray.CreateBuilder<string>();
        var complete = true;
        foreach (var command in ButtonCommands(slot, mainPage, pet))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                foreach (var key in ReadCommandKeys(command))
                    if (TryNormalize(key, out var normalized) && !keys.Contains(normalized) &&
                        (!effective || ReadEffectiveKeyCommand(key) == command))
                        keys.Add(normalized);
            }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
            {
                complete = false;
                RefreshReverseHints(token);
                if (!_reverseHints.TryGetValue(command, out var hints)) continue;
                foreach (var key in hints)
                {
                    try
                    {
                        if ((effective ? ReadEffectiveKeyCommand(key) : ReadKeyCommand(key)) == command &&
                            TryNormalize(key, out var normalized) && !keys.Contains(normalized))
                            keys.Add(normalized);
                    }
                    catch (Exception issue) when (WowSkillMemory.IsReadIssue(issue)) { }
                }
            }
        }
        return complete || keys.Count != 0 ? keys.ToImmutable() : default;
    }

    private string[] ReadCommandKeys(string command)
    {
        var bytes = Encoding.UTF8.GetBytes(command);
        var layout = memory.Layout;
        var context = (byte)0;
        var rawCount = ReadUInt32LittleEndian(memory.Relative(layout.KeyCommandCount, 4));
        if (rawCount is not (0 or uint.MaxValue))
        {
            var countCommands = WowSkillMemory.BoundedCount(rawCount, 8192);
            var rows = WowSkillMemory.Pointer(memory.Relative(layout.KeyCommandRows, 8));
            context = FindKeyNode(rows, countCommands, command, minimumSize: 0x8C)?[0x8B] ?? 0;
            WowSkillMemory.Require(context <= 9, "技能栏绑定上下文超出范围。");
        }
        var table = memory.Relative(layout.KeyByCommand + (uint)context * 0x20, 16);
        var count = WowSkillMemory.BoundedCount(ReadUInt64LittleEndian(table), 16384);
        if (count == 0) return [];
        WowSkillMemory.Require(BitOperations.IsPow2(count), "快捷键哈希容量无效。");
        var buckets = WowSkillMemory.Pointer(table.AsSpan(8));
        var bucket = buckets + (Murmur(bytes) & ((uint)count - 1)) * 8;
        var pointer = memory.UInt64(bucket);
        HashSet<ulong> seen = [];
        while (pointer != 0)
        {
            WowSkillMemory.Require(seen.Add(pointer) && seen.Count <= 256, "快捷键哈希链无效。");
            var node = memory.Read(pointer, 0x58);
            var length = ReadUInt64LittleEndian(node.AsSpan(0x10));
            if (length == (ulong)bytes.Length &&
                memory.Read(WowSkillMemory.Pointer(node.AsSpan(8)), bytes.Length).AsSpan().SequenceEqual(bytes))
            {
                var size = WowSkillMemory.BoundedCount(ReadUInt64LittleEndian(node.AsSpan(0x50)), 64);
                if (size == 0) return [];
                var data = memory.Read(WowSkillMemory.Pointer(node.AsSpan(0x48)), size * 0x38);
                return Enumerable.Range(0, size)
                    .Select(i => memory.String(WowSkillMemory.Pointer(data.AsSpan(i * 0x38)), 128)).ToArray();
            }
            pointer = ReadUInt64LittleEndian(node);
        }
        return [];
    }

    private void RefreshReverseHints(CancellationToken token)
    {
        var tick = Environment.TickCount64;
        if (_lastScan is { } previous && tick - previous < 1000) return;
        _lastScan = tick;
        try
        {
            var (rows, count) = ReverseTable();
            var data = memory.Read(rows, count * 0x18);
            var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var bucket = data.AsSpan(i * 0x18);
                try
                {
                    foreach (var node in ReverseNodes(ReadUInt64LittleEndian(bucket[0x10..]), ReadInt32LittleEndian(bucket)))
                    {
                        var action = ReadUInt64LittleEndian(node.AsSpan(0x40));
                        if (action == 0) continue;
                        var command = memory.String(action, 192);
                        if (!command.Contains("BUTTON", StringComparison.OrdinalIgnoreCase) &&
                            command is not ("TARGETNEARESTENEMY" or "TARGETNEARESTFRIEND" or "INTERACTTARGET")) continue;
                        var key = memory.String(WowSkillMemory.Pointer(node.AsSpan(0x30)), 128);
                        var hash = Jenkins(Encoding.UTF8.GetBytes(key));
                        if (hash != ReadUInt32LittleEndian(node.AsSpan(0x28)) || hash % count != i) continue;
                        if (!found.TryGetValue(command, out var list)) found.Add(command, list = []);
                        list.Add(key);
                    }
                }
                catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { }
            }
            // Prior hints remain candidates after an incomplete scan. Each is independently looked up
            // before it may influence a dispatch.
            foreach (var entry in found)
                _reverseHints[entry.Key] = entry.Value.Concat(_reverseHints.GetValueOrDefault(entry.Key) ?? [])
                    .Distinct(StringComparer.Ordinal).Take(64).ToList();
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { }
    }

    private string? ReadKeyCommand(string key)
    {
        var (rows, count) = ReverseTable();
        return Command(FindKeyNode(rows, count, key));
    }

    private string? ReadEffectiveKeyCommand(string key)
    {
        var layout = memory.Layout;
        var raw = ReadUInt32LittleEndian(memory.Relative(layout.OverrideKeyCount, 4));
        if (raw is not (0 or uint.MaxValue))
        {
            var count = WowSkillMemory.BoundedCount(raw, 8192);
            var rows = WowSkillMemory.Pointer(memory.Relative(layout.OverrideKeyRows, 8));
            if (FindKeyNode(rows, count, key, minimumSize: 0x68) is { } row &&
                (WowSkillMemory.IsPointer(ReadUInt64LittleEndian(row.AsSpan(0x48))) &&
                    (ReadUInt64LittleEndian(row.AsSpan(0x48)) & 1) == 0 ||
                 WowSkillMemory.IsPointer(ReadUInt64LittleEndian(row.AsSpan(0x60))) &&
                    (ReadUInt64LittleEndian(row.AsSpan(0x60)) & 1) == 0))
                return null;
        }
        if (memory.Relative(layout.AlternateKeyFlag1, 1)[0] != 0 &&
            memory.Relative(layout.AlternateKeyFlag2, 1)[0] == 1 &&
            memory.Relative(layout.AlternateKeyFlag3, 1)[0] != 0)
        {
            var (rows, count) = ReverseTable(layout.AlternateKeys);
            if (FindKeyNode(rows, count, key) is { } row) return Command(row);
        }
        return ReadKeyCommand(key);
    }

    private string? Command(byte[]? node)
    {
        if (node is null) return null;
        var command = ReadUInt64LittleEndian(node.AsSpan(0x40));
        return command == 0 ? null : memory.String(command, 192);
    }

    private byte[]? FindKeyNode(ulong rows, int count, string key, int minimumSize = 0x48)
    {
        var hash = Jenkins(Encoding.UTF8.GetBytes(key));
        var bucket = memory.Read(rows + hash % (uint)count * 0x18, 0x18);
        foreach (var node in ReverseNodes(ReadUInt64LittleEndian(bucket.AsSpan(0x10)), ReadInt32LittleEndian(bucket), minimumSize))
        {
            if (ReadUInt32LittleEndian(node.AsSpan(0x28)) != hash ||
                memory.String(WowSkillMemory.Pointer(node.AsSpan(0x30)), 128) != key) continue;
            return node;
        }
        return null;
    }

    private (ulong Rows, int Count) ReverseTable(uint? rva = null)
    {
        var header = memory.Relative(rva ?? memory.Layout.CommandByKey, 0x50);
        var count = WowSkillMemory.BoundedCount(ReadUInt32LittleEndian(header.AsSpan(0x48)), 8192);
        WowSkillMemory.Require(count != 0, "实际按键表尚未初始化。");
        return (WowSkillMemory.Pointer(header.AsSpan(0x30)), count);
    }

    private IEnumerable<byte[]> ReverseNodes(ulong pointer, int link, int minimumSize = 0x48)
    {
        if (pointer == 0 || (pointer & 1) != 0) yield break;
        WowSkillMemory.Require(link is >= 0 and <= 0x100, "按键链表链接偏移无效。");
        HashSet<ulong> seen = [];
        while (pointer != 0 && (pointer & 1) == 0)
        {
            WowSkillMemory.Require(seen.Add(pointer) && seen.Count <= 256, "按键链表无效。");
            var node = memory.Read(pointer, Math.Max(minimumSize, link + 16));
            pointer = ReadUInt64LittleEndian(node.AsSpan(link + 8));
            yield return node;
        }
    }

    internal static IEnumerable<string> ButtonCommands(int slot, int activePage, bool pet)
    {
        if (pet)
        {
            if (slot is >= 1 and <= 10)
            {
                yield return $"BONUSACTIONBUTTON{slot}";
                yield return $"CLICK PetActionButton{slot}:LeftButton";
            }
            yield break;
        }
        var button = (slot - 1) % 12 + 1;
        var page = (slot - 1) / 12 + 1;
        if (page == activePage)
        {
            yield return $"ACTIONBUTTON{button}";
            yield return $"CLICK ActionButton{button}:LeftButton";
        }
        for (var index = 0; index < SideBars.Length; index++)
        {
            var bar = SideBars[index];
            if (bar.Page != page) continue;
            yield return $"MULTIACTIONBAR{index + 1}BUTTON{button}";
            yield return $"CLICK MultiBar{bar.Frame}Button{button}:LeftButton";
        }
    }

    internal static IEnumerable<int> PlayerButtonSlots(int activePage)
    {
        for (var slot = (activePage - 1) * 12 + 1; slot <= activePage * 12; slot++) yield return slot;
        foreach (var bar in SideBars)
        {
            if (bar.Page == activePage) continue;
            for (var slot = (bar.Page - 1) * 12 + 1; slot <= bar.Page * 12; slot++) yield return slot;
        }
    }

    internal static bool TryNormalize(string raw, out string key)
    {
        var separator = raw.IndexOf('-');
        var prefix = separator > 0 ? raw[..separator] switch
        {
            "CTRL" => "Ctrl+", "ALT" => "Alt+", "SHIFT" => "Shift+", _ => ""
        } : "";
        var primary = prefix.Length != 0 ? raw[(separator + 1)..] : raw;
        primary = primary switch
        {
            [>= '0' and <= '9'] => "D" + primary,
            "-" => "OemMinus", "=" => "OemPlus", "[" => "OemOpenBrackets", "]" => "OemCloseBrackets",
            "," => "OemComma", "." => "OemPeriod", "/" => "OemQuestion", "SPACE" => "Space",
            "TAB" => "Tab", "ENTER" => "Enter", "ESCAPE" => "Escape", "BACKSPACE" => "Back",
            _ => primary
        };
        key = prefix + primary;
        return KmBoxNetKeyboardInput.SupportsKey(key);
    }

    internal static ulong Murmur(ReadOnlySpan<byte> bytes)
    {
        const ulong c1 = 0x87c37b91114253d5, c2 = 0x4cf5ad432745937f;
        ulong a = 0, b = 0;
        var length = (ulong)bytes.Length;
        while (bytes.Length >= 16)
        {
            a ^= BitOperations.RotateLeft(ReadUInt64LittleEndian(bytes) * c1, 31) * c2;
            a = (BitOperations.RotateLeft(a, 27) + b) * 5 + 0x52dce729;
            b ^= BitOperations.RotateLeft(ReadUInt64LittleEndian(bytes[8..]) * c2, 33) * c1;
            b = (BitOperations.RotateLeft(b, 31) + a) * 5 + 0x38495ab5;
            bytes = bytes[16..];
        }
        if (bytes.Length > 8) b ^= BitOperations.RotateLeft(Pack(bytes[8..]) * c2, 33) * c1;
        if (!bytes.IsEmpty) a ^= BitOperations.RotateLeft(Pack(bytes[..Math.Min(8, bytes.Length)]) * c1, 31) * c2;
        a ^= length;
        b ^= length;
        a += b;
        b += a;
        return WowSkillMemory.Mix(a) + WowSkillMemory.Mix(b);
    }

    internal static uint Jenkins(ReadOnlySpan<byte> bytes)
    {
        uint a = 0x9e3779b9, b = a, c = 0;
        var length = (uint)bytes.Length;
        while (bytes.Length >= 12)
        {
            a += (uint)Pack(bytes[..4], key: true);
            b += (uint)Pack(bytes[4..8], key: true);
            c += (uint)Pack(bytes[8..12], key: true);
            Mix(ref a, ref b, ref c);
            bytes = bytes[12..];
        }
        a += (uint)Pack(bytes[..Math.Min(4, bytes.Length)], key: true);
        if (bytes.Length > 4) b += (uint)Pack(bytes[4..Math.Min(8, bytes.Length)], key: true);
        if (bytes.Length > 8) c += (uint)(Pack(bytes[8..], key: true) << 8);
        c += length;
        Mix(ref a, ref b, ref c);
        return c;
    }

    private static ulong Pack(ReadOnlySpan<byte> bytes, bool key = false)
    {
        ulong value = 0;
        for (var index = 0; index < bytes.Length; index++)
        {
            var b = bytes[index];
            if (key) b = b switch
            {
                >= (byte)'a' and <= (byte)'z' => (byte)(b - 32),
                (byte)'/' => (byte)'\\',
                _ => b
            };
            value |= (ulong)b << (8 * index);
        }
        return value;
    }

    private static void Mix(ref uint a, ref uint b, ref uint c)
    {
        a = (a - b - c) ^ (c >> 13); b = (b - c - a) ^ (a << 8); c = (c - a - b) ^ (b >> 13);
        a = (a - b - c) ^ (c >> 12); b = (b - c - a) ^ (a << 16); c = (c - a - b) ^ (b >> 5);
        a = (a - b - c) ^ (c >> 3); b = (b - c - a) ^ (a << 10); c = (c - a - b) ^ (b >> 15);
    }
}
