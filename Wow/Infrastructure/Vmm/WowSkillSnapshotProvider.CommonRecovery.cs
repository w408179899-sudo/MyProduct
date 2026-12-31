using Wow.Application.Hunting;
using Wow.Core.Skills;
using static Wow.Infrastructure.Vmm.WowSkillMemory;

namespace Wow.Infrastructure.Vmm;

internal enum UiRemedy { Bags, Map, Character, Spells, Merchant, Auction, Mailbox, Taxi, Reload }

internal static class CommonRecovery
{
    internal static readonly TimeSpan Trigger = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan Passive = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan Confirmation = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);

    internal static UiRemedy Strategy(string frame, string step) => frame switch
    {
        "MerchantFrame" => UiRemedy.Merchant,
        "AuctionHouseFrame" => UiRemedy.Auction,
        "MailFrame" or "InboxFrame" => UiRemedy.Mailbox,
        "TaxiFrame" => UiRemedy.Taxi,
        _ when step != "visibility" => UiRemedy.Reload,
        "WorldMapFrame" => UiRemedy.Map,
        "CharacterFrame" => UiRemedy.Character,
        "SpellBookFrame" or "PlayerSpellsFrame" => UiRemedy.Spells,
        _ when frame.StartsWith("ContainerFrame", StringComparison.Ordinal) => UiRemedy.Bags,
        _ => UiRemedy.Reload
    };
}

internal sealed record WakePanel(SkillGameSession Session, string? Key, bool? Open, bool Safe);
internal interface IWowWakeSource
{
    SkillObservation<WakePanel> ObserveWakePanel(SkillGameSession session, UiRemedy remedy, CancellationToken token);
    bool RefreshUiCaches();
    string DescribeReadPage(ulong address) => "unknown";
}

internal sealed partial class WowSkillReader : IWowWakeSource
{
    // Diagnostic only. A short read alone does not distinguish compression
    // from paging. Never label a neighbouring page returned by the VAD map.
    public string DescribeReadPage(ulong address)
    {
        if (_process is not { } process) return "unknown";
        var page = address & ~0xfffUL;
        foreach (var region in process.MapVAD(false))
        {
            if (page < region.vaStart || page > region.vaEnd) continue;
            var offset = (page - region.vaStart) >> 12;
            if (offset >= region.cVadExPages || offset + region.cVadExPagesBase > uint.MaxValue) break;
            var entries = process.MapVADEx(region.cVadExPagesBase + (uint)offset, 1);
            if (entries is [var entry]) return DescribePageType(page, entry.va, entry.tp);
            break;
        }
        return "unknown";
    }

    internal static string DescribePageType(ulong expectedPage, ulong actualPage, uint type) =>
        expectedPage != actualPage ? "unknown" : type switch
        {
            1 => "hardware", 2 => "transition", 3 => "prototype", 4 => "demand_zero",
            5 => "compressed", 6 => "pagefile", 7 => "file", _ => "unknown"
        };

    public bool RefreshUiCaches() => vmm.SetConfig(Vmmsharp.Vmm.CONFIG_OPT_REFRESH_FREQ_MEM, 1) &
        vmm.SetConfig(Vmmsharp.Vmm.CONFIG_OPT_REFRESH_FREQ_TLB, 1);

    public SkillObservation<WakePanel> ObserveWakePanel(SkillGameSession session, UiRemedy remedy, CancellationToken token)
    {
        var memory = EquipmentMemory(session);
        var ui = _equipmentUi ??= new(memory);
        var binding = remedy switch
        {
            UiRemedy.Bags => _equipmentBindings.ObserveCommandKey("OPENALLBAGS", "SHIFT-B", token),
            UiRemedy.Map => _equipmentBindings.ObserveCommandKey("TOGGLEWORLDMAP", "M", token),
            UiRemedy.Character => _equipmentBindings.ObserveCommandKey("TOGGLECHARACTER0", "C", token),
            UiRemedy.Spells => _equipmentBindings.ObserveCommandKey("TOGGLESPELLBOOK", "P", token),
            _ => throw new ArgumentOutOfRangeException(nameof(remedy))
        };
        if (remedy == UiRemedy.Bags && binding is { Observed: true, Key: null })
            binding = _equipmentBindings.ObserveCommandKey("TOGGLEBACKPACK", "B", token);
        return new(ui.ReadWakePanel(session, remedy, binding.Observed ? binding.Key : null), true);
    }
}

internal sealed partial class WowRecoveryUi
{
    // Only the requested toggle may be unknown. Never publish this on the ordinary panel channel.
    internal WakePanel ReadWakePanel(SkillGameSession session, UiRemedy remedy, string? key)
    {
        var (state, globals, viewport) = ReadViewport();
        var active = ReadManagedPanels(globals).Where(p => p.Kind == TableType).ToHashSet();
        _merchantCursorMode ??= Resolve(memory, CursorModeCode, "0FB60D", "488D45E8488945F0C745DCFFFFFFFF");
        if (viewport.Bounds.Size != new Size(1280, 720) || ShownDialogs(globals).Length != 0 ||
            memory.Relative(_merchantCursorMode.Value, 1)[0] != 0 || PanelShown(globals, "LootFrame") ||
            PanelShown(globals, "GameMenuFrame")) return new(session, key, null, false);

        bool open = false, unknown = false;
        bool Conflicts(string name)
        {
            var target = CommonRecovery.Strategy(name, "visibility") == remedy;
            try
            {
                if (!PanelShown(globals, name)) return false;
                if (!target) return true;
                open = true;
            }
            catch (WowDmaShortReadException error) when (target && error.RequestedBytes == 1 &&
                error.Data["panelStep"] is "visibility") { unknown = true; }
            return false;
        }

        if (Conflicts("WorldMapFrame") || Conflicts("ContainerFrameCombinedBags") ||
            Enumerable.Range(1, 13).Any(i => Conflicts($"ContainerFrame{i}"))) return new(session, key, null, false);
        if (remedy == UiRemedy.Character) Conflicts("CharacterFrame");
        if (remedy == UiRemedy.Spells) { Conflicts("SpellBookFrame"); Conflicts("PlayerSpellsFrame"); }
        var allowed = active.Count == 0 || active.Count == 1 && open &&
            WowRecoveryUi.ShortcutFrames.Keys.Append("WorldMapFrame").Any(name =>
                CommonRecovery.Strategy(name, "visibility") == remedy && active.Contains(Get(globals, name)));
        Require(ReadFrameScript() == (state, globals) &&
            active.SetEquals(ReadManagedPanels(globals).Where(p => p.Kind == TableType)), "Panel state changed");
        return new(session, key, open ? true : unknown ? null : false, allowed);
    }
}
