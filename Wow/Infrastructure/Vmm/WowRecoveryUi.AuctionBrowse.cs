using static Wow.Infrastructure.Vmm.WowSkillMemory;
using System.Drawing;
using Wow.Core.Skills;

namespace Wow.Infrastructure.Vmm;

internal sealed record AuctionScrollUi(AuctionWindowUi View, Rectangle List, ulong Results, int First) : IAuctionUi;
internal sealed record ScanRow(string Name, Rectangle Hit, bool Selected, int Id = 0, long Copper = 0, int Available = 0);
internal sealed record AuctionBrowseUi(AuctionWindowUi View, ScanRow[] Categories, Rectangle Search,
    ScanRow[] Items, int Total = 0, ulong Results = 0, int First = 0, Rectangle Back = default) : IAuctionUi;

internal sealed partial class WowRecoveryUi
{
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

    internal AuctionBrowseUi ReadAuctionBrowse(SkillGameSession session, bool resultsOnly)
    {
        var (view, data) = ReadAuction(session, context => ReadBrowse(context, resultsOnly), static (a, b) =>
            Require(a.Total == b.Total && a.Results == b.Results && a.First == b.First && a.Back == b.Back &&
                a.Search == b.Search && a.Categories.SequenceEqual(b.Categories) && a.Items.SequenceEqual(b.Items),
                "拍卖浏览列表发生变化。"));
        return new(view, data.Categories ?? [], data.Search, data.Items ?? [], data.Total, data.Results, data.First, data.Back);
    }

    private (ScanRow[] Categories, Rectangle Search, ScanRow[] Items, int Total, ulong Results, int First, Rectangle Back)
        ReadBrowse(AuctionReadContext context, bool resultsOnly)
    {
        var root = Table(context.Frame);
        if (!resultsOnly)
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
                var cells = ReadShownDialogArray(memory, Table(Get(frame, "cells")));
                Require(cells.Length >= 2 && Get(cells[1], "rowData") == (TableType, data), "拍卖行单元格正在更新。");
                var label = ReadLabel(memory, Native(Table(Get(cells[1], "Text"))));
                var name = label.StartsWith("|c", StringComparison.Ordinal) && label.EndsWith("|r", StringComparison.Ordinal)
                    && label.Length > 12 ? label[10..^2] : label;
                var id = Integer(Get(Table(Get(data, "itemKey")), "itemID"), 1, int.MaxValue);
                var price = NumberField(data, "minPrice");
                var quantity = Integer(Get(data, "totalQuantity"), 1, int.MaxValue);
                Require(id.HasValue && quantity.HasValue && !string.IsNullOrWhiteSpace(name) &&
                    price is > 0 and < 1e14 && price == Math.Truncate(price.Value), "材料信息正在更新。");
                items.Add(new(name, hit, false, id.GetValueOrDefault(), (long)price.GetValueOrDefault(), quantity.GetValueOrDefault()));
            }
        }
        return ([], default, items.OrderBy(row => row.Hit.Y).ToArray(), total ?? 0,
            ready ? provider.Address : 0, first ?? 0, default);
    }

    private IEnumerable<(ulong Frame, ulong Data, Rectangle Hit)> AuctionRows(AuctionReadContext context, ulong list, bool items = false)
    {
        var box = Get(list, "ScrollBox");
        var clip = VisibleFrame(context.Viewport, box, "ScrollBox", true);
        if (clip.IsEmpty) yield break;
        var frames = Table(Get(Table(Get(Table(box), "view")), "frames"));
        foreach (var frame in ReadShownDialogArray(memory, frames))
        {
            var hit = Rectangle.Intersect(clip, VisibleFrame(context.Viewport, Native(frame), "AuctionRow", true));
            if (hit.Height < 8) continue;
            var data = items ? Table(Get(frame, "rowData")) : GetGossipElementData(frame, out _);
            Require(data != 0, "拍卖列表行没有对应数据。");
            yield return (frame, data, hit);
        }
    }
}

internal interface IAuctionBrowseSource
{
    SkillObservation<AuctionScrollUi> ObserveAuctionScroll(SkillGameSession session);
    SkillObservation<AuctionBrowseUi> ObserveBrowse(SkillGameSession session, bool resultsOnly);
}

internal sealed partial class WowSkillReader : IAuctionBrowseSource
{
    public SkillObservation<AuctionScrollUi> ObserveAuctionScroll(SkillGameSession session) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionScroll(session), true);

    public SkillObservation<AuctionBrowseUi> ObserveBrowse(SkillGameSession session, bool resultsOnly) =>
        new((_recoveryUi ??= new(_memory)).ReadAuctionBrowse(session, resultsOnly), true);
}

internal sealed partial class WowSkillSnapshotProvider
{
    private static readonly Channel<AuctionScrollUi> BrowseScroll = new("auction.scroll",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObserveAuctionScroll(session));
    private static readonly Channel<AuctionBrowseUi> Browse = new("auction.browse",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, false));
    private static readonly Channel<AuctionBrowseUi> BrowseItems = new("auction.items",
        (source, session, _, _) => ((IAuctionBrowseSource)source).ObserveBrowse(session, true));

    internal Task<AuctionScrollUi?> ReadAuctionScrollAsync(SkillGameSession session, CancellationToken token) =>
        ReadAuctionStepAsync(BrowseScroll, session, token);

    internal Task<WowSnapshotStamp?> ScrollAuctionAsync(AuctionBrowseUi page, Rectangle hit,
        Func<CancellationToken, Task> scroll, CancellationToken token) =>
        TryAuctionControlAsync(BrowseScroll, page.View, hit,
            ui => ui.List.Contains(hit) && ui.Results == page.Results && ui.First == page.First,
            () => PublicationBoundary(BrowseItems), scroll, token);

    internal Task<AuctionBrowseUi?> ReadBrowseAsync(SkillGameSession session, CancellationToken token, bool items = false) =>
        ReadAuctionStepAsync(items ? BrowseItems : Browse, session, token);

    internal Task<WowSnapshotStamp?> ClickBrowseAsync(AuctionWindowUi opened, Rectangle hit, Func<AuctionBrowseUi, bool> check,
        Func<CancellationToken, Task> click, CancellationToken token, bool items = false)
    {
        var channel = items ? BrowseItems : Browse;
        return hit.IsEmpty ? Task.FromResult<WowSnapshotStamp?>(null) :
            TryAuctionControlAsync(channel, opened, hit, check, () => PublicationBoundary(channel), click, token);
    }
}
