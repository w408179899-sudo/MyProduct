using static Wow.Infrastructure.Vmm.WowSkillMemory;
using System.Drawing;
using Wow.Core.Skills;
using Wow.Core.Accounts;

namespace Wow.Infrastructure.Vmm;

internal sealed record PluginReport(SkillGameSession Session, bool Installed, PluginPurchaseStats? Stats);

internal enum BrowseMode { Controls, Ids, Names, Catalog }
internal sealed record AuctionScrollUi(AuctionWindowUi View, Rectangle List, ulong Results, int First) : IAuctionUi;
internal sealed record ScanRow(string Name, Rectangle Hit, bool Selected, int Id = 0, long Copper = 0, int Available = 0);
internal sealed record AuctionBrowseUi(AuctionWindowUi View, ScanRow[] Categories, Rectangle Search,
    ScanRow[] Items, int Total = 0, ulong Results = 0, int First = 0, Rectangle Back = default) : IAuctionUi;

internal sealed partial class WowRecoveryUi
{
    internal PluginReport ReadPluginReport(SkillGameSession session)
    {
        var script = ReadFrameScript();
        var value = Get(script.Globals, "LeatherWatchStats");
        var result = Read();
        Require(ReadFrameScript() == script && Get(script.Globals, "LeatherWatchStats") == value,
            "插件正在更新成交统计。");
        return result;

        PluginReport Read()
        {
            if (value.Kind == Nil) return new(session, false, null);
            var table = Table(value);
            int Count(string key) => Integer(Get(table, key), 0, int.MaxValue)
                ?? throw new InvalidDataException("插件统计字段无效。");
            var id = Count("item");
            if (id == 0) return new(session, true, null);
            var spent = NumberField(table, "spent");
            Require(spent is >= 0 and <= 9007199254740991 && Math.Truncate(spent.Value) == spent.Value, "插件成交金额无效。");
            var unpriced = Get(table, "unpriced");
            var unpricedQty = Get(table, "unpricedQty");
            var legacy = unpriced.Kind == Nil && unpricedQty.Kind == Nil;
            var stats = new PluginPurchaseStats(id, Text(Get(table, "name")), Count("requests"), Count("orders"),
                Count("quantity"), (long)spent.GetValueOrDefault(), Count("failed"), Count("skipped"), Count("unknown"), Count("pending"),
                legacy ? 0 : Integer(unpriced, 0, int.MaxValue) ?? throw new InvalidDataException("待核价订单数无效。"),
                legacy ? 0 : Integer(unpricedQty, 0, int.MaxValue) ?? throw new InvalidDataException("待核价件数无效。"));
            Require(!string.IsNullOrWhiteSpace(stats.Name) && stats.Pending <= 1 &&
                stats.Unpriced <= stats.Unknown && stats.Unpriced <= stats.UnpricedQty &&
                (stats.Unpriced == 0) == (stats.UnpricedQty == 0) && (long)stats.Quantity + stats.UnpricedQty <= int.MaxValue &&
                (long)stats.Orders + stats.Skipped + stats.Failed + stats.Unknown + stats.Pending <= stats.Requests &&
                stats.Orders <= stats.Quantity && (stats.Quantity == 0 ? stats.Spent == 0 : stats.Spent >= stats.Quantity),
                "插件成交统计不一致。");
            return new(session, true, stats);
        }
    }

    internal AuctionScrollUi ReadAuctionScroll(SkillGameSession session)
    {
        var (window, scroll) = ReadAuction(session, context =>
        {
            var frame = Table(Get(Table(context.Frame), "BrowseResultsFrame"));
            var list = Table(Get(frame, "ItemList"));
            var box = Get(list, "ScrollBox");
            var view = Table(Get(Table(box), "view"));
            var results = Get(view, "dataProvider");
            return (List: VisibleFrame(context.Viewport, box, "ScrollBox", true),
                Results: results.Kind == TableType ? results.Address : 0UL,
                First: Integer(Get(view, "dataIndexBegin"), 1, 100000) ?? 0);
        }, static (a, b) => Require(a == b, "拍卖列表滚动位置变化。"));
        return new(window, scroll.List, scroll.Results, scroll.First);
    }

