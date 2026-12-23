using System.Drawing;
using System.Text;
using Wow.Application.Input;
using Wow.Core.Hunting;
using Wow.Core.Skills;
using static System.Buffers.Binary.BinaryPrimitives;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed record RecoveryButton(int Slot, Rectangle Bounds);

internal sealed record HuntRecoveryUi(SkillGameSession Session, CursorSnapshot Cursor,
    RecoveryButton? ReleaseSpirit = null, RecoveryButton? ReclaimCorpse = null, RecoveryButton? SpiritHealer = null,
    RecoveryButton? SpiritHealerOption = null, bool GossipOpen = false, bool PopupOpen = false,
    RecoveryButton? SpiritHealerWarning = null)
{
    internal RecoveryButton? Button(HuntInput action) => action switch
    {
        HuntInput.ReleaseSpirit => ReleaseSpirit,
        HuntInput.ReclaimCorpse => ReclaimCorpse,
        HuntInput.ConfirmSpiritHealer => SpiritHealer,
        HuntInput.SelectSpiritHealerOption => SpiritHealerOption,
        HuntInput.AcceptSpiritHealerWarning => SpiritHealerWarning,
        _ => null
    };
}

internal sealed partial class WowRecoveryUi(WowSkillMemory memory)
{
    private const int NodeSize = 0x38;
    private const byte Nil = 0;
    private const byte Boolean = 1;
    private const byte LightUserData = 2;
    private const byte Number = 3;
    private const byte String = 4;
    private const byte TableType = 5;
    private const byte Function = 6;
    private const int ValueSize = 0x18;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // FrameScript state, physical display size and cursor coordinate accessors.
    private readonly uint _script = Resolve(memory, 0x6C42C0, "48895C2408574883EC30488B3D", "0FB6DA488BD1488BCF");
    private readonly uint _screen = Resolve(memory, 0x1A89AD2, "488B15", "488D45E833DB488945E8");
    private readonly uint _cursor = Resolve(memory, 0x152939E, "488B05", "48894DD0C645D800C745DCFFFFFFFF");

    internal HuntRecoveryUi Read(SkillGameSession session, CancellationToken token, bool includeGossip = false)
    {
        var (state, globals, viewport) = ReadViewport();
        var shown = ShownDialogs(globals);

        RecoveryButton? release = null, reclaim = null, spiritHealer = null, spiritHealerWarning = null;
        for (var slot = 1; slot <= 4; slot++)
        {
            token.ThrowIfCancellationRequested();
            var name = $"StaticPopup{slot}";
            var dialog = Get(globals, name);
            if (dialog.Kind != TableType || !shown.Contains(dialog.Address)) continue;
            var table = Table(dialog);
            var which = Get(table, "which");
            if (which.Kind != String) continue;
            var kind = Text(which);
            var healer = kind is "XP_LOSS" or "XP_LOSS_NO_SICKNESS" or "XP_LOSS_NO_SICKNESS_NO_DURABILITY";
            if (!healer && kind is not ("DEATH" or "RECOVER_CORPSE")) continue;
            if (Get(table, "acceptDelay").Kind != Nil || !ReadRect(Native(table)).Visible) continue;
            var data = kind == "XP_LOSS" ? Get(table, "data") : default;

            var button = Table(Get(globals, name + "Button1"));
            var geometry = ReadRect(Native(button));
            if (!geometry.Visible) continue;
            var label = ReadLabel(memory, Native(Table(Get(button, "Text"))));
            var expected = Text(Get(globals, kind == "DEATH" ? "DEATH_RELEASE" : "ACCEPT"));
            if (label != expected || label.Length == 0) continue;
            var hit = viewport.Hit(geometry);
            Require(!hit.IsEmpty, "复活按钮矩形无效。");
            Require(Get(table, "which") == which && ReadRect(Native(button)) == geometry, "复活弹窗正在变化。");
            if (kind == "XP_LOSS")
            {
                // The first Accept clears data while keeping the same dialog and button visible.
                Require(Get(table, "data") == data, "灵魂医者确认阶段正在变化。");
                if (data.Kind == Nil || data.Kind == Boolean && (uint)data.Address == 0) spiritHealer = new(slot, hit);
                else spiritHealerWarning = new(slot, hit);
            }
            else if (healer) spiritHealer = new(slot, hit);
            else if (kind == "DEATH") release = new(slot, hit);
            else reclaim = new(slot, hit);
        }
        var gossip = includeGossip && shown.Length == 0 ? ReadSpiritHealerGossip(globals, viewport, token) : default;
        Require(ReadUInt64LittleEndian(memory.Relative(_script, 8)) == state && shown.AsSpan().SequenceEqual(ShownDialogs(globals)),
            "游戏 UI 弹窗列表已变化。");
        return new(session, viewport.Cursor, release, reclaim, spiritHealer, gossip.Button, gossip.Open, shown.Length != 0,
            spiritHealerWarning);
    }

