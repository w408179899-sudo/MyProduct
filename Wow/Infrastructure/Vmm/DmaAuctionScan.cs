using System.Diagnostics;
using System.Drawing;
using Wow.Application.Input;
using Wow.Core.Accounts;
using Wow.Core.Input;
using Wow.Core.Diagnostics;
using Wow.Core.Paths;
using Wow.Infrastructure.Input;

namespace Wow.Infrastructure.Vmm;

internal sealed partial class DmaMerchantSale
{
    internal Task<string> ScanAsync(AccountProfile account, AuctionScanSettings rule, AuctionScanProgress progress,
        CancellationToken token) => WithAuctionAsync(account, progress,
            (scan, ct) => scan.RunAsync(rule, ct, account.CharacterName, progress.Update), token);

    internal Task<AuctionMaterial[]> MaterialsAsync(AccountProfile account, AuctionScanSettings rule, IProgress<string> progress,
        CancellationToken token) => WithAuctionAsync(account, progress,
            (scan, ct) => scan.MaterialsAsync(rule, ct, account.CharacterName), token);

    private async Task<T> WithAuctionAsync<T>(AccountProfile account, IProgress<string> progress,
        Func<DmaAuctionScan, CancellationToken, Task<T>> run,
        CancellationToken token)
    {
        var hardware = await reader.GetAvailableHardwareAsync(account, token).ConfigureAwait(false);
        return await guard.UseDmaLeaseAsync(hardware, Path.GetDirectoryName(executable)!, cancellation =>
            guard.UseKmBoxExclusiveAsync(hardware.KmBox, RunAsync, cancellation), token).ConfigureAwait(false);

        async Task<T> RunAsync(CancellationToken exclusive)
        {
            using var vmm = new WowReadOnlyVmm(hardware.DmaReadEndpoint);
            using var snapshots = WowSkillSnapshotProvider.Create(vmm, logger);
            using var scope = snapshots.BeginAutomation();
            var address = hardware.KmBox;
            using var input = new KmBoxNetKeyboardInput(new KmBoxNetKeyboardInputOptions
            {
                IpAddress = address.IpAddress, Port = address.Port, Mac = address.Mac
            });
            try
            {
                return await run(new(snapshots, input, input, progress, logger), exclusive).ConfigureAwait(false);
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await input.ReleaseAllAsync(release.Token).ConfigureAwait(false);
            }
        }
    }
}