    internal AuctionBrowseUi ReadAuctionBrowse(SkillGameSession session, BrowseMode mode)
    {
        var (view, data) = ReadAuction(session, context => ReadBrowse(context, mode), static (a, b) =>
            Require(a.Total == b.Total && a.Results == b.Results && a.First == b.First && a.Back == b.Back &&
                a.Search == b.Search && a.Categories.SequenceEqual(b.Categories) && a.Items.SequenceEqual(b.Items),
                "拍卖浏览列表发生变化。"));
        return new(view, data.Categories ?? [], data.Search, data.Items ?? [], data.Total, data.Results, data.First, data.Back);
    }

    private (ScanRow[] Categories, Rectangle Search, ScanRow[] Items, int Total, ulong Results, int First, Rectangle Back)
        ReadBrowse(AuctionReadContext context, BrowseMode mode)
    {
        var root = Table(context.Frame);
        if (mode == BrowseMode.Controls)
        {
            if (NumberField(root, "selectedTab") == 3)
                return ([], default, [], 0, 0, 0, VisibleFrame(context.Viewport, Get(root, "BuyTab"), "BuyTab", true));
            var page = Get(root, "CommoditiesBuyFrame");
            if (!VisibleFrame(context.Viewport, page, "CommoditiesBuyFrame", true).IsEmpty)
            {
                var dialog = Get(root, "BuyDialog");
                if (!VisibleFrame(context.Viewport, dialog, "BuyDialog", true).IsEmpty)
                    return ([], default, [], 0, 0, 0, default);
                return ([], default, [], 0, 0, 0,
                    EnabledAuctionButton(context.Viewport, Get(page.Address, "BackButton"), "BackButton", true));
            }
            var categories = Get(root, "CategoriesList");
            if (VisibleFrame(context.Viewport, categories, "CategoriesList", true).IsEmpty) return ([], default, [], 0, 0, 0, default);
            var search = EnabledAuctionButton(context.Viewport, Get(Table(Get(root, "SearchBar")), "SearchButton"), "SearchButton", true);
            var rows = new List<ScanRow>();
            foreach (var (frame, data, hit) in AuctionRows(context, Table(categories)))
            {
                var selected = !VisibleFrame(context.Viewport, Get(frame, "SelectedTexture"), "SelectedTexture", true).IsEmpty;
                rows.Add(new(Text(Get(data, "name")), hit, selected));
            }
            return (rows.ToArray(), search, [], 0, 0, 0, default);
        }
        var results = Table(Get(root, "BrowseResultsFrame"));
        var list = Table(Get(results, "ItemList"));
        var items = new List<ScanRow>();
        var view = Table(Get(Table(Get(list, "ScrollBox")), "view"));
        var provider = Get(view, "dataProvider");
        var ready = NumberField(list, "state") == 4 && provider.Kind == TableType;
        var total = ready ? Integer(Get(provider.Address, "size"), 0, 100000) : null;
        var first = ready ? Integer(Get(view, "dataIndexBegin"), 1, 100000) : null;
        if (ready)
        {
            foreach (var (frame, data, hit) in AuctionRows(context, list, items: true))
            {
                var id = Integer(Get(Table(Get(data, "itemKey")), "itemID"), 1, int.MaxValue);
                Require(id.HasValue, "材料编号正在更新。");
                if (mode == BrowseMode.Ids)
                {
                    items.Add(new("", hit, false, id.GetValueOrDefault()));
                    continue;
                }
                var cells = ReadShownDialogArray(memory, Table(Get(frame, "cells")));
                Require(cells.Length >= 2 && Get(cells[1], "rowData") == (TableType, data), "拍卖行单元格正在更新。");
                var label = ReadLabel(memory, Native(Table(Get(cells[1], "Text"))));
                var name = label.StartsWith("|c", StringComparison.Ordinal) && label.EndsWith("|r", StringComparison.Ordinal)
                    && label.Length > 12 ? label[10..^2] : label;
                Require(!string.IsNullOrWhiteSpace(name), "材料名称正在更新。");
                if (mode == BrowseMode.Names)
                {
                    items.Add(new(name, hit, false, id.GetValueOrDefault()));
                    continue;
                }
                var price = NumberField(data, "minPrice");
                var quantity = Integer(Get(data, "totalQuantity"), 1, int.MaxValue);
                Require(quantity.HasValue &&
                    price is > 0 and < 1e14 && price == Math.Truncate(price.Value), "材料信息正在更新。");
                items.Add(new(name, hit, false, id.GetValueOrDefault(), (long)price.GetValueOrDefault(), quantity.GetValueOrDefault()));
            }
        }
        return ([], default, items.OrderBy(row => row.Hit.Y).ToArray(), total ?? 0,
            ready ? provider.Address : 0, first ?? 0, default);
    }


}