    private (ulong State, ulong Globals) ReadFrameScript()
    {
        var state = Pointer(memory.Relative(_script, 8));
        var environment = memory.Read(state + 0x90, 16);
        Require(environment[8] == TableType, "游戏 UI 全局表类型不匹配。");
        return (state, Pointer(environment));
    }

    internal CursorSnapshot ReadTrackingCursor()
    {
        var (state, globals, viewport) = ReadViewport();
        Require(ReadFrameScript() == (state, globals), "吸附光标所在界面已变化。");
        return viewport.Cursor;
    }

    private (ulong State, ulong Globals, UiViewport Viewport) ReadViewport()
    {
        var (state, globals) = ReadFrameScript();
        return (state, globals, ReadViewport(Table(Get(globals, "UIParent"))));
    }

    private UiViewport ReadViewport(ulong rootTable)
    {
        var root = ReadRect(Native(rootTable));
        var render = Pointer(memory.Relative(_screen, 8));
        var renderer = memory.Read(render, 0x48);
        var display = ReadUInt64LittleEndian(renderer.AsSpan(0x18));
        var extent = display == 0 ? ReadUInt32LittleEndian(renderer.AsSpan(0x44))
            : ReadUInt32LittleEndian(memory.Read(display + 0xC, 4));
        if (display != 0 && extent >> 16 == 0) extent = ReadUInt32LittleEndian(renderer.AsSpan(0x40));
        var bounds = new Rectangle(0, 0, (int)(extent & 0xFFFF), (int)(extent >> 16));
        Require(bounds.Width is >= 320 and <= 16384 && bounds.Height is >= 200 and <= 16384 && root.Width > 0 && root.Height > 0,
            "游戏 UI 视口无效。");
        var pointer = Pointer(memory.Relative(_cursor, 8));
        var cursor = memory.Read(pointer + 0xE38, 8);
        return new(root, bounds, ReadSingleLittleEndian(cursor), ReadSingleLittleEndian(cursor.AsSpan(4)));
    }

    private ulong[] ShownDialogs(ulong globals)
    {
        // The active popup list is the sole upvalue of this build's lookup function.
        var function = Get(globals, "StaticPopup_FindVisible");
        Require(function.Kind == Function, "找不到游戏弹窗列表入口。");
        var closure = memory.Read(function.Address, 0x40);
        Require(closure[0x12] == 0 && closure[0x13] == 1, "游戏弹窗列表入口布局变化。");
        var upvalue = memory.Read(Pointer(closure.AsSpan(0x38)), 0x20);
        var value = memory.Read(Pointer(upvalue.AsSpan(0x18)), ValueSize);
        return ReadShownDialogArray(memory, Table((value[8], ReadUInt64LittleEndian(value))));
    }

    internal static ulong[] ReadShownDialogArray(WowSkillMemory memory, ulong address)
    {
        var list = memory.Read(address, 0x48);
        var count = BoundedCount(ReadUInt32LittleEndian(list.AsSpan(0x40)), 32);
        if (count == 0) return [];
        // The metatable at +0x18 can be null even when the value array is populated.
        var array = memory.Read(Pointer(list.AsSpan(0x20)), count * ValueSize);
        var shown = new List<ulong>(count);
        for (var index = 0; index < count; index++)
        {
            var item = array.AsSpan(index * ValueSize, ValueSize);
            if (item[8] == Nil) break;
            shown.Add(Table((item[8], ReadUInt64LittleEndian(item))));
        }
        return shown.ToArray();
    }

    private (byte Kind, ulong Address) Get(ulong table, string key)
    {
        // Read the Lua string-key bucket without executing any client code.
        var bytes = Encoding.ASCII.GetBytes(key);
        var hash = (uint)bytes.Length;
        var step = (bytes.Length >> 5) + 1;
        for (var i = bytes.Length; i >= step; i -= step) hash ^= (hash << 5) + (hash >> 2) + bytes[i - 1];
        var (start, count) = Nodes(table);
        var node = start + (hash & (count - 1)) * NodeSize;
        for (var hop = 0; node != 0 && hop < 64; hop++)
        {
            Require(node >= start && node < start + count * NodeSize && (node - start) % NodeSize == 0, "游戏 UI 字段链无效。");
            var entry = memory.Read(node, NodeSize);
            if (entry[0x20] == String && Text((String, Pointer(entry.AsSpan(0x18)))) == key)
                return (entry[8], ReadUInt64LittleEndian(entry));
            node = ReadUInt64LittleEndian(entry.AsSpan(0x30));
        }
        Require(node == 0, "游戏 UI 字段链超限。");
        return default;
    }

