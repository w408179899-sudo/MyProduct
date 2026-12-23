using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowRecoveryUi
{
    // 71619 FontString.GetTextColor. Verify the default-color branch, RGB load and alpha load.
    private uint? _fontColorOffset;

    internal static uint ResolveFontColorOffset(ReadOnlySpan<byte> code)
    {
        Require(code.Length == 41 &&
            code[..24].SequenceEqual(Convert.FromHexString("488B7D40F68777010000027409C74538FFFFFFFFEB1E8B87")) &&
            code[28..].SequenceEqual(Convert.FromHexString("8945380FB6877401000088453B")),
            "快捷键颜色读取指令不匹配。");
        var offset = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(code[24..]);
        Require(offset is >= 0x100 and <= 0x170, "快捷键颜色偏移异常。");
        return offset;
    }

    internal bool? ReadHunterRange(int slot, int page)
    {
        var offset = _fontColorOffset ??= ResolveFontColorOffset(memory.Relative(0x970D0C, 41));
        var script = ReadFrameScript();
        foreach (var (command, name) in WowActionBindings.Buttons(slot, page, false))
        {
            var frame = Get(script.Globals, name);
            if (frame.Kind != TableType || !ReadRect(Native(frame.Address)).Visible) continue;
            var action = Get(frame.Address, "action");
            var binding = Get(frame.Address, "bindingAction");
            Require(action == (Number, BitConverter.DoubleToUInt64Bits(slot)) &&
                binding.Kind == String && Text(binding) == command, "远程技能栏槽位发生变化。");
            var hotkey = Get(frame.Address, "HotKey");
            if (hotkey.Kind != TableType) continue;
            var font = Native(hotkey.Address);
            if (!ReadRect(font).Visible) continue;
            var color = memory.ReadUncached(font + offset, (int)(0x178 - offset));
            Require(ReadFrameScript() == script && Get(script.Globals, name) == frame &&
                Get(frame.Address, "action") == action && Get(frame.Address, "HotKey") == hotkey &&
                Native(hotkey.Address) == font && ReadRect(font).Visible &&
                memory.ReadUncached(font + offset, color.Length).AsSpan().SequenceEqual(color),
                "远程技能快捷键正在变化。");
            if ((color[^1] & 2) != 0 || color[^4] == 0) continue;
            return (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(color) & 0xFFFFFF) switch
            {
                0xFF2020 => false,
                0xCCCCCC => true,
                _ => null
            };
        }
        return null;
    }

    internal string? ReadActionButtonHotkey(string frameName, string command, int slot)
    {
        var (state, globals) = ReadFrameScript();
        var frame = Get(globals, frameName);
        if (frame.Kind != TableType) return null;
        var action = Get(frame.Address, "action");
        if (action != (Number, BitConverter.DoubleToUInt64Bits(slot))) return null;
        var binding = Get(frame.Address, "bindingAction");
        if (binding.Kind != String || Text(binding) != command) return null;
        var hotkey = Get(frame.Address, "HotKey");
        if (hotkey.Kind != TableType) return null;
        var button = Native(frame.Address);
        var font = Native(hotkey.Address);
        if (!ReadRect(button).Visible || !ReadRect(font).Visible) return null;
        var key = ReadLabel(memory, font, maximum: 32);
        if (key.Length == 0) return null;
        Require(ReadFrameScript() == (state, globals) && Get(globals, frameName) == frame &&
            Get(frame.Address, "action") == action && Get(frame.Address, "bindingAction") == binding &&
            Get(frame.Address, "HotKey") == hotkey && ReadRect(button).Visible && ReadRect(font).Visible &&
            key == ReadLabel(memory, font, maximum: 32), "快捷栏按钮或热键在读取期间变化。");
        return key;
    }
}