internal sealed class DmaAuctionScan(WowSkillSnapshotProvider snapshots, IKeyboardInput input, IInputStateReset reset, IProgress<string> progress,
    IAppLogger? logger = null)
{
    private async Task<AuctionWindowUi> OpenAsync(string? character, CancellationToken token,
        Wow.Core.Skills.SkillGameSession? expected = null)
    {
        var game = new DmaHuntSession(snapshots, input, reset);
        var world = await game.ReadWorldAsync(token);
        var session = world.Session;
        if (expected is not null && session != expected) throw Changed();
        if (!string.IsNullOrWhiteSpace(character) &&
            (await snapshots.ReadCharacterInSessionAsync(session, token))?.Name != character.Trim())
            throw new InvalidOperationException("当前角色与账号设置不一致，已停止。");
        var window = await snapshots.ReadAuctionWindowAsync(session, token) ?? throw Changed();
        if (window.Blocked) throw Changed();
        var auction = new DmaAuctionListing(snapshots, input, logger);
        if (window.Window.IsEmpty)
        {
            world = await game.ReadWorldAsync(token);
            if (world.Session != session) throw Changed();
            var survey = await snapshots.ReadCampNpcsAsync(token);
            if (survey.Session != session) throw Changed();
            var npc = survey.Npcs.Where(n => n.Services.HasFlag(CampNpcServices.Auction) && n.MapId == session.Map)
                .MinBy(n => PathRecordingBuffer.Distance(world.Position.Point, n.Position));
            if (npc is null || PathRecordingBuffer.Distance(world.Position.Point, npc.Position) > 6)
                throw new InvalidOperationException("请站到拍卖师旁边。");
            progress.Report("打开拍卖行");
            window = await auction.OpenAsync(world,
                new(npc.EntryId, npc.Name, npc.MapId) { Position = npc.Position }, token);
        }
        return window;
    }

    internal async Task<AuctionMaterial[]> MaterialsAsync(AuctionScanSettings rule, CancellationToken token, string? character = null)
    {
        var window = await OpenAsync(character, token);
        return await SearchAsync(window, rule.Normalize(), true, token);
    }

    internal async Task<string> RunAsync(AuctionScanSettings rule, CancellationToken token, string? character = null,
        Action<AuctionScanStats>? update = null)
    {
        rule = rule.Normalize();
        if (rule.MaxCopper <= 0 || string.IsNullOrWhiteSpace(rule.Item)) throw new InvalidOperationException("请输入物品和最高单价。");
        var window = await OpenAsync(character, token);
        var session = window.Session;
        var auction = new DmaAuctionListing(snapshots, input, logger);
        Task Move(Rectangle hit, CancellationToken ct) => MoveAsync(window, hit, ct);
        Task Click(CancellationToken ct) => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, ct);
        async Task<CommodityQuote> Read(CancellationToken ct)
        {
            var ui = await snapshots.ReadCommodityAsync(session, ct);
            if (ui is null || !WowSkillSnapshotProvider.SameAuction(window, ui.View)) throw Changed();
            return ui.Quote;
        }

        var initial = await Read(token);
        if (initial.Dialog || initial.Processing) throw Changed();
        var onTarget = initial.Id != 0 && initial.Name == rule.Item && (rule.ItemId == 0 || initial.Id == rule.ItemId);
        var id = onTarget ? initial.Id : await BrowseAsync(window, rule, token);
        if (rule.ItemId > 0 && id != rule.ItemId) throw Changed();

        bool Matches(CommodityQuote q) => q.Id == id && q.Name == rule.Item;
        bool Allowed(CommodityQuote q) => Matches(q) && rule.Allows(q.Name, q.Copper, q.Quantity);
        var cash = await snapshots.ReadAuctionWalletAsync(session, token) ?? throw Changed();
        var paid = 0;
        var pending = 0;
        long total = 0;
        int refreshes = 0, misses = 0;
        void Publish(bool awaiting = false, long unverified = 0) =>
            update?.Invoke(new(paid, total, refreshes, misses, pending + (awaiting ? 1 : 0), unverified));
        bool Finished() => paid + (rule.RetryUncharged ? 0 : pending) >= rule.Quantity;
        string Summary() => $"{rule.Item} 已扣款 {paid}/{rule.Quantity} 件，共 {total} 铜，待核实 {pending} 件";
        var clock = Stopwatch.StartNew();
        void Log(string action, long copper) => logger?.Info(action, new Dictionary<string, object?>
        {
            ["itemId"] = id, ["item"] = rule.Item, ["quantity"] = 1, ["maxCopper"] = rule.MaxCopper,
            ["copper"] = copper, ["elapsedMs"] = clock.ElapsedMilliseconds
        });
        while (true)
        {
            var before = await Read(token);
            if (before.Id != 0 && (!Matches(before) || before.Dialog)) throw Changed();
            if (before.Refresh.IsEmpty || before.Results == 0)
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(10)) return "商品详情未就绪，请检查物品和窗口";
                await Task.Delay(60, token);
                continue;
            }
            if (before.Quantity != 1) throw new InvalidOperationException("请将购买数量设为 1。");
            await Move(before.Refresh, token);
            CommodityQuote baseline = default;
            if (await snapshots.ClickCommodityAsync(window, before.Refresh, q =>
                {
                    baseline = q;
                    return Matches(q) && q.Refresh == before.Refresh && q.Quantity == 1 && !q.Dialog;
                }, Click, token) is null) continue;
            clock.Restart();
            refreshes++;
            Publish();
            // Aim during the server round trip. Use the same provider publication to check the new
            // result and dispatch, so a favorable update never waits for a second full read.
            if (Finished())
                return Summary() + "，已重开并刷新，待核实订单不重发";
            var aim = baseline.Buy;
            if (!aim.IsEmpty) await Move(aim, token);
            bool Updated(CommodityQuote q) => Matches(q) && !q.Dialog && q.Results != 0 &&
                q.Results != baseline.Results && q.Copper > 0;
            var clicked = false;
            var matchedAt = TimeSpan.Zero;
            long offer = 0;
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                wait.CancelAfter(TimeSpan.FromSeconds(5));
                while (true)
                {
                    CommodityQuote? observed = null;
                    if (!aim.IsEmpty)
                    {
                        clicked = await snapshots.ClickCommodityAsync(window, aim, q =>
                        {
                            observed = q;
                            return Updated(q) && q.Buy == aim && Allowed(q) && cash.Copper >= (ulong)q.Copper;
                        }, async ct =>
                        {
                            matchedAt = clock.Elapsed;
                            await Click(ct);
                        }, wait.Token) is not null;
                    }
                    var fresh = observed ?? await Read(wait.Token);
                    if (fresh.Dialog || fresh.Id != 0 && !Matches(fresh)) throw Changed();
                    if (!Updated(fresh)) continue;
                    progress.Report($"{rule.Item}  {fresh.Copper} 铜，已买 {paid}/{rule.Quantity}，待核实 {pending}");
                    offer = fresh.Copper;
                    if (clicked || !Allowed(fresh) || fresh.Buy.IsEmpty) break;
                    if (cash.Copper < (ulong)fresh.Copper) return "余额不足";
                    aim = fresh.Buy;
                    await Move(aim, wait.Token);
                }
            }
            if (!clicked) continue;
            Log("auction.scan.buy", offer);
            progress.Report($"已点购买，刷新后 {clock.ElapsedMilliseconds} ms");
            using var quoteTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            quoteTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            var ct = quoteTimeout.Token;
            // This sample is only a pointer destination while awaiting the quote. A click must
            // still land inside the actual enabled BuyNowButton in the verified publication.
            if (window.Cursor.Bounds == new Rectangle(0, 0, 1280, 720) &&
                window.Window == new Rectangle(34, 84, 750, 505) && aim == new Rectangle(312, 421, 184, 21))
                // Inside both observed BuyNowButton and OkayButton. The actual control is checked on dispatch.
                await Move(new Rectangle(358, 300, 40, 12), ct);
            CommodityQuote? previousDialog = null;
            void ObserveDialog(CommodityQuote q)
            {
                if (!q.Dialog || previousDialog == q) return;
                previousDialog = q;
                progress.Report($"刷新后 {clock.ElapsedMilliseconds} ms，报价={q.Copper} 确认={q.Confirm} 提示={q.Notice} 转圈={q.Processing} 文案={q.Message}");
            }
            var submitted = false;
            var pendingAtStart = pending;
            var paidAtStart = paid;
            const string uncertain = "已尝试确认，成交未核实。请核对余额和邮件，勿重复购买。";
            try
            {
                CommodityQuote dialog = default;
                var dismissed = false;
                while (true)
                {
                    CursorSnapshot? dialogCursor = null;
                    var noticeAt = clock.ElapsedMilliseconds;
                    var sent = await snapshots.TryCommodityDialogAsync(window, ui =>
                    {
                        dialogCursor = ui.View.Cursor;
                        dialog = ui.Quote;
                        noticeAt = clock.ElapsedMilliseconds;
                        return dialog.Notice.IsEmpty ? Allowed(dialog) : Matches(dialog) && dialog.Confirm.IsEmpty;
                    }, cancellation =>
                    {
                        submitted = dialog.Notice.IsEmpty;
                        return Click(cancellation);
                    }, ct);
                    ObserveDialog(dialog);
                    if (sent is not null && submitted) break;
                    if (dialog.Id != 0 && !Matches(dialog)) return "弹窗商品不符合，未确认";
                    if (!dialog.Dialog) continue;
                    var notice = !dialog.Notice.IsEmpty;
                    if (notice || !dialog.Confirm.IsEmpty && !Allowed(dialog))
                    {
                        var hit = notice ? dialog.Notice : dialog.Cancel;
                        if (hit.IsEmpty) return "弹窗商品、数量或价格不符合，未确认";
                        if (sent is null)
                        {
                            await MoveAsync(window, hit, ct, observed: dialogCursor);
                            if (await snapshots.ClickCommodityAsync(window, hit, q => Matches(q) && q.Dialog &&
                                (notice ? q.Notice == hit && q.Confirm.IsEmpty : q.Cancel == hit && !Allowed(q)),
                                Click, ct) is null) continue;
                        }
                        if (notice && dialog.Rejected)
                        {
                            misses++;
                            Publish();
                        }
                        if (notice) progress.Report($"发现提示到点击完成 {clock.ElapsedMilliseconds - noticeAt} ms");
                        while ((await Read(ct)).Dialog) await Task.Delay(10, ct);
                        progress.Report(notice ? "已关闭购买提示，继续刷新" : "报价变化，已取消并继续刷新");
                        dismissed = true;
                        break;
                    }
                    if (!dialog.Confirm.IsEmpty) await Move(dialog.Confirm, ct);
                }
                if (dismissed) continue;
                Publish(awaiting: true);
                var elapsed = clock.ElapsedMilliseconds;
                var matchMs = (long)(clock.Elapsed - matchedAt).TotalMilliseconds;
                progress.Report($"命中到确认 {matchMs} ms");
                Log("auction.scan.submitted", dialog.Copper);
                progress.Report($"已确认，刷新后 {elapsed} ms，正在核对余额");
                using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
                check.CancelAfter(TimeSpan.FromSeconds(rule.TimeoutSeconds + 5));
                var processing = new Stopwatch();
                var priorityUntil = elapsed + 500;
                var reportedProcessing = false;
                var closePrepared = false;
                var limit = TimeSpan.FromSeconds(rule.TimeoutSeconds);
                while (true)
                {
                    AuctionQuoteUi? status = null;
                    long noticeAt = 0;
                    bool Failure(CommodityQuote q) => Matches(q) && q.Dialog && q.Rejected &&
                        !q.Notice.IsEmpty && q.Confirm.IsEmpty;
                    var clickedNotice = await snapshots.TryCommodityDialogAsync(window, ui =>
                    {
                        status = ui;
                        noticeAt = clock.ElapsedMilliseconds;
                        return Failure(ui.Quote);
                    }, Click, check.Token);
                    var reply = status?.Quote ?? default;
                    ObserveDialog(reply);
                    var rejected = Failure(reply);
                    if (rejected)
                    {
                        if (clickedNotice is null)
                        {
                            await MoveAsync(window, reply.Notice, check.Token, observed: status?.View.Cursor);
                            if (await snapshots.ClickCommodityAsync(window, reply.Notice,
                                q => Failure(q) && q.Notice == reply.Notice, Click, check.Token) is null) continue;
                        }
                        progress.Report($"发现失败提示到点击完成 {clock.ElapsedMilliseconds - noticeAt} ms");
                        while ((await Read(check.Token)).Dialog) await Task.Delay(10, check.Token);
                    }
                    else if (reply.Dialog && clock.ElapsedMilliseconds < priorityUntil)
                    {
                        // Keep sampling the short-lived notice without a wallet read or polling delay.
                        if (Matches(reply) && reply.Processing) processing.Start();
                        else processing.Reset();
                        continue;
                    }
                    var after = await snapshots.ReadAuctionWalletAsync(session, check.Token);
                    if (after is null) return uncertain;
                    if (cash.Copper >= (ulong)dialog.Copper && after.Copper == cash.Copper - (ulong)dialog.Copper)
                    {
                        Log("auction.scan.debited", dialog.Copper);
                        paid++;
                        total += dialog.Copper;
                        cash = after;
                        Publish();
                        var receipt = $"{rule.Item} × 1 已扣款 {dialog.Copper} 铜，刷新至确认 {elapsed} ms，命中至确认 {matchMs} ms";
                        if (rule.Quantity == 1 && pending == 0) return receipt;
                        progress.Report(receipt);
                        Log("auction.scan.progress", total);
                        if (Finished()) return Summary();
                        using var settle = CancellationTokenSource.CreateLinkedTokenSource(token);
                        settle.CancelAfter(TimeSpan.FromSeconds(10));
                        while (true)
                        {
                            var next = await Read(settle.Token);
                            if (Matches(next) && !next.Dialog && next.Quantity == 1 && !next.Refresh.IsEmpty) break;
                            await Task.Delay(40, settle.Token);
                        }
                        clock.Restart();
                        break;
                    }
                    if (status is null || after.Copper != cash.Copper)
                    {
                        Publish(awaiting: true, unverified: after.Copper < cash.Copper ?
                            (long)Math.Min((ulong)long.MaxValue, cash.Copper - after.Copper) : 0);
                        return uncertain;
                    }
                    if (rejected)
                    {
                        misses++;
                        Publish();
                        Log("auction.scan.rejected", dialog.Copper);
                        progress.Report("购买失败且未扣款，继续刷新");
                        break;
                    }
                    if (!Matches(reply) || !reply.Processing)
                    {
                        processing.Reset();
                        closePrepared = false;
                    }
                    else if (!processing.IsRunning) processing.Start();
                    var remaining = limit - processing.Elapsed;
                    // Move only. The next pass must still observe processing and unchanged funds.
                    if (!closePrepared && remaining > TimeSpan.Zero && remaining.TotalMilliseconds <= 500)
                    {
                        closePrepared = true;
                        var close = await snapshots.ReadAuctionCloseAsync(session, check.Token);
                        if (close is { HasDraft: false, Button.IsEmpty: false } &&
                            WowSkillSnapshotProvider.SameAuction(window, close.View))
                            await Move(close.Button, check.Token);
                        continue;
                    }
                    if (remaining <= TimeSpan.Zero)
                    {
                        pending++;
                        Publish();
                        progress.Report($"连续转圈 {rule.TimeoutSeconds} 秒，核对余额后重开拍卖行");
                        Log("auction.scan.processing_timeout", dialog.Copper);
                        if ((await snapshots.ReadAuctionWalletAsync(session, token))?.Copper != cash.Copper ||
                            !await auction.TryCloseAsync(window, token, Move)) return uncertain;
                        window = await OpenAsync(character, token, session);
                        if (await BrowseAsync(window, rule, token) != id ||
                            (await snapshots.ReadAuctionWalletAsync(session, token))?.Copper != cash.Copper)
                            return uncertain;
                        if (rule.RetryUncharged)
                            progress.Report("重开后未扣款，继续按实际扣款数量购买");
                        clock.Restart();
                        break;
                    }
                    if (reply.Processing && !reportedProcessing)
                    {
                        progress.Report("拍卖行正在处理，等待扣款或明确的失败提示");
                        reportedProcessing = true;
                    }
                    var pollMs = processing.ElapsedMilliseconds < 1500 ? 10 : 40;
                    await Task.Delay(Math.Clamp((int)(limit - processing.Elapsed).TotalMilliseconds, 1, pollMs), check.Token);
                }
            }
            catch (Exception error) when (submitted)
            {
                Publish(awaiting: paid == paidAtStart && pending == pendingAtStart);
                logger?.Error("auction.scan.unconfirmed", error);
                return uncertain;
            }
        }
    }

    private async Task<int> BrowseAsync(AuctionWindowUi window, AuctionScanSettings rule, CancellationToken token) =>
        (await SearchAsync(window, rule, false, token)).Single().Id;

    private async Task<AuctionMaterial[]> SearchAsync(AuctionWindowUi window, AuctionScanSettings rule, bool collect,
        CancellationToken token)
    {
        Task Click(CancellationToken ct) => DmaMerchantSale.ClickAsync(input, InputMouseButton.Left, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        async Task<AuctionBrowseUi> Read(bool items = false)
        {
            var ui = await snapshots.ReadBrowseAsync(window.Session, ct, items);
            return ui is not null && WowSkillSnapshotProvider.SameAuction(window, ui.View) ? ui : throw Changed();
        }
        async Task Select(Rectangle hit, Func<AuctionBrowseUi, bool> check, bool twice = false, bool tab = false)
        {
            await MoveAsync(window, hit, ct, tab);
            if (await snapshots.ClickBrowseAsync(window, hit, check, async cancellation =>
                {
                    await Click(cancellation);
                    if (twice) await Click(cancellation);
                }, ct, items: twice) is null) throw Changed();
        }
        var controls = await Read();
        if (!controls.Back.IsEmpty)
        {
            await Select(controls.Back, ui => ui.Back == controls.Back, tab: true);
            while ((controls = await Read()).Categories.Length == 0) await Task.Delay(50, ct);
        }
        if (rule.Subcategory.Length == 0 && controls.Categories.Count(x => x.Selected) > 1)
        {
            var parent = controls.Categories.Single(x => x.Name == rule.Category);
            await Select(parent.Hit, ui => ui.Categories.Contains(parent));
            while ((await Read()).Categories.Count(x => x.Selected) > 1) await Task.Delay(50, ct);
        }
        foreach (var category in new[] { rule.Category, rule.Subcategory })
        {
            if (category.Length == 0) continue;
            var row = (await Read()).Categories.SingleOrDefault(x => x.Name == category)
                ?? throw new InvalidOperationException($"未找到分类 {category}");
            if (row.Selected) continue;
            progress.Report($"选择 {category}");
            await Select(row.Hit, ui => ui.Categories.Contains(row));
            while (!(await Read()).Categories.Any(x => x.Name == category && x.Selected)) await Task.Delay(30, ct);
        }
        progress.Report($"搜索 {(collect ? rule.Category + " " + rule.Subcategory : rule.Item)}");
        var previous = (await snapshots.ReadAuctionScrollAsync(window.Session, ct) ?? throw Changed()).Results;
        async Task Search()
        {
            var search = (await Read()).Search;
            if (search.IsEmpty) throw new InvalidOperationException("请先进入拍卖行购买页。");
            await Select(search, ui => ui.Search == search &&
                new[] { rule.Category, rule.Subcategory }.All(name => name.Length == 0 ||
                    ui.Categories.Any(row => row.Name == name && row.Selected)));
        }
        await Search();
        var attempts = 1;
        var waiting = Stopwatch.StartNew();
        var found = new Dictionary<int, AuctionMaterial>();
        var lastFirst = -1;
        var stationary = 0;
        var needTop = true;
        var stride = 8;
        ulong generation = 0;
        while (true)
        {
            var page = await Read(items: true);
            if ((page.Results == previous && previous != 0) || page.Items.Length == 0)
            {
                if (waiting.Elapsed >= TimeSpan.FromSeconds(4))
                {
                    if (attempts >= 3 || generation != 0)
                        throw new InvalidOperationException("没有新结果，请检查游戏搜索框与过滤条件。");
                    progress.Report($"重新搜索（{++attempts}/3）");
                    await Search();
                    waiting.Restart();
                }
                await Task.Delay(100, ct);
                continue;
            }
            waiting.Restart();
            if (generation != page.Results)
            {
                found.Clear();
                generation = page.Results;
                lastFirst = -1;
                needTop = true;
            }
            var rows = page.Items;
            if (needTop && page.First <= 1) needTop = false;
            var gap = !needTop && lastFirst > 0 && page.First > lastFirst &&
                !rows.Any(row => found.ContainsKey(row.Id));
            if (gap) stride = Math.Max(1, stride / 2);
            var rewind = needTop || gap;
            if (!collect && !rewind)
            {
                var match = rows.SingleOrDefault(x => x.Name == rule.Item && (rule.ItemId == 0 || x.Id == rule.ItemId));
                if (match is not null)
                {
                    await Select(match.Hit, ui => ui.Items.Contains(match), true);
                    return [Material(match)];
                }
            }
            if (!rewind)
                foreach (var row in rows) found[row.Id] = Material(row);
            progress.Report($"已读取 {found.Count} / {page.Total} 种材料");
            if (page.Total > 0 && found.Count == page.Total)
            {
                if (!collect) throw new InvalidOperationException($"当前分类没有在售的{rule.Item}。");
                return found.Values.OrderBy(x => x.Copper).ThenBy(x => x.Name).ToArray();
            }
            stationary = page.First == lastFirst ? stationary + 1 : 0;
            if (stationary >= 3)
                throw new InvalidOperationException($"列表未完整读取（{found.Count}/{page.Total}），请重新刷新。");
            lastFirst = page.First;
            var middle = rows[rows.Length / 2];
            await MoveAsync(window, middle.Hit, ct);
            if (await snapshots.ScrollAuctionAsync(page, middle.Hit,
                async cancellation =>
                {
                    var steps = Math.Min(stride, Math.Max(1, (rows.Length - 3) / 2));
                    for (var i = 0; i < steps; i++)
                    {
                        if (i > 0) await Task.Delay(40, cancellation);
                        var wheel = await input.ScrollMouseAsync(rewind ? 1 : -1, cancellation);
                        if (!wheel.Success) throw new InvalidOperationException(wheel.Error);
                    }
                }, ct) is null) throw Changed();
            await Task.Delay(100, ct);
        }

        static AuctionMaterial Material(ScanRow row) => new(row.Id, row.Name, row.Copper, row.Available);
    }

    internal async Task MoveAsync(AuctionWindowUi window, Rectangle hit, CancellationToken token, bool tab = false, CursorSnapshot? observed = null)
    {
        if (hit.Width < 6 || hit.Height < 6 || !(window.Window.Contains(hit) || tab && window.Window.IntersectsWith(hit))) throw Changed();
        var target = Rectangle.Inflate(hit, -2, -2);
        async Task<CursorSnapshot> Pointer(CancellationToken ct) =>
            (await snapshots.ReadPointerInSessionAsync(window.Session, ct))?.Cursor ?? throw Changed();
        var cursor = observed ?? await Pointer(token);
        if (target.Contains(cursor.Position)) return;
        if (!cursor.Bounds.Contains(hit) || !cursor.Bounds.Contains(cursor.Position)) throw Changed();
        // A single timed move avoids waiting for pointer feedback after every 70 pixels.
        // The endpoint can drift with mouse acceleration. Only the published cursor authorizes a click.
        if (input is ITimedMouseCurveInput timed)
        {
            var dx = hit.Left + hit.Width / 2 - cursor.Position.X;
            var dy = hit.Top + hit.Height / 2 - cursor.Position.Y;
            var duration = Math.Clamp((int)(Math.Sqrt(dx * dx + dy * dy) / 5.35), 20, 160);
            var move = await timed.MoveMouseCurveAsync(new(dx, dy), new(dx / 3, dy / 3),
                new(dx * 2 / 3, dy * 2 / 3), duration, token);
            if (!move.Success) throw new InvalidOperationException(move.Error);
            var timer = Stopwatch.StartNew();
            do
            {
                var point = await Pointer(token);
                if (target.Contains(point.Position)) return;
                await Task.Delay(8, token);
            } while (timer.ElapsedMilliseconds < 55);
        }
        await new FeedbackMouseMover(input, Pointer).MoveIntoAsync(target, TimeSpan.FromSeconds(3), token);
    }

    private static InvalidOperationException Changed() => new("拍卖窗口、商品或角色已变化，请返回购买列表后重试。");
}