    private ulong Native(ulong table)
    {
        // The UI wrapper keeps the native object in its numeric key zero.
        const int keyPrefixSize = 0x21;
        var (start, count) = Nodes(table);
        Require(count <= 512, "游戏 UI 控件表超限。");
        // Only the key and value are needed. The last node's unused tail can cross a DMA page boundary.
        var nodes = memory.Read(start, ((int)count - 1) * NodeSize + keyPrefixSize);
        for (var i = 0; i < nodes.Length; i += NodeSize)
        {
            var entry = nodes.AsSpan(i, keyPrefixSize);
            if (entry[8] == LightUserData && entry[0x20] == Number && ReadUInt64LittleEndian(entry[0x18..]) == 0)
                return Pointer(entry);
        }
        throw new InvalidDataException("游戏 UI 控件缺少原生对象。");
    }

    private (ulong Start, uint Count) Nodes(ulong table)
    {
        var header = memory.Read(table, 0x30);
        Require(header[0x10] == TableType && header[0x13] <= 18, "游戏 UI 哈希表无效。");
        return (Pointer(header.AsSpan(0x28)), 1u << header[0x13]);
    }

    private static ulong Table((byte Kind, ulong Address) value)
    {
        Require(value.Kind == TableType && IsPointer(value.Address), "游戏 UI 控件表无效。");
        return value.Address;
    }

    private string Text((byte Kind, ulong Address) value)
    {
        Require(value.Kind == String, "游戏 UI 字符串类型无效。");
        var header = memory.Read(value.Address, 0x20);
        Require(header[0x10] == String, "游戏 UI 字符串对象无效。");
        var length = ReadUInt64LittleEndian(header.AsSpan(0x18));
        return length <= 256 ? Utf8.GetString(memory.Read(value.Address + 0x20, (int)length)) : "";
    }

    internal static string ReadLabel(WowSkillMemory memory, ulong font, int maximum = 96)
    {
        var text = memory.UInt64(font + 0x1E8);
        return text == 0 ? "" : memory.String(text, maximum);
    }

    private UiRect ReadRect(ulong frame)
    {
        var bytes = memory.Read(frame, 0x50);
        var flags = ReadUInt16LittleEndian(bytes.AsSpan(0x10));
        return new(ReadSingleLittleEndian(bytes.AsSpan(0x44)), ReadSingleLittleEndian(bytes.AsSpan(0x4C)),
            ReadSingleLittleEndian(bytes.AsSpan(0x40)), ReadSingleLittleEndian(bytes.AsSpan(0x48)), (flags & 0x120) == 0x20);
    }

    private static uint Resolve(WowSkillMemory memory, uint rva, string before, string after)
    {
        var prefix = Convert.FromHexString(before);
        var suffix = Convert.FromHexString(after);
        var instructionEnd = prefix.Length + 4;
        var bytes = memory.Relative(rva, instructionEnd + suffix.Length);
        Require(bytes.AsSpan(0, prefix.Length).SequenceEqual(prefix) && bytes.AsSpan(instructionEnd).SequenceEqual(suffix),
            $"复活 UI 特征码未匹配 {WowClientOffsets.Current.SourceBuild.Revision}。");
        return checked((uint)(rva + instructionEnd + ReadInt32LittleEndian(bytes.AsSpan(prefix.Length))));
    }

    private readonly record struct UiRect(float Left, float Right, float Bottom, float Top, bool Visible)
    {
        internal float Width => Right - Left;
        internal float Height => Top - Bottom;
    }

    private readonly record struct UiViewport(UiRect Root, Rectangle Bounds, float CursorX, float CursorY)
    {
        internal CursorSnapshot Cursor => new(Pixels(CursorX, CursorY), Bounds);

        internal Rectangle Hit(UiRect rect)
        {
            if (!rect.Visible || rect.Width <= 0 || rect.Height <= 0) return Rectangle.Empty;
            var start = Pixels(rect.Left, rect.Top);
            var end = Pixels(rect.Right, rect.Bottom);
            var hit = Rectangle.FromLTRB(start.X, start.Y, end.X, end.Y);
            return hit.Width > 0 && hit.Height > 0 && Bounds.Contains(hit) ? hit : Rectangle.Empty;
        }

        internal static bool ValidPoint(float x, float y) =>
            float.IsFinite(x) && float.IsFinite(y) && Math.Abs(x) < 10 && Math.Abs(y) < 10;

        private Point Pixels(float x, float y)
        {
            Require(ValidPoint(x, y), "游戏 UI 坐标非法。");
            return new((int)MathF.Round((x - Root.Left) * Bounds.Width / Root.Width),
                (int)MathF.Round((Root.Top - y) * Bounds.Height / Root.Height));
        }
    }
}
