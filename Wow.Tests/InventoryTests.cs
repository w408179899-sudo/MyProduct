using Wow.Core.Diagnostics;
using Wow.Core.Hunting;
using Wow.Core.Inventory;
using Wow.Core.Skills;
using Wow.Infrastructure.Vmm;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Wow.Tests;

internal static class InventoryTests
{
    internal static void ReadsBagsWithUnmappedTradeAndMailFrames() => VerifyUi(shortNodeTail: false);

    internal static void ReadsNativeControlWithShortNodeTail() => VerifyUi(shortNodeTail: true);

    internal static void ReadsRepairWithoutGoodsLayout() => VerifyUi(shortNodeTail: false, repairOnly: true);

    internal static void ReadsTaxiGossipDiagnostics() => VerifyUi(shortNodeTail: false, taxiGossip: true);
    internal static void ReadsTaxiButtonSlotDiagnostics() => VerifyUi(shortNodeTail: false, taxiMap: true);
    internal static void ReadsActionBarHotkeyDuringBindingShortRead() => VerifyUi(shortNodeTail: false, actionBar: true);

    internal static void FieldPanels() => VerifyUi(false, scenario: "field");
    internal static void SelectionPanels() => VerifyUi(false, scenario: "selection");
    internal static void ShortcutPanels() => VerifyUi(false, scenario: "shortcut");
    internal static void ClosedAuction() => VerifyUi(false, scenario: "auction");
    internal static void HiddenExitPopup() => VerifyUi(false, scenario: "exit");

