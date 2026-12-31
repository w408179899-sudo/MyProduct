using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal readonly record struct CommandKeyObservation(string? Key, bool Observed)
{
    internal static CommandKeyObservation Unbound => new(null, true);
}

internal sealed class WowActionBindings(WowSkillMemory memory)
{
    private static readonly (int Page, string Frame)[] SideBars =
        [(6, "BottomLeft"), (5, "BottomRight"), (4, "Right"), (3, "Left"), (13, "5"), (14, "6"), (15, "7")];
    private Dictionary<string, List<string>> _reverseHints = new(StringComparer.Ordinal);
    internal IReadOnlySet<string> ConfirmedNonButtonKeys { get; private set; } = new HashSet<string>();
    private long? _lastScan;
    private bool _reverseComplete;
    private Exception? _reverseReadError;
    private WowRecoveryUi? _actionBar;

    internal CommandKeyObservation ObserveCommandKey(string command, string defaultKey, CancellationToken token)
    {
        var verified = true;
        if (TryGet(defaultKey) is { } direct) return new(direct, true);
        var forward = true;
        try
        {
            foreach (var key in ReadCommandKeys(command))
                if (TryGet(key) is { } actual) return new(actual, true);
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { forward = false; }
        RefreshReverseHints(token);
        if (_reverseHints.TryGetValue(command, out var hints))
            foreach (var key in hints)
                if (TryGet(key) is { } actual) return new(actual, true);
        return new(null, verified && (forward || _reverseComplete));

        string? TryGet(string key)
        {
            token.ThrowIfCancellationRequested();
            try { return TryNormalize(key, out var normalized) && ReadEffectiveKeyCommand(key) == command ? normalized : null; }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { verified = false; return null; }
        }
    }

    internal (ImmutableArray<string> Keys, bool Complete) ObserveKeys(int slot, int mainPage, bool pet,
        CancellationToken token, Dictionary<string, string?>? confirmedCommands = null,
        Action<string, Exception?>? reportIncomplete = null)
    {
        var keys = ImmutableArray.CreateBuilder<string>();
        var complete = true;
        string? failedStep = null;
        Exception? readError = null;
        foreach (var command in ButtonCommands(slot, mainPage, pet))
        {
            token.ThrowIfCancellationRequested();
            var countBefore = keys.Count;
            var forwardComplete = true;
            try
            {
                forwardComplete = ConfirmKeys(command, ReadCommandKeys(command));
            }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
            {
                forwardComplete = false;
                RecordReadError("forward_key_table", error);
            }
            if (confirmedCommands is not null || !forwardComplete || keys.Count == countBefore)
            {
                if (confirmedCommands is null) RefreshReverseHints(token);
                var readable = ConfirmKeys(command, _reverseHints.GetValueOrDefault(command) ?? []);
                forwardComplete = readable && (_reverseComplete || forwardComplete && keys.Count != countBefore);
            }
            complete &= forwardComplete;
        }
        if (keys.Count == 0 && !complete && !pet && mainPage > 0)
        {
            // A missed scan bucket can become readable before the next full scan.
            // The slot only chooses a probe. Require the effective command, including
            // any override, and never mark the rest of the table complete.
            if (slot > 0 && (slot - 1) / 12 + 1 == mainPage)
            {
                var index = (slot - 1) % 12;
                var candidate = "1234567890-="[index].ToString();
                foreach (var command in ButtonCommands(slot, mainPage, false))
                {
                    token.ThrowIfCancellationRequested();
                    if (!ConfirmKeys(command, [candidate]) || keys.Count != 0) break;
                }
                if (keys.Count != 0) return (keys.ToImmutable(), false);
            }
            foreach (var (command, frame) in Buttons(slot, mainPage, pet))
            {
                token.ThrowIfCancellationRequested();
                if (ReadDisplayedKey(slot, command, frame, confirmedCommands) is not { } key) continue;
                keys.Add(key);
                break;
            }
        }
        if (keys.Count == 0 && !complete)
            reportIncomplete?.Invoke(failedStep ?? "reverse_key_table", readError ?? _reverseReadError);
        return (keys.ToImmutable(), complete);

        void RecordReadError(string step, Exception error)
        {
            if (reportIncomplete is null || readError is not null) return;
            failedStep = step;
            readError = error;
        }

        bool ConfirmKeys(string command, IEnumerable<string> candidates)
        {
            var readable = true;
            foreach (var key in candidates)
            {
                if (!TryNormalize(key, out var normalized) || keys.Contains(normalized)) continue;
                try
                {
                    if (confirmedCommands is null || !confirmedCommands.TryGetValue(key, out var effective))
                    {
                        effective = ReadEffectiveKeyCommand(key);
                        if (confirmedCommands is not null) confirmedCommands[key] = effective;
                    }
                    if (effective == command) keys.Add(normalized);
                }
                catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
                {
                    readable = false;
                    RecordReadError("effective_key_command", error);
                }
            }
            return readable;
        }
    }

    private string? ReadDisplayedKey(int slot, string command, string frame, Dictionary<string, string?>? confirmedCommands)
    {
        try
        {
            if (!UsesNormalKeys()) return null;
            var label = (_actionBar ??= new(memory)).ReadActionButtonHotkey(frame, command, slot);
            if (label is null || !IsPlainHotkey(label) || !TryNormalize(label, out var key)) return null;

            // A visible button proves a binding when the table could not be read. An observed
            // conflicting mapping takes precedence over the label.
            var click = $"CLICK {frame}:LeftButton";
            if (confirmedCommands?.GetValueOrDefault(label) is { } known && known != command && known != click)
                return null;
            try
            {
                var current = ReadKeyCommand(label);
                if (current is null ? _reverseComplete : current != command && current != click) return null;
            }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { }

            if (!UsesNormalKeys()) return null;
            if (confirmedCommands is not null) confirmedCommands[label] = command;
            return key;
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { return null; }
    }

    private bool UsesNormalKeys() => ReadUInt32LittleEndian(memory.Relative(memory.Layout.OverrideKeyCount, 4))
        is (0 or uint.MaxValue) && !HasAlternateKeys();

    private static bool IsPlainHotkey(string text) =>
        text is [>= '0' and <= '9' or >= 'A' and <= 'Z' or '-' or '=' or '[' or ']' or ',' or '.' or '/'] ||
        text is ['F', >= '1' and <= '9'] or ['F', '1', >= '0' and <= '2'];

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
                var data = memory.Read(WowSkillMemory.Pointer(node.AsSpan(0x48)), (size - 1) * 0x38 + sizeof(ulong));
                return Enumerable.Range(0, size)
                    .Select(i => memory.String(WowSkillMemory.Pointer(data.AsSpan(i * 0x38)), 128)).ToArray();
            }
            pointer = ReadUInt64LittleEndian(node);
        }
        return [];
    }

    internal void RefreshReverseHints(CancellationToken token, bool force = false)
    {
        var tick = Environment.TickCount64;
        if (!force && _lastScan is { } previous && tick - previous < 1000) return;
        var found = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var nonButtonKeys = new HashSet<string>(StringComparer.Ordinal);
        var useBaseForUnbind = false;
        _reverseReadError = null;
        _reverseComplete = CaptureReverseHints(null);
        try
        {
            if (HasAlternateKeys()) _reverseComplete &= CaptureReverseHints(memory.Layout.AlternateKeys);
            else useBaseForUnbind = true;
        }
        catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
        {
            _reverseComplete = false;
            _reverseReadError ??= error;
        }
        if (_reverseComplete) _reverseHints = found;
        else
        {
            foreach (var entry in found)
                _reverseHints[entry.Key] = entry.Value.Concat(_reverseHints.GetValueOrDefault(entry.Key) ?? [])
                    .Distinct(StringComparer.Ordinal).ToList();
        }
        ConfirmedNonButtonKeys = useBaseForUnbind ? nonButtonKeys : new HashSet<string>();
        _lastScan = Environment.TickCount64;

        bool CaptureReverseHints(uint? table)
        {
            try
            {
                const int bucketSize = 0x18;
                const int batchSize = 64;
                var (rows, count) = ReverseTable(table);
                var complete = true;
                for (var start = 0; start < count; start += batchSize)
                {
                    token.ThrowIfCancellationRequested();
                    var length = Math.Min(batchSize, count - start);
                    var address = rows + (uint)(start * bucketSize);
                    byte[]? batch = null;
                    try { batch = memory.Read(address, length * bucketSize); }
                    catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { }
                    for (var offset = 0; offset < length; offset++)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var bucket = batch is null
                                ? memory.Read(address + (uint)(offset * bucketSize), bucketSize).AsSpan()
                                : batch.AsSpan(offset * bucketSize, bucketSize);
                            complete &= ReadHints(bucket, start + offset, count, table is null);
                        }
                        catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
                        {
                            complete = false;
                            _reverseReadError ??= error;
                        }
                    }
                }
                if (ReverseTable(table) == (rows, count)) return complete;
            }
            catch (Exception error) when (WowSkillMemory.IsReadIssue(error)) { _reverseReadError ??= error; }
            if (table is null) nonButtonKeys.Clear();
            return false;
        }

        bool ReadHints(ReadOnlySpan<byte> bucket, int index, int count, bool baseTable)
        {
            var complete = true;
            foreach (var node in ReverseNodes(ReadUInt64LittleEndian(bucket[0x10..]), ReadInt32LittleEndian(bucket)))
            {
                try
                {
                    var name = ReadUInt64LittleEndian(node.AsSpan(0x30));
                    if (name == 0) continue;
                    var key = memory.String(name, 128);
                    var hash = Jenkins(Encoding.UTF8.GetBytes(key));
                    WowSkillMemory.Require(hash == ReadUInt32LittleEndian(node.AsSpan(0x28)) && hash % count == index,
                        "按键哈希项与所属位置不一致。");
                    var command = Command(node);
                    if (command?.Contains("BUTTON", StringComparison.OrdinalIgnoreCase) == true ||
                        command is "TARGETNEARESTENEMY" or "TARGETNEARESTFRIEND")
                    {
                        if (!found.TryGetValue(command, out var list)) found.Add(command, list = []);
                        if (!list.Contains(key)) list.Add(key);
                    }
                    else if (baseTable && TryNormalize(key, out var normalized)) nonButtonKeys.Add(normalized);
                }
                catch (Exception error) when (WowSkillMemory.IsReadIssue(error))
                {
                    complete = false;
                    _reverseReadError ??= error;
                }
            }
            return complete;
        }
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
        if (HasAlternateKeys())
        {
            var (rows, count) = ReverseTable(layout.AlternateKeys);
            if (FindKeyNode(rows, count, key) is { } row) return Command(row);
        }
        return ReadKeyCommand(key);
    }

    private bool HasAlternateKeys()
    {
        var layout = memory.Layout;
        return memory.Relative(layout.AlternateKeyFlag1, 1)[0] != 0 &&
            memory.Relative(layout.AlternateKeyFlag2, 1)[0] == 1 &&
            memory.Relative(layout.AlternateKeyFlag3, 1)[0] != 0;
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
        var header = memory.Relative((rva ?? memory.Layout.CommandByKey) + 0x30, 0x1C);
        var count = WowSkillMemory.BoundedCount(ReadUInt32LittleEndian(header.AsSpan(0x18)), 8192);
        WowSkillMemory.Require(count != 0, "实际按键表尚未初始化。");
        return (WowSkillMemory.Pointer(header), count);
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
        foreach (var (command, frame) in Buttons(slot, activePage, pet))
        {
            yield return command;
            yield return $"CLICK {frame}:LeftButton";
        }
    }

    internal static IEnumerable<(string Command, string Frame)> Buttons(int slot, int activePage, bool pet)
    {
        if (pet)
        {
            if (slot is >= 1 and <= 10)
                yield return ($"BONUSACTIONBUTTON{slot}", $"PetActionButton{slot}");
            yield break;
        }
        var button = (slot - 1) % 12 + 1;
        var page = (slot - 1) / 12 + 1;
        if (page == activePage)
            yield return ($"ACTIONBUTTON{button}", $"ActionButton{button}");
        for (var index = 0; index < SideBars.Length; index++)
        {
            var bar = SideBars[index];
            if (bar.Page != page) continue;
            yield return ($"MULTIACTIONBAR{index + 1}BUTTON{button}", $"MultiBar{bar.Frame}Button{button}");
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