internal interface IAuctionBrowseSource
{
    SkillObservation<PluginReport> ObservePluginReport(SkillGameSession session);
    SkillObservation<AuctionScrollUi> ObserveAuctionScroll(SkillGameSession session);
    SkillObservation<AuctionBrowseUi> ObserveBrowse(SkillGameSession session, BrowseMode mode);
}

internal sealed partial class WowSkillReader : IAuctionBrowseSource
{
    public SkillObservation<PluginReport> ObservePluginReport(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadPluginReport(session), true);

    public SkillObservation<AuctionScrollUi> ObserveAuctionScroll(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionScroll(session), true);

    public SkillObservation<AuctionBrowseUi> ObserveBrowse(SkillGameSession session, BrowseMode mode) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionBrowse(session, mode), true);
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<PluginReport> PluginSales = new("auction.plugin_sales",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObservePluginReport(session));

    internal Task<PluginReport> ReadPluginReportAsync(CancellationToken token) => ReadAsync(PluginSales, token);

    private static readonly Channel<AuctionScrollUi> BrowseScroll = new("auction.scroll",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObserveAuctionScroll(session));
    private static readonly Channel<AuctionBrowseUi> Browse = new("auction.browse",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, BrowseMode.Controls));
    private static readonly Channel<AuctionBrowseUi> BrowseItems = new("auction.items",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, BrowseMode.Catalog));
    private static readonly Channel<AuctionBrowseUi> BrowseIds = new("auction.ids",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, BrowseMode.Ids));
    private static readonly Channel<AuctionBrowseUi> BrowseNames = new("auction.names",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, BrowseMode.Names));

    private static Channel<AuctionBrowseUi> BrowseChannel(BrowseMode mode) => mode switch
    {
        BrowseMode.Ids => BrowseIds,
        BrowseMode.Names => BrowseNames,
        BrowseMode.Catalog => BrowseItems,
        _ => Browse
    };

    internal Task<AuctionWindowUi> ReadScanWindowAsync(CancellationToken token) => ReadAsync(AuctionWindow, token);

    internal Task<AuctionScrollUi?> ReadAuctionScrollAsync(SkillGameSession session, CancellationToken token) =>
        ReadAuctionStepAsync(BrowseScroll, session, token);

    internal Task<WowSnapshotStamp?> ScrollAuctionAsync(AuctionBrowseUi page, Rectangle hit, BrowseMode mode,
        Func<CancellationToken, Task> scroll, CancellationToken token) =>
        TryAuctionControlAsync(BrowseScroll, page.View, hit,
            ui => ui.List.Contains(hit) && ui.Results == page.Results && ui.First == page.First,
            () => PublicationBoundary(BrowseChannel(mode)), scroll, token);

    internal Task<AuctionBrowseUi?> ReadBrowseAsync(SkillGameSession session, CancellationToken token, BrowseMode mode) =>
        ReadAuctionStepAsync(BrowseChannel(mode), session, token);

    internal Task<WowSnapshotStamp?> ClickBrowseAsync(AuctionWindowUi opened, Rectangle hit, Func<AuctionBrowseUi, bool> check,
        Func<CancellationToken, Task> click, CancellationToken token, BrowseMode mode)
    {
        var channel = BrowseChannel(mode);
        return hit.IsEmpty ? Task.FromResult<WowSnapshotStamp?>(null) :
            TryAuctionControlAsync(channel, opened, hit, check, () => PublicationBoundary(channel), click, token);
    }
}