    private static void VerifyUi(bool shortNodeTail, bool repairOnly = false, bool taxiGossip = false, bool taxiMap = false,
        bool actionBar = false, string? scenario = null)
    {
        const ulong module = 0x10000, heap = 0x40000000;
        const int nodeSize = 0x38;
        const ulong shortNodes = heap + 0xC410, pageEnd = heap + 0xE000;
        var bytes = new byte[0x10000];
        var instructions = new Dictionary<ulong, byte[]>();
        uint next = 0;
        var state = Allocate(0x100);
        var render = Allocate(0x50);
        var cursor = Allocate(0xE40);
        Code(0x6C42C0, "48895C2408574883EC30488B3D", "0FB6DA488BD1488BCF", 0x2000);
        Code(0x1A89AD2, "488B15", "488D45E833DB488945E8", 0x2010);
        Code(0x152939E, "488B05", "48894DD0C645D800C745DCFFFFFFFF", 0x2020);
        Code(0x131E177, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF", 0x2030);
        instructions[module + 0x2000] = BitConverter.GetBytes(state);
        instructions[module + 0x2010] = BitConverter.GetBytes(render);
        instructions[module + 0x2020] = BitConverter.GetBytes(cursor);
        instructions[module + 0x2030] = [0];
        WriteUInt32LittleEndian(At(render + 0x44, 4), (720u << 16) | 1280u);

        var trade = Table(0x50000000);
        var mail = Table(0x50001000);
        var panels = Table(0);
        Set(panels, "GetUIPanel", 6, Closure(Table(0)));
        var buttonFrame = Frame();
        var button = Table(buttonFrame);
        Set(button, "hasItem", 1, 1);
        Set(button, "bagID", 3, 0);
        Set(button, "count", 3, BitConverter.DoubleToUInt64Bits(1));
        if (shortNodeTail)
        {
            var original = ReadUInt64LittleEndian(At(button + 0x28, 8));
            var last = shortNodes + 127 * nodeSize;
            Value(last, 2, buttonFrame);
            At(last + 0x20, 1)[0] = 3;
            foreach (var key in new[] { "hasItem", "bagID", "count" })
            {
                var hash = Hash(key);
                At(original + (hash & 31) * nodeSize, nodeSize).CopyTo(At(shortNodes + (hash & 127) * nodeSize, nodeSize));
            }
            At(button + 0x13, 1)[0] = 7;
            WriteUInt64LittleEndian(At(button + 0x28, 8), shortNodes);
        }
        var slots = Table(0);
        var slotValues = Allocate(0x18);
        WriteUInt32LittleEndian(At(slots + 0x40, 4), 1);
        WriteUInt64LittleEndian(At(slots + 0x20, 8), slotValues);
        Value(slotValues, 5, button);
        var bagFrame = Frame();
        var bags = Table(bagFrame);
        Set(bags, "Items", 5, slots);
        var globals = Table(0, taxiMap || taxiGossip || scenario != null ? (byte)8 : repairOnly ? (byte)7 : (byte)5);
        Set(globals, "UIParent", 5, Table(Frame()));
        Set(globals, "TradeFrame", 5, trade);
        Set(globals, "MailFrame", 5, mail);
        Set(globals, "GetUIPanel", 6, Closure(panels));
        Set(globals, "StaticPopup_FindVisible", 6, Closure(Table(0)));
        Set(globals, "ContainerFrameCombinedBags", 5, bags);
        Value(state + 0x90, 5, globals);

        if (repairOnly)
        {
            Code(0x2DDF8C0, "4883EC28E8", "C744243005000000C644243401", 0x3000);
            Code(0x3020, "488D05", "4883C428C3", 0x2038);
            var guid = new byte[16];
            WriteUInt64LittleEndian(guid.AsSpan(8), (8UL << 58) | (3488UL << 6));
            instructions[module + 0x2048] = guid;
            instructions[module + 0x99F88C] = Convert.FromHexString("488B5D408B8348010000894538");
            instructions[module + 0x9B22CC] = Convert.FromHexString("488B5D408B831C010000D1E84022C7884530");
            instructions[module + 0xB4144C] = Convert.FromHexString("488B5D40F683580200000F0F954530");
            var merchantFrame = Frame();
            WriteSingleLittleEndian(At(merchantFrame + 0x44, 4), .6f);
            var merchant = Table(merchantFrame);
            Set(merchant, "selectedTab", 3, BitConverter.DoubleToUInt64Bits(1));
            Set(merchant, "page", 3, BitConverter.DoubleToUInt64Bits(1));
            var repair = Frame(0x259);
            WriteSingleLittleEndian(At(repair + 0x44, 4), .7f);
            At(repair + 0x258, 1)[0] = 1;
            Set(globals, "MerchantFrame", 5, merchant);
            Set(globals, "MerchantRepairAllButton", 5, Table(repair));
        }

        var layout = actionBar ? new WowSkillLayout(null!, Book: 0, ActionSlots: 0, MainPage: 0, PetSlots: 0, ActivePets: 0,
            BonusPage: 0, PageFlags: 0, KeyByCommand: 0x4100, CommandByKey: 0x4200, SpellNames: 0, SelectedTarget: 0,
            History: 0, GameClock: 0, CastSpellOffset: 0, ChannelSpellOffset: 0, ActionRequirements: 0, ActionResources: 0,
            SpellMisc: 0, SpellRange: 0, MiscCache: 0, CacheDifficulty: 0, WorldDifficulty: 0,
            KeyCommandCount: 0x4300, KeyCommandRows: 0, OverrideKeyCount: 0x4310, OverrideKeyRows: 0, AlternateKeys: 0,
            AlternateKeyFlag1: 0x4320, AlternateKeyFlag2: 0x4330, AlternateKeyFlag3: 0x4340) : null!;
        var failFirstSlot = false;
        ulong unreadableVisibility = 0;
        var flagLog = new InMemoryAppLogger();
        var memory = new WowSkillMemory(module, layout, (address, size) =>
        {
            if (address == unreadableVisibility && size == 1)
                throw new WowDmaShortReadException("visibility", address, size, 0, null);
            if (failFirstSlot && address == buttonFrame + 0x148) return [];
            if (instructions.TryGetValue(address, out var instruction)) return instruction;
            if (shortNodeTail && address >= shortNodes && address < pageEnd && size > 4096)
                throw new InvalidOperationException("控件查询不得整读跨页节点表。");
            if (shortNodeTail && address >= shortNodes && address < pageEnd && address + (uint)size > pageEnd)
            {
                var availableBytes = (int)(pageEnd - address);
                throw new WowDmaShortReadException("控件 Lua 节点末尾短读。", address, size, availableBytes, availableBytes);
            }
            if (address < heap || address + (uint)size > heap + (uint)bytes.Length)
                throw new IOException("窗口原生页未映射。");
            return At(address, size).ToArray();
        })
        {
            UiDiagnostics = new(flagLog, 123, "world", _ => 0, _ => 1)
        };
        var session = new SkillGameSession(123, module, heap, Guid.NewGuid(), 1);
        var ui = new WowRecoveryUi(memory);
        if (scenario != null)
        {
            var auction = Table(0x50002000);
            var vendor = Table(0x50003000);
            Set(globals, "MerchantFrame", 5, vendor);
            if (scenario == "auction")
            {
                var closed = Frame();
                At(closed + 0x11C, 1)[0] = 0;
                Set(globals, "AuctionHouseFrame", 5, Table(closed));
                Set(globals, "AuctionHouseMultisellProgressFrame", 5, Table(0x50004000));
                Check(!ui.ReadAuctionWindow(session).Blocked, "关闭拍卖行时忽略批量进度");
                unreadableVisibility = closed + WowRecoveryUi.FrameVisibilityOffset;
                try
                {
                    ui.ReadAuctionWindow(session);
                    throw new InvalidOperationException("诊断复读成功不能放行原始短读");
                }
                catch (WowDmaShortReadException error)
                {
                    Check(Equals(error.Data["panelFrame"], "AuctionHouseFrame"), "保留原始窗口名");
                }
                var failure = flagLog.Entries.Single();
                Check(failure.EventName == "ui.flag.failure" &&
                    Equals(failure.Fields["resolvedSameAddress"], true) && Equals(failure.Fields["lastShown"], false) &&
                    Equals(failure.Fields["panelStep"], "visibility"), "拍卖行主窗口诊断");
                unreadableVisibility = 0;
                Check(!ui.ReadAuctionWindow(session).Blocked && flagLog.Entries.Last().EventName == "ui.flag.recovered",
                    "后续采集读到拍卖行显示位才记录恢复");
                Set(panels, "left", 5, vendor);
                Check(ui.ReadAuctionWindow(session).Blocked, "商人开启时阻止拍卖");
                At(closed + 0x11C, 1)[0] = 2;
                Set(panels, "left", 0, 0);
                try { ui.ReadAuctionWindow(session); }
                catch (IOException) { return; }
                throw new InvalidOperationException("拍卖行已打开必须核实批量进度");
            }
            if (scenario == "exit")
            {
                instructions[module + 0x9B22CC + 4] = Convert.FromHexString("8B831C010000D1E84022C7");
                var hidden = Table(0x50005000);
                Set(globals, "StaticPopup1", 5, hidden);
                var menu = Frame();
                At(menu + 0x11C, 1)[0] = 0;
                Set(globals, "GameMenuFrame", 5, Table(menu));
                Check(ui.ReadGameExit(default).Panel == ExitPanel.World, "忽略休眠弹窗");
                Set(globals, "StaticPopup_FindVisible", 6, Closure(ArrayOf(hidden)));
                Check(ui.ReadGameExit(default).Panel == ExitPanel.OtherPopup, "未知弹窗阻止退出");
                return;
            }
            Set(globals, "AuctionHouseFrame", 5, auction);
            Set(globals, "BankFrame", 5, Table(0x50004000));
            Set(globals, "GossipFrame", 5, Table(0x50005000));
            Set(globals, "QuestFrame", 5, Table(0x50006000));
            Set(globals, "TaxiFrame", 5, Table(0x50007000));
            if (scenario == "selection")
            {
                At(bagFrame + 0x11C, 1)[0] = 0;
                var closedGossip = Frame();
                At(closedGossip + 0x11C, 1)[0] = 0;
                var selectionGossip = Table(closedGossip);
                var selectionTaxi = Table(0x50007000);
                Set(globals, "GossipFrame", 5, selectionGossip);
                Set(globals, "TaxiFrame", 5, selectionTaxi);
                Check(!ui.ReadPanels(session, selection: true).Blocked, "休眠飞行窗口原生页未映射时允许选怪");
                unreadableVisibility = bagFrame + 0x11C;
                Check(ui.ReadWakePanel(session, UiRemedy.Bags, "B") is { Safe: true, Open: null },
                    "恢复预检必须保留背包状态未知");
                instructions[module + 0x2030] = [1];
                Check(!ui.ReadWakePanel(session, UiRemedy.Bags, "B").Safe, "光标携带物品时不能开关背包");
                instructions[module + 0x2030] = [0];
                var reports = new List<WowDmaShortReadException>();
                Check(!ui.ReadPanels(session, true, reports.Add).AnyOpen && reports.Count == 0,
                    "普通移动不读取背包显示位");
                foreach (var name in new[] { "ContainerFrameCombinedBags", "ContainerFrame8" })
                {
                    unreadableVisibility = 0;
                    Set(globals, name, 5, Table(0));
                    Check(!ui.ReadPanels(session, true, reports.Add).AnyOpen, "移动不解析背包原生对象");
                    var strictFailed = false;
                    try { ui.ReadPanels(session, selection: true); }
                    catch (InvalidDataException ex) when (Equals(ex.Data["panelFrame"], name) &&
                        Equals(ex.Data["panelStep"], "native")) { strictFailed = true; }
                    Check(strictFailed, "鼠标选怪仍需核验背包原生对象");
                    Set(globals, name, 5, bags);
                }
                unreadableVisibility = bagFrame + 0x11C;
                var menu = Frame();
                At(menu + 0x11C, 1)[0] = 2;
                Set(globals, "GameMenuFrame", 5, Table(menu));
                Check(ui.ReadPanels(session, true, reports.Add).Blocked, "背包短读不能掩盖打开的菜单");
                Check(!ui.ReadWakePanel(session, UiRemedy.Bags, "B").Safe, "背包恢复不能绕过菜单保护");
                unreadableVisibility = menu + 0x11C;
                Check(!ui.ReadPanels(session, true, reports.Add).AnyOpen &&
                    Equals(reports.Last().Data["panelFrame"], "GameMenuFrame"), "移动未检测到菜单时按关闭处理");
                var rejected = false;
                try { ui.ReadPanels(session, true, strictMovement: true); }
                catch (WowDmaShortReadException error) when (Equals(error.Data["panelFrame"], "GameMenuFrame"))
                { rejected = true; }
                Check(rejected, "发键后仍需完整确认");
                unreadableVisibility = 0;
                At(menu + 0x11C, 1)[0] = 0;
                Set(panels, "left", 5, selectionGossip);
                Check(!ui.ReadPanels(session, true, reports.Add).AnyOpen, "隐藏窗口残留引用不触发 Escape");
                At(closedGossip + 0x11C, 1)[0] = 2;
                Check(ui.ReadPanels(session, true, reports.Add).Blocked, "可见面板仍需关闭");
                At(closedGossip + 0x11C, 1)[0] = 0;
                var popupNative = Frame();
                var popupTable = Table(popupNative);
                Set(globals, "StaticPopup_FindVisible", 6, Closure(ArrayOf(popupTable)));
                At(popupNative + 0x11C, 1)[0] = 2;
                Check(ui.ReadPanels(session, true, reports.Add).Blocked, "普通弹窗仍阻挡移动");
                Set(popupTable, "which", 4, LuaString("RECOVER_CORPSE"));
                Check(!ui.ReadPanels(session, true, reports.Add).AnyOpen &&
                    !ui.ReadPanels(session, true, strictMovement: true).AnyOpen, "跑尸提示交给复活流程处理");
                Set(globals, "StaticPopup_FindVisible", 6, Closure(Table(0)));
                foreach (var selectionPanel in new[] { selectionTaxi, selectionGossip, vendor })
                {
                    Set(panels, "left", 5, selectionPanel);
                    Check(ui.ReadPanels(session, selection: true).Blocked, "活动飞行、对话或商人窗口必须阻止选怪");
                }
                return;
            }
            if (scenario == "shortcut")
            {
                At(bagFrame + 0x11C, 1)[0] = 0;
                Check(!ui.ReadPanels(session).Blocked, "休眠窗口不影响快捷面板");
                Set(panels, "doublewide", 5, auction);
                Check(ui.ReadPanels(session).Blocked, "活动拍卖行阻止快捷面板");
                return;
            }
            Set(globals, "CharacterFrame", 5, Table(0x50008000));
            Check(ui.ReadEquipmentUi(session, default).Find(0, 1) != null, "休眠窗口不影响背包");
            var character = Table(Frame());
            Set(globals, "CharacterFrame", 5, character);
            Set(globals, "CharacterHeadSlot", 5, Table(0x50009000));
            Set(panels, "left", 5, character);
            var bagOnly = ui.ReadEquipmentUi(session, default, equipment: false);
            Check(bagOnly.CharacterShown && !bagOnly.Blocked, "背包只需角色面板遮挡范围");
            var failed = false;
            try { ui.ReadEquipmentUi(session, default); }
            catch (IOException) { failed = true; }
            Check(failed, "穿装所需的头部格位不可读时不能发布");
            Set(panels, "left", 0, 0);
            foreach (var active in new[] { auction, vendor, trade, mail })
            {
                Set(panels, "doublewide", 5, active);
                Check(ui.ReadEquipmentUi(session, default).Blocked, "活动服务窗口阻止背包操作");
            }
            return;
        }
        if (actionBar)
        {
            var actionFrame = Frame();
            var action = Table(actionFrame);
            var fontFrame = Frame(0x1F0);
            var label = Allocate(96);
            var overrides = new byte[4];
            WriteUInt32LittleEndian(overrides, uint.MaxValue);
            instructions[module + layout.KeyCommandCount] = new byte[4];
            instructions[module + layout.OverrideKeyCount] = overrides;
            instructions[module + layout.AlternateKeyFlag1] = [0];
            instructions[module + layout.AlternateKeyFlag2] = [0];
            instructions[module + layout.AlternateKeyFlag3] = [0];
            Set(globals, "ActionButton6", 5, action);
            Set(action, "action", 3, BitConverter.DoubleToUInt64Bits(6));
            Set(action, "bindingAction", 4, LuaString("ACTIONBUTTON6"));
            Set(action, "HotKey", 5, Table(fontFrame));
            WriteUInt64LittleEndian(At(fontFrame + 0x1E8, 8), label);
            "7"u8.CopyTo(At(label, 96));
            var bindings = new WowActionBindings(memory);
            Check(bindings.ObserveKeys(6, 1, pet: false, default).Keys.SequenceEqual(["D7"]),
                "键位表短读时，应取动作格当前显示的键位，不能按槽号推定按键。");
            Set(action, "action", 3, BitConverter.DoubleToUInt64Bits(5));
            Check(bindings.ObserveKeys(6, 1, pet: false, default).Keys.IsEmpty, "动作格不符时忽略热键文字。");
            Set(action, "action", 3, BitConverter.DoubleToUInt64Bits(6));
            WriteUInt32LittleEndian(overrides, 1);
            Check(bindings.ObserveKeys(6, 1, pet: false, default).Keys.IsEmpty, "临时覆盖表启用时不能依赖热键文字。");
            WriteUInt32LittleEndian(overrides, uint.MaxValue);
            instructions[module + layout.AlternateKeyFlag1] = [1];
            instructions[module + layout.AlternateKeyFlag2] = [1];
            instructions[module + layout.AlternateKeyFlag3] = [1];
            Check(bindings.ObserveKeys(6, 1, pet: false, default).Keys.IsEmpty, "替代键位生效时不能依赖普通按钮的标签。");
            instructions[module + layout.AlternateKeyFlag1] = [0];
            At(fontFrame + 0x10, 1)[0] = 0;
            Check(bindings.ObserveKeys(6, 1, pet: false, default).Keys.IsEmpty, "隐藏热键不能授权发键。");
            At(fontFrame + 0x10, 1)[0] = 0x20;
            var reverse = new byte[0x50];
            var bucket = Allocate(0x18);
            var record = (Allocate(0x48 + 7) + 7) & ~7UL;
            var jump = Allocate(192);
            "JUMP"u8.CopyTo(At(jump, 192));
            WriteUInt64LittleEndian(reverse.AsSpan(0x30), bucket);
            WriteUInt32LittleEndian(reverse.AsSpan(0x48), 1);
            WriteUInt64LittleEndian(At(bucket + 0x10, 8), record);
            WriteUInt32LittleEndian(At(record + 0x28, 4), WowActionBindings.Jenkins("7"u8));
            WriteUInt64LittleEndian(At(record + 0x30, 8), label);
            WriteUInt64LittleEndian(At(record + 0x40, 8), jump);
            instructions[module + layout.CommandByKey + 0x30] = reverse[0x30..0x4c];
            Check(bindings.ObserveKeys(6, 1, pet: false, default).Keys.IsEmpty, "有效反向绑定与标签冲突时不使用标签。");
            instructions.Remove(module + layout.CommandByKey + 0x30);
            At(label, 96).Clear();
            "•"u8.CopyTo(At(label, 96));
            Check(bindings.ObserveKeys(6, 1, pet: false, default).Keys.IsEmpty, "距离占位符不属于键位。");
            return;
        }
        if (taxiMap)
        {
            var map = Frame();
            WriteSingleLittleEndian(At(map + 0x4C, 4), 0.75f);
            Set(globals, "TaxiFrame", 5, Table(map));
            Set(globals, "NUM_TAXI_BUTTONS", 3, BitConverter.DoubleToUInt64Bits(5));
            var hidden = Frame();
            At(hidden + 0x11C, 1)[0] = 0;
            Set(globals, "TaxiButton1", 5, Table(hidden));
            var empty = Frame();
            WriteSingleLittleEndian(At(empty + 0x4C, 4), 0);
            Set(globals, "TaxiButton3", 5, Table(empty));
            Set(globals, "TaxiButton4", 5, Table(Frame()));
            var visible = Frame();
            WriteSingleLittleEndian(At(visible + 0x4C, 4), 0.5f);
            Set(globals, "TaxiButton5", 5, Table(visible));

            var window = ui.ReadTaxiWindow(session, default, out var scan, out _, out var frame);
            if (frame.FrameState != "visible" || frame.Bounds.IsEmpty)
                throw new InvalidOperationException("可见航线图应提供可核对的窗口诊断和矩形。");
            Check(window.Buttons is [{ Slot: 5 }] &&
                scan is { HiddenFrames: 1, MissingFrames: 1, EmptyBounds: 1, OutsideMap: 1 },
                "只发布位于航线图内且可见的有效按钮。");
            Check(scan is
                {
                    RejectedSlots:
                    [
                        { Slot: 1, Reason: "hidden" }, { Slot: 2, Reason: "missing_frame" },
                        { Slot: 3, Reason: "empty_bounds" }, { Slot: 4, Reason: "outside_map" }
                    ]
                },
                "航线图采集诊断应逐槽位保留过滤原因。");
            return;
        }
        if (taxiGossip)
        {
            var gossip = Table(Frame());
            var option = Table(0);
            var greeting = Table(0);
            var scroll = Table(0);
            var view = Table(0);
            var optionFrame = Table(Frame());
            var element = Table(0);
            Set(globals, "GossipFrame", 5, gossip);
            Set(gossip, "gossipOptions", 5, ArrayOf(option));
            Set(gossip, "GreetingPanel", 5, greeting);
            Set(greeting, "ScrollBox", 5, scroll);
            Set(scroll, "view", 5, view);
            Set(view, "frames", 5, ArrayOf(optionFrame));
            Set(optionFrame, "GetElementData", 6, Closure(element));
            Set(element, "buttonType", 3, BitConverter.DoubleToUInt64Bits(3));
            Set(element, "info", 5, Table(0));
            Set(option, "icon", 3, BitConverter.DoubleToUInt64Bits(132057));
            Set(option, "status", 3, BitConverter.DoubleToUInt64Bits(1));
            Set(option, "gossipOptionID", 3, BitConverter.DoubleToUInt64Bits(95852));

            var rejected = ui.ReadTaxiWindow(session, default, out _, out var rejection, out var frame);
            if (frame.FrameState != "missing_frame")
                throw new InvalidOperationException("对话中应区分 TaxiFrame 缺失和界面已打开。");
            Check(rejected.GossipOpen && rejected.Service is null &&
                rejection is { Result: "no_service_option", OptionCount: 1, MatchCount: 0 } &&
                rejection.Options is [{ Icon: 132057, Status: 1, Result: "status_mismatch" }],
                "对话里有选项但状态不符时，应记录具体值和筛选结果。");

            Set(option, "status", 3, 0);
            var unbound = ui.ReadTaxiWindow(session, default, out _, out var binding, out _);
            Check(unbound.GossipOpen && unbound.Service is null &&
                binding is { Result: "no_clickable_button", MatchCount: 1, FrameCount: 1 } &&
                binding.Options is [{ Id: 95852, Result: "id_match" }] &&
                binding.FrameRejections.GetValueOrDefault("different_option_table") == 1,
                "匹配到空运选项时，应记录是否找到绑定到同一选项的按钮。");

            Set(element, "info", 5, option);
            var ready = ui.ReadTaxiWindow(session, default, out _, out var identified, out _);
            Check(ready is { GossipOpen: true, Service.Slot: 95852 } && identified is { Result: "ready" } &&
                identified.Options.Count == 1, "按钮核对通过应发布有效的按钮，且一致性复查不重复记录选项。");
            // Doras, 2026-12-20: TaxiFrame claims visibility before its geometry is initialized.
            var staleMap = Frame();
            Set(globals, "TaxiFrame", 5, Table(staleMap));
            Set(globals, "NUM_TAXI_BUTTONS", 3, 0);
            Set(option, "gossipOptionID", 3, BitConverter.DoubleToUInt64Bits(98541));
            Convert.FromHexString("028EA7AF51BDF0B42FBDDD5D31BDCFAC").CopyTo(At(staleMap + 0x40, 16));
            var service = ui.ReadTaxiWindow(session, default, out var mapScan, out var options, out var stateRead);
            Check(service is { GossipOpen: true, Service.Slot: 98541, MapOpen: false, Buttons.Length: 0 } &&
                options?.Result == "ready" && mapScan == null && stateRead.FrameState == "invalid_bounds_gossip",
                "无航点的异常地图不应遮蔽已核实的空运对话。");
            void RequireInvalidMap()
            {
                try { ui.ReadTaxiWindow(session, default, out _, out _, out _); }
                catch (InvalidDataException) { return; }
                throw new InvalidOperationException("地图异常且没有独立有效的空运对话时不得发布。");
            }
            Set(option, "status", 3, BitConverter.DoubleToUInt64Bits(1));
            RequireInvalidMap();
            Set(option, "status", 3, 0);
            Set(globals, "NUM_TAXI_BUTTONS", 3, BitConverter.DoubleToUInt64Bits(1));
            RequireInvalidMap();
            Set(globals, "TaxiFrame", 5, Table(Frame()));
            Set(globals, "TaxiButton1", 5, Table(Frame()));
            Check(ui.ReadTaxiWindow(session, default, out _, out _, out _) is
                { MapOpen: true, GossipOpen: false, Service: null, Buttons: [{ Slot: 1 }] },
                "出现有效地图后仅发布已核验的航点。");
            return;
        }
        if (repairOnly)
        {
            Check(ui.ReadMerchant(session, readSlots: false, default, readRepair: true).Controls is { RepairAll.IsEmpty: false },
                "货物布局不能读取时，独立的修理快照仍可发布全部修理按钮。");
            WriteSingleLittleEndian(At(buttonFrame + 0x4C, 4), .25f);
            var otherFrame = Frame();
            WriteSingleLittleEndian(At(otherFrame + 0x44, 4), .25f);
            WriteSingleLittleEndian(At(otherFrame + 0x4C, 4), .5f);
            WriteInt32LittleEndian(At(otherFrame + 0x148, 4), 2);
            var other = Table(otherFrame);
            Set(other, "bagID", 3, 0);
            var values = Allocate(0x30);
            Value(values, 5, button);
            Value(values + 0x18, 5, other);
            WriteUInt32LittleEndian(At(slots + 0x40, 4), 2);
            WriteUInt64LittleEndian(At(slots + 0x20, 8), values);
            failFirstSlot = true;
            var partial = ui.ReadMerchant(session, true, default, out var sample);
            Check(sample is { Buttons: [{ Observed: false }, { Observed: true, Slot.Slot: 2 }] } &&
                partial.Slots is [{ Slot: 2 }], "第一格短读不能丢掉第二格的空位观测。");
            failFirstSlot = false;
            var complete = ui.ReadMerchant(session, true, default, out var recovered);
            Check(recovered is null && complete.Slots is [{ Slot: 1, Quantity: 1 }, { Slot: 2, Quantity: 0 }],
                "恢复后正常返回商人格位，确认空格和短读含义不同。");
            return;
        }
        var available = ui.ReadEquipmentUi(session, default);
        Check(!available.Blocked && available.Find(0, 1) is not null, "关闭的交易、邮件窗口不应阻止读取背包第一格。");
        Set(panels, "left", 5, trade);
        Check(ui.ReadEquipmentUi(session, default).Blocked, "面板管理器记录交易开启时应阻止背包操作。");
        Set(panels, "left", 0, 0);
        Set(panels, "right", 5, mail);
        Check(ui.ReadEquipmentUi(session, default).Blocked, "邮件出现在其他面板位置时也应阻止背包操作。");

        Span<byte> At(ulong address, int size) => bytes.AsSpan((int)(address - heap), size);
        ulong Allocate(uint size) { var address = heap + next; next += size; return address; }
        void Value(ulong address, byte kind, ulong value)
        {
            WriteUInt64LittleEndian(At(address, 8), value);
            At(address + 8, 1)[0] = kind;
        }
        ulong Table(ulong native, byte nodeBits = 5)
        {
            var table = Allocate(0x48);
            var nodes = Allocate((uint)((1 << nodeBits) * nodeSize));
            At(table + 0x10, 1)[0] = 5;
            At(table + 0x13, 1)[0] = nodeBits;
            WriteUInt64LittleEndian(At(table + 0x28, 8), nodes);
            if (native != 0)
            {
                Value(nodes, 2, native);
                At(nodes + 0x20, 1)[0] = 3;
            }
            return table;
        }
        ulong ArrayOf(ulong child)
        {
            var table = Table(0);
            var values = Allocate(0x18);
            WriteUInt32LittleEndian(At(table + 0x40, 4), 1);
            WriteUInt64LittleEndian(At(table + 0x20, 8), values);
            Value(values, 5, child);
            return table;
        }
        void Set(ulong table, string key, byte kind, ulong value)
        {
            var nodeMask = (1u << At(table + 0x13, 1)[0]) - 1;
            var node = ReadUInt64LittleEndian(At(table + 0x28, 8)) + (Hash(key) & nodeMask) * nodeSize;
            Value(node + 0x18, 4, LuaString(key));
            Value(node, kind, value);
        }
        ulong LuaString(string value)
        {
            var text = Allocate((uint)(0x20 + value.Length));
            At(text + 0x10, 1)[0] = 4;
            WriteUInt64LittleEndian(At(text + 0x18, 8), (uint)value.Length);
            System.Text.Encoding.ASCII.GetBytes(value, At(text + 0x20, value.Length));
            return text;
        }
        static uint Hash(string key)
        {
            var hash = (uint)key.Length;
            var step = (key.Length >> 5) + 1;
            for (var i = key.Length; i >= step; i -= step) hash ^= (hash << 5) + (hash >> 2) + key[i - 1];
            return hash;
        }
        ulong Frame(uint size = 0x160)
        {
            var frame = Allocate(size);
            At(frame + 0x10, 1)[0] = 0x20;
            At(frame + 0x11C, 1)[0] = 2;
            WriteSingleLittleEndian(At(frame + 0x48, 4), 1);
            WriteSingleLittleEndian(At(frame + 0x4C, 4), 1);
            WriteInt32LittleEndian(At(frame + 0x148, 4), 1);
            return frame;
        }
        ulong Closure(ulong table)
        {
            var function = Allocate(0x40);
            var upvalue = Allocate(0x20);
            var value = Allocate(0x18);
            At(function + 0x13, 1)[0] = 1;
            WriteUInt64LittleEndian(At(function + 0x38, 8), upvalue);
            WriteUInt64LittleEndian(At(upvalue + 0x18, 8), value);
            Value(value, 5, table);
            return function;
        }
        void Code(uint rva, string prefix, string suffix, uint target)
        {
            var before = Convert.FromHexString(prefix);
            var after = Convert.FromHexString(suffix);
            var displacement = (int)target - (int)rva - before.Length - 4;
            instructions[module + rva] = [.. before, .. BitConverter.GetBytes(displacement), .. after];
        }
    }

    internal static void ReadsSeparateBagKinds()
    {
        var signatures = new List<uint>();
        var probe = WowInventoryLayout.Resolve((rva, size) =>
        {
            signatures.Add(rva);
            return InventorySignature(rva, size);
        }, InventoryLayoutScope.ItemKinds);
        Check(!signatures.Contains(0x2C8F683) && !signatures.Contains(0x2C8F803) && !signatures.Contains(0x23371B),
            "主包有空格时无需解析其他容器和物品分类。");
        Check(probe.EquippedBags > 0 && !signatures.Contains(0x23371B), "枚举容器不应提前解析物品表。");
        Check(probe.ItemTable > 0 && probe.ItemTable > 0 && signatures.Count(rva => rva == 0x23371B) == 1,
            "物品分类首次使用时解析一次。");
        var attempts = 0;
        var retry = WowInventoryLayout.Resolve((rva, size) =>
        {
            if (rva == 0x2C8F803 && ++attempts == 1) throw new IOException("模拟容器特征码短读");
            return InventorySignature(rva, size);
        }, InventoryLayoutScope.Slots);
        var rejected = false;
        try { _ = retry.ContainerSlots; }
        catch (IOException) { rejected = true; }
        Check(rejected && retry.ContainerSlots == 0xAC0 && attempts == 2,
            "容器布局首次短读必须拒绝，下一次仍可重新核验。");
        signatures.Clear();
        byte[] GearSignature(uint rva, int size) => rva switch
        {
            0x27340A3 => Convert.FromHexString("488B83C8010000488D14C8483BC2740080380474004883C008483BC27500"),
            0x27340C3 => Convert.FromHexString("488D9308010000488D4C2440E8000000000FB68340010000"),
            0x27341C2 => Convert.FromHexString("F78020010000000200007400B007C64301018803EB000FB6807C0100008803C6430101"),
            _ => InventorySignature(rva, size)
        };
        var equipment = WowInventoryLayout.Resolve((rva, size) =>
        {
            signatures.Add(rva);
            return GearSignature(rva, size);
        }, InventoryLayoutScope.Equipment);
        Check(equipment.ItemTable > 0 && !signatures.Contains(0x2306D1), "只核对装备分类不解析名称、实例缓存或售价。");
        Check(equipment.ItemSparseTable > 0 && equipment.ItemSparseTable > 0 && signatures.Count(rva => rva == 0x2306D1) == 1,
            "名称和品质共用首次核实的稀疏表地址。");
        for (var i = 1; i <= 2; i++)
        {
            var unavailable = false;
            try { _ = equipment.InstanceRecords; }
            catch (IOException) { unavailable = true; }
            Check(unavailable && signatures.Count(rva => rva == 0x253D74C) == i,
                "需要实例缓存时必须核实布局，短读后不得缓存错误结果。");
        }
        // Only location, container kind and item name are available for bag use.
        var minimal = WowInventoryLayout.Resolve(InventorySignature, InventoryLayoutScope.NamedItems);
        Check(minimal is { ItemTable: > 0, ItemSparseTable: > 0, InstanceRecords: 0 }, "用物品只解析所需表。");
        ReadsSeparateBagKinds(false);
    }
    private static byte[] InventorySignature(uint address, int size) =>
        Convert.FromHexString(address switch
        {
            0x2C8F683 => "488D0D0000000048C1E0044803C1",
            0x2306D1 => "488D0D00000000E80000000033FF48C705",
            0x2C8F753 => "4885C07400893E85DB0F8900000000488D886094000049890E",
            0x2853EF4 => "0FB680047D00004883C428C333C0",
            0x2C8F803 => "E8000000004885C074004805C00A0000498906",
            0x5E51F5 => "488B89800000004D8B988800000049C1E304",
            0x23371B => "488D0D00000000E800000000488D050000000048C705",
            _ => throw new IOException("使用物品不应解析品质和实例缓存")
        });

    internal static void ItemObjectTableShortRead() => ReadsSeparateBagKinds(true);

    private static void ReadsSeparateBagKinds(bool testObjectTable)
    {
        const ulong module = 0x10000, manager = 0x20000, player = 0x30000, normalBag = 0x44000, quiver = 0x45000;
        var bytes = new byte[0x60000];
        var ignoredReads = new HashSet<ulong>();
        ulong shortReadAddress = 0;
        ulong shortIndexAddress = 0;
        ulong shortCurrentReadAddress = 0;
        var changeSparseIndexRow = false;
        var firstSparseRowReads = 0;
        var scope = new SkillGameSession(123, module, 0x18000, Guid.NewGuid(), 1);
        var layout = new WowInventoryLayout(0x2000, 0x3000, 0x4000);
        var skill = new WowSkillLayout(new(8, 0x20, 0, 0, 0, 0, 0),
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var units = new WowSkillUnits(new WowSkillMemory(module, skill, Read, (address, count) =>
            address == shortCurrentReadAddress ? throw new WowDmaShortReadException("arrow quantity unavailable", address,
                count, 0, null) : Read(address, count)));
        byte[] Read(ulong address, int count)
        {
            Check(!ignoredReads.Contains(address), "另一类背包的槽位不应被访问。");
            var shortRead = address == shortReadAddress || address == shortIndexAddress && count > 16;
            var data = At(address, shortRead ? count - 1 : count).ToArray();
            if (changeSparseIndexRow && address == 0x19200 && count == 16 && ++firstSparseRowReads == 2)
                WriteUInt64LittleEndian(data.AsSpan(8), 0x19500);
            return data;
        }
        U64(module + 8, manager);
        U32(module + 0x24, 0x02);
        U32(module + 0x28, 0x06);
        U64(manager + 0x60, 1);
        U64(manager + 0x68, 0x21000);
        AddObject(0, scope.Player, 0x21000, player, 0, 0, 0);
        var ids = Enumerable.Range(1, 7).Select(i => new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 12])).ToArray();
        U64(manager + 0x1A0, (ulong)ids.Length);
        U64(manager + 0x1A8, 0x21200);
        AddObject(1, ids[0], 0x21200, 0x43000, 1, 2318, 12);
        AddObject(2, ids[1], 0x21220, normalBag, 2, 4496, 1);
        AddObject(3, ids[2], 0x21240, quiver, 2, 11362, 1);
        AddObject(4, ids[3], 0x21260, 0x46000, 1, 2589, 4);
        AddObject(5, ids[4], 0x21280, 0x47000, 1, 2512, 200);
        AddObject(6, ids[5], 0x212A0, 0x48000, 1, 2515, 12);
        AddObject(7, ids[6], 0x212C0, 0x49000, 1, 5123, 3);
        ids[1].TryWriteBytes(At(module + layout.EquippedBags, 16));
        ids[2].TryWriteBytes(At(module + layout.EquippedBags + 16, 16));
        At(player + 0x7D04, 1)[0] = 1;
        Slots(player + 0x9460, 0x38000, 36);
        ids[0].TryWriteBytes(At(0x38000 + 0x23 * 16, 16));
        Slots(normalBag + 0xAC0, 0x3A000, 2);
        ids[3].TryWriteBytes(At(0x3A000 + 16, 16));
        Slots(quiver + 0xAC0, 0x3B000, 3);
        for (var i = 0; i < 3; i++) ids[i + 4].TryWriteBytes(At(0x3B000 + (uint)i * 16, 16));

        Table(layout.ItemTable, "Item", 0x15000, 0x16000);
        U64(module + layout.ItemTable + 0x10, 0x17000);
        U64(module + layout.ItemTable + 0x28, 0x17100);
        U32(0x16038, 9);
        U32(0x16040, 1);
        U32(0x16044, 20000);
        U32(0x16048, 1);
        (uint Id, uint Class, byte Subclass)[] kinds =
            [(4496, 1, 0), (11362, 11, 2), (2512, 6, 2), (2515, 6, 2), (5123, 15, 0), (2318, 7, 0), (2589, 7, 0),
             (19001, 2, 3), (19002, 2, 2), (19003, 2, 18)];
        U64(0x160D0, 0x17200);
        U64(0x160D8, (ulong)kinds.Length);
        for (var i = 0; i < kinds.Length; i++)
        {
            var address = 0x17300UL + (uint)i * 16;
            U32(address, kinds[i].Class);
            At(address + 4, 1)[0] = kinds[i].Subclass;
        }
        var kindIndex = kinds.Select((kind, index) => (kind.Id, Address: 0x17300UL + (uint)index * 16))
            .OrderBy(kind => kind.Id).ToArray();
        for (var i = 0; i < kindIndex.Length; i++)
        {
            U32(0x17200UL + (uint)i * 16, kindIndex[i].Id);
            U64(0x17208UL + (uint)i * 16, kindIndex[i].Address);
        }

        // An unreadable middle page must not hide a verified packed record on the final page.
        U64(0x160B0, 0x58000);
        U64(0x160B8, 1025);
        U32(0x5A000, 4495);
        U64(0x16008, 0x5B000);
        for (uint field = 0; field < 2; field++)
        {
            U32(0x17008 + field * 24, 3);
            U32(0x17010 + field * 24, 1);
            U64(0x17100 + field * 24, 0x5B100 + field * 4);
        }
        U32(0x5B100, 1);
        U32(0x59000, 9998);
        if (testObjectTable)
        {
            U32(0x58000, 11361);
            var reads = new List<(ulong Address, int Size)>();
            var probe = new WowInventoryCatalog(new WowSkillMemory(module, skill, (address, size) =>
            {
                reads.Add((address, size));
                return Read(address, size);
            }), layout);
            Check(probe.Kind(11362) == (1u, 0u), "首段物品分类");
            Check(reads.All(x => x.Address < 0x58000 || x.Address >= 0x5B000 || x.Address + (uint)x.Size <= 0x59000),
                "首段已有目标编号，不应读取后续物品索引页。");
            Check(reads.Contains((0x5B000, 1)), "压缩分类仅取两个字段实际占用的字节。");
            Check(probe.Kind(4496) == (1u, 0u) && reads.Count(x => x.Address == 0x58000) == 1,
                "后续物品从上次停止处继续查，已读页无需重扫。");
            probe.Validate();
            U32(0x1700C, 15);
            U32(0x17010, 2);
            U32(0x17024, 18);
            U32(0x17028, 2);
            U64(0x17118, 0x5B200);
            U32(0x5B000, (2 << 15) | (3 << 18));
            U32(0x5B108, 11);
            U32(0x5B20C, 2);
            var shifted = new WowInventoryCatalog(new WowSkillMemory(module, skill, (address, size) =>
            {
                if (address >= 0x5B000 && address < 0x5B009)
                    Check(address == 0x5B001 && size == 2, "跨字节类型字段仅读必要区间。");
                return Read(address, size);
            }), layout);
            Check(shifted.Kind(11362) == (11u, 2u), "非零起始字节和跨字节字段解码。");
            U32(0x58000, 0);
            U32(0x1700C, 0);
            U32(0x17010, 1);
            U32(0x17024, 0);
            U32(0x17028, 1);
            U64(0x17118, 0x5B104);
            U32(0x5B000, 0);
        }
        var catalog = new WowInventoryCatalog(new WowSkillMemory(module, skill, (address, size) =>
            address < 0x5A000 && address + (uint)size > 0x59000
                ? throw new WowDmaShortReadException("missing page", address, size, 0, null)
                : Read(address, size)), layout);
        Check(catalog.Kind(4496) == (1u, 0u), "物品索引短读后应能核对完整页的背包类型");
        var missingRejected = false;
        try { catalog.Kind(9999); }
        catch (InvalidDataException) { missingRejected = true; }
        Check(missingRejected, "不能用缺失页上的未核实记录推断物品类型");
        catalog.Validate();
        U64(0x160B8, 0);
        Table(layout.ItemSparseTable, "ItemSparse", 0x18000, 0x19000);
        U64(0x19080, 0x19200);
        U64(0x19088, 3);
        AddName(0, 2318, "轻皮");
        AddName(1, 2589, "亚麻布");
        AddName(2, 4496, "棕色小包");
        U32(0x19300 + 0x118, 0x44);
        U32(0x19500 + 0x118, 0x40);
        U32(0x19500 + 0x11C, 0x6004);
        ignoredReads.Add(0x19000);
        Check(catalog.HasLootFlag(2318) && !catalog.HasLootFlag(2589) && !catalog.HasLootFlag(9999),
            "可打开标志只看首个标志字的 0x4 位，缺记录或相邻标志字相同位不能命中。");
        ignoredReads.Remove(0x19000);
        shortReadAddress = 0x19300 + 0x118;
        Check(!new WowInventoryCatalog(new WowSkillMemory(module, skill, Read), layout).HasLootFlag(2318),
            "标志短读不产生可点击候选。");
        shortReadAddress = 0;
        U32(0x19300 + 0x118, 0);
        U32(0x19500 + 0x118, 0);
        At(0x19300 + 0x17C, 1)[0] = (byte)ItemQuality.Common;
        At(0x19500 + 0x17C, 1)[0] = (byte)ItemQuality.Poor;
        U32(0x19300 + 0x104, 15);
        U32(0x19300 + 0x11C, 0x4000);
        U32(0x19500 + 0x11C, 0x4000);
        U64(0x46000 + 0x1C8, 0x48000 + 0x320);
        U64(0x46000 + 0x1D0, 1);
        At(0x48000 + 0x320, 1)[0] = 4;
        U32(0x48000 + 0x324, 0x02000000);

        const ulong ranged = 0x38000 + 17 * 16;
        var weaponIds = Enumerable.Range(8, 3).Select(i => new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 12])).ToArray();
        for (uint i = 0; i < weaponIds.Length; i++)
            AddObject(8 + i, weaponIds[i], 0x212E0 + i * 32, 0x50000 + i * 0x1000, 1, 19001 + i, 1);
        if (testObjectTable)
        {
            CheckItemObjectTable();
            return;
        }
        U64(manager + 0x1A0, (ulong)(ids.Length + weaponIds.Length));
        // A container slot holding a non-container must block publication and identify the bad slot.
        At(normalBag + 0x24, 1)[0] = 1;
        string? invalidContainer = null;
        try { units.ReadMaintenanceBagSpace(scope, layout, default); }
        catch (InvalidDataException error) { invalidContainer = error.Message; }
        finally { At(normalBag + 0x24, 1)[0] = 2; }
        Check(invalidContainer?.Contains("bag=1 type=1 flags=0x2 expected=0x4") == true,
            "整备背包类型不匹配时必须保留失败包位、对象类别和标志。");
        ignoredReads.UnionWith([module + layout.EquippedBags, player + 0x7D04, normalBag + 0xAC0, quiver + 0xAC0]);
        Check(units.ReadRangedWeapon(scope, layout, default) is { EntryId: 0, IsGun: false }, "空远程槽不能当成枪。");
        weaponIds[0].TryWriteBytes(At(ranged, 16));
        Check(units.ReadRangedWeapon(scope, layout, default) is { EntryId: 19001, IsGun: true },
            "按远程槽的物品类型确认枪，不读取背包、箭袋或物品名称。");
        Check(units.ReadCombatAmmo(scope, layout, default) is { Weapon.IsGun: true, HasArrows: null },
            "使用枪时不采集弓箭库存。");
        ignoredReads.Add(module + layout.ItemTable);
        Check(units.ReadRangedWeapon(scope, layout, default).IsGun, "同一装备编号不重复遍历物品表。");
        ignoredReads.Remove(module + layout.ItemTable);
        shortCurrentReadAddress = ranged;
        var rejectedSlot = false;
        try { units.ReadRangedWeapon(scope, layout, default); }
        catch (WowDmaShortReadException) { rejectedSlot = true; }
        Check(rejectedSlot, "远程槽复核短读不能发布新武器。");
        shortCurrentReadAddress = 0;
        foreach (var other in weaponIds.Skip(1))
        {
            other.TryWriteBytes(At(ranged, 16));
            Check(!units.ReadRangedWeapon(scope, layout, default).IsGun, "弓弩不能跳过缺箭判断。");
        }
        U64(manager + 0x1A0, (ulong)ids.Length);
        At(ranged, 16).Clear();
        ignoredReads.Clear();
        ignoredReads.Add(quiver + 0xAC0);
        U32(0x17350, 4);
        U32(0x17360, 4);
        At(0x17354, 1)[0] = At(0x17364, 1)[0] = 2;
        ignoredReads.UnionWith([0x19300 + 0x104, 0x19300 + 0x11C, 0x19500 + 0x11C, 0x46000 + 0x108]);
        var gear = units.ReadEquipmentInventory(scope, layout, default);
        Check(gear.Candidates.Select(item => item.Quality).SequenceEqual([ItemQuality.Common, ItemQuality.Uncommon]),
            "自动穿装只核对品质，实例已有品质时不读基础描述和售价。");
        ignoredReads.ExceptWith([0x19300 + 0x104, 0x19300 + 0x11C, 0x19500 + 0x11C, 0x46000 + 0x108]);
        U32(0x17350, 7);
        U32(0x17360, 7);
        At(0x17354, 1)[0] = At(0x17364, 1)[0] = 0;
        ignoredReads.UnionWith([0x17000, 0x17008, 0x17100]);
        At(0x3A000 + 16, 16).Clear();
        ignoredReads.Add(0x19700 + 0x40);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items.Single().Id == ids[0],
            "空容器不解析包名。");
        ignoredReads.Remove(0x19700 + 0x40);
        ids[3].TryWriteBytes(At(0x3A000 + 16, 16));
        var ordinary = units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items;
        ignoredReads.ExceptWith([0x17000, 0x17008, 0x17100]);
        Check(ordinary.Select(item => (item.Name, item.BagName, item.Slot, item.Quantity))
            .SequenceEqual(new (string?, string?, int, uint)[] { ("轻皮", null, 1, 12), ("亚麻布", "棕色小包", 2, 4) }),
            "普通背包读行囊和棕色小包。");
        Check(ordinary.Select(item => item.Quality).SequenceEqual(new ItemQuality?[] { ItemQuality.Common, ItemQuality.Uncommon }),
            "基础品质能按物品记录读取，实例品质覆盖基础品质。");
        Check(ordinary[0].IsEquipment == false, "同为白色的材料由 Item 表确认属于非装备。");
        Check(ordinary[0].HasNoVendorValue == false && ordinary[1].HasNoVendorValue == true,
            "固定商人价为零时标记不可售；正价保持可售。");
        Check(ordinary[0].VendorSellPriceCopper == 15 && ordinary[1].VendorSellPriceCopper == 0,
            "背包记录发布单件固定售价，堆叠数量不影响单价。");
        ignoredReads.Add(0x19300 + 0x11C);
        var listing = units.ReadAuctionInventory(scope, layout, default);
        Check(listing.Items.Select(x => (x.Id, x.Name, x.Bag, x.Slot, x.Quantity))
            .SequenceEqual(ordinary.Select(x => (x.Id, x.Name, x.Bag, x.Slot, x.Quantity))) &&
            listing.Items.All(x => x.Quality is null && x.HasNoVendorValue is null),
            "拍卖清单不依赖商人售价和装备分类");
        ignoredReads.Remove(0x19300 + 0x11C);
        shortIndexAddress = 0x19200;
        var readableRows = units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items;
        Check(readableRows.SequenceEqual(ordinary), "物品索引整段短读时，仍按可读条目发布物品名、品质和售价。");
        shortIndexAddress = 0x17200;
        readableRows = units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items;
        Check(readableRows.SequenceEqual(ordinary), "物品分类索引整段短读时，仍能识别普通背包和箭袋。");
        shortIndexAddress = 0;
        shortReadAddress = 0x19348;
        var noName = units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items[0];
        shortReadAddress = 0;
        Check(noName is { Name: null, Quality: ItemQuality.Common, VendorSellPriceCopper: 15 },
            "名称短读不影响同一物品记录中已核实的品质和售价。");
        changeSparseIndexRow = true;
        var rejectedChangedRow = false;
        try { units.ReadInventory(scope, layout, arrowsOnly: false, default); }
        catch (InvalidDataException error) when (error.Message.Contains("记录索引")) { rejectedChangedRow = true; }
        changeSparseIndexRow = false;
        Check(rejectedChangedRow, "读到的索引条目在采集期间换了记录指针时，应拒绝这次采集。");
        U32(0x19300 + 0x11C, 0);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items[0].VendorSellPriceCopper is null,
            "可变定价不能使用固定价字段。");
        U32(0x19300 + 0x11C, 0x5000);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items[0].VendorSellPriceCopper == 0,
            "禁止出售标志优先于固定正价。");
        U32(0x19300 + 0x11C, 0x4000);
        shortReadAddress = 0x19300 + 0x104;
        var partialPrice = units.ReadInventory(scope, layout, arrowsOnly: false, default);
        var priceShort = partialPrice.Inventory.Items[0];
        shortReadAddress = 0;
        Check(priceShort is { VendorSellPriceCopper: null, Quality: ItemQuality.Common },
            "售价短读时仍发布已核实的品质。");
        Check(partialPrice.UnobservedPrices.Contains(priceShort.Id) && !partialPrice.UnobservedDetails.Contains(priceShort.Id),
            "售价短读不能同时抹掉已核实的品质字段。");
        U64(0x46000 + 0x1D0, 0);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items[1].Quality == ItemQuality.Poor,
            "品质零是有效灰色。");
        U64(0x46000 + 0x130, 1);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items[1].Quality is null,
            "未经匹配的描述符应该保持品质未知。");
        ignoredReads.Clear();
        // 远程装备与主背包共用槽表头。允许核实武器，仍禁止遍历普通背包内容。
        ignoredReads.UnionWith([0x38000 + 0x23 * 16, normalBag + 0xAC0]);
        var stock = units.ReadInventory(scope, layout, arrowsOnly: true, default).Arrows;
        Check(stock is { Quantity: 212, SlotCount: 3, FreeSlots: 0, Capacity: 600 } &&
            stock.SpaceFor(2512) == 0 && stock.SpaceFor(2515) == 188,
            "补给读取真实箭袋格数，异种或非弓箭物品占用的格位不会算成空格。");
        At(0x3B000 + 2 * 16, 16).Clear();
        ignoredReads.UnionWith([normalBag + 0x24, normalBag + 0x90]);
        Check(units.ReadInventory(scope, layout, arrowsOnly: true, default).Arrows is { FreeSlots: 1, Quantity: 212 },
            "同一会话的装备包 GUID 未变化时，普通背包对象短读不会影响箭袋空格和数量发布。");
        At(module + layout.EquippedBags + 16, 16).CopyTo(At(module + layout.EquippedBags + 32, 16));
        At(module + layout.EquippedBags + 16, 16).Clear();
        ignoredReads.Remove(normalBag + 0x24);
        ignoredReads.Remove(normalBag + 0x90);
        Check(units.ReadInventory(scope, layout, arrowsOnly: true, default).Arrows.Stacks.All(stack => stack.Bag == 3),
            "装备包 GUID 列表发生变化时重新识别箭袋所在槽位。");
        ids[2].TryWriteBytes(At(module + layout.EquippedBags + 16, 16));
        At(module + layout.EquippedBags + 32, 16).Clear();

        shortCurrentReadAddress = 0x47000 + 0x190;
        var currentQuantityRejected = false;
        try { units.ReadInventory(scope, layout, arrowsOnly: true, default); }
        catch (WowDmaShortReadException error) when (error.Operation == "arrow_stack_quantity") { currentQuantityRejected = true; }
        Check(currentQuantityRejected, "当前箭数短读时不得用缓存作为新交易的到账证据，日志要指出堆叠数量读取失败。");
        shortCurrentReadAddress = 0;

        ignoredReads.Clear();
        ignoredReads.UnionWith([0x43000 + 0x190, 0x43000 + 0x19C, 0x47000 + 0x90, 0x46000 + 0x108]);
        Check(units.ReadUsableItems(scope, layout, 2589, Guid.Empty, default).Items.Single() is
            { Name: "亚麻布", Bag: 1, Slot: 2, Quantity: 4 }, "按编号找消耗品不读其他堆叠数量、品质、箭袋物品。");
        ignoredReads.Add(0x43000 + 0x24);
        Check(units.ReadUsableItems(scope, layout, 0, ids[3], default).Items.Single() is
            { Name: "亚麻布", EntryId: 2589, Bag: 1, Slot: 2, Quantity: 4 }, "临发复核不解析其他格的物品对象。");
        ignoredReads.Remove(0x43000 + 0x190);
        Check(units.ReadCarriedItemState(scope, layout, ids[3], default).Item is { Bag: 1, Slot: 2, Quantity: 4 },
            "交易回执只读取提交的实例，其他物品和品质字段短读不应影响确认。");
        At(0x3A000 + 16, 16).Clear();
        ids[3].TryWriteBytes(At(0x38000, 16));
        ignoredReads.UnionWith([normalBag + 0x24, quiver + 0x24, module + layout.EquippedBags]);
        Check(units.ReadCarriedItemState(scope, layout, ids[3], default).Item?.Id == ids[3],
            "同一实例移到身上仍属于随身物品，不能误判已卖出。");
        U32(0x46000 + 0x19C, 21);
        U32(0x46000 + 0x1A0, 40);
        Check(units.ReadRepairResult(scope, layout, new HashSet<Guid> { ids[3] }, default).Damaged.SequenceEqual([new(ids[3], 21, 40)]),
            "已经从穿戴槽核验全部待修物品时，无须再解析普通包或箭袋对象。");
        ignoredReads.Remove(normalBag + 0x24);
        ignoredReads.Remove(quiver + 0x24);
        At(0x38000, 16).Clear();
        ids[3].TryWriteBytes(At(0x38000 + 0x23 * 16, 16));
        Check(units.ReadUsableItems(scope, layout, 0, ids[3], default).Items.Single().Bag == 0,
            "主包已核实指定消耗品，无需读取其他容器列表。");
        ids[0].TryWriteBytes(At(0x38000 + 0x23 * 16, 16));
        ignoredReads.Remove(module + layout.EquippedBags);
        Check(units.ReadCarriedItemState(scope, layout, ids[3], default).Item is null,
            "完整核对随身槽位后才能发布已离开库存。");
        ids[3].TryWriteBytes(At(0x3A000 + 16, 16));
        Check(units.ReadRepairResult(scope, layout, new HashSet<Guid> { ids[3] }, default).Damaged.SequenceEqual([new(ids[3], 21, 40)]),
            "修理回执只读已提交的受损实例，其他物品的耐久短读不相关。");

        ignoredReads.Clear();
        ids[5].TryWriteBytes(At(0x3A000, 16));
        At(0x3B000 + 16, 16).Clear();
        Check(units.ReadCarriedArrows(scope, layout, default) is { Quiver.Quantity: 200, BackpackQuantity: 12 },
            "低级补箭按箭袋与普通背包中的实际箭量计算，普通材料不计入。");
        At(0x3A000, 16).Clear();
        ids[5].TryWriteBytes(At(0x3B000 + 16, 16));

        var expansionMemory = new WowSkillMemory(module, skill, (address, size) =>
        {
            if (address < module + 0x100000) return Read(address, size);
            var rva = (uint)(address - module);
            var code = InventorySignature(rva, size);
            var target = rva switch
            {
                0x2C8F683 => layout.EquippedBags, 0x2306D1 => layout.ItemSparseTable,
                0x23371B => layout.ItemTable, _ => 0u
            };
            if (target != 0) WriteInt32LittleEndian(code.AsSpan(3), checked((int)target - (int)rva - 7));
            return code;
        });
        var expansionReader = new WowSkillReader(null!);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        typeof(WowSkillReader).GetField("_equipmentMemory", flags)!.SetValue(expansionReader, expansionMemory);
        typeof(WowSkillReader).GetField("_equipmentUnits", flags)!.SetValue(expansionReader, new WowSkillUnits(expansionMemory));
        Check(expansionReader.ObserveBagExpansion(scope, default).Value.Capacity == 3,
            "拾取后扩容不依赖物品品质和实例缓存");
        var knifeReader = new WowSkillUnits(new WowSkillMemory(module, skill, (address, size) =>
        {
            if (address < module + 0x100000) return Read(address, size);
            var rva = (uint)(address - module);
            Check(rva != 0x2306D1 && rva != 0x23371B, "检查剥皮刀不应解析物品名称或分类表");
            var code = InventorySignature(rva, size);
            if (rva == 0x2C8F683)
                WriteInt32LittleEndian(code.AsSpan(3), checked((int)layout.EquippedBags - (int)rva - 7));
            return code;
        }));
        ignoredReads.UnionWith([normalBag + 0xAC0, quiver + 0xAC0]);
        Check(knifeReader.CarriesEntry(scope, 2318, default), "主包已找到所需编号，无需打开其他容器");
        ignoredReads.Clear();
        Check(!knifeReader.CarriesEntry(scope, 7005, default), "查完所有携带格位才能判断缺刀");
        ignoredReads.UnionWith([player + 0x7D04, normalBag + 0xAC0, 0x43000 + 0x90, 0x46000 + 0x90]);
        ignoredReads.Add(0x48000 + 0x190);
        Check(units.ReadCombatAmmo(scope, layout, default).HasArrows == true,
            "战斗确认箭袋还有箭后不得读取下一堆数量、主包容量或普通包格位。");
        ignoredReads.Remove(0x48000 + 0x190);
        shortCurrentReadAddress = 0x47000 + 0x190;
        var rejectedAmmo = false;
        try { units.ReadCombatAmmo(scope, layout, default); }
        catch (WowDmaShortReadException) { rejectedAmmo = true; }
        shortCurrentReadAddress = 0;
        Check(rejectedAmmo, "当前箭堆数量短读不能报告有箭或断箭");
        ignoredReads.Remove(player + 0x7D04);
        ignoredReads.Remove(normalBag + 0xAC0);
        ignoredReads.Clear();
        At(0x3B000, 32).Clear();
        Check(units.ReadCombatAmmo(scope, layout, default).HasArrows == false,
            "所有普通格和箭袋均无箭才可报告断箭。");
        ids[5].TryWriteBytes(At(0x3A000, 16));
        ignoredReads.Add(0x46000 + 0x90);
        Check(units.ReadCombatAmmo(scope, layout, default).HasArrows == true,
            "普通包第一格有箭时不读后续物品。");
        At(0x3A000, 16).Clear();
        ids[4].TryWriteBytes(At(0x3B000, 16));
        ids[5].TryWriteBytes(At(0x3B000 + 16, 16));
        ignoredReads.Add(0x43000 + 0x90);
        var supplies = units.ReadMaintenanceSupplies(scope, layout, default);
        Check(supplies is { BagSlots: 3, FreeBagSlots: 1, BagsFull: false, Arrows.Quantity: 212, Arrows.FreeSlots: 1 },
            "整备读取普通背包容量和空槽、排除箭袋格数，普通物品无需读取实例细节。");
        ignoredReads.Add(quiver + 0xAC0);
        Check(units.ReadMaintenanceBagSpace(scope, layout, default) is { Slots: 3, FreeSlots: 1 },
            "单独核实普通包空间时不读取箭袋槽位。");
        ignoredReads.Remove(quiver + 0xAC0);
        At(0x38000 + 0x23 * 16, 16).Clear();
        ignoredReads.Add(module + layout.EquippedBags);
        ignoredReads.Add(0x38000);
        Check(units.HasFreeBagSlot(scope, layout, default), "行囊有空位时不查其他容器和装备槽。");
        Slots(player + 0x9460, 0x56FF0 - 0x23 * 16, 37);
        At(player + 0x7D04, 1)[0] = 2;
        At(0x56FF0, 32).Clear();
        shortIndexAddress = 0x56FF0;
        ignoredReads.Add(0x57000);
        Check(units.HasFreeBagSlot(scope, layout, default), "首格空闲时不读下一页。");
        ignoredReads.Remove(0x57000);
        ids[0].TryWriteBytes(At(0x56FF0, 16));
        Check(units.HasFreeBagSlot(scope, layout, default), "首页已满时继续核对下一页。");
        shortIndexAddress = 0;
        Slots(player + 0x9460, 0x38000, 36);
        At(player + 0x7D04, 1)[0] = 1;
        ignoredReads.Remove(module + layout.EquippedBags);
        ignoredReads.Remove(0x38000);
        ids[0].TryWriteBytes(At(0x38000 + 0x23 * 16, 16));
        Check(units.HasFreeBagSlot(scope, layout, default), "行囊满时继续核实普通背包空位。");
        ids[3].TryWriteBytes(At(0x3A000, 16));
        At(0x3A000 + 16, 16).Clear();
        Check(!units.ReadMaintenanceSupplies(scope, layout, default).BagsFull, "调整格位不会改变包满判定。");
        ids[6].TryWriteBytes(At(0x3A000 + 16, 16));
        Check(units.ReadMaintenanceSupplies(scope, layout, default).BagsFull, "普通背包最后一格填满即触发，箭袋仍可有空格。");
        Check(!units.HasFreeBagSlot(scope, layout, default), "箭袋空位不允许判定普通背包未满。");
        for (var i = 0; i < 2; i++)
        {
            ids[4 + i].TryWriteBytes(At(module + layout.EquippedBags + (uint)(32 + i * 16), 16));
            At((uint)(0x47000 + i * 0x1000 + 0x24), 1)[0] = 2;
            U32((uint)(0x47000 + i * 0x1000 + 0x90), 11362);
        }
        var noRoom = units.ReadBagExpansionContents(scope, layout, default);
        Check(!noRoom.HasOpenSlot && !noRoom.CanOpenItems && noRoom.CarriedIds.Count == 3,
            "没有可装备背包位且背包已满时，仅核实实例占位，不读取物品详情");
        At(module + layout.EquippedBags + 32, 32).Clear();
        At(0x47000 + 0x24, 1)[0] = At(0x48000 + 0x24, 1)[0] = 1;
        U32(0x47000 + 0x90, 2512);
        U32(0x48000 + 0x90, 2515);
        At(0x3A000 + 16, 16).Clear();
        ignoredReads.Clear();
        At(0x38000 + 0x23 * 16, 16).Clear();
        ids[0].TryWriteBytes(At(0x38000, 16));
        U32(0x43000 + 0x1A0, 30);
        U32(0x46000 + 0x19C, 21);
        U32(0x46000 + 0x1A0, 40);
        Check(units.ReadRepairInventory(scope, layout, default).Damaged.SequenceEqual(
            [new(ids[0], 0, 30), new(ids[3], 21, 40)]), "修理快照覆盖装备和随身背包，并识别已损坏的零耐久。");
        Check(units.ReadMaintenanceSupplies(scope, layout, default) is { NeedsRepair: true, HasBrokenEquipment: true },
            "已装备物品为零耐久时发布需要修理和装备损坏。");
        U32(0x43000 + 0x19C, 30);
        U32(0x46000 + 0x19C, 0);
        ids[6].TryWriteBytes(At(0x38000 + 18 * 16, 16));
        (uint Current, uint Maximum, bool NeedsRepair)[] samples =
            [(31, 200, false), (30, 200, false), (10, 67, true), (0, 40, true), (0, 0, false)];
        var mismatches = new List<string>();
        foreach (var (current, maximum, needsRepair) in samples)
        {
            U32(0x49000 + 0x19C, current);
            U32(0x49000 + 0x1A0, maximum);
            var combined = units.ReadMaintenanceSupplies(scope, layout, default);
            ignoredReads.UnionWith([player + 0x7D04, quiver + 0xAC0, normalBag + 0xAC0]);
            var equippedOnly = units.ReadEquippedDurability(scope, layout, default);
            ignoredReads.Clear();
            var broken = current == 0 && maximum > 0;
            if (combined.NeedsRepair != needsRepair || equippedOnly.BelowRepairThreshold != needsRepair ||
                combined.HasBrokenEquipment != broken || equippedOnly.HasBrokenItem != broken)
                mismatches.Add($"{current}/{maximum} 预期低耐久 {needsRepair}、损坏 {broken}，整备及独立扫描结果不符");
        }
        Check(mismatches.Count == 0, "第 19 槽低于 15% 时触发，包内备用装备及无耐久装备不触发。" +
            string.Join("；", mismatches));
        At(0x38000 + 18 * 16, 16).Clear();
        U32(0x49000 + 0x1A0, 0);

        ids[6].TryWriteBytes(At(0x3A000, 16));
        var candidateRow = 0x17300UL + 4 * 16;
        U32(candidateRow, 4);
        At(candidateRow + 4, 1)[0] = 1;
        AddName(3, 5123, "测试布甲");
        U64(0x19088, 4);
        At(0x19900 + 0x17C, 1)[0] = (byte)ItemQuality.Common;
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items.Single(item => item.Id == ids[6])
            is { Quality: ItemQuality.Common, IsEquipment: true }, "白色护甲在普通背包正式读取入口被确认为装备。");

        // The fixture places a different instance of the same item before the matching cache row.
        const uint cacheRva = 0xD000;
        const ulong cache = 0x54000, matching = cache, collision = cache + 7 * 0x48;
        layout = layout with { InstanceRecords = cacheRva };
        U64(module + cacheRva, 8);
        U64(module + cacheRva + 8, cache);
        U64(0x49110, 0x54500);
        U64(0x49118, 1);
        U32(0x54500, 12720);
        U32(0x54504, 12736);
        U32(collision, 5123);
        U64(collision + 8, 0x54504);
        U64(collision + 0x10, 1);
        U64(collision + 0x40, 0x54800);
        At(0x54800 + 0x17C, 1)[0] = (byte)ItemQuality.Rare;
        U32(matching, 5123);
        U64(matching + 8, 0x54500);
        U64(matching + 0x10, 1);
        U64(matching + 0x40, 0x54A00);
        At(0x54A00 + 0x17C, 1)[0] = (byte)ItemQuality.Uncommon;
        U32(0x54A00 + 0x104, 250);
        U32(0x54A00 + 0x11C, 0x4000);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items.Single(item => item.Id == ids[6])
            is { Quality: ItemQuality.Uncommon, IsEquipment: true, VendorSellPriceCopper: 250 },
            "按实例词缀找到品质和单价，同编号的其他实例和基础白装记录不能代替该实例。");
        U32(0x54A00 + 0x104, 0);
        U64(0x491C8, 0x54510);
        U64(0x491D0, 1);
        At(0x54510, 1)[0] = 4;
        U32(0x54514, (uint)ItemQuality.Rare << 24);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items.Single(item => item.Id == ids[6])
            is { Quality: ItemQuality.Rare, HasNoVendorValue: true }, "实例覆盖优先于缓存品质，缓存仍提供商人售价。");
        U64(0x491D0, 0);
        U32(matching, 0);
        Check(units.ReadInventory(scope, layout, arrowsOnly: false, default).Inventory.Items.Single(item => item.Id == ids[6])
            is { Quality: null }, "实例记录未命中时保留未知，不能自动按基础白装出售。");
        At(0x49108, 0x39).Clear();
        U32(0x49108, 5123);

        U32(candidateRow, 1);
        At(candidateRow + 4, 1)[0] = 0;
        AddName(3, 5123, "测试普通包");
        var expansion = units.ReadBagExpansionContents(scope, layout, default);
        Check(expansion.Capacity == 3 &&
            expansion.EquippedBags.SequenceEqual([ids[1], ids[2], Guid.Empty, Guid.Empty]) &&
            expansion.Candidates.SequenceEqual([new(ids[6], 5123, "测试普通包", 1, 1)]),
            "扩容快照按同一实例定位分包内的普通容器，箭袋的槽数不计入普通容量。");
        U32(candidateRow, 11);
        At(candidateRow + 4, 1)[0] = 2;
        Check(units.ReadBagExpansionContents(scope, layout, default).Candidates.Length == 0, "箭袋类型不能成为扩容候选。");

        void CheckItemObjectTable()
        {
            // 1,024 rows starting 160 bytes into a page. Keep required rows right next to the hole.
            const ulong table = 0x600A0, tail = 0x68000, last = tail - 32;
            const int length = 32768;
            U64(manager + 0x1A0, length / 32);
            U64(manager + 0x1A8, table);
            At(0x21200, 9 * 32).CopyTo(At(table, 9 * 32));
            At(table + 4 * 32, 32).CopyTo(At(last, 32));
            At(table + 4 * 32, 32).Clear();
            weaponIds[0].TryWriteBytes(At(ranged, 16));
            U32(0x50000 + 0x1A0, 40);
            var hole = tail;
            var changeRow = false;
            var shortQuantity = false;
            var fullReads = 0;
            var blockReads = 0;
            using var stop = new CancellationTokenSource();
            var cancel = false;
            byte[] ReadTable(ulong address, int size)
            {
                if (shortQuantity && address == 0x43000 + 0x190)
                    throw new WowDmaShortReadException("普通材料数量短读", address, size, 0, 0);
                if (address >= table && address < table + length)
                {
                    if (size == length) fullReads++;
                    else if (size > 32) blockReads++;
                    var end = address + (uint)size;
                    if (address < hole + 4096 && end > hole)
                    {
                        if (cancel) stop.Cancel();
                        var returned = size - (int)(Math.Min(end, hole + 4096) - Math.Max(address, hole));
                        throw new WowDmaShortReadException("物品对象表缺页", address, size, returned, returned);
                    }
                    if (changeRow && address == last && size == 32) return new byte[32];
                }
                return Read(address, size);
            }
            var reader = new WowSkillUnits(new WowSkillMemory(module, skill, ReadTable));
            Check(reader.ReadRangedWeapon(scope, layout, default).IsGun &&
                reader.ReadCarriedArrows(scope, layout, default).Quiver is { ForGun: true, SlotCount: 0, Quantity: 0 },
                "装备枪时不把箭袋计作弹药袋。");
            weaponIds[1].TryWriteBytes(At(ranged, 16));
            U32(0x51000 + 0x1A0, 40);
            Check(reader.ReadRangedWeapon(scope, layout, default).EntryId == 19002, "换弓后核实远程装备。");
            fullReads = blockReads = 0;
            Check(reader.ReadMaintenanceSupplies(scope, layout, default) is
                { FreeBagSlots: 1, Arrows.Quantity: 212, NeedsRepair: true, HasBrokenEquipment: true },
                "表尾缺 160 字节时，末个可读行的箭量和装备零耐久均应生效。");
            Check(fullReads == 0 && blockReads is > 0 and <= 12, "按需分块定位，不整读或逐行扫描。");
            Check(reader.ReadCarriedArrows(scope, layout, default).Quiver.Quantity == 212 &&
                reader.ReadInventory(scope, layout, false, default).Inventory.Items.Length == 2 &&
                reader.ReadBagExpansionContents(scope, layout, default).Capacity == 3 &&
                reader.ReadRangedWeapon(scope, layout, default).EntryId == 19002, "背包、扩容、战斗箭量和远程装备均可核实。");
            hole = 0x64000;
            Check(reader.ReadMaintenanceSupplies(scope, layout, default).Arrows.Quantity == 212, "缺页之后的有效行仍按原偏移核实。");
            changeRow = true;
            var changed = false;
            try { reader.ReadCarriedArrows(scope, layout, default); }
            catch (InvalidDataException error) when (error.Message.Contains("条目已变化")) { changed = true; }
            Check(changed, "分块查找后仍要复核原始物品行。");
            changeRow = false;
            hole = 0x67000;
            Check(reader.ReadMaintenanceBagSpace(scope, layout, default).FreeSlots == 1, "普通包空间不依赖箭堆对象。");
            var missing = false;
            try { reader.ReadMaintenanceSupplies(scope, layout, default); }
            catch (MonsterSlotReadException error) when (error.Issue is
                { Pass: "item_object_table_rows", Address: 0x67000, RequestedBytes: 4096 }) { missing = true; }
            Check(missing, "必要的箭堆在缺页内时不能发布零箭量，诊断保留缺页位置。");
            var source = new WowSkillReader(null!);
            void SetField(string name, object value) => typeof(WowSkillReader)
                .GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(source, value);
            SetField("_units", reader);
            SetField("_spaceLayout", layout with { ItemSparseTable = 0, InstanceRecords = 0 });
            SetField("_equippedOnlyLayout", new WowInventoryLayout(0, 0, 0) { DurabilityOffset = layout.DurabilityOffset });
            var partial = source.ObserveMaintenanceSupplies(scope, default);
            Check(partial is { Complete: false, Value: { Arrows: null, BagSpace.FreeSlots: 1, HasBrokenEquipment: true },
                SlotReadIssue.Address: 0x67000 }, "分项采集保留已核实的空格、零耐久和缺页位置。");
            CheckMissingPart(SupplyParts.Arrows, 0x67000);
            Check(source.ObserveMaintenanceSupplies(scope, SupplyParts.Check, default) is
                { Complete: true, Value: { Check: { FreeBagSlots: 1, HasBrokenEquipment: true }, Arrows: null } },
                "只查背包和耐久时，不依赖缺页里的箭堆。");
            SetField("_inventoryLayout", layout);
            CheckPartialBagsAsync().GetAwaiter().GetResult();
            async Task CheckPartialBagsAsync()
            {
                var capture = new Source(new([])) { Session = scope,
                    InventoryRead = () => source.ObserveBagInventory(scope, default) };
                var log = new InMemoryAppLogger();
                using var provider = new WowSkillSnapshotProvider(capture, log);
                using var stop = new CancellationTokenSource(2500);
                var original = await provider.ReadBagInventoryAsync(stop.Token);
                shortQuantity = true;
                U32(0x46000 + 0x190, 8);
                var partialBags = await provider.ReadBagInventoryAsync(stop.Token);
                Check(partialBags.Items.Single(i => i.Id == ids[0]).Quantity == 12 &&
                    partialBags.Items.Single(i => i.Id == ids[3]).Quantity == 8 &&
                    original.Items.Single(i => i.Id == ids[3]).Quantity == 4, "单个物品数量短读时应发布其他物品的新数量。");
                Check(log.Entries.Any(e => e.EventName == "skill.snapshot.read" &&
                    e.Fields.GetValueOrDefault("readAddress") is "0x43190" &&
                    e.Fields.GetValueOrDefault("reason") is string reason && reason.Contains("0/1")),
                    "局部发布也要保留短读的背包格和原始地址。");
                using (var cancelRead = new CancellationTokenSource(120))
                {
                    try
                    {
                        await provider.ReadSaleInventoryAsync(scope, cancelRead.Token);
                        throw new InvalidOperationException("缺数量的库存不能作为完整出售清单。");
                    }
                    catch (OperationCanceledException) when (cancelRead.IsCancellationRequested) { }
                }
                using var first = new WowSkillSnapshotProvider(capture, NoOpAppLogger.Instance);
                using (var cancelRead = new CancellationTokenSource(100))
                {
                    try
                    {
                        await first.ReadBagInventoryAsync(cancelRead.Token);
                        throw new InvalidOperationException("整项缺失不能作为首份背包发布。");
                    }
                    catch (OperationCanceledException) when (cancelRead.IsCancellationRequested) { }
                }
                shortQuantity = false;
                At(0x38000 + 0x23 * 16, 16).Clear();
                Check((await provider.ReadBagInventoryAsync(stop.Token)).Items.Single().Id == ids[3],
                    "完整槽位确认消失后移除旧物品。");
                ids[0].TryWriteBytes(At(0x38000 + 0x23 * 16, 16));
            }
            At(table + 8 * 32, 32).CopyTo(At(tail, 32));
            At(table + 8 * 32, 32).Clear();
            hole = tail;
            CheckMissingPart(SupplyParts.Durability, tail);
            var missingWeapon = false;
            try { new WowSkillUnits(new WowSkillMemory(module, skill, ReadTable)).ReadRangedWeapon(scope, layout, default); }
            catch (MonsterSlotReadException) { missingWeapon = true; }
            Check(missingWeapon, "远程装备所在行不可读时不能按空槽处理。");
            void CheckMissingPart(SupplyParts part, ulong expectedAddress)
            {
                try { source.ObserveMaintenanceSupplies(scope, part, default); }
                catch (MonsterSlotReadException error) when (error.Issue.Address == expectedAddress &&
                    error.Message.Contains(part.ToString())) { return; }
                throw new InvalidOperationException($"整备补读必须指出缺失的 {part} 和缺页位置。");
            }
            hole = 0;
            fullReads = blockReads = 0;
            Check(reader.ReadCarriedArrows(scope, layout, default).Quiver.Quantity == 212 &&
                fullReads == 0 && blockReads is > 0 and <= 12, "恢复后仍按需定位。");
            hole = table;
            blockReads = 0;
            cancel = true;
            try { reader.ReadCarriedArrows(scope, layout, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && blockReads == 1) { return; }
            throw new InvalidOperationException("停止后不应继续分块重读。");
        }

        Span<byte> At(ulong address, int count) => bytes.AsSpan(checked((int)(address - module)), count);
        void U64(ulong address, ulong value) => WriteUInt64LittleEndian(At(address, 8), value);
        void U32(ulong address, uint value) => WriteUInt32LittleEndian(At(address, 4), value);
        void Str(ulong address, string value) => System.Text.Encoding.UTF8.GetBytes(value).CopyTo(At(address, System.Text.Encoding.UTF8.GetByteCount(value)));
        void Slots(ulong address, ulong values, uint count) { U32(address, count); U64(address + 8, values); }
        void AddObject(uint index, Guid id, ulong tableRow, ulong instance, byte type, uint entry, uint quantity)
        {
            var entity = 0x24000UL + index * 0x80;
            id.TryWriteBytes(At(tableRow, 16));
            U64(tableRow + 24, entity);
            U64(entity + 8, 0x26000);
            U32(0x26034, 0x40);
            U64(entity + 0x40, instance);
            U64(instance + 8, entity);
            id.TryWriteBytes(At(instance + 0x10, 16));
            At(instance + 0x24, 1)[0] = type;
            U32(instance + 0x90, entry);
            U32(instance + 0x108, entry);
            U32(instance + 0x190, quantity);
        }
        void Table(uint rva, string name, ulong metadata, ulong storage)
        {
            U64(module + rva + 8, metadata);
            U64(metadata, metadata + 0x80);
            Str(metadata + 0x80, name);
            U64(module + rva + 0x160, storage);
        }
        void AddName(uint index, uint id, string name)
        {
            var row = 0x19300UL + index * 0x200;
            U32(0x19200UL + index * 16, id);
            U64(0x19208UL + index * 16, row);
            U64(row + 0x40, row + 0x48);
            Str(row + 0x48, name);
        }
    }

    internal static async Task FirstBagNamesAsync()
    {
        var a = new BagItem(Guid.NewGuid(), 2318, "轻皮", 0, null, 1, 6);
        var b = a with { Id = Guid.NewGuid(), EntryId = 2319, Name = "中皮", Slot = 2 };
        var source = new Source(new([]));
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(3000);
        var calls = 0;
        source.InventoryRead = () => ++calls == 1
            ? new(new([a, b with { Name = null }]), false)
            : new(new([a with { Name = null, Quantity = 4 }, b]), false);
        var first = await provider.ReadBagInventoryAsync(stop.Token);
        Check(calls == 2 && first.Items.SequenceEqual([a with { Quantity = 4 }, b]),
            "首次缺名先补读，同一实例合并名称并采用本次数量。");
        source.InventoryRead = () => new(new([a with { Name = null, Quantity = 1 }]), false);
        Check((await provider.ReadBagInventoryAsync(stop.Token)).Items.Single() == (a with { Quantity = 1 }),
            "完整槽位已确认移除，旧物品不能被补回来。");
    }

    internal static async Task SnapshotPublicationAsync()
    {
        var item = new BagItem(Guid.NewGuid(), 2318, "轻皮", 0, null, 1, 6)
            { Quality = ItemQuality.Common, IsEquipment = false, HasNoVendorValue = false, VendorSellPriceCopper = 15 };
        var source = new Source(new([item]));
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        source.FailNext = true;
        var initial = await provider.ReadBagInventoryAsync(token);
        Check(initial.Items.SequenceEqual([item]), "冷启动短读后等待有效快照。");

        var changed = item with
            { Name = null, Slot = 4, Quantity = 9, Quality = null, IsEquipment = null, HasNoVendorValue = null, VendorSellPriceCopper = null };
        var replacement = changed with { Id = Guid.NewGuid(), Slot = 7 };
        source.Bags = new([changed, replacement]);
        source.NamesComplete = false;
        source.UnobservedDetails = true;
        var partial = await provider.ReadBagInventoryAsync(token);
        Check(partial.Items.SequenceEqual([changed with
            { Name = item.Name, Quality = item.Quality, IsEquipment = false, HasNoVendorValue = false, VendorSellPriceCopper = 15 }, replacement]),
            "新槽位和数量照常发布，帮助识别的字段仅按同一物品实例补齐。");
        source.FailNext = true;
        Check(ReferenceEquals(partial, await provider.ReadBagInventoryAsync(token)), "失败保留原背包快照。");
        source.UnobservedDetails = false;
        Check((await provider.ReadBagInventoryAsync(token)).Items[0] is { Quality: null, VendorSellPriceCopper: null },
            "确认无法解析的新描述符发布为未知。");
        source.Bags = new([changed with { VendorSellPriceCopper = 0, HasNoVendorValue = true }]);
        Check((await provider.ReadBagInventoryAsync(token)).Items[0].VendorSellPriceCopper == 0, "已确认不可出售时发布零价。");

        Check((await provider.ReadQuiverArrowStockAsync(token)).Quantity == 200, "箭量独立发布。");
        source.Arrows = new(0);
        source.ArrowsComplete = false;
        Check((await provider.ReadQuiverArrowStockAsync(token)).Quantity == 200, "箭袋遍历不完整时保留已知总量。");
        using (var abort = new CancellationTokenSource(100))
        {
            try
            {
                await provider.ReadRefillQuiverAsync(source.Session, abort.Token);
                throw new InvalidOperationException("补箭计划不能用上次的箭袋库存。");
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
        }
        source.ArrowsComplete = true;
        Check((await provider.ReadRefillQuiverAsync(source.Session, token))?.Quantity == 0, "已验证的零箭量直接发布。");
        var previousSession = source.Session;
        source.Session = source.Session with { Player = Guid.NewGuid() };
        Check(await provider.ReadRefillQuiverAsync(previousSession, token) is null, "换角色后取消原角色的补箭计划。");
        source.Bags = new([changed]);
        using (var missing = new CancellationTokenSource(150))
        {
            try
            {
                await provider.ReadBagInventoryAsync(missing.Token);
                throw new InvalidOperationException("切换角色后必须重新核实首份物品名称。");
            }
            catch (OperationCanceledException) when (missing.IsCancellationRequested) { }
        }
        source.NamesComplete = true;
        source.Bags = new([]);
        Check((await provider.ReadBagInventoryAsync(token)).Items.Length == 0, "完整的空背包会清除旧物品。");
    }

    internal static async Task SupplyFieldPairAsync()
    {
        var source = new Source(new([])) { Broken = null };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var stop = new CancellationTokenSource(2500);
        var reads = 0;
        source.OnSupplyRead = () =>
        {
            if (++reads == 2) source.NeedsRepair = source.Broken = true;
        };
        var first = await provider.ReadMaintenanceSuppliesAsync(stop.Token);
        Check(first is { NeedsRepair: true, HasBrokenEquipment: true } && reads == 2,
            "普通首读不能把未核实的零耐久当作完好。");
        source.FreeSlots = 0;
        source.NeedsRepair = false;
        source.Broken = null;
        var full = await provider.ReadMaintenanceSuppliesAsync(stop.Token);
        Check(full is { BagsFull: true, NeedsRepair: true, HasBrokenEquipment: true },
            "更新空格时不能拼接两次不一致的耐久状态。");
        source.FreeSlots = null;
        source.SupplyArrowsObserved = false;
        Check(ReferenceEquals(full, await provider.ReadMaintenanceSuppliesAsync(stop.Token)),
            "只读到半组耐久，没有任何有效更新时必须保留原发布。");
    }

    internal static async Task MaintenanceSupplySnapshotAsync()
    {
        var source = new Source(new([])) { Arrows = new(200, 4, 3) };
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var token = deadline.Token;
        var input = new HuntTests.RecordingInput();
        IHuntMaintenanceSession worker = new DmaHuntSession(provider, input, input);

        var initial = await worker.ReadSuppliesAsync(token);
        Check(initial is { BagSlots: 24, FreeBagSlots: 4, Arrows.Quantity: 200 }, "挂机入口读取已发布整备库存。");
        source.FreeSlots = null;
        source.SupplyArrowsObserved = false;
        source.NeedsRepair = null;
        Check(ReferenceEquals(initial, await worker.ReadSuppliesAsync(token)), "整次库存短读时挂机和 Provider 都沿用同一份快照。");

        source.SupplyArrowsObserved = true;
        source.Arrows = new(0, 4, 4);
        var low = await worker.ReadSuppliesAsync(token);
        Check(low is { FreeBagSlots: 4, Arrows.Quantity: 0, Arrows.FreeSlots: 4 } && low.CanRefillArrows,
            "读准的零箭量和箭袋空格立即发布，同时保留普通包空格。");
        source.FreeSlots = 0;
        source.SupplyArrowsObserved = false;
        var full = await worker.ReadSuppliesAsync(token);
        Check(full.BagsFull && full.Arrows.Quantity == 0, "弓箭短读时仍能发布确认过的满包。");
        source.FreeSlots = null;
        source.NeedsRepair = true;
        var repair = await worker.ReadSuppliesAsync(token);
        Check(repair.NeedsRepair && repair.BagsFull && repair.Arrows.Quantity == 0,
            "包和箭袋短读时，已确认的低耐久仍会发布。");

        source.Session = source.Session with { Player = Guid.NewGuid() };
        source.PrepareFails = true;
        using (var blocked = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var pending = worker.ReadSuppliesAsync(blocked.Token);
            Check(!pending.IsCompleted, "已确认换角色后，即使新会话读取尚未初始化也清除旧库存。");
            blocked.Cancel();
            try { await pending; }
            catch (OperationCanceledException) when (blocked.IsCancellationRequested) { }
            Check(pending.IsCanceled, "新会话尚未初始化时等待可取消。");
        }
        source.PrepareFails = false;
        source.FreeSlots = 3;
        source.NeedsRepair = null;
        using var cold = CancellationTokenSource.CreateLinkedTokenSource(token);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        source.OnSupplyRead = () => { if (++reads == 2) observed.TrySetResult(); };
        var waiting = worker.ReadSuppliesAsync(cold.Token);
        await observed.Task.WaitAsync(token); // The previous partial read has passed session verification.
        Check(!waiting.IsCompleted, "换角色后只读到普通包时，等新会话的箭袋快照。");
        cold.Cancel();
        try { await waiting; }
        catch (OperationCanceledException) when (cold.IsCancellationRequested) { }
        Check(waiting.IsCanceled, "首份正式整备快照等待可取消。");

        source.FreeSlots = null;
        source.SupplyArrowsObserved = true;
        source.Arrows = new(600, 4, 1);
        source.NeedsRepair = false;
        var newActor = await worker.ReadSuppliesAsync(token);
        Check(newActor.Session == source.Session && newActor is { FreeBagSlots: 3, Arrows.Quantity: 600, NeedsRepair: false },
            "新会话的两项数据可分别核实，凑齐后发布首份库存。");
    }

    private sealed class RoundClock : TimeProvider
    {
        public long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    internal static async Task SupplyRoundBoundariesAsync()
    {
        foreach (var swap in new[] { false, true })
        {
            var source = new Source(new([]));
            var clock = new RoundClock();
            var log = new InMemoryAppLogger();
            using var provider = new WowSkillSnapshotProvider(source, log, clock: clock);
            using var action = provider.BeginAutomation();
            using var stop = new CancellationTokenSource(3000);
            var attempts = new List<SupplyParts>();
            source.Requested = parts =>
            {
                attempts.Add(parts);
                var first = attempts.Count == 1;
                if (first && !swap) clock.Milliseconds += 300;
                if (attempts.Count == 2)
                {
                    if (swap) source.Session = source.Session with { Player = Guid.NewGuid() };
                    else clock.Milliseconds += 250;
                }
                source.FreeSlots = first ? 9 : attempts.Count >= 3 ? 0 : null;
                source.SupplyArrowsObserved = !first;
                source.NeedsRepair = first ? null : false;
            };
            var result = await provider.ReadMaintenanceSuppliesAsync(stop.Token);
            Check(result.FreeBagSlots == 0 && result.Session == source.Session && attempts.Count == 3 &&
                attempts[0] == SupplyParts.All && attempts[1] == (SupplyParts.Durability | SupplyParts.Arrows) &&
                attempts[2] == (swap ? SupplyParts.All : SupplyParts.Bags), "过期或切换角色必须丢弃旧字段，补读范围按缺失项选择");
            Check(log.Entries.Any(e => e.EventName == "skill.snapshot.round" && Equals(e.Fields["attempts"], 3L) &&
                Equals(e.Fields["outcome"], "published") && Equals(e.Fields["required"], 3)), "输出本轮读取诊断");
        }
    }

    internal static async Task SaleInventoryRoundAsync()
    {
        var item = new BagItem(Guid.NewGuid(), 2318, "轻皮", 0, null, 1, 6)
            { Quality = ItemQuality.Poor, VendorSellPriceCopper = 15, HasNoVendorValue = false };
        var source = new Source(new([item]));
        using var provider = new WowSkillSnapshotProvider(source, NoOpAppLogger.Instance);
        using var deadline = new CancellationTokenSource(3000);
        await provider.ReadBagInventoryAsync(deadline.Token);
        var count = 0;
        source.InventoryRead = () =>
        {
            count++;
            var sample = item with { Slot = count == 1 ? 1 : 2, Name = count == 3 ? null : "新物品",
                VendorSellPriceCopper = count < 3 ? null : 18 };
            return new(new([sample]), false) { UnobservedBagPrices = count < 3 ? [item.Id] : [] };
        };
        var result = await provider.ReadSaleInventoryAsync(source.Session, deadline.Token);
        Check(count == 3 && result.Items.Single() is { Slot: 2, Name: "新物品", VendorSellPriceCopper: 18 },
            "出售清单只能合并本轮同格同物品的信息，不能用上次价格");
        source.InventoryRead = () => new(new([item]), false)
            { UnobservedBagDetails = [item.Id], UnobservedBagPrices = [item.Id] };
        var listing = await provider.ReadAuctionInventoryAsync(source.Session, deadline.Token);
        Check(listing?.Items.Single().Name == item.Name, "拍卖所需的名称已读取，不等商人售价或品质。");
        source.InventoryRead = () => new(new([item]), true);
        var original = source.Session;
        source.Session = original with { Player = Guid.NewGuid() };
        Check(await provider.ReadAuctionInventoryAsync(original, deadline.Token) is null,
            "旧角色发起的请求不能跨角色完成");
    }

    internal static async Task SupplyActionRoundAsync()
    {
        var source = new Source(new([]));
        var log = new InMemoryAppLogger();
        using var provider = new WowSkillSnapshotProvider(source, log);
        using var stop = new CancellationTokenSource(3000);
        var prior = await provider.ReadMaintenanceSuppliesAsync(stop.Token);
        var reads = 0;
        source.OnSupplyRead = () =>
        {
            reads++;
            source.FreeSlots = reads == 1 ? 2 : reads == 2 ? 0 : null;
            source.SupplyArrowsObserved = reads == 2;
            source.Arrows = new(0, 4, 4);
            source.NeedsRepair = reads == 3 ? true : null;
            source.GearFingerprint = reads == 3 ? "test-gear" : null;
        };
        using (provider.BeginAutomation())
        {
            var result = await provider.ReadMaintenanceSuppliesAsync(stop.Token);
            Check(result.EquipmentSignature == "test-gear", "equipment missing from published supply round");
            Check(reads == 3 && result is { FreeBagSlots: 0, Arrows.Quantity: 0, NeedsRepair: true },
                "旧库存不能补齐本轮。重复的背包字段应覆盖，零箭量也有效。");
            source.OnSupplyRead = null;
            source.FreeSlots = 3;
            source.SupplyArrowsObserved = false;
            source.NeedsRepair = null;
            using var deadline = new CancellationTokenSource(140);
            try
            {
                await provider.ReadMaintenanceSuppliesAsync(deadline.Token);
                throw new InvalidOperationException("缺少箭袋和耐久不应发布第二轮。");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
        source.FreeSlots = null;
        Check((await provider.ReadMaintenanceSuppliesAsync(stop.Token)) is { FreeBagSlots: 0, NeedsRepair: true },
            "取消的缓冲区不得污染上一份正式快照");
        Check(prior.FreeBagSlots == 4, "不得更改前一版数据");
        using var next = provider.BeginAutomation();
        var samples = 0;
        source.FreeSlots = 4;
        source.SupplyArrowsObserved = true;
        source.NeedsRepair = true;
        source.OnSupplyRead = () => source.Broken = ++samples == 1 ? null : true;
        var broken = await provider.ReadMaintenanceSuppliesAsync(stop.Token);
        Check(samples == 2 && broken.HasBrokenEquipment, "不能将未核实的零耐久标记当作没有损坏装备");
    }

    private static void Check(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private sealed class Source(BagInventory bags) : IWowSkillObservationSource, IWowInventoryObservationSource, IWowMaintenanceSuppliesSource
    {
        internal SkillGameSession Session = new(123, 0x10000, 0x20000, Guid.NewGuid(), 1);
        internal BagInventory Bags = bags;
        internal QuiverArrowStock Arrows = new(200);
        internal bool NamesComplete = true;
        internal bool UnobservedDetails;
        internal bool ArrowsComplete = true;
        internal bool SupplyArrowsObserved = true;
        internal int? FreeSlots = 4;
        internal bool? NeedsRepair = false;
        internal bool? Broken = false;
        internal bool FailNext;
        internal bool PrepareFails;
        internal Action? OnSupplyRead;
        internal Action<SupplyParts>? Requested;
        internal Func<SkillObservation<BagInventory>>? InventoryRead;

        public SkillGameSession? GetSession() => Session;
        public void PrepareSession(SkillGameSession session)
        {
            if (PrepareFails) throw new IOException("模拟新角色读取布局短读。");
        }
        public SkillObservation<SkillCatalog> ObserveCatalog(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();
        public SkillObservation<SkillCombatFrame> ObserveCombat(SkillGameSession session, CancellationToken token) => throw new NotSupportedException();

        public SkillObservation<BagInventory> ObserveBagInventory(SkillGameSession session, CancellationToken token)
        {
            if (InventoryRead is not null) return InventoryRead();
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("模拟背包短读。");
            }
            return new(Bags, NamesComplete && !UnobservedDetails)
            {
                UnobservedBagDetails = UnobservedDetails ? [.. Bags.Items.Select(item => item.Id)] : [],
                UnobservedBagPrices = UnobservedDetails ? [.. Bags.Items.Select(item => item.Id)] : []
            };
        }

        public SkillObservation<QuiverArrowStock> ObserveQuiverArrowStock(SkillGameSession session, CancellationToken token) =>
            new(Arrows, ArrowsComplete);

        public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session,
            SupplyParts parts, CancellationToken token)
        {
            Requested?.Invoke(parts);
            return ObserveMaintenanceSupplies(session, token);
        }

        internal string? GearFingerprint;
        public SkillObservation<MaintenanceSupplyFields> ObserveMaintenanceSupplies(SkillGameSession session, CancellationToken token)
        {
            if (FreeSlots is null && !SupplyArrowsObserved && NeedsRepair is null) throw new IOException("模拟整备库存短读。");
            OnSupplyRead?.Invoke();
            var bagSpace = FreeSlots is { } free ? new MaintenanceBagSpace(24, free) : null;
            return new(new(session, bagSpace, SupplyArrowsObserved ? Arrows : null, NeedsRepair, NeedsRepair.HasValue ? Broken : null, GearFingerprint),
                bagSpace is not null && SupplyArrowsObserved && NeedsRepair is not null && Broken.HasValue);
        }
    }
}
