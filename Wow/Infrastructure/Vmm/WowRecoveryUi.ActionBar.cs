using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class WowRecoveryUi
{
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
